using System.Buffers;
using System.Text;
using System.Threading.Channels;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;
using QuantumBook.Storage.Catalog;
using ZstdSharp;

namespace QuantumBook.Storage.RawJournal;

public sealed record RawJournalOptions
{
    /// <summary>Сколько дней хранить: 30 с этапа 4.0 (Q4) — из журнала этап 4А пересоберёт всё, записанное до хранилища.</summary>
    public int KeepDays { get; init; } = 30;

    public int BlockRecords { get; init; } = 65_536;

    public int BlockBytes { get; init; } = 4 << 20;

    /// <summary>Блок закрывается и пишется на диск не реже этого (DATABASE_DESIGN.md §3).</summary>
    public TimeSpan FlushEvery { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Сброс кэша ОС на диск (потеря при отключении питания — не больше этого).</summary>
    public TimeSpan SyncEvery { get; init; } = TimeSpan.FromSeconds(10);

    public int QueueCapacity { get; init; } = 200_000;

    public int ZstdLevel { get; init; } = 3;
}

/// <summary>Состояние журнала для окна «Диагностика».</summary>
public sealed record RawJournalStatus(
    string? CurrentFile,
    long Records,
    long Blocks,
    long BytesWritten,
    long Lost,
    int QueueLength,
    string? LastError,
    string? Recovered,
    int DeletedFiles);

/// <summary>
/// Сырой журнал инструмента: каждый кадр биржи и каждая смена связи — как были, до разбора (ADR-0003, ADR-0004).
/// Пишет отдельный поток: соединения только кладут запись в очередь. Очередь полна или диск недоступен —
/// записи считаются потерянными и видны в «Диагностике»; данные для экрана это не задерживает.
/// </summary>
public sealed class RawJournalWriter : IRawFrameSink, IAsyncDisposable
{
    private readonly string _dataRoot;
    private readonly InstrumentId _instrument;
    private readonly TimeProvider _time;
    private readonly RawJournalOptions _options;
    private readonly Channel<JournalRecord> _queue;
    private readonly ArrayBufferWriter<byte> _block = new(1 << 20);
    private readonly Compressor _compressor;
    private readonly Task _loop;
    private readonly object _statusLock = new();

    private FileStream? _file;
    private DateOnly _day;
    private string? _path;
    private int _blockCount;
    private long _blockFirstUs;
    private long _blockPreviousUs;
    private long _blockLastUs;
    private long _blockOpenedAt;
    private long _lastSyncAt;
    private long _lastRetentionAt = long.MinValue;
    private byte[] _compressed = [];

    private long _records;
    private long _blocks;
    private long _bytes;
    private long _lost;
    private string? _lastError;
    private string? _recovered;
    private int _deleted;

