using System.Globalization;
using System.Text;
using System.Text.Json;
using QuantumBook.MarketData.Instruments;
using QuantumBook.Storage.Segments;

namespace QuantumBook.Storage.Catalog;

/// <summary>
/// Итог сверки дня с архивом биржи и дозаполнения (план 4А.8). Пути — от папки данных, разделитель <c>/</c>.
/// <see cref="RecordedBytes"/> и <see cref="RecordedModifiedTicks"/> — наш файл дня на момент сверки: если он с тех пор
/// изменился (пересборка дописала день), день сверяется заново. <see cref="Problem"/> — почему дозаполнения нет.
/// </summary>
public sealed record CompletenessMark
{
    public required DateTime AtUtc { get; init; }
    public required DateOnly Day { get; init; }
    public required string Variant { get; init; }
    public required string Archive { get; init; }
    public string? ArchiveSha256 { get; init; }
    public long ArchiveBytes { get; init; }
    public string? Recorded { get; init; }
    public long RecordedBytes { get; init; }
    /// <summary>Время изменения нашего файла дня (тики UTC, точно как у файловой системы).</summary>
    public long? RecordedModifiedTicks { get; init; }
    public string? Fill { get; init; }
    public long FillBytes { get; init; }
    public long ArchiveTrades { get; init; }
    public long Matched { get; init; }
    public long MatchedBackfill { get; init; }
    public long FilledBefore { get; init; }
    public long Filled { get; init; }
    public long Extra { get; init; }
    public long Mismatched { get; init; }
    public long Duplicates { get; init; }
    public long Unexplained { get; init; }
    public long UnexplainedRanges { get; init; }
    public long Rows { get; init; }
    public long Rejected { get; init; }
    public long FinerPrice { get; init; }
    public bool Streamed { get; init; } = true;
    public string? Problem { get; init; }

    /// <summary>Записано вживую, % дня.</summary>
    public double RecordedPercent => ArchiveTrades == 0 ? 0 : 100.0 * Matched / ArchiveTrades;

    /// <summary>После дозаполнения, % дня.</summary>
    public double FilledPercent => ArchiveTrades == 0 ? 0 : 100.0 * (Matched + FilledBefore + Filled) / ArchiveTrades;
}

/// <summary>
/// Итоги сверки дней с архивом: <c>data\{биржа}\{рынок}\{символ}\completeness.jsonl</c>, одна строка — одна сверка
/// дня, только дописывание (как <see cref="RemovalHistory"/>). Последняя строка дня — его отметка: день с отметкой без
/// проблемы, чей файл записи с тех пор не менялся, второй раз не сверяется. Оборванная строка не читается, и день
/// сверяется заново. Файл не удаляется никогда.
/// </summary>
public static class CompletenessLog
{
    public const string FileName = "completeness.jsonl";

    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly object Sync = new();

    public static string PathOf(string dataRoot, InstrumentId id) => System.IO.Path.Combine(SegmentFormat.InstrumentDirectory(dataRoot, id), FileName);

