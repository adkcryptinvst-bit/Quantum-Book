using System.Globalization;
using System.Text;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;

namespace QuantumBook.MarketData.OrderBook;

/// <summary>
/// Книга одного потока стакана: синхронизация по правилу биржи, проверка порядка, пересинхронизация, отметки качества.
/// Главное правило: книга либо подтверждена (<see cref="BookState.Live"/>), либо явно помечена, а при разрыве
/// очищается — «последнее известное состояние» не выдаётся за текущее (ORDERBOOK_ENGINE.md).
/// Однопоточный: вызывается только из актора инструмента (ADR-0005).
/// </summary>
public sealed class BookFeed
{
    private readonly IBookSyncRule _rule;
    private readonly ICanonicalSink _quality;
    private readonly IBookChangeListener? _listener;
    private readonly BookFeedOptions _options;
    private readonly Queue<BookEvent> _buffer = new();

    private bool _hasSnapshot;
    private long _snapshotUpdateId;
    private bool _firstDeltaApplied;
    private BookKind? _kind;
    private long? _bidKnownFloor;
    private long? _askKnownCeiling;

    private long _lastEventTimeUs;
    private long _lastRecvTimeUs;
    private long _lastVerifiedRecvUs;
    private long _lastVerifiedEventUs;

    private bool _gapOpen;
    private long _gapFromUs;
    private string _gapReason = string.Empty;
    private long _staleFromUs;
    private long _unverifiedFromUs;

