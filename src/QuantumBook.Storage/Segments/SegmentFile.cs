using System.Buffers;
using System.Buffers.Binary;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using ZstdSharp;

namespace QuantumBook.Storage.Segments;

/// <summary>Итог проверки файла сегмента (DATABASE_DESIGN.md §7).</summary>
public sealed record SegmentScan(string Path, SegmentHeader Header, int Blocks, long Records, long ValidLength, long FileLength, long? FirstTimeUs, long? LastTimeUs, string? Problem)
{
    /// <summary>Хвост после последнего целого блока (обрыв записи при отключении питания или сбое).</summary>
    public long DamagedTail => FileLength - ValidLength;
}

/// <summary>Чтение сегментов: блок за блоком с проверкой CRC; повреждённый блок и всё после него не читаются.</summary>
public static class SegmentReader
{
    public static SegmentScan Scan(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = file.Length;
        var start = new byte[Math.Min(length, 4096)];
        file.ReadExactly(start);
        var headerLength = SegmentFormat.ReadFileHeader(start, out var header);
        if (headerLength < 0) return new SegmentScan(path, default, 0, 0, 0, length, null, null, "не файл сегмента или неизвестная версия");

        var blocks = 0;
        long records = 0;
        long? first = null, last = null;
        var position = (long)headerLength;
        string? problem = null;
        var head = new byte[SegmentFormat.BlockHeaderSize];
        byte[] data = [];
        while (position < length)
        {
            if (length - position < SegmentFormat.BlockHeaderSize)
            {
                problem = "незаконченный заголовок блока";
                break;
            }

            file.Position = position;
            file.ReadExactly(head);
            if (!SegmentFormat.TryReadBlockHeader(head, out var block))
            {
                problem = "неверный заголовок блока";
                break;
            }

            if (length - position - SegmentFormat.BlockHeaderSize < block.CompressedLength)
            {
                problem = "незаконченный блок";
                break;
            }

            if (data.Length < block.CompressedLength) data = new byte[block.CompressedLength];
            file.ReadExactly(data, 0, block.CompressedLength);
            if (SegmentFormat.Crc(head, data.AsSpan(0, block.CompressedLength)) != block.Crc)
            {
                problem = "CRC блока не совпадает";
                break;
            }

            blocks++;
            records += block.Count;
            first = first is null ? block.FirstTimeUs : Math.Min(first.Value, block.FirstTimeUs);
            last = last is null ? block.LastTimeUs : Math.Max(last.Value, block.LastTimeUs);
            position += SegmentFormat.BlockHeaderSize + block.CompressedLength;
        }

        return new SegmentScan(path, header, blocks, records, position, length, first, last, problem);
    }

    public static IEnumerable<TradeEvent> ReadTrades(string path, long fromUs = long.MinValue, long toUs = long.MaxValue)
        => Read(path, SegmentKind.Trades, fromUs, toUs, (codec, span, at, header) => (codec.ReadTrade(span, ref at, header.Instrument), at));

    /// <summary>Записи стакана по порядку. Чтобы получить книгу на момент — <see cref="BookReplay"/>.</summary>
    public static IEnumerable<BookRecord> ReadBook(string path, long fromUs = long.MinValue, long toUs = long.MaxValue)
        => Read(path, SegmentKind.Book, fromUs, toUs, (codec, span, at, _) => (codec.ReadBook(span, ref at), at));

    public static IEnumerable<MarketEvent> ReadEvents(string path, long fromUs = long.MinValue, long toUs = long.MaxValue)
        => Read(path, SegmentKind.Events, fromUs, toUs, (codec, span, at, header) => (codec.ReadEvent(span, ref at, header.Instrument), at));

    private delegate (T Record, int At) RecordReader<T>(SegmentCodec codec, ReadOnlySpan<byte> span, int at, SegmentHeader header);

    /// <summary>
    /// Блоки, целиком лежащие вне [<paramref name="fromUs"/>, <paramref name="toUs"/>] по времени биржи, пропускаются без
    /// распаковки; границы внутри блока проверяет вызывающий.
    /// </summary>
    private static IEnumerable<T> Read<T>(string path, SegmentKind kind, long fromUs, long toUs, RecordReader<T> read)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        var length = file.Length;
        var start = new byte[Math.Min(length, 4096)];
        file.ReadExactly(start);
        var headerLength = SegmentFormat.ReadFileHeader(start, out var header);
        if (headerLength < 0) throw new InvalidDataException($"{path}: не файл сегмента или неизвестная версия");
        if (header.Kind != kind) throw new InvalidDataException($"{path}: в файле {header.Kind}, а читается {kind}");

