using System.Globalization;
using System.Text;
using System.Text.Json;
using QuantumBook.MarketData.Instruments;
using QuantumBook.Storage.Segments;

namespace QuantumBook.Storage.Catalog;

/// <summary>
/// Удалённый файл рынка. <paramref name="Path"/> — от папки данных, разделитель <c>/</c>; <paramref name="Reason"/> —
/// <see cref="RemovalHistory.Budget"/> или <see cref="RemovalHistory.Age"/>.
/// </summary>
public sealed record RemovedFile(DateTime AtUtc, string Path, string Category, DateOnly? Day, long Bytes, string? Sha256, string Reason);

/// <summary>
/// Что и почему удалено у инструмента: <c>data\{биржа}\{рынок}\{символ}\removed.jsonl</c>, одна строка — один файл, только
/// дописывание (как <see cref="SpecHistory"/>). Строка пишется до удаления: так пропуск дня объясняется («удалено по
/// бюджету»), а не выглядит как «нет данных». Отметка объясняет только отсутствие: если файл на месте (удалить не
/// удалось), он важнее отметки. Сам файл не удаляется никогда.
/// </summary>
public static class RemovalHistory
{
    public const string FileName = "removed.jsonl";

    /// <summary>Удалён менеджером бюджета диска (занято ≥ 95 %).</summary>
    public const string Budget = "budget";

    /// <summary>Удалён по сроку хранения (сырой журнал — 30 дней).</summary>
    public const string Age = "age";

    private static readonly UTF8Encoding Utf8 = new(false);

    // Дописывают и запись журнала (срок), и бюджет (проверка каталога) — из разных потоков одного процесса.
    private static readonly object Sync = new();

    public static string PathOf(string dataRoot, InstrumentId id) => System.IO.Path.Combine(SegmentFormat.InstrumentDirectory(dataRoot, id), FileName);

    /// <summary>Дописывает строку и сбрасывает её на диск. Ошибка ввода-вывода выходит наружу: тогда файл не удаляют.</summary>
    public static void Append(string dataRoot, InstrumentId id, RemovedFile entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Append(dataRoot, id, [entry]);
    }

    /// <summary>Дописывает строки одной записью и сбрасывает их на диск (отметки дня стакана — все сразу).</summary>
    public static void Append(string dataRoot, InstrumentId id, IReadOnlyList<RemovedFile> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0) return;
        var line = string.Join("\n", entries.Select(Serialize));
        var path = PathOf(dataRoot, id);
        lock (Sync)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);

            // Последняя строка могла оборваться при отключении питания: новая начинается с новой строки.
            var prefix = string.Empty;
            if (file.Length > 0)
            {
                file.Position = file.Length - 1;
                if (file.ReadByte() != '\n') prefix = "\n";
            }

            file.Position = file.Length;
            file.Write(Utf8.GetBytes(prefix + line + "\n"));
            file.Flush(flushToDisk: true);
        }
    }

    /// <summary>Отметки по порядку строк; нет файла — пусто. Оборванные строки считаются отдельно.</summary>
    public static (IReadOnlyList<RemovedFile> Files, int BadLines) Read(string dataRoot, InstrumentId id)
    {
        var path = PathOf(dataRoot, id);
        var files = new List<RemovedFile>();
        var bad = 0;
        if (!File.Exists(path)) return (files, 0);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: false);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            if (TryParse(line, out var entry)) files.Add(entry);
            else bad++;
        }

        return (files, bad);
    }

    internal static string Serialize(RemovedFile entry)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("at", entry.AtUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
            w.WriteString("path", entry.Path);
            w.WriteString("category", entry.Category);
            if (entry.Day is { } day) w.WriteString("day", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            else w.WriteNull("day");
            w.WriteNumber("bytes", entry.Bytes);
            if (entry.Sha256 is { } sha) w.WriteString("sha256", sha);
            else w.WriteNull("sha256");
            w.WriteString("reason", entry.Reason);
            w.WriteEndObject();
        }

        return Utf8.GetString(buffer.ToArray());
    }

    private static bool TryParse(string line, out RemovedFile entry)
    {
        entry = null!;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var at = DateTime.ParseExact(root.GetProperty("at").GetString()!, "yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
            var dayElement = root.GetProperty("day");
            DateOnly? day = dayElement.ValueKind == JsonValueKind.Null
                ? null
                : DateOnly.ParseExact(dayElement.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var shaElement = root.GetProperty("sha256");
            entry = new RemovedFile(
                at,
                root.GetProperty("path").GetString()!,
                root.GetProperty("category").GetString()!,
                day,
                root.GetProperty("bytes").GetInt64(),
                shaElement.ValueKind == JsonValueKind.Null ? null : shaElement.GetString(),
                root.GetProperty("reason").GetString()!);
            return true;
        }
        catch (Exception e) when (e is JsonException or FormatException or KeyNotFoundException or InvalidOperationException or ArgumentNullException)
        {
            return false;
        }
    }
}