    /// <summary>Дописывает строку и сбрасывает её на диск.</summary>
    public static void Append(string dataRoot, InstrumentId id, CompletenessMark mark)
    {
        ArgumentNullException.ThrowIfNull(mark);
        var path = PathOf(dataRoot, id);
        lock (Sync)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            var prefix = string.Empty;
            if (file.Length > 0)
            {
                file.Position = file.Length - 1;
                if (file.ReadByte() != '\n') prefix = "\n";
            }

            file.Position = file.Length;
            file.Write(Utf8.GetBytes(prefix + Serialize(mark) + "\n"));
            file.Flush(flushToDisk: true);
        }
    }

    /// <summary>Все строки по порядку; нет файла — пусто. Оборванные строки считаются отдельно.</summary>
    public static (IReadOnlyList<CompletenessMark> Marks, int BadLines) Read(string dataRoot, InstrumentId id)
    {
        var path = PathOf(dataRoot, id);
        var marks = new List<CompletenessMark>();
        var bad = 0;
        if (!File.Exists(path)) return (marks, 0);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: false);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            if (TryParse(line, out var mark)) marks.Add(mark);
            else bad++;
        }

        return (marks, bad);
    }

    /// <summary>Последняя отметка каждого дня.</summary>
    public static IReadOnlyDictionary<DateOnly, CompletenessMark> Latest(string dataRoot, InstrumentId id)
    {
        var latest = new Dictionary<DateOnly, CompletenessMark>();
        foreach (var mark in Read(dataRoot, id).Marks) latest[mark.Day] = mark;
        return latest;
    }

    private const string TimeFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";

    internal static string Serialize(CompletenessMark m)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("at", m.AtUtc.ToString(TimeFormat, CultureInfo.InvariantCulture));
            w.WriteString("day", m.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            w.WriteString("variant", m.Variant);
            w.WriteString("archive", m.Archive);
            Text(w, "archiveSha256", m.ArchiveSha256);
            w.WriteNumber("archiveBytes", m.ArchiveBytes);
            Text(w, "recorded", m.Recorded);
            w.WriteNumber("recordedBytes", m.RecordedBytes);
            if (m.RecordedModifiedTicks is { } ticks) w.WriteNumber("recordedModifiedTicks", ticks);
            else w.WriteNull("recordedModifiedTicks");
            Text(w, "fill", m.Fill);
            w.WriteNumber("fillBytes", m.FillBytes);
            w.WriteNumber("archiveTrades", m.ArchiveTrades);
            w.WriteNumber("matched", m.Matched);
            w.WriteNumber("matchedBackfill", m.MatchedBackfill);
            w.WriteNumber("filledBefore", m.FilledBefore);
            w.WriteNumber("filled", m.Filled);
            w.WriteNumber("extra", m.Extra);
            w.WriteNumber("mismatched", m.Mismatched);
            w.WriteNumber("duplicates", m.Duplicates);
            w.WriteNumber("unexplained", m.Unexplained);
            w.WriteNumber("unexplainedRanges", m.UnexplainedRanges);
            w.WriteNumber("rows", m.Rows);
            w.WriteNumber("rejected", m.Rejected);
            w.WriteNumber("finerPrice", m.FinerPrice);
            w.WriteBoolean("streamed", m.Streamed);
            Text(w, "problem", m.Problem);
            w.WriteEndObject();
        }

        return Utf8.GetString(buffer.ToArray());
    }

    private static void Text(Utf8JsonWriter w, string name, string? value)
    {
        if (value is null) w.WriteNull(name);
        else w.WriteString(name, value);
    }

    internal static bool TryParse(string line, out CompletenessMark mark)
    {
        mark = null!;
        try
        {
            using var document = JsonDocument.Parse(line);
            var r = document.RootElement;
            mark = new CompletenessMark
            {
                AtUtc = Time(r.GetProperty("at").GetString()!),
                Day = DateOnly.ParseExact(r.GetProperty("day").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                Variant = r.GetProperty("variant").GetString()!,
                Archive = r.GetProperty("archive").GetString()!,
                ArchiveSha256 = OptText(r, "archiveSha256"),
                ArchiveBytes = r.GetProperty("archiveBytes").GetInt64(),
                Recorded = OptText(r, "recorded"),
                RecordedBytes = r.GetProperty("recordedBytes").GetInt64(),
                RecordedModifiedTicks = r.GetProperty("recordedModifiedTicks") is { ValueKind: JsonValueKind.Number } ticks ? ticks.GetInt64() : null,
                Fill = OptText(r, "fill"),
                FillBytes = r.GetProperty("fillBytes").GetInt64(),
                ArchiveTrades = r.GetProperty("archiveTrades").GetInt64(),
                Matched = r.GetProperty("matched").GetInt64(),
                MatchedBackfill = r.GetProperty("matchedBackfill").GetInt64(),
                FilledBefore = r.GetProperty("filledBefore").GetInt64(),
                Filled = r.GetProperty("filled").GetInt64(),
                Extra = r.GetProperty("extra").GetInt64(),
                Mismatched = r.GetProperty("mismatched").GetInt64(),
                Duplicates = r.GetProperty("duplicates").GetInt64(),
                Unexplained = r.GetProperty("unexplained").GetInt64(),
                UnexplainedRanges = r.GetProperty("unexplainedRanges").GetInt64(),
                Rows = r.GetProperty("rows").GetInt64(),
                Rejected = r.GetProperty("rejected").GetInt64(),
                FinerPrice = r.GetProperty("finerPrice").GetInt64(),
                Streamed = r.GetProperty("streamed").GetBoolean(),
                Problem = OptText(r, "problem"),
            };
            return true;
        }
        catch (Exception e) when (e is JsonException or FormatException or KeyNotFoundException or InvalidOperationException or ArgumentNullException)
        {
            return false;
        }
    }

    private static DateTime Time(string text)
        => DateTime.ParseExact(text, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    private static string? OptText(JsonElement root, string name)
    {
        var e = root.GetProperty(name);
        return e.ValueKind == JsonValueKind.Null ? null : e.GetString();
    }
}
