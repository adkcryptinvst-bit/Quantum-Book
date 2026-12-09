using QuantumBook.MarketData.Instruments;
using ZstdSharp;

namespace QuantumBook.Storage.RawJournal;

/// <summary>Итог проверки файла журнала (DATABASE_DESIGN.md §7).</summary>
public sealed record JournalScan(
    string Path,
    InstrumentId Instrument,
    DateOnly Day,
    int Blocks,
    long Records,
    long ValidLength,
    long FileLength,
    long? FirstTimeUs,
    long? LastTimeUs,
    string? Problem)
{
    /// <summary>Хвост после последнего целого блока (обрыв записи при отключении питания или сбое).</summary>
    public long DamagedTail => FileLength - ValidLength;
}

/// <summary>
/// Чтение <c>*.qraw</c>: блок за блоком с проверкой CRC. Повреждённый блок и всё после него не читаются —
/// это видимый конец данных, а не исключение посреди повтора.
/// </summary>
public static class RawJournalReader
{
    /// <summary>Проверяет заголовки и CRC всех блоков, не распаковывая данных.</summary>
    public static JournalScan Scan(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Scan(file, path);
    }

    internal static JournalScan Scan(Stream file, string path)
    {
        var length = file.Length;
        var start = new byte[Math.Min(length, 4096)];
        file.ReadExactly(start);
        var headerLength = RawJournalFormat.ReadFileHeader(start, out var id, out var day);
        if (headerLength < 0) return new JournalScan(path, default, default, 0, 0, 0, length, null, null, "не файл журнала или неизвестная версия");

        var blocks = 0;
        long records = 0;
        long? first = null, last = null;
        var position = (long)headerLength;
        string? problem = null;
        var header = new byte[RawJournalFormat.BlockHeaderSize];
        byte[] data = [];
        while (position < length)
        {
            if (length - position < RawJournalFormat.BlockHeaderSize)
            {
                problem = "незаконченный заголовок блока";
                break;
            }

            file.Position = position;
            file.ReadExactly(header);
            if (!RawJournalFormat.TryReadBlockHeader(header, out var block))
            {
                problem = "неверный заголовок блока";
                break;
            }

            if (length - position - RawJournalFormat.BlockHeaderSize < block.CompressedLength)
            {
                problem = "незаконченный блок";
                break;
            }

            if (data.Length < block.CompressedLength) data = new byte[block.CompressedLength];
            file.ReadExactly(data, 0, block.CompressedLength);
            if (RawJournalFormat.Crc(header, data.AsSpan(0, block.CompressedLength)) != block.Crc)
            {
                problem = "CRC блока не совпадает";
                break;
            }

            blocks++;
            records += block.Count;
            first ??= block.FirstTimeUs;
            last = block.LastTimeUs;
            position += RawJournalFormat.BlockHeaderSize + block.CompressedLength;
        }

        return new JournalScan(path, id, day, blocks, records, position, length, first, last, problem);
    }

    /// <summary>
    /// Записи файла по порядку. <paramref name="fromUs"/>/<paramref name="toUs"/> пропускают блоки целиком по времени
    /// из заголовка (без распаковки); границы внутри блока проверяет вызывающий.
    /// </summary>
    public static IEnumerable<JournalRecord> Read(string path, long fromUs = long.MinValue, long toUs = long.MaxValue)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        var length = file.Length;
        var start = new byte[Math.Min(length, 4096)];
        file.ReadExactly(start);
        var headerLength = RawJournalFormat.ReadFileHeader(start, out _, out _);
        if (headerLength < 0) yield break;

        using var decompressor = new Decompressor();
        var streams = new Dictionary<string, StreamKey>(StringComparer.Ordinal);
        var header = new byte[RawJournalFormat.BlockHeaderSize];
        var position = (long)headerLength;
        while (length - position >= RawJournalFormat.BlockHeaderSize)
        {
            file.Position = position;
            file.ReadExactly(header);
            if (!RawJournalFormat.TryReadBlockHeader(header, out var block)) yield break;
            if (length - position - RawJournalFormat.BlockHeaderSize < block.CompressedLength) yield break;
            position += RawJournalFormat.BlockHeaderSize + block.CompressedLength;
            if (block.LastTimeUs < fromUs || block.FirstTimeUs > toUs) continue;

            var compressed = new byte[block.CompressedLength];
            file.ReadExactly(compressed);
            if (RawJournalFormat.Crc(header, compressed) != block.Crc) yield break;
            var raw = new byte[block.RawLength];
            if (decompressor.Unwrap(compressed, raw) != block.RawLength) yield break;

            var memory = new ReadOnlyMemory<byte>(raw);
            var at = 0;
            var previous = block.FirstTimeUs;
            for (var i = 0; i < block.Count; i++)
            {
                yield return RawJournalFormat.ReadRecord(memory, ref at, ref previous, streams);
            }
        }
    }

    /// <summary>Файлы журнала инструмента, по дням.</summary>
    public static IReadOnlyList<(DateOnly Day, string Path)> Files(string dataRoot, InstrumentId id)
    {
        var dir = RawJournalFormat.Directory(dataRoot, id);
        if (!Directory.Exists(dir)) return [];
        return [.. Directory.EnumerateFiles(dir, "*" + RawJournalFormat.Extension)
            .Select(p => (Ok: RawJournalFormat.TryParseDay(p, out var d), Day: d, Path: p))
            .Where(x => x.Ok)
            .OrderBy(x => x.Day)
            .Select(x => (x.Day, x.Path))];
    }

    /// <summary>
    /// Записи инструмента за отрезок времени получения из всех файлов, которые его задевают (с соседними днями:
    /// кадр, полученный в 00:00:00.010, мог нести сделку прошлого дня).
    /// </summary>
    public static IEnumerable<JournalRecord> ReadRange(string dataRoot, InstrumentId id, long fromUs, long toUs)
    {
        var firstDay = RawJournalFormat.DayOf(fromUs);
        var lastDay = RawJournalFormat.DayOf(toUs);
        foreach (var (day, path) in Files(dataRoot, id))
        {
            if (day < firstDay || day > lastDay) continue;
            foreach (var record in Read(path, fromUs, toUs))
            {
                if (record.RecvTimeUs >= fromUs && record.RecvTimeUs <= toUs) yield return record;
            }
        }
    }
}