        using var decompressor = new Decompressor();
        var codec = new SegmentCodec();
        var head = new byte[SegmentFormat.BlockHeaderSize];
        var position = (long)headerLength;
        while (length - position >= SegmentFormat.BlockHeaderSize)
        {
            file.Position = position;
            file.ReadExactly(head);
            if (!SegmentFormat.TryReadBlockHeader(head, out var block)) yield break;
            if (length - position - SegmentFormat.BlockHeaderSize < block.CompressedLength) yield break;
            position += SegmentFormat.BlockHeaderSize + block.CompressedLength;
            if (block.LastTimeUs < fromUs || block.FirstTimeUs > toUs) continue;

            var compressed = new byte[block.CompressedLength];
            file.ReadExactly(compressed);
            if (SegmentFormat.Crc(head, compressed) != block.Crc) yield break;
            var raw = new byte[block.RawLength];
            if (decompressor.Unwrap(compressed, raw) != block.RawLength) yield break;

            codec.Reset();
            var at = 0;
            for (var i = 0; i < block.Count; i++)
            {
                var (record, next) = read(codec, raw, at, header);
                at = next;
                yield return record;
            }
        }
    }

    /// <summary>Файлы инструмента за день (может не быть ни одного).</summary>
    public static IReadOnlyList<string> DayFiles(string dataRoot, InstrumentId id, DateOnly day)
    {
        var dir = SegmentFormat.DayDirectory(dataRoot, id, day);
        if (!Directory.Exists(dir)) return [];
        return [.. Directory.EnumerateFiles(dir).Where(p => p.EndsWith(".qbt", StringComparison.Ordinal) || p.EndsWith(".qbb", StringComparison.Ordinal) || p.EndsWith(".qbm", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];
    }
}

/// <summary>Перенос сегментов (пересборка из журнала пишет во временную папку, потом переносит дни).</summary>
public static class SegmentMerge
{
    /// <summary>
    /// Ставит записи <paramref name="source"/> перед записями <paramref name="destination"/>: если файла назначения нет —
    /// просто перемещает. Пересборка восстанавливает то, что было записано раньше живой записи этого дня, поэтому её
    /// блоки идут первыми, и книга читается по порядку. Блоки самостоятельны, заголовки обоих файлов должны совпадать.
    /// Файл назначения заменяется целиком через временный файл; источник удаляется.
    /// </summary>
    public static void PrependTo(string source, string destination)
    {
        var from = SegmentReader.Scan(source);
        if (from.ValidLength == 0) throw new InvalidDataException($"{source}: {from.Problem}");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destination)!);
        if (!File.Exists(destination))
        {
            if (from.DamagedTail > 0)
            {
                using var cut = new FileStream(source, FileMode.Open, FileAccess.Write, FileShare.None);
                cut.SetLength(from.ValidLength);
            }

            File.Move(source, destination);
            return;
        }

        var to = SegmentReader.Scan(destination);
        if (to.ValidLength == 0 || to.Header != from.Header) throw new InvalidDataException($"{destination}: другой заголовок, соединить нельзя");
        var merged = destination + ".merge";
        using (var output = new FileStream(merged, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            output.Write(SegmentFormat.FileHeader(from.Header.Kind, from.Header.Instrument, from.Header.Day, from.Header.Variant));
            CopyBlocks(source, from.ValidLength, output);
            CopyBlocks(destination, to.ValidLength, output);
            output.Flush(flushToDisk: true);
        }

        File.Move(merged, destination, overwrite: true);
        File.Delete(source);
    }

    private static void CopyBlocks(string path, long validLength, FileStream output)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var start = new byte[Math.Min(validLength, 4096)];
        input.ReadExactly(start);
        var headerLength = SegmentFormat.ReadFileHeader(start, out _);
        input.Position = headerLength;
        var remaining = validLength - headerLength;
        var buffer = new byte[1 << 20];
        while (remaining > 0)
        {
            var n = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (n <= 0) throw new EndOfStreamException(path);
            output.Write(buffer, 0, n);
            remaining -= n;
        }
    }
}

