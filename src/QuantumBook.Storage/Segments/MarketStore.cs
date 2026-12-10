using System.Threading.Channels;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.OrderBook;
using QuantumBook.Storage.RawJournal;

namespace QuantumBook.Storage.Segments;

public sealed record MarketStoreOptions
{
    public int BlockRecords { get; init; } = 65_536;

    public int BlockBytes { get; init; } = 4 << 20;

    /// <summary>Блок закрывается и пишется на диск не реже этого (DATABASE_DESIGN.md §3).</summary>
    public TimeSpan FlushEvery { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Сброс кэша ОС на диск: потеря при отключении питания — не больше этого.</summary>
    public TimeSpan SyncEvery { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Файл без новых записей дольше этого закрывается (вчерашний день после полуночи).</summary>
    public TimeSpan CloseIdleAfter { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Блок сделок или стакана закрывается, если время биржи следующей записи отличается от предыдущей больше этого (в любую
    /// сторону): внутри блока нет дыры длиннее, и каталог видит дыры в данных по одним заголовкам блоков (план 4А.9).
    /// </summary>
    public long SplitBlockOnJumpUs { get; init; } = 2_000_000;

    /// <summary>Контрольный снимок книги не реже этого по времени биржи.</summary>
    public long CheckpointEveryUs { get; init; } = 5 * 60 * 1_000_000L;

    public int QueueCapacity { get; init; } = 500_000;

    /// <summary>
    /// Очередь полна: ждать места (пересборка из журнала — ничего не теряем) или считать запись потерянной
    /// (живая запись — актор не ждёт диска).
    /// </summary>
    public bool WaitWhenFull { get; init; }

    public int ZstdLevel { get; init; } = 3;
}

/// <summary>
/// Простой записи перед этим запуском (TD27, план 4А.9): последние данные инструмента (<paramref name="LastUs"/>, время
/// биржи) и оборвался ли прошлый запуск (<paramref name="Crashed"/>: сбой, отключение питания — книга не была «очищена»).
/// </summary>
public sealed record LiveSessionStart(long LastUs, bool Crashed, int Marks);

/// <summary>Состояние хранилища для «Диагностики».</summary>
public sealed record MarketStoreStatus(long Records, long Blocks, long BytesWritten, long Lost, int QueueLength, int OpenFiles, string? LastError, string? Recovered);

/// <summary>
/// Хранилище инструмента (этап 4А, DATABASE_DESIGN.md §1, §3): канонические сделки, применённые изменения стакана с
/// контрольными снимками, funding, открытый интерес, ликвидации и отметки качества — по файлам дня UTC.
/// Актор только кладёт записи в очередь; сжимает и пишет отдельный поток. Очередь полна или диск недоступен —
/// записи считаются потерянными и видны в «Диагностике», а книга следующей записью начинается с контрольного снимка.
/// </summary>
public sealed class MarketStore : ICanonicalSink, IBookListenerFactory, IAsyncDisposable
{
    private readonly string _dataRoot;
    private readonly InstrumentId _instrument;
    private readonly TimeProvider _time;
    private readonly MarketStoreOptions _options;
    private readonly Channel<StoreItem> _queue;
    private readonly Dictionary<(SegmentKind Kind, string Variant, DateOnly Day), SegmentAppender> _open = [];
    private readonly Task _loop;
    private readonly object _statusLock = new();
    private readonly List<BookRecorder> _books = [];

    private long _lastSyncAt;
    private long _records;
    private long _blocks;
    private long _bytes;
    private long _lost;
    private string? _lastError;
    private string? _recovered;
    private string? _sessionFile;
    private readonly Dictionary<StreamKey, QualityEvent> _downtime = []; // открытые отметки простоя; под lock (_downtime)
    private int _downtimeOpen; // их число, чтобы сделки не брали замок

    public MarketStore(string dataRoot, InstrumentId instrument, TimeProvider? time = null, MarketStoreOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataRoot);
        _dataRoot = dataRoot;
        _instrument = instrument;
        _time = time ?? TimeProvider.System;
        _options = options ?? new MarketStoreOptions();
        _queue = Channel.CreateBounded<StoreItem>(new BoundedChannelOptions(_options.QueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
        _lastSyncAt = _time.GetTimestamp();
        _loop = Task.Run(RunAsync);
    }

    public InstrumentId Instrument => _instrument;

    public MarketStoreStatus Status
    {
        get
        {
            lock (_statusLock)
            {
                return new MarketStoreStatus(_records, _blocks, _bytes, Interlocked.Read(ref _lost), _queue.Reader.Count, _open.Count, _lastError, _recovered);
            }
        }
    }

    /// <summary>Выход актора: сделки и события по дню времени биржи. Стакан сюда не приходит (он идёт через наблюдателя книги).</summary>
    public void Publish(MarketEvent marketEvent)
    {
        ArgumentNullException.ThrowIfNull(marketEvent);
        if (marketEvent.Instrument != _instrument) return;
        var time = TimeOf(marketEvent.Meta);
        switch (marketEvent)
        {
            case TradeEvent trade:
                Enqueue(new StoreItem(SegmentKind.Trades, SegmentFormat.TradeVariant(trade.IsAggregate), RawJournalFormat.DayOf(time), time, trade));
                if (Volatile.Read(ref _downtimeOpen) > 0) EndDowntime(k => k.Kind == "trade", time); // сделки снова идут
                break;
            case var e when SegmentCodec.IsStoredEvent(e):
                Enqueue(new StoreItem(SegmentKind.Events, string.Empty, RawJournalFormat.DayOf(time), time, e));
                // Поток событий подключился (его первая отметка): простой этого потока кончился.
                if (e is QualityEvent q && Volatile.Read(ref _downtimeOpen) > 0 && q.Stream.Kind is not ("trade" or "book")) EndDowntime(k => k == q.Stream, time);
                break;
        }
    }

    /// <summary>
    /// Закрывает отметки простоя потоков (<see cref="BeginLiveSession"/>) на времени первых данных этого запуска: сделки —
    /// первая сделка, стакан — первый снимок книги, события — подключение потока. Время закрытия — и время записи
    /// отметки: она ложится в файл дня возобновления.
    /// </summary>
    private void EndDowntime(Func<StreamKey, bool> match, long timeUs)
    {
        List<QualityEvent>? closed = null;
        lock (_downtime)
        {
            foreach (var (key, mark) in _downtime)
            {
                if (!match(key)) continue;
                // Перезапуск — всегда простой: книга неизвестна до нового снимка. Данные раньше последних старых (часы ПК
                // впереди биржи) — простой хотя бы в 1 мкс, чтобы день не выглядел полным.
                var to = Math.Max(timeUs, mark.FromUs + 1);
                (closed ??= []).Add(mark with { Meta = new EventMeta(to, null, to, 0, EventSource.Derived), ToUs = to });
            }

            foreach (var q in closed ?? []) _downtime.Remove(q.Stream);
            Volatile.Write(ref _downtimeOpen, _downtime.Count);
        }

        foreach (var q in closed ?? []) Enqueue(new StoreItem(SegmentKind.Events, string.Empty, RawJournalFormat.DayOf(q.Meta.EventTimeUs), q.Meta.EventTimeUs, q));
    }

    public IBookChangeListener? CreateBookListener(StreamKey stream, Func<L2Book> book)
    {
        ArgumentNullException.ThrowIfNull(book);
        if (stream.Instrument != _instrument) return null;
        var recorder = new BookRecorder(this, stream, book);
        lock (_books) _books.Add(recorder);
        return recorder;
    }

    /// <summary>
    /// Конец сессии записи книг (остановка записи, граница сессий при пересборке): каждая книга получает контрольный
    /// снимок «очищена» на время своего последнего события — дальше книга неизвестна до нового снимка. Вызывать,
    /// когда акторы с этими наблюдателями уже остановлены.
    /// </summary>
    public void EndBookSessions()
    {
        lock (_books)
        {
            foreach (var recorder in _books) recorder.End();
            _books.Clear();
        }
    }

    /// <summary>Время для дня и заголовка блока: время биржи, а если его нет — время получения.</summary>
    private static long TimeOf(in EventMeta meta) => meta.EventTimeUs > 0 ? meta.EventTimeUs : meta.RecvTimeUs;

    private bool Enqueue(in StoreItem item)
    {
        if (_queue.Writer.TryWrite(item)) return true;
        if (_options.WaitWhenFull && WaitForRoom(item)) return true;
        Interlocked.Increment(ref _lost);
        return false;
    }

    /// <summary>
    /// Ждёт места в очереди, пока поток записи жив: если он остановился (сбой, закрытие), ждать нечего — запись
    /// считается потерянной, а не вешает пересборку и остановку программы.
    /// </summary>
    private bool WaitForRoom(StoreItem item)
    {
        while (!_loop.IsCompleted)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                if (!_queue.Writer.WaitToWriteAsync(timeout.Token).AsTask().GetAwaiter().GetResult()) return false;
            }
            catch (OperationCanceledException)
            {
                continue;
            }

            if (_queue.Writer.TryWrite(item)) return true;
        }

        return false;
    }

    /// <summary>
    /// Пересборка из журнала: заменить файл дня подготовленным (<see cref="SegmentMerge.Prepare"/>) в потоке записи.
    /// Открытый файл дня сначала закрывается (его блоки дописаны), дописанное после подготовки переносится — живая
    /// запись в это время не пишет этот файл, а следующая её запись откроет его заново.
    /// </summary>
    public Task CommitMergeAsync(PreparedMerge merge, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(merge);
        if (merge.Header.Instrument != _instrument) throw new ArgumentException($"{merge.Destination}: файл другого инструмента", nameof(merge));
        var request = new MergeRequest(merge);
        var item = new StoreItem(merge.Header.Kind, merge.Header.Variant, merge.Header.Day, 0, request);
        if (!_queue.Writer.TryWrite(item) && !WaitForRoom(item)) throw new IOException("хранилище закрыто: соединение с файлом дня не выполнено");
        return WaitAsync(request, cancel);
    }

    private async Task WaitAsync(MergeRequest request, CancellationToken cancel)
    {
        var first = await Task.WhenAny(request.Done.Task, _loop).WaitAsync(cancel).ConfigureAwait(false);
        if (first != request.Done.Task && !request.Done.Task.IsCompleted) throw new IOException("поток записи хранилища остановился: соединение с файлом дня не выполнено");
        await request.Done.Task.ConfigureAwait(false);
    }

    private sealed class MergeRequest(PreparedMerge merge)
    {
        public PreparedMerge Merge { get; } = merge;

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void Commit(in StoreItem item, MergeRequest request)
    {
        var key = (item.Kind, item.Variant, item.Day);
        if (_open.TryGetValue(key, out var appender))
        {
            Close(appender);
            lock (_statusLock) _open.Remove(key);
        }

        try
        {
            SegmentMerge.Commit(request.Merge);
            request.Done.TrySetResult();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Сбой соединения не должен останавливать живую запись: ошибка уходит пересборке.
            request.Done.TrySetException(e);
        }
    }

    private async Task RunAsync()
    {
        var reader = _queue.Reader;
        while (true)
        {
            while (reader.TryRead(out var item))
            {
                Append(item);
            }

            Housekeeping();
            var wait = _open.Values.Any(a => a.Count > 0) ? _options.FlushEvery : _options.SyncEvery;
            using var timeout = new CancellationTokenSource(wait, _time);
            try
            {
                if (!await reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false)) break;
            }
            catch (OperationCanceledException)
            {
            }
        }

        foreach (var appender in _open.Values) Close(appender);
        _open.Clear();
    }

    private void Append(in StoreItem item)
    {
        if (item.Record is MergeRequest request)
        {
            Commit(item, request);
            return;
        }

        var key = (item.Kind, item.Variant, item.Day);
        if (!_open.TryGetValue(key, out var appender))
        {
            var path = SegmentFormat.FilePath(_dataRoot, _instrument, item.Day, item.Kind, item.Variant);
            try
            {
                appender = SegmentAppender.Open(path, item.Kind, _instrument, item.Day, item.Variant, _options.ZstdLevel);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Interlocked.Increment(ref _lost);
                SetError($"{path}: {e.Message}");
                return;
            }

            if (appender.Recovered is { } recovered)
            {
                lock (_statusLock) _recovered = recovered;
            }

            lock (_statusLock) _open.Add(key, appender);
        }

        var record = item.Record;
        var now = _time.GetTimestamp();
        if (item.Kind != SegmentKind.Events && appender.Count > 0 && Math.Abs(item.TimeUs - appender.LastAddedUs) > _options.SplitBlockOnJumpUs)
        {
            CloseBlock(key, appender);
            if (!_open.ContainsKey(key))
            {
                Interlocked.Increment(ref _lost); // блок не записан (ошибка диска): файл закрыт, и эта запись тоже потеряна
                return;
            }
        }

        switch (item.Kind)
        {
            case SegmentKind.Trades:
                appender.Add(item.TimeUs, now, (codec, buffer) => codec.WriteTrade(buffer, (TradeEvent)record));
                break;
            case SegmentKind.Book:
                appender.Add(item.TimeUs, now, (codec, buffer) => codec.WriteBook(buffer, (BookRecord)record));
                break;
            default:
                appender.Add(item.TimeUs, now, (codec, buffer) => codec.WriteEvent(buffer, (MarketEvent)record));
                break;
        }

        if (appender.Count >= _options.BlockRecords || appender.RawBytes >= _options.BlockBytes) CloseBlock(key, appender);
    }

    private void Housekeeping()
    {
        foreach (var (key, appender) in _open.ToList())
        {
            if (appender.Count > 0 && _time.GetElapsedTime(appender.BlockOpenedAt) >= _options.FlushEvery) CloseBlock(key, appender);
            if (appender.Count == 0 && _time.GetElapsedTime(appender.LastWriteAt) >= _options.CloseIdleAfter)
            {
                Close(appender);
                lock (_statusLock) _open.Remove(key);
            }
        }

        if (_time.GetElapsedTime(_lastSyncAt) >= _options.SyncEvery)
        {
            foreach (var (key, appender) in _open.ToList())
            {
                try
                {
                    appender.Sync();
                }
                catch (IOException e)
                {
                    Drop(key, appender, e.Message);
                }
            }

            _lastSyncAt = _time.GetTimestamp();
        }
    }

    private void CloseBlock((SegmentKind, string, DateOnly) key, SegmentAppender appender)
    {
        var count = appender.Count;
        try
        {
            var written = appender.CloseBlock();
            lock (_statusLock)
            {
                _records += count;
                _blocks++;
                _bytes += written;
            }
        }
        catch (IOException e)
        {
            Interlocked.Add(ref _lost, count);
            Drop(key, appender, e.Message);
        }
    }

    /// <summary>Файл, в который не удалось записать, закрывается; следующая запись откроет его заново (с проверкой хвоста).</summary>
    private void Drop((SegmentKind, string, DateOnly) key, SegmentAppender appender, string error)
    {
        SetError($"{appender.Path}: {error}");
        try
        {
            appender.Dispose();
        }
        catch (IOException)
        {
        }

        lock (_statusLock) _open.Remove(key);
    }

    private void Close(SegmentAppender appender)
    {
        var count = appender.Count;
        try
        {
            var written = appender.CloseBlock();
            if (count > 0)
            {
                lock (_statusLock)
                {
                    _records += count;
                    _blocks++;
                    _bytes += written;
                }
            }

            appender.Dispose();
        }
        catch (IOException e)
        {
            Interlocked.Add(ref _lost, count);
            SetError($"{appender.Path}: {e.Message}");
        }
    }

    private void SetError(string message)
    {
        lock (_statusLock) _lastError = message;
    }

    /// <summary>Дописывает всё из очереди, закрывает блоки и файлы; у живой записи — снимает отметку «запись идёт».</summary>
    public async ValueTask DisposeAsync()
    {
        EndBookSessions();
        _queue.Writer.TryComplete();
        await _loop.ConfigureAwait(false);
        if (_sessionFile is { } session)
        {
            try
            {
                File.Delete(session);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Отметка осталась: следующий запуск сочтёт этот сбоем и лишний раз «очистит» книгу — это безопасно.
            }
        }
    }

    /// <summary>Отметка «запись идёт» у инструмента: <c>data\{биржа}\{рынок}\{символ}\recording.json</c>.</summary>
    public const string SessionFileName = "recording.json";

    /// <summary>
    /// Начало живой записи (TD27, план 4А.9). Время между последними данными инструмента и первыми данными этого запуска
    /// — простой записи: каждый поток (<paramref name="streams"/>) получает отметку «запись не работала» с последних
    /// данных; её закрывают первые данные потока этого запуска (сделка, снимок книги, подключение потока событий). Если
    /// прошлый запуск оборвался (осталась отметка «запись идёт»), книги последнего дня сначала получают контрольный снимок
    /// «очищена» на время своих последних данных — иначе книга после сбоя выглядела бы известной. Вызывать до первой
    /// записи этого запуска: снимок «очищена» должен лечь в файл раньше нового снимка книги. Сначала пишет отметку «запись
    /// идёт» (её снимает <see cref="DisposeAsync"/>), чтобы следующий запуск узнал о сбое этого.
    /// </summary>
    public LiveSessionStart? BeginLiveSession(IReadOnlyCollection<StreamKey> streams, long nowUs)
    {
        ArgumentNullException.ThrowIfNull(streams);
        var directory = SegmentFormat.InstrumentDirectory(_dataRoot, _instrument);
        var marker = Path.Combine(directory, SessionFileName);
        var crashed = File.Exists(marker);
        Directory.CreateDirectory(directory);
        File.WriteAllText(marker, $"{{\"pid\":{Environment.ProcessId},\"startedUs\":{nowUs}}}\n");
        _sessionFile = marker;
        if (LastData(directory) is not { } last) return null;
        if (crashed)
        {
            foreach (var (variant, bookLast) in last.Books)
            {
                var meta = new EventMeta(bookLast, null, bookLast, 0, EventSource.Derived);
                Enqueue(new StoreItem(SegmentKind.Book, variant, last.Day, bookLast, new BookCheckpoint(meta, 0, BookCheckpointReason.Cleared, [], [])));
            }
        }

        var reason = crashed
            ? "запись не работала: прошлый запуск записи оборвался (сбой, отключение питания или перезагрузка)"
            : "запись не работала: запись была остановлена";
        var marks = streams.Where(s => s.Instrument == _instrument).Distinct().Select(stream => new QualityEvent
        {
            Instrument = _instrument,
            Meta = new EventMeta(last.LastUs, null, last.LastUs, 0, EventSource.Derived),
            Stream = stream,
            State = StreamState.Disconnected,
            FromUs = last.LastUs,
            Reason = reason,
            Recovered = false,
        }).ToList();
        lock (_downtime)
        {
            foreach (var mark in marks) _downtime[mark.Stream] = mark;
            Volatile.Write(ref _downtimeOpen, _downtime.Count);
        }

        foreach (var mark in marks) Enqueue(new StoreItem(SegmentKind.Events, string.Empty, last.Day, last.LastUs, mark));
        return new LiveSessionStart(last.LastUs, crashed, marks.Count);
    }

    /// <summary>Хвост файла, в котором ищутся последние блоки при запуске записи (блок — не больше 4 МБ данных).</summary>
    internal const long TailBytes = 8L << 20;

    /// <summary>
    /// Последние данные инструмента: самый поздний день с файлами записи (без дозаполнения из архива), наибольшее время
    /// биржи по заголовкам последних блоков всех его файлов и отдельно у каждого файла стакана.
    /// </summary>
    private static (DateOnly Day, long LastUs, List<(string Variant, long LastUs)> Books)? LastData(string directory)
    {
        if (!Directory.Exists(directory)) return null;
        var days = new List<(DateOnly Day, string Path)>();
        foreach (var year in Directory.EnumerateDirectories(directory))
        {
            foreach (var month in Directory.EnumerateDirectories(year))
            {
                foreach (var day in Directory.EnumerateDirectories(month))
                {
                    var text = $"{Path.GetFileName(year)}-{Path.GetFileName(month)}-{Path.GetFileName(day)}";
                    if (DateOnly.TryParseExact(text, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date)) days.Add((date, day));
                }
            }
        }

        foreach (var (date, path) in days.OrderByDescending(d => d.Day))
        {
            long? last = null;
            var books = new List<(string, long)>();
            foreach (var file in Directory.EnumerateFiles(path))
            {
                var name = Path.GetFileName(file);
                var isBook = name.StartsWith("book-", StringComparison.Ordinal) && name.EndsWith(".qbb", StringComparison.Ordinal);
                var isTrade = name.StartsWith("trade-", StringComparison.Ordinal) && name.EndsWith(".qbt", StringComparison.Ordinal) && !name.EndsWith(SegmentFormat.ArchiveSuffix + ".qbt", StringComparison.Ordinal);
                if (!isBook && !isTrade && name != SegmentFormat.EventsFile) continue;
                long? fileLast = null;
                void Seen(long to) => fileLast = fileLast is null ? to : Math.Max(fileLast.Value, to);
                try
                {
                    if (!SegmentReader.WalkTail(file, TailBytes, (_, to) => Seen(to))) SegmentReader.WalkBlocks(file, long.MaxValue, (_, _, to) => Seen(to));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                if (fileLast is not { } value) continue;
                last = last is null ? value : Math.Max(last.Value, value);
                if (isBook) books.Add((name[5..^4], value));
            }

            if (last is { } found) return (date, found, books);
        }

        return null;
    }

    private readonly record struct StoreItem(SegmentKind Kind, string Variant, DateOnly Day, long TimeUs, object Record);

    /// <summary>
    /// Наблюдатель книги одного потока (поток актора). Пишет изменения уровней, а контрольный снимок — при загрузке
    /// снимка или очистке книги, в начале каждого файла (новый день, новый запуск, после потерь) и раз в 5 минут.
    /// Снимок, сделанный на изменении, уже содержит это изменение, поэтому само изменение тогда не пишется.
    /// День файла не уменьшается: позднее событие прошлого дня пишется в текущий файл.
    /// </summary>
    private sealed class BookRecorder(MarketStore store, StreamKey stream, Func<L2Book> book) : IBookChangeListener
    {
        private readonly string _variant = stream.Variant;
        private bool _hasBase;
        private bool _cleared;
        private DateOnly _day;
        private long _epoch;
        private long _lastCheckpointUs;
        private EventMeta _last;

        public void OnBookReset(long epoch, in EventMeta meta)
        {
            _epoch = epoch;
            var current = book();
            var empty = current.Bids.Count == 0 && current.Asks.Count == 0;
            Checkpoint(meta, empty ? BookCheckpointReason.Cleared : BookCheckpointReason.Snapshot, current);
        }

        public void OnLevelChanged(bool isBid, long price, long oldQty, long newQty, in EventMeta meta)
        {
            var time = TimeOf(meta);
            var day = RawJournalFormat.DayOf(time);
            if (!_hasBase || day > _day)
            {
                Checkpoint(meta, BookCheckpointReason.FileStart, book());
                return;
            }

            if (time - _lastCheckpointUs >= store._options.CheckpointEveryUs)
            {
                Checkpoint(meta, BookCheckpointReason.Periodic, book());
                return;
            }

            _last = meta;
            if (!store.Enqueue(new StoreItem(SegmentKind.Book, _variant, _day, time, new BookChange(meta, isBid, price, newQty))))
            {
                _hasBase = false; // изменение потеряно: следующая запись начнётся с полного снимка
            }
        }

        /// <summary>Запись книги кончилась: «очищена» на время последнего события (если книга была известна).</summary>
        public void End()
        {
            if (!_hasBase || _cleared) return;
            var meta = _last with { Source = EventSource.Derived, Flags = EventFlags.None, PublishTimeUs = null };
            store.Enqueue(new StoreItem(SegmentKind.Book, _variant, _day, TimeOf(meta), new BookCheckpoint(meta, _epoch, BookCheckpointReason.Cleared, [], [])));
            _cleared = true;
        }

        private void Checkpoint(in EventMeta meta, BookCheckpointReason reason, L2Book current)
        {
            var time = TimeOf(meta);
            var day = RawJournalFormat.DayOf(time);
            if (!_hasBase || day > _day) _day = day;
            var record = new BookCheckpoint(meta, _epoch, reason, current.Bids.Top(current.Bids.Count), current.Asks.Top(current.Asks.Count));
            _hasBase = store.Enqueue(new StoreItem(SegmentKind.Book, _variant, _day, time, record));
            _lastCheckpointUs = time;
            _last = meta;
            _cleared = reason == BookCheckpointReason.Cleared;
            if (reason == BookCheckpointReason.Snapshot && Volatile.Read(ref store._downtimeOpen) > 0) store.EndDowntime(k => k == stream, time); // книга снова известна
        }
    }
}

/// <summary>
/// Книга по записям файла стакана: контрольный снимок заменяет книгу, изменение ставит уровень. Для потоков с
/// ограниченной глубиной (<c>depth_N</c>) книга обрезается после каждого события биржи — как вживую.
/// </summary>
public sealed class BookReplay(string variant)
{
    private readonly int? _depth = TryDepth(variant);
    private long _groupSeq = long.MinValue;

    public L2Book Book { get; } = new();

    /// <summary>Книга известна (был снимок, и после него не было очистки).</summary>
    public bool Known { get; private set; }

    public long Epoch { get; private set; }

    public long LastEventTimeUs { get; private set; }

    public void Apply(BookRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Meta.RecvSeq != _groupSeq) EndGroup();
        _groupSeq = record.Meta.RecvSeq;
        LastEventTimeUs = record.Meta.EventTimeUs;
        switch (record)
        {
            case BookCheckpoint checkpoint:
                Book.Load(checkpoint.Bids, checkpoint.Asks);
                Known = checkpoint.Reason != BookCheckpointReason.Cleared;
                Epoch = checkpoint.Epoch;
                break;
            case BookChange change:
                (change.IsBid ? Book.Bids : Book.Asks).Set(change.Price, change.Qty);
                break;
        }
    }

    /// <summary>Конец данных: обрезка последнего события.</summary>
    public void Complete() => EndGroup();

    private void EndGroup()
    {
        if (_depth is { } depth) Book.TrimTo(depth);
    }

    private static int? TryDepth(string variant)
    {
        try
        {
            var kind = BookKind.Parse(variant);
            return kind.Type == BookKindType.Depth ? kind.Depth : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