    public RawJournalWriter(string dataRoot, InstrumentId instrument, TimeProvider? time = null, RawJournalOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataRoot);
        _dataRoot = dataRoot;
        _instrument = instrument;
        _time = time ?? TimeProvider.System;
        _options = options ?? new RawJournalOptions();
        _compressor = new Compressor(_options.ZstdLevel);
        _queue = Channel.CreateBounded<JournalRecord>(new BoundedChannelOptions(_options.QueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
        _loop = Task.Run(RunAsync);
    }

    public InstrumentId Instrument => _instrument;

    public RawJournalStatus Status
    {
        get
        {
            lock (_statusLock)
            {
                return new RawJournalStatus(_path, _records, _blocks, _bytes, Interlocked.Read(ref _lost), _queue.Reader.Count, _lastError, _recovered, _deleted);
            }
        }
    }

    public void Write(in RawFrame frame)
        => Enqueue(new JournalRecord(ActorInputKind.Frame, frame.RecvSeq, frame.RecvTimeUs, frame.ConnId, frame.Source, frame.Stream, frame.Bytes));

    public void WriteControl(in ActorInput input, long recvSeq)
    {
        if (input.Kind is not (ActorInputKind.StreamUp or ActorInputKind.StreamDown or ActorInputKind.RequestFailed)) return;
        var reason = input.Reason is null ? ReadOnlyMemory<byte>.Empty : Encoding.UTF8.GetBytes(input.Reason);
        Enqueue(new JournalRecord(input.Kind, recvSeq, input.TimeUs, 0, EventSource.Ws, input.Stream, reason));
    }

    private void Enqueue(in JournalRecord record)
    {
        if (!_queue.Writer.TryWrite(record)) Interlocked.Increment(ref _lost);
    }

    private async Task RunAsync()
    {
        var reader = _queue.Reader;
        while (true)
        {
            while (reader.TryRead(out var record))
            {
                Append(record);
            }

            Housekeeping();

            bool more;
            if (_blockCount > 0)
            {
                var wait = _options.FlushEvery - _time.GetElapsedTime(_blockOpenedAt);
                if (wait <= TimeSpan.Zero) continue;
                using var timeout = new CancellationTokenSource(wait, _time);
                try
                {
                    more = await reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    continue;
                }
            }
            else
            {
                more = await reader.WaitToReadAsync().ConfigureAwait(false);
            }

            if (!more) break;
        }

        CloseBlock();
        CloseFile();
    }

    private void Append(in JournalRecord record)
    {
        var day = RawJournalFormat.DayOf(record.RecvTimeUs);
        if (_file is null || day != _day)
        {
            CloseBlock();
            CloseFile();
            if (!OpenFile(day))
            {
                Interlocked.Increment(ref _lost);
                return;
            }
        }

        if (_blockCount == 0)
        {
            _blockFirstUs = record.RecvTimeUs;
            _blockPreviousUs = 0; // первая запись блока — полное время, дальше разности (блок читается сам по себе)
            _blockLastUs = record.RecvTimeUs;
            _blockOpenedAt = _time.GetTimestamp();
        }

        RawJournalFormat.WriteRecord(_block, record, _blockPreviousUs);
        _blockPreviousUs = record.RecvTimeUs;
        _blockLastUs = Math.Max(_blockLastUs, record.RecvTimeUs);
        _blockFirstUs = Math.Min(_blockFirstUs, record.RecvTimeUs);
        _blockCount++;
        if (_blockCount >= _options.BlockRecords || _block.WrittenCount >= _options.BlockBytes) CloseBlock();
    }

    private void Housekeeping()
    {
        if (_blockCount > 0 && _time.GetElapsedTime(_blockOpenedAt) >= _options.FlushEvery) CloseBlock();
        if (_file is not null && _time.GetElapsedTime(_lastSyncAt) >= _options.SyncEvery)
        {
            try
            {
                _file.Flush(flushToDisk: true);
            }
            catch (IOException exception)
            {
                SetError(exception.Message);
            }

            _lastSyncAt = _time.GetTimestamp();
        }

        if (_lastRetentionAt == long.MinValue || _time.GetElapsedTime(_lastRetentionAt) >= TimeSpan.FromHours(1))
        {
            _lastRetentionAt = _time.GetTimestamp();
            var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
            var deleted = RawJournalRetention.DeleteOlderThan(_dataRoot, _instrument, today, _options.KeepDays, _file is null ? null : _day, _time.GetUtcNow().UtcDateTime);
            lock (_statusLock) _deleted += deleted;
        }
    }

    private bool OpenFile(DateOnly day)
    {
        var path = RawJournalFormat.FilePath(_dataRoot, _instrument, day);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path)) RecoverExisting(path);
            var exists = File.Exists(path);
            var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read | FileShare.Delete, 1 << 16);
            if (!exists || file.Length == 0)
            {
                file.SetLength(0);
                file.Write(RawJournalFormat.FileHeader(_instrument, day));
                file.Flush(flushToDisk: true);
            }

