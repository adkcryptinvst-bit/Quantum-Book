using System.Text;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Serialization;
using QuantumBook.Storage.Segments;

namespace QuantumBook.Storage.Catalog;

/// <summary>
/// Все версии спецификации инструмента, которые видела запись: <c>data\{биржа}\{рынок}\{символ}\specs.jsonl</c>, одна
/// версия — одна строка канонического JSON, только дописывание. Старые дни читаются в своём масштабе цены и после смены
/// шага у биржи, поэтому версии хранятся в файле рядом с данными, а каталог <c>market.db</c> — лишь их проекция
/// (испорченный каталог собирается заново без потерь). <c>instrument.json</c> — только последняя версия (кэш справочника).
/// </summary>
public static class SpecHistory
{
    public const string FileName = "specs.jsonl";

    private static readonly UTF8Encoding Utf8 = new(false);

    public static string PathOf(string dataRoot, InstrumentId id) => Path.Combine(SegmentFormat.InstrumentDirectory(dataRoot, id), FileName);

    /// <summary>Дописывает версию, если точно такой строки ещё нет. <see langword="true"/> — дописана.</summary>
    public static bool Append(string dataRoot, InstrumentSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var line = CanonicalJson.SerializeInstrument(spec);
        var path = PathOf(dataRoot, spec.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        using (var reader = new StreamReader(file, Utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true))
        {
            while (reader.ReadLine() is { } existing)
            {
                if (existing == line) return false;
            }
        }

        // Последняя строка могла оборваться при отключении питания: новая версия начинается с новой строки.
        var prefix = string.Empty;
        if (file.Length > 0)
        {
            file.Position = file.Length - 1;
            if (file.ReadByte() != '\n') prefix = "\n";
        }

        file.Position = file.Length;
        file.Write(Utf8.GetBytes(prefix + line + "\n"));
        file.Flush(flushToDisk: true);
        return true;
    }

    /// <summary>Версии из файла по порядку строк; строки, которые не разбираются (оборванная запись), считаются отдельно.</summary>
    public static (IReadOnlyList<InstrumentSpec> Specs, int BadLines) Read(string path)
    {
        var specs = new List<InstrumentSpec>();
        var bad = 0;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file, Utf8, detectEncodingFromByteOrderMarks: false);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            try
            {
                specs.Add(CanonicalJson.DeserializeInstrument(line));
            }
            catch (Exception e) when (e is System.Text.Json.JsonException or FormatException or KeyNotFoundException or InvalidOperationException or ArgumentException)
            {
                bad++;
            }
        }

        return (specs, bad);
    }
}