    public BookFeed(StreamKey stream, int specVersion, IBookSyncRule rule, ICanonicalSink qualitySink, BookFeedOptions? options = null, IBookChangeListener? listener = null)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(qualitySink);
        Stream = stream;
        SpecVersion = specVersion;
        _rule = rule;
        _quality = qualitySink;
        _options = options ?? new BookFeedOptions();
        _listener = listener;
    }

    public StreamKey Stream { get; }

    public int SpecVersion { get; }

    public BookState State { get; private set; } = BookState.Empty;

    /// <summary>Растёт при каждой загрузке снимка: изменения разных эпох не сравниваются.</summary>
    public long Epoch { get; private set; }

    public long LastUpdateId { get; private set; }

    public L2Book Book { get; } = new();

    public BookFeedCounters Counters { get; } = new();

    /// <summary>Нужен новый снимок REST (или переподписка для потоков со снимком внутри). Читает транспорт (2Б).</summary>
    public bool SnapshotRequested { get; private set; }

    /// <summary>Причина последней пересинхронизации.</summary>
    public string? LastResyncReason { get; private set; }

    public int BufferedCount => _buffer.Count;

    private BookSyncState SyncState => new(
        State,
        _hasSnapshot,
        _snapshotUpdateId,
        LastUpdateId,
        _firstDeltaApplied,
        _buffer.Count > 0 ? _buffer.Peek().FirstUpdateId : null,
        _buffer.Count > 0 ? _buffer.Peek().LastUpdateId : null);

    /// <summary>Подписка оформлена: ждём снимок.</summary>
    public void Start(in EventMeta meta)
    {
        if (State != BookState.Empty) return;
        State = BookState.Buffering;
        SnapshotRequested = !_rule.SnapshotInStream;
        Emit(meta, StreamState.Syncing, meta.EventTimeUs, null, "subscribe", null);
    }

    /// <summary>Транспорт потерял соединение: книга больше не текущая.</summary>
    public void OnDisconnected(in EventMeta meta, string reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        if (State is BookState.Empty) return;
        StartResync(meta, "disconnected: " + reason, null);
    }

    public void Handle(BookEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (e.Instrument != Stream.Instrument) throw new ArgumentException($"событие {e.Instrument} не относится к потоку {Stream}", nameof(e));
        if (State == BookState.Empty) Start(e.Meta);
        _kind ??= e.BookKind;
        if (e.IsSnapshot) HandleSnapshot(e);
        else HandleDelta(e);
    }

    private void HandleSnapshot(BookEvent s)
    {
        var decision = _rule.OnSnapshot(s, SyncState);
        switch (decision.Action)
        {
            case SyncAction.Apply:
                LoadSnapshot(s);
                break;
            case SyncAction.Resync:
                StartResync(s.Meta, decision.Reason ?? "snapshot rejected", null);
                break;
            default:
                Counters.Dropped++;
                break;
        }
    }

    private void LoadSnapshot(BookEvent s)
    {
        Counters.Snapshots++;
        Epoch++;
        Book.Load(s.Bids, s.Asks);
        if (_kind is { Type: BookKindType.Depth } depthKind) Book.TrimTo(depthKind.Depth);
        _hasSnapshot = true;
        _snapshotUpdateId = s.LastUpdateId;
        LastUpdateId = s.LastUpdateId;
        _firstDeltaApplied = false;
        SnapshotRequested = false;
        _lastVerifiedRecvUs = s.Meta.RecvTimeUs;
        _lastVerifiedEventUs = s.Meta.EventTimeUs;
        _lastRecvTimeUs = s.Meta.RecvTimeUs;

        // Где снимок обрезан по глубине, дальше него книга «не известна», а не «пуста».
        _bidKnownFloor = s.DepthLimit is { } limit && s.Bids.Length >= limit ? Book.Bids.WorstPrice : null;
        _askKnownCeiling = s.DepthLimit is { } limit2 && s.Asks.Length >= limit2 ? Book.Asks.WorstPrice : null;
        _listener?.OnBookReset(Epoch, s.Meta);

        if (Book.IsCrossed)
        {
            Counters.Crossed++;
            StartResync(s.Meta, "crossed snapshot", null);
            return;
        }

        if (_rule.SnapshotInStream)
        {
            BecomeLive(s.Meta);
        }
        else
        {
            State = BookState.Syncing;
        }

        // Изменения, накопленные до снимка, применяются по тому же правилу.
        while (_buffer.Count > 0 && _hasSnapshot)
        {
            HandleDelta(_buffer.Dequeue(), fromBuffer: true);
        }
    }

    private void HandleDelta(BookEvent d, bool fromBuffer = false)
    {
        var decision = _rule.OnDelta(d, SyncState);
        switch (decision.Action)
        {
            case SyncAction.Buffer:
                if (_buffer.Count >= _options.BufferCapacity)
                {
                    Counters.BufferOverflows++;
                    _buffer.Clear();
                    StartResync(d.Meta, "buffer_overflow", d);
                    return;
                }

                _buffer.Enqueue(d);
                Counters.Buffered++;
                break;
            case SyncAction.DropOld:
                Counters.Dropped++;
                break;
            case SyncAction.Resync:
                StartResync(d.Meta, decision.Reason ?? "sequence break", fromBuffer ? null : d);
                break;
            case SyncAction.Apply:
                ApplyDelta(d);
                break;
        }
    }

    private void ApplyDelta(BookEvent d)
    {
        foreach (var level in d.Bids)
        {
            var old = Book.Bids.Set(level.Price, level.Qty);
            if (old != level.Qty) _listener?.OnLevelChanged(true, level.Price, old, level.Qty, d.Meta);
        }

        foreach (var level in d.Asks)
        {
            var old = Book.Asks.Set(level.Price, level.Qty);
            if (old != level.Qty) _listener?.OnLevelChanged(false, level.Price, old, level.Qty, d.Meta);
        }

        if (_kind is { Type: BookKindType.Depth } depthKind) Book.TrimTo(depthKind.Depth);
        LastUpdateId = d.LastUpdateId;
        _firstDeltaApplied = true;
        Counters.Applied++;
        _lastRecvTimeUs = d.Meta.RecvTimeUs;

        if (Book.IsCrossed)
        {
            Counters.Crossed++;
            StartResync(d.Meta, "crossed", null);
            return;
        }

        _lastEventTimeUs = d.Meta.EventTimeUs;
        switch (State)
        {
            case BookState.Syncing:
                BecomeLive(d.Meta);
                break;
            case BookState.Stale:
                State = _unverifiedFromUs != 0 ? BookState.Unverified : BookState.Live;
                Emit(d.Meta, StreamState.Stale, _staleFromUs, d.Meta.EventTimeUs, "updates resumed", true);
                break;
        }
    }

    private void BecomeLive(in EventMeta meta)
    {
        State = BookState.Live;
        _lastEventTimeUs = meta.EventTimeUs;
        _unverifiedFromUs = 0;
        if (_gapOpen)
        {
            _gapOpen = false;
            Emit(meta, StreamState.Gap, _gapFromUs, meta.EventTimeUs, _gapReason, true);
        }
        else
        {
            Emit(meta, StreamState.Normal, meta.EventTimeUs, null, "synced", null);
        }
    }

    private void StartResync(in EventMeta meta, string reason, BookEvent? keep)
    {
        LastResyncReason = reason;
        if (!_gapOpen)
        {
            _gapOpen = true;
            _gapFromUs = _lastEventTimeUs != 0 ? _lastEventTimeUs : meta.EventTimeUs;
            _gapReason = reason;
            Counters.Resyncs++;
            Emit(meta, StreamState.Gap, _gapFromUs, null, reason, false);
        }

        State = BookState.Resyncing;
        Book.Clear();
        _hasSnapshot = false;
        _firstDeltaApplied = false;
        _bidKnownFloor = null;
        _askKnownCeiling = null;
        _buffer.Clear();
        SnapshotRequested = true;
        _staleFromUs = 0;
        _unverifiedFromUs = 0;
        _listener?.OnBookReset(Epoch, meta);

        // Событие, на котором обнаружен разрыв, понадобится для новой синхронизации.
        if (keep is not null && _rule.OnDelta(keep, SyncState).Action == SyncAction.Buffer)
        {
            _buffer.Enqueue(keep);
            Counters.Buffered++;
        }
    }

    /// <summary>
    /// Таймер (время ПК через <c>TimeProvider</c> у вызывающего): «нет обновлений» и «давно не сверено».
    /// </summary>
    public void OnClock(long nowRecvUs)
    {
        if (State is BookState.Live or BookState.Unverified && _lastRecvTimeUs != 0 && nowRecvUs - _lastRecvTimeUs > _options.StaleAfterUs)
        {
            _staleFromUs = _lastEventTimeUs;
            State = BookState.Stale;
            Emit(new EventMeta(_lastEventTimeUs, null, nowRecvUs, 0, EventSource.Derived), StreamState.Stale, _staleFromUs, null, $"no updates for {(nowRecvUs - _lastRecvTimeUs) / 1000} ms", false);
            return;
        }

        if (State == BookState.Live && !_rule.GuaranteesContinuity && nowRecvUs - _lastVerifiedRecvUs > _options.VerifyEveryUs)
        {
            State = BookState.Unverified;
            _unverifiedFromUs = _lastVerifiedEventUs;
            SnapshotRequested = true;
            Emit(new EventMeta(_lastEventTimeUs, null, nowRecvUs, 0, EventSource.Derived), StreamState.Unverified, _unverifiedFromUs, null, "no snapshot check", false);
        }
    }

    /// <summary>Нужна ли сверка со снимком REST (поток без гарантии непрерывности).</summary>
    public bool VerificationDue(long nowRecvUs)
        => !_rule.GuaranteesContinuity && State is BookState.Live or BookState.Unverified && nowRecvUs - _lastVerifiedRecvUs > _options.VerifyEveryUs;

    /// <summary>
    /// Сверка книги со снимком REST на том же номере (ORDERBOOK_ENGINE.md §4.5). Сравнивается только та глубина,
    /// которую покрывает снимок. Несовпадение → пересинхронизация с первыми расхождениями в причине.
    /// </summary>
    public SnapshotCheckResult Verify(BookEvent snapshot, IInstrumentCatalog? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!snapshot.IsSnapshot) throw new ArgumentException("для сверки нужен снимок", nameof(snapshot));
        if (State is not (BookState.Live or BookState.Unverified or BookState.Stale) || snapshot.LastUpdateId != LastUpdateId)
        {
            return SnapshotCheckResult.NotComparable;
        }

        Counters.Verifications++;
        var spec = catalog?.Resolve(snapshot.Instrument, snapshot.SpecVersion);
        var diffs = new StringBuilder();
        var count = 0;
        CompareSide(Book.Bids, snapshot.Bids, snapshot.DepthLimit, "bid", spec, diffs, ref count);
        CompareSide(Book.Asks, snapshot.Asks, snapshot.DepthLimit, "ask", spec, diffs, ref count);
        if (count == 0)
        {
            _lastVerifiedRecvUs = snapshot.Meta.RecvTimeUs;
            _lastVerifiedEventUs = snapshot.Meta.EventTimeUs;
            if (State == BookState.Unverified)
            {
                State = BookState.Live;
                Emit(snapshot.Meta, StreamState.Unverified, _unverifiedFromUs, snapshot.Meta.EventTimeUs, "snapshot check passed", true);
                _unverifiedFromUs = 0;
            }

            SnapshotRequested = false;
            return SnapshotCheckResult.Match;
        }

        Counters.Mismatches++;
        StartResync(snapshot.Meta, string.Create(CultureInfo.InvariantCulture, $"snapshot_mismatch ({count}): {diffs}"), null);
        return SnapshotCheckResult.Mismatch;
    }

    private void CompareSide(BookSide local, System.Collections.Immutable.ImmutableArray<PriceLevel> remote, int? depthLimit, string name, InstrumentSpec? spec, StringBuilder diffs, ref int count)
    {
        var remoteMap = new Dictionary<long, long>(remote.Length);
        foreach (var level in remote)
        {
            if (level.Qty != 0) remoteMap[level.Price] = level.Qty;
        }

        // Граница сравнения — худшая цена снимка, если он обрезан по глубине.
        long? boundary = null;
        if (depthLimit is { } limit && remoteMap.Count >= limit && remoteMap.Count > 0)
        {
            boundary = local.IsBid ? remoteMap.Keys.Min() : remoteMap.Keys.Max();
        }

        foreach (var level in local.Levels())
        {
            if (boundary is { } b && !local.IsWithin(level.Price, b)) break;
            if (!remoteMap.Remove(level.Price, out var remoteQty)) remoteQty = 0;
            if (remoteQty != level.Qty) AddDiff(diffs, ref count, name, level.Price, level.Qty, remoteQty, spec);
        }

        foreach (var (price, qty) in remoteMap.OrderBy(p => local.IsBid ? -p.Key : p.Key))
        {
            AddDiff(diffs, ref count, name, price, 0, qty, spec);
        }
    }

    private void AddDiff(StringBuilder diffs, ref int count, string side, long price, long localQty, long remoteQty, InstrumentSpec? spec)
    {
        count++;
        if (count > _options.MaxReportedDifferences) return;
        if (diffs.Length > 0) diffs.Append("; ");
        var p = spec?.FormatPrice(price) ?? price.ToString(CultureInfo.InvariantCulture);
        var l = spec?.FormatQty(localQty) ?? localQty.ToString(CultureInfo.InvariantCulture);
        var r = spec?.FormatQty(remoteQty) ?? remoteQty.ToString(CultureInfo.InvariantCulture);
        diffs.Append(CultureInfo.InvariantCulture, $"{side} {p}: local {l}, snapshot {r}");
    }

    /// <summary>Неизменяемый кадр для UI: верх <paramref name="levels"/> уровней.</summary>
    public BookFrame CreateFrame(int levels)
        => new(Stream, State, Epoch, LastUpdateId, _lastEventTimeUs, Book.Bids.Top(levels), Book.Asks.Top(levels), _bidKnownFloor, _askKnownCeiling);

    private void Emit(in EventMeta trigger, StreamState state, long fromUs, long? toUs, string reason, bool? recovered)
    {
        _quality.Publish(new QualityEvent
        {
            Instrument = Stream.Instrument,
            SpecVersion = SpecVersion,
            Meta = new EventMeta(trigger.EventTimeUs, null, trigger.RecvTimeUs, trigger.RecvSeq, EventSource.Derived),
            Stream = Stream,
            State = state,
            FromUs = fromUs,
            ToUs = toUs,
            Reason = reason,
            Recovered = recovered,
        });
    }
}