            file.Seek(0, SeekOrigin.End);
            _file = file;
            _day = day;
            _lastSyncAt = _time.GetTimestamp();
            lock (_statusLock) _path = path;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SetError($"{path}: {exception.Message}");
            return false;
        }
    }

    /// <summary>Файл дня уже есть (перезапуск): целые блоки остаются, повреждённый хвост отрезается (DATABASE_DESIGN.md §7).</summary>
    private void RecoverExisting(string path)
    {
        var scan = RawJournalReader.Scan(path);
        if (scan.ValidLength == 0)
        {
            var bad = path + ".bad";
            File.Move(path, bad, overwrite: true);
            lock (_statusLock) _recovered = $"{Path.GetFileName(path)}: не файл журнала ({scan.Problem}), отложен как .bad";
            return;
        }

        if (scan.DamagedTail > 0)
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read))
            {
                file.SetLength(scan.ValidLength);
            }

            lock (_statusLock) _recovered = $"{Path.GetFileName(path)}: отрезан повреждённый хвост {scan.DamagedTail} байт ({scan.Problem}); целых блоков {scan.Blocks}";
        }
    }

    private void CloseBlock()
    {
        if (_blockCount == 0) return;
        var raw = _block.WrittenSpan;
        var bound = Compressor.GetCompressBound(raw.Length);
        if (_compressed.Length < bound) _compressed = new byte[bound];
        var compressedLength = _compressor.Wrap(raw, _compressed);
        Span<byte> header = stackalloc byte[RawJournalFormat.BlockHeaderSize];
        RawJournalFormat.WriteBlockHeader(header, compressedLength, raw.Length, _blockCount, _blockFirstUs, _blockLastUs);
        var crc = RawJournalFormat.Crc(header, _compressed.AsSpan(0, compressedLength));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header[RawJournalFormat.CrcOffset..], crc);
        var count = _blockCount;
        _block.ResetWrittenCount();
        _blockCount = 0;
        try
        {
            _file!.Write(header);
            _file.Write(_compressed, 0, compressedLength);
            _file.Flush(flushToDisk: false);
            lock (_statusLock)
            {
                _records += count;
                _blocks++;
                _bytes += RawJournalFormat.BlockHeaderSize + compressedLength;
            }
        }
        catch (IOException exception)
        {
            Interlocked.Add(ref _lost, count);
            SetError(exception.Message);
            CloseFile();
        }
    }

    private void CloseFile()
    {
        if (_file is null) return;
        try
        {
            _file.Flush(flushToDisk: true);
            _file.Dispose();
        }
        catch (IOException exception)
        {
            SetError(exception.Message);
        }

        _file = null;
    }

    private void SetError(string message)
    {
        lock (_statusLock) _lastError = message;
    }

    /// <summary>Дописывает всё из очереди, закрывает блок и файл.</summary>
    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await _loop.ConfigureAwait(false);
        _compressor.Dispose();
    }
}

/// <summary>Срок хранения сырого журнала (Q4: 30 дней по умолчанию с этапа 4.0).</summary>
public static class RawJournalRetention
{
    /// <summary>
    /// Удаляет файлы дней старше <paramref name="keepDays"/> (сегодняшний день считается первым). Файл, в который
    /// сейчас идёт запись (<paramref name="writing"/>), не трогается никогда. Перед удалением — отметка в
    /// <c>removed.jsonl</c> инструмента (<see cref="RemovalHistory"/>, причина «срок»); не записалась — файл остаётся до
    /// следующего раза.
    /// </summary>
    public static int DeleteOlderThan(string dataRoot, InstrumentId id, DateOnly today, int keepDays, DateOnly? writing = null, DateTime? utcNow = null)
    {
        var deleted = 0;
        var oldestKept = today.AddDays(-(keepDays - 1));
        foreach (var (day, path) in RawJournalReader.Files(dataRoot, id))
        {
            if (day >= oldestKept || day == writing) continue;
            try
            {
                // Файл открыт кем-то ещё или только для чтения — отметка не пишется зря при каждом повторе.
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly)) continue;
                using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Delete);
                var relative = Path.GetRelativePath(dataRoot, path).Replace('\\', '/');
                RemovalHistory.Append(dataRoot, id, new RemovedFile(utcNow ?? DateTime.UtcNow, relative, CatalogCategory.Journal, day, probe.Length, null, RemovalHistory.Age));
                File.Delete(path);
                deleted++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Файл занят (например, открыт чтением) — удалим в следующий раз.
            }
        }

        return deleted;
    }
}
