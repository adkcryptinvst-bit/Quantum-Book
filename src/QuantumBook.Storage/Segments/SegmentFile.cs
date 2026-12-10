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
    public static SegmentScan Scan(string path) => Scan(path, null);

    /// <summary>
    /// Проверка с продолжением: <paramref name="resume"/> — прошлый итог того же файла. Файлы только дописываются, поэтому
    /// проверяются лишь новые блоки после его конца. Если там не начало целого блока (файл заменён или укорочен) —
    /// файл проверяется заново целиком. <paramref name="cancel"/> проверяется на каждом блоке: остановка записи не ждёт
    /// конца большого файла.
    /// </summary>
    public static SegmentScan Scan(string path, SegmentScan? resume, CancellationToken cancel = default) => Scan(path, resume, null, cancel);

    /// <summary>
    /// То же с <paramref name="onBlock"/>: вызывается на каждом целом блоке — номер блока от начала файла, наименьшее и
    /// наибольшее время биржи. Номер 0 при продолжении значит, что файл проверяется заново целиком.
    /// </summary>
    public static SegmentScan Scan(string path, SegmentScan? resume, Action<int, long, long>? onBlock, CancellationToken cancel = default)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        var length = file.Length;
        var start = new byte[Math.Min(length, 4096)];
        file.ReadExactly(start);
        var headerLength = SegmentFormat.ReadFileHeader(start, out var header);
        if (headerLength < 0) return new SegmentScan(path, default, 0, 0, 0, length, null, null, "не файл сегмента или неизвестная версия");

        var from = new SegmentScan(path, header, 0, 0, headerLength, length, null, null, null);
        if (resume is { Blocks: > 0 } r && r.Header == header && r.ValidLength > headerLength && r.ValidLength <= length) from = r;
        var scan = Continue(file, path, length, from, onBlock, cancel);
        if (from.ValidLength > headerLength && scan.ValidLength == from.ValidLength && scan.Problem is { } problem && !IsUnfinished(problem))
        {
            scan = Continue(file, path, length, new SegmentScan(path, header, 0, 0, headerLength, length, null, null, null), onBlock, cancel);
        }

        return scan;
    }

    /// <summary>
    /// Только заголовки блоков от начала файла до <paramref name="validLength"/> (уже проверенная часть): номер блока,
    /// наименьшее и наибольшее время биржи. Данные блоков не читаются — для дыр в данных у файлов, проверенных раньше.
    /// </summary>
    public static void WalkBlocks(string path, long validLength, Action<int, long, long> onBlock, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(onBlock);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
        var start = new byte[Math.Min(file.Length, 4096)];
        file.ReadExactly(start);
        var position = (long)SegmentFormat.ReadFileHeader(start, out _);
        if (position < 0) return;
        var end = Math.Min(validLength, file.Length);
        var head = new byte[SegmentFormat.BlockHeaderSize];
        var index = 0;
        while (end - position >= SegmentFormat.BlockHeaderSize)
        {
            cancel.ThrowIfCancellationRequested();
            file.Position = position;
            file.ReadExactly(head);
            if (!SegmentFormat.TryReadBlockHeader(head, out var block) || end - position - SegmentFormat.BlockHeaderSize < block.CompressedLength) return;
            onBlock(index++, block.FirstTimeUs, block.LastTimeUs);
            position += SegmentFormat.BlockHeaderSize + block.CompressedLength;
        }
    }

    /// <summary>
    /// Заголовки блоков в последних <paramref name="tailBytes"/> байтах файла, без обхода с начала (запуск записи после
    /// сбоя не ждёт десятков тысяч заголовков). В хвосте ищется цепочка заголовков, которая доходит до конца файла
    /// (последний блок может быть недописан); её первый блок сверяется по CRC, у всех проверяются резерв и время (день
    /// файла ± сутки). Цепочки нет (испорченный хвост, блок больше хвоста) — <see langword="false"/>: тогда — с начала.
    /// </summary>
    public static bool WalkTail(string path, long tailBytes, Action<long, long> onBlock)
    {
        ArgumentNullException.ThrowIfNull(onBlock);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
        var length = file.Length;
        var start = new byte[Math.Min(length, 4096)];
        file.ReadExactly(start);
        var headerEnd = SegmentFormat.ReadFileHeader(start, out var header);
        if (headerEnd < 0) return false;
        var from = Math.Max(headerEnd, length - tailBytes);
        var buffer = new byte[length - from];
        file.Position = from;
        file.ReadExactly(buffer);
        var dayStart = (header.Day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) - DateTime.UnixEpoch).Ticks / 10;
        var (low, high) = (dayStart - 86_400_000_000, dayStart + (2 * 86_400_000_000));
        for (var i = 0; i + SegmentFormat.BlockHeaderSize <= buffer.Length; i++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(i)) != SegmentFormat.BlockMagic) continue;
            if (from + i != headerEnd && !Anchored(buffer, i)) continue;
            if (!Chain(buffer, i, low, high, null)) continue;
            Chain(buffer, i, low, high, onBlock);
            return true;
        }

        return from == headerEnd && buffer.Length < SegmentFormat.BlockHeaderSize; // файл без блоков (или только начатый) — блоков нет
    }

    /// <summary>Первый блок цепочки целиком в хвосте и сходится по CRC.</summary>
    private static bool Anchored(byte[] buffer, int at)
    {
        if (!SegmentFormat.TryReadBlockHeader(buffer.AsSpan(at, SegmentFormat.BlockHeaderSize), out var block)) return false;
        if (buffer.Length - at - SegmentFormat.BlockHeaderSize < block.CompressedLength) return false;
        var head = buffer.AsSpan(at, SegmentFormat.BlockHeaderSize);
        return SegmentFormat.Crc(head[..SegmentFormat.CrcOffset], buffer.AsSpan(at + SegmentFormat.BlockHeaderSize, block.CompressedLength)) == block.Crc;
    }

    /// <summary>Цепочка заголовков от <paramref name="at"/> до конца буфера: хотя бы один целый блок, конец — точно или недописанный блок.</summary>
    private static bool Chain(byte[] buffer, int at, long low, long high, Action<long, long>? onBlock)
    {
        long position = at;
        var blocks = 0;
        while (buffer.Length - position >= SegmentFormat.BlockHeaderSize)
        {
            var head = buffer.AsSpan((int)position, SegmentFormat.BlockHeaderSize);
            if (!SegmentFormat.TryReadBlockHeader(head, out var block) || BinaryPrimitives.ReadUInt32LittleEndian(head[36..]) != 0) return false;
            if (block.FirstTimeUs > block.LastTimeUs || block.FirstTimeUs < low || block.LastTimeUs > high) return false;
            var next = position + SegmentFormat.BlockHeaderSize + block.CompressedLength;
            if (next > buffer.Length) break; // последний блок недописан (сбой посреди записи)
            onBlock?.Invoke(block.FirstTimeUs, block.LastTimeUs);
            blocks++;
            position = next;
        }

        return blocks > 0;
    }

    /// <summary>Незаконченный последний блок: у файла, в который ещё пишут, это не ошибка, а блок в пути на диск.</summary>
    public static bool IsUnfinished(string problem) => problem is UnfinishedHeader or UnfinishedBlock;

    internal const string UnfinishedHeader = "незаконченный заголовок блока";
    internal const string UnfinishedBlock = "незаконченный блок";

    private static SegmentScan Continue(FileStream file, string path, long length, SegmentScan from, Action<int, long, long>? onBlock, CancellationToken cancel)
    {
        var blocks = from.Blocks;
        var records = from.Records;
        var first = from.FirstTimeUs;
        var last = from.LastTimeUs;
        var position = from.ValidLength;
        string? problem = null;
        var head = new byte[SegmentFormat.BlockHeaderSize];
        byte[] data = [];
        while (position < length)
        {
            cancel.ThrowIfCancellationRequested();
            if (length - position < SegmentFormat.BlockHeaderSize)
            {
                problem = UnfinishedHeader;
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
                problem = UnfinishedBlock;
                break;
            }

            if (data.Length < block.CompressedLength) data = new byte[block.CompressedLength];
            file.ReadExactly(data, 0, block.CompressedLength);
            if (SegmentFormat.Crc(head, data.AsSpan(0, block.CompressedLength)) != block.Crc)
            {
                problem = "CRC блока не совпадает";
                break;
            }

            onBlock?.Invoke(blocks, block.FirstTimeUs, block.LastTimeUs);
            blocks++;
            records += block.Count;
            first = first is null ? block.FirstTimeUs : Math.Min(first.Value, block.FirstTimeUs);
            last = last is null ? block.LastTimeUs : Math.Max(last.Value, block.LastTimeUs);
            position += SegmentFormat.BlockHeaderSize + block.CompressedLength;
        }

        return new SegmentScan(path, from.Header, blocks, records, position, length, first, last, problem);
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
    /// <summary>Суффикс подготовленного файла рядом с файлом дня.</summary>
    public const string MergedSuffix = ".merge";

    /// <summary>
    /// Ставит записи <paramref name="source"/> перед записями <paramref name="destination"/> сразу (подготовка и замена
    /// подряд). Только когда файл дня никто не пишет; при живой записи — <see cref="Prepare"/> здесь и
    /// <see cref="MarketStore.CommitMergeAsync"/> в потоке записи.
    /// </summary>
    /// <returns><see langword="false"/> — соединять нечего: источник пуст или его записи уже есть в файле дня.</returns>
    public static bool PrependTo(string source, string destination, CancellationToken cancel = default)
    {
        var merge = Prepare(source, destination, cancel);
        if (merge is null) return false;
        Commit(merge);
        return true;
    }

    /// <summary>
    /// Тяжёлая часть: пишет рядом с файлом дня <c>*.merge</c> = заголовок + блоки источника + целые блоки файла дня на
    /// этот момент. Файл дня не меняется и не блокируется: живая запись может его дописывать.
    /// Пересборка восстанавливает то, что было раньше живой записи, поэтому её блоки идут первыми и книга читается
    /// по порядку. Если файл дня начинается с той же записи, что и источник (те же время биржи, время и номер
    /// получения), источник уже в нём — соединение прошло раньше: возвращает <see langword="null"/>, и повтор после
    /// сбоя ничего не задваивает. Сравнивается сама запись, а не время: часы биржи и ПК могут расходиться.
    /// </summary>
    public static PreparedMerge? Prepare(string source, string destination, CancellationToken cancel = default)
    {
        var from = SegmentReader.Scan(source);
        if (from.ValidLength == 0) throw new InvalidDataException($"{source}: {from.Problem}");
        if (from.Blocks == 0) return null;
        SegmentScan? to = null;
        if (File.Exists(destination))
        {
            to = SegmentReader.Scan(destination);
            if (to.ValidLength == 0 || to.Header != from.Header) throw new InvalidDataException($"{destination}: другой заголовок, соединить нельзя");
            if (to.Blocks > 0 && FirstMeta(destination, to.Header.Kind) is { } first && first == FirstMeta(source, from.Header.Kind)) return null;
        }

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destination)!);
        var merged = destination + MergedSuffix;
        try
        {
            using (var output = new FileStream(merged, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                output.Write(SegmentFormat.FileHeader(from.Header.Kind, from.Header.Instrument, from.Header.Day, from.Header.Variant));
                CopyBlocks(source, null, from.ValidLength, output, cancel);
                if (to is not null) CopyBlocks(destination, null, to.ValidLength, output, cancel);
                output.Flush(flushToDisk: true);
            }
        }
        catch
        {
            DeleteQuietly(merged);
            throw;
        }

        return new PreparedMerge(source, destination, merged, from.Header, to);
    }

    /// <summary>
    /// Замена: дописанное в файл дня после подготовки переносится в конец <c>*.merge</c>, затем он становится файлом
    /// дня, а источник удаляется. Вызывать там, где файл дня в это время никто не пишет (поток записи хранилища).
    /// </summary>
    public static void Commit(PreparedMerge merge)
    {
        ArgumentNullException.ThrowIfNull(merge);
        try
        {
            if (File.Exists(merge.Destination))
            {
                // Файла не было при подготовке — его создала живая запись: переносится целиком.
                var now = SegmentReader.Scan(merge.Destination, merge.DestinationScan);
                if (now.Header != merge.Header) throw new InvalidDataException($"{merge.Destination}: другой заголовок, соединить нельзя");
                var copied = merge.DestinationScan?.ValidLength ?? 0;
                if (now.ValidLength < copied) throw new InvalidDataException($"{merge.Destination}: файл дня укоротился после подготовки, соединение отменено");
                if (now.ValidLength > copied)
                {
                    using var output = new FileStream(merge.Merged, FileMode.Append, FileAccess.Write, FileShare.None, 1 << 16);
                    CopyBlocks(merge.Destination, copied == 0 ? null : copied, now.ValidLength, output, CancellationToken.None);
                    output.Flush(flushToDisk: true);
                }
            }

            File.Move(merge.Merged, merge.Destination, overwrite: true);
        }
        catch
        {
            DeleteQuietly(merge.Merged);
            throw;
        }

        DeleteQuietly(merge.Source);
    }

    /// <summary>Отметки первой записи файла (у пересобранного и живого файла они не совпадают никогда).</summary>
    private static EventMeta? FirstMeta(string path, SegmentKind kind) => kind switch
    {
        SegmentKind.Trades => SegmentReader.ReadTrades(path).Select(r => (EventMeta?)r.Meta).FirstOrDefault(),
        SegmentKind.Book => SegmentReader.ReadBook(path).Select(r => (EventMeta?)r.Meta).FirstOrDefault(),
        _ => SegmentReader.ReadEvents(path).Select(r => (EventMeta?)r.Meta).FirstOrDefault(),
    };

    /// <summary>Байты блоков файла: с конца заголовка (или с <paramref name="from"/>) до <paramref name="validLength"/>.</summary>
    private static void CopyBlocks(string path, long? from, long validLength, FileStream output, CancellationToken cancel)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        long position;
        if (from is { } start)
        {
            position = start;
        }
        else
        {
            var head = new byte[Math.Min(validLength, 4096)];
            input.ReadExactly(head);
            position = SegmentFormat.ReadFileHeader(head, out _);
            if (position < 0) throw new InvalidDataException($"{path}: не файл сегмента");
        }

        input.Position = position;
        var remaining = validLength - position;
        var buffer = new byte[1 << 20];
        while (remaining > 0)
        {
            cancel.ThrowIfCancellationRequested();
            var n = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (n <= 0) throw new EndOfStreamException(path);
            output.Write(buffer, 0, n);
            remaining -= n;
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>Подготовленное соединение (<see cref="SegmentMerge.Prepare"/>): что уже скопировано из файла дня.</summary>
public sealed record PreparedMerge(string Source, string Destination, string Merged, SegmentHeader Header, SegmentScan? DestinationScan);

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

    /// <summary>Время биржи последней записи текущего блока (при пустом блоке — не имеет смысла).</summary>
    public long LastAddedUs { get; private set; }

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
        LastAddedUs = timeUs;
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