/// <summary>
/// Дописывание одного файла сегмента. Открывает файл дня (существующий проверяет и отрезает повреждённый хвост),
/// копит записи в блок и пишет блок целиком. Не потокобезопасен: работает в потоке записи хранилища.
/// </summary>
internal sealed class SegmentAppender : IDisposable
{
    private readonly ArrayBufferWriter<byte> _block = new(1 << 16);
    private readonly SegmentCodec _codec = new();
    private readonly Compressor _compressor;
    private readonly FileStream _file;
    private byte[] _compressed = [];
    private int _count;
    private long _firstUs;
    private long _lastUs;

    private SegmentAppender(string path, FileStream file, int zstdLevel, string? recovered)
    {
        Path = path;
        _file = file;
        _compressor = new Compressor(zstdLevel);
        Recovered = recovered;
    }

    public string Path { get; }

    /// <summary>Что пришлось исправить при открытии (повреждённый хвост, чужой файл).</summary>
    public string? Recovered { get; }

    public int Count => _count;

    public long BlockOpenedAt { get; private set; }

    public long LastWriteAt { get; set; }

    public long RawBytes => _block.WrittenCount;

    public static SegmentAppender Open(string path, SegmentKind kind, InstrumentId id, DateOnly day, string variant, int zstdLevel)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        string? recovered = null;
        if (File.Exists(path))
        {
            var scan = SegmentReader.Scan(path);
            if (scan.ValidLength == 0 || scan.Header.Kind != kind || scan.Header.Day != day || scan.Header.Instrument != id || scan.Header.Variant != variant)
            {
                File.Move(path, path + ".bad", overwrite: true);
                recovered = $"{System.IO.Path.GetFileName(path)}: не тот файл ({scan.Problem ?? "другой заголовок"}), отложен как .bad";
            }
            else if (scan.DamagedTail > 0)
            {
                using (var cut = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read))
                {
                    cut.SetLength(scan.ValidLength);
                }

                recovered = $"{System.IO.Path.GetFileName(path)}: отрезан повреждённый хвост {scan.DamagedTail} байт ({scan.Problem}); целых блоков {scan.Blocks}";
            }
        }

        var exists = File.Exists(path);
        var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read | FileShare.Delete, 1 << 16);
        try
        {
            if (!exists || file.Length == 0)
            {
                file.SetLength(0);
                file.Write(SegmentFormat.FileHeader(kind, id, day, variant));
                file.Flush(flushToDisk: true);
            }

            file.Seek(0, SeekOrigin.End);
        }
        catch
        {
            file.Dispose();
            throw;
        }

        return new SegmentAppender(path, file, zstdLevel, recovered);
    }

    /// <summary>Добавляет запись в текущий блок. <paramref name="timeUs"/> — время биржи (для заголовка блока).</summary>
    public void Add(long timeUs, long now, Action<SegmentCodec, ArrayBufferWriter<byte>> write)
    {
        if (_count == 0)
        {
            _codec.Reset();
            _firstUs = timeUs;
            _lastUs = timeUs;
            BlockOpenedAt = now;
        }

        write(_codec, _block);
        _firstUs = Math.Min(_firstUs, timeUs);
        _lastUs = Math.Max(_lastUs, timeUs);
        _count++;
        LastWriteAt = now;
    }

    /// <summary>Сжимает и пишет блок; возвращает число записанных байт (0 — блок пуст).</summary>
    public int CloseBlock()
    {
        if (_count == 0) return 0;
        var raw = _block.WrittenSpan;
        var bound = Compressor.GetCompressBound(raw.Length);
        if (_compressed.Length < bound) _compressed = new byte[bound];
        var compressedLength = _compressor.Wrap(raw, _compressed);
        Span<byte> header = stackalloc byte[SegmentFormat.BlockHeaderSize];
        SegmentFormat.WriteBlockHeader(header, compressedLength, raw.Length, _count, _firstUs, _lastUs);
        BinaryPrimitives.WriteUInt32LittleEndian(header[SegmentFormat.CrcOffset..], SegmentFormat.Crc(header, _compressed.AsSpan(0, compressedLength)));
        _block.ResetWrittenCount();
        _count = 0;
        _file.Write(header);
        _file.Write(_compressed, 0, compressedLength);
        _file.Flush(flushToDisk: false);
        return SegmentFormat.BlockHeaderSize + compressedLength;
    }

    public void Sync() => _file.Flush(flushToDisk: true);

    /// <summary>Записи блока, не записанные на диск, теряются: перед закрытием вызывать <see cref="CloseBlock"/>.</summary>
    public void Dispose()
    {
        try
        {
            _file.Flush(flushToDisk: true);
        }
        finally
        {
            _file.Dispose();
            _compressor.Dispose();
        }
    }
}
