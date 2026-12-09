using System.Collections.Immutable;
using System.Globalization;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.OrderBook;
using QuantumBook.MarketData.Trades;

namespace QuantumBook.MarketData.Pipeline;

public sealed record InstrumentActorOptions
{
    /// <summary>Сколько уровней стакана на сторону идёт в кадр UI.</summary>
    public int BookFrameLevels { get; init; } = 20;

    /// <summary>Сколько последних сделок держит лента.</summary>
    public int TapeSize { get; init; } = 200;

    public int LiquidationsKept { get; init; } = 20;

    /// <summary>Ответа на запрос REST нет дольше — запрос считается потерянным и повторяется.</summary>
    public long RequestTimeoutUs { get; init; } = 30_000_000;

    /// <summary>Пауза перед повтором после отказа; удваивается до <see cref="MaxRetryDelayUs"/>.</summary>
    public long RetryDelayUs { get; init; } = 2_000_000;

    public long MaxRetryDelayUs { get; init; } = 60_000_000;

    /// <summary>Снимок стакана запрашивается не чаще (лимиты REST бирж).</summary>
    public long MinSnapshotIntervalUs { get; init; } = 1_000_000;

    public BookFeedOptions Book { get; init; } = new();
    public TradeFeedOptions Trades { get; init; } = new();

    /// <summary>Кто слушает применённые изменения стакана (хранилище, этап 4А); <see langword="null"/> — никто.</summary>
    public IBookListenerFactory? BookListeners { get; init; }
}

/// <summary>
/// Актор инструмента (ADR-0005, DATA_FLOW.md §1): один поток обрабатывает все кадры инструмента по порядку —
/// декодер → стакан и сделки → отметки качества → кадр для UI. Сам ни часов, ни сети не трогает: время приходит
/// во входах, запросы REST уходят через <see cref="IVenueRequests"/>. Поэтому повтор из журнала даёт тот же результат.
/// </summary>
public sealed class InstrumentActor
{
    private readonly Dictionary<StreamKey, Slot> _slots = [];
    private readonly List<Slot> _order = [];
    private readonly IVenueRequests _requests;
    private readonly ICanonicalSink _output;
    private readonly InstrumentActorOptions _options;
    private readonly FrameCollector _collector = new();
    private readonly TradeEvent?[] _tape;
    private readonly LinkedList<LiquidationEvent> _liquidations = new();
    private readonly List<TradeEvent> _restTrades = [];
    private int _tapeHead;
    private int _tapeCount;
    private FundingEvent? _funding;
    private OpenInterestEvent? _openInterest;
    private InstrumentFrame? _latest;
    private long _version;
    private long _lagWindowStartUs;
    private long _lagMaxUs;
    private long _lastLagMaxUs;
    private Slot? _bookSlot;

    public InstrumentActor(InstrumentSpec spec, IEnumerable<StreamBinding> bindings, IVenueRequests requests, ICanonicalSink output, InstrumentActorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(output);
        Spec = spec;
        _requests = requests;
        _output = output;
        _options = options ?? new InstrumentActorOptions();
        _tape = new TradeEvent?[_options.TapeSize];

        foreach (var binding in bindings)
        {
            if (binding.Key.Instrument != spec.Id) throw new ArgumentException($"поток {binding.Key} не относится к {spec.Id}", nameof(bindings));
            var slot = new Slot(binding, this);
            _slots.Add(binding.Key, slot);
            _order.Add(slot);
            if (binding.Role == StreamRole.Book) _bookSlot ??= slot;
        }
    }

    public InstrumentSpec Spec { get; }

    /// <summary>Последний опубликованный кадр (читается из потока UI).</summary>
    public InstrumentFrame? Latest => Volatile.Read(ref _latest);

    public long ProcessingErrors { get; private set; }

    public string? LastProcessingError { get; private set; }

    /// <summary>Кадры потоков, которых у актора нет.</summary>
    public long UnroutedFrames { get; private set; }

    public BookFeed? BookOf(StreamKey stream) => _slots.TryGetValue(stream, out var s) ? s.Book : null;

    public TradeFeed? TradesOf(StreamKey stream) => _slots.TryGetValue(stream, out var s) ? s.Trades : null;

    /// <summary>
    /// Обработать один вход. <paramref name="dequeuedAtUs"/> — время, когда вход взят из очереди (для замера отставания;
    /// при повторе — время получения кадра).
    /// </summary>
    public void Process(in ActorInput input, long dequeuedAtUs)
    {
        try
        {
            switch (input.Kind)
            {
                case ActorInputKind.Frame:
                    TrackLag(dequeuedAtUs, dequeuedAtUs - input.Frame.RecvTimeUs);
                    OnFrame(input.Frame);
                    break;
                case ActorInputKind.StreamUp:
                    OnUp(input.Stream, input.TimeUs);
                    break;
                case ActorInputKind.StreamDown:
                    OnDown(input.Stream, input.TimeUs, input.Reason ?? "disconnected");
                    break;
                case ActorInputKind.RequestFailed:
                    OnRequestFailed(input.Stream, input.TimeUs, input.Reason ?? "request failed");
                    break;
                case ActorInputKind.Tick:
                    OnTick(input.TimeUs);
                    break;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Ошибка в коде обработки не должна останавливать весь инструмент: она видна в окне «Диагностика».
            ProcessingErrors++;
            LastProcessingError = $"{input.Kind} {input.Stream}: {exception.GetType().Name}: {exception.Message}";
        }
    }

    private void OnFrame(in RawFrame frame)
    {
        if (!_slots.TryGetValue(frame.Stream, out var slot))
        {
            UnroutedFrames++;
            return;
        }

        slot.Frames++;
        slot.LastFrameRecvUs = frame.RecvTimeUs;
        var fromRest = frame.Source == EventSource.Rest;
        var decoder = fromRest && slot.Binding.RestDecoder is { } rest ? rest : slot.Binding.Decoder;

        _collector.Clear();
        decoder.Decode(frame, _collector);
        _restTrades.Clear();
        long? publishUs = null;
        foreach (var e in _collector.Events)
        {
            slot.Events++;
            if (e.Meta.PublishTimeUs is { } p && e.Meta.Source == EventSource.Ws) publishUs ??= p;
            switch (e)
            {
                case QualityEvent q:
                    slot.OnQuality(q);
                    _output.Publish(q);
                    break;
                case BookEvent b when slot.Book is not null:
                    slot.LastEventTimeUs = Math.Max(slot.LastEventTimeUs, b.Meta.EventTimeUs);
                    slot.Book.Handle(b);
                    break;
                case TradeEvent t when slot.Trades is not null:
                    if (fromRest && slot.Trades.Mode == TradeSequenceMode.Unsequenced) _restTrades.Add(t);
                    else slot.Trades.Handle(t);
                    break;
                case FundingEvent f:
                    _funding = f;
                    slot.LastEventTimeUs = Math.Max(slot.LastEventTimeUs, f.Meta.EventTimeUs);
                    _output.Publish(f);
                    break;
                case OpenInterestEvent oi:
                    _openInterest = oi;
                    slot.LastEventTimeUs = Math.Max(slot.LastEventTimeUs, oi.Meta.EventTimeUs);
                    _output.Publish(oi);
                    break;
                case LiquidationEvent l:
                    _liquidations.AddFirst(l);
                    while (_liquidations.Count > _options.LiquidationsKept) _liquidations.RemoveLast();
                    slot.LastEventTimeUs = Math.Max(slot.LastEventTimeUs, l.Meta.EventTimeUs);
                    _output.Publish(l);
                    break;
                default:
                    _output.Publish(e);
                    break;
            }
        }

        if (publishUs is { } published) slot.Latency.Add(frame.RecvTimeUs - published);

        if (fromRest)
        {
            if (slot.Trades is { Mode: TradeSequenceMode.Unsequenced } trades && slot.RecentPending)
            {
                var meta = new EventMeta(frame.RecvTimeUs, null, frame.RecvTimeUs, frame.RecvSeq, EventSource.Derived);
                trades.ApplyRecent(_restTrades, meta);
                slot.RecentPending = false;
            }

            slot.OnRestAnswered();
        }

        if (slot.StaleSinceUs != 0 && !fromRest)
        {
            var meta = new EventMeta(frame.RecvTimeUs, null, frame.RecvTimeUs, frame.RecvSeq, EventSource.Derived);
            slot.Emit(meta, StreamState.Stale, slot.StaleSinceUs, frame.RecvTimeUs, "updates resumed", true);
            slot.StaleSinceUs = 0;
        }

        CheckRequests(slot, frame.RecvTimeUs);
    }

    private void OnUp(StreamKey stream, long timeUs)
    {
        if (!_slots.TryGetValue(stream, out var slot)) return;
        slot.Connected = true;
        slot.LastFrameRecvUs = timeUs;
        var meta = new EventMeta(timeUs, null, timeUs, 0, EventSource.Derived);
        if (slot.Book is { State: BookState.Empty } book) book.Start(meta);
        else if (slot.Book is null) slot.Emit(meta, StreamState.Syncing, timeUs, null, "connected", null);
        CheckRequests(slot, timeUs);
    }

    private void OnDown(StreamKey stream, long timeUs, string reason)
    {
        if (!_slots.TryGetValue(stream, out var slot)) return;
        slot.Connected = false;
        slot.DisconnectReason = reason;
        var meta = new EventMeta(timeUs, null, timeUs, 0, EventSource.Derived);
        if (slot.Book is not null) slot.Book.OnDisconnected(meta, reason);
        else if (slot.Trades is not null) slot.Trades.OnDisconnected(meta, reason);
        else slot.Emit(meta, StreamState.Disconnected, slot.LastEventTimeUs != 0 ? slot.LastEventTimeUs : timeUs, null, "disconnected: " + reason, false);

        // Ответы на запросы старого соединения уже не ждём: после переподключения запросим заново.
        slot.SnapshotPendingSinceUs = 0;
        slot.BackfillPendingSinceUs = 0;
        slot.RecentPending = false;
    }

    private void OnRequestFailed(StreamKey stream, long timeUs, string reason)
    {
        if (!_slots.TryGetValue(stream, out var slot)) return;
        slot.LastIssue = "request failed: " + reason;
        slot.SnapshotPendingSinceUs = 0;
        slot.BackfillPendingSinceUs = 0;
        if (slot.RecentPending && slot.Trades is { Mode: TradeSequenceMode.Unsequenced } trades && trades.Uncertain is not null)
        {
            // Последние сделки не получены: интервал остаётся пропуском, повтор не поможет — сделки уже ушли из окна REST.
            var meta = new EventMeta(timeUs, null, timeUs, 0, EventSource.Derived);
            trades.ApplyRecent([], meta);
        }

        slot.RecentPending = false;
        slot.RetryDelayUs = slot.RetryDelayUs == 0 ? _options.RetryDelayUs : Math.Min(slot.RetryDelayUs * 2, _options.MaxRetryDelayUs);
        slot.NextRequestAllowedUs = timeUs + slot.RetryDelayUs;
    }

    private void OnTick(long nowUs)
    {
        foreach (var slot in _order)
        {
            if (slot.Book is { } book)
            {
                book.OnClock(nowUs);
            }
            else if (slot.Connected && slot.StaleSinceUs == 0 && slot.Frames > 0 && nowUs - slot.LastFrameRecvUs > slot.Binding.StaleAfterUs)
            {
                slot.StaleSinceUs = slot.LastFrameRecvUs;
                var meta = new EventMeta(nowUs, null, nowUs, 0, EventSource.Derived);
                slot.Emit(meta, StreamState.Stale, slot.LastFrameRecvUs, null, string.Create(CultureInfo.InvariantCulture, $"no updates for {(nowUs - slot.LastFrameRecvUs) / 1_000_000} s"), false);
            }

            CheckRequests(slot, nowUs);
            slot.UpdateRate(nowUs);
        }

        Publish(nowUs);
    }

    private void CheckRequests(Slot slot, long nowUs)
    {
        if (!slot.Connected || nowUs < slot.NextRequestAllowedUs) return;

        if (slot.Book is { SnapshotRequested: true } book)
        {
            var bufferReady = slot.Binding.BookRule is { SnapshotInStream: false } ? book.BufferedCount > 0 : false;
            var timedOut = slot.SnapshotPendingSinceUs != 0 && nowUs - slot.SnapshotPendingSinceUs > _options.RequestTimeoutUs;
            var spaced = nowUs - slot.LastSnapshotRequestUs >= _options.MinSnapshotIntervalUs;
            if (bufferReady && spaced && (slot.SnapshotPendingSinceUs == 0 || timedOut))
            {
                slot.SnapshotPendingSinceUs = nowUs;
                slot.LastSnapshotRequestUs = nowUs;
                _requests.RequestBookSnapshot(slot.Binding.Key);
            }
        }

        if (slot.Trades is { } trades)
        {
            if (trades.Mode == TradeSequenceMode.Contiguous)
            {
                var timedOut = slot.BackfillPendingSinceUs != 0 && nowUs - slot.BackfillPendingSinceUs > _options.RequestTimeoutUs;
                if (slot.BackfillPendingSinceUs == 0 || timedOut)
                {
                    foreach (var gap in trades.Gaps)
                    {
                        if (slot.AbandonedGaps.Contains(gap.Id)) continue;
                        slot.BackfillPendingSinceUs = nowUs;
                        slot.BackfillGap = (gap.Id, gap.FromSeq);
                        _requests.RequestTradeBackfill(slot.Binding.Key, gap.FromSeq, gap.ToSeq);
                        break;
                    }
                }
            }
            else if (trades.Uncertain is not null && !slot.RecentPending)
            {
                slot.RecentPending = true;
                _requests.RequestRecentTrades(slot.Binding.Key);
            }
        }
    }

    private void TrackLag(long nowUs, long lagUs)
    {
        if (nowUs - _lagWindowStartUs >= 1_000_000)
        {
            _lastLagMaxUs = _lagMaxUs;
            _lagMaxUs = 0;
            _lagWindowStartUs = nowUs;
        }

        if (lagUs > _lagMaxUs) _lagMaxUs = lagUs;
    }

    private void AddToTape(TradeEvent t)
    {
        _tape[_tapeHead] = t;
        _tapeHead = (_tapeHead + 1) % _tape.Length;
        if (_tapeCount < _tape.Length) _tapeCount++;
    }

    private void Publish(long nowUs)
    {
        var tape = ImmutableArray.CreateBuilder<TradeEvent>(_tapeCount);
        for (var i = 1; i <= _tapeCount; i++)
        {
            tape.Add(_tape[(_tapeHead - i + _tape.Length) % _tape.Length]!);
        }

        var streams = ImmutableArray.CreateBuilder<StreamHealth>(_order.Count);
        foreach (var slot in _order) streams.Add(slot.Health());

        _version++;
        Volatile.Write(ref _latest, new InstrumentFrame
        {
            Spec = Spec,
            Version = _version,
            NowUs = nowUs,
            Streams = streams.MoveToImmutable(),
            Book = _bookSlot?.Book?.CreateFrame(_options.BookFrameLevels),
            Tape = tape.MoveToImmutable(),
            Funding = _funding,
            OpenInterest = _openInterest,
            Liquidations = [.. _liquidations],
            QueueLagMs = Math.Max(_lagMaxUs, _lastLagMaxUs) / 1000.0,
            ProcessingErrors = ProcessingErrors,
            LastProcessingError = LastProcessingError,
        });
    }

    private sealed class FrameCollector : ICanonicalSink
    {
        public List<MarketEvent> Events { get; } = [];

        public void Clear() => Events.Clear();

        public void Publish(MarketEvent marketEvent) => Events.Add(marketEvent);
    }

    /// <summary>Состояние одного потока внутри актора.</summary>
    private sealed class Slot : ICanonicalSink
    {
        private readonly InstrumentActor _owner;
        private long _rateFrames;
        private long _rateStartUs;
        private double _framesPerSecond;

        public Slot(StreamBinding binding, InstrumentActor owner)
        {
            Binding = binding;
            _owner = owner;
            switch (binding.Role)
            {
                case StreamRole.Book:
                    var rule = binding.BookRule ?? throw new ArgumentException($"у потока стакана {binding.Key} нет правила синхронизации", nameof(binding));
                    BookFeed? feed = null;
                    var listener = owner._options.BookListeners?.CreateBookListener(binding.Key, () => feed!.Book);
                    feed = new BookFeed(binding.Key, owner.Spec.SpecVersion, rule, this, owner._options.Book, listener);
                    Book = feed;
                    break;
                case StreamRole.Trades:
                    Trades = new TradeFeed(binding.Key, owner.Spec.SpecVersion, binding.TradeMode, this, owner._options.Trades);
                    break;
            }
        }

        public StreamBinding Binding { get; }
        public BookFeed? Book { get; }
        public TradeFeed? Trades { get; }
        public bool Connected { get; set; }
        public string? DisconnectReason { get; set; }
        public string? LastIssue { get; set; }
        public long Frames { get; set; }
        public long Events { get; set; }
        public long LastFrameRecvUs { get; set; }
        public long LastEventTimeUs { get; set; }
        public long StaleSinceUs { get; set; }
        public long SnapshotPendingSinceUs { get; set; }
        public long LastSnapshotRequestUs { get; set; } = long.MinValue / 2;
        public long BackfillPendingSinceUs { get; set; }
        public (long GapId, long FromSeq) BackfillGap { get; set; }
        public HashSet<long> AbandonedGaps { get; } = [];
        public bool RecentPending { get; set; }
        public long NextRequestAllowedUs { get; set; }
        public long RetryDelayUs { get; set; }
        public long ParseErrors { get; private set; }
        public long Gaps { get; private set; }
        public double GapSeconds { get; private set; }
        public LatencyWindow Latency { get; } = new(1024);

        /// <summary>Выходы стакана и сделок (BookFeed, TradeFeed) приходят сюда.</summary>
        public void Publish(MarketEvent marketEvent)
        {
            switch (marketEvent)
            {
                case QualityEvent q:
                    OnQuality(q);
                    _owner._output.Publish(q);
                    break;
                case TradeEvent t:
                    LastEventTimeUs = Math.Max(LastEventTimeUs, t.Meta.EventTimeUs);
                    _owner.AddToTape(t);
                    _owner._output.Publish(t);
                    break;
                default:
                    _owner._output.Publish(marketEvent);
                    break;
            }
        }

        public void OnQuality(QualityEvent q)
        {
            if ((q.Meta.Flags & EventFlags.ParseError) != 0)
            {
                ParseErrors++;
                LastIssue = q.Reason;
                return;
            }

            if (q.State is StreamState.Gap)
            {
                // Разрыв считается один раз: при открытии или, если открытия не было (поток без номера), при закрытии без восстановления.
                if (q.ToUs is null || q.Recovered == false && q.Reason.StartsWith("disconnected, trades may be lost", StringComparison.Ordinal)) Gaps++;
                if (q.ToUs is { } to && (Book is not null || q.Recovered != true)) GapSeconds += Math.Max(0, to - q.FromUs) / 1_000_000.0;

                // Поток без номера: интервал после обрыва восстановлен перекрытием REST — это уже не пропуск.
                if (q.Recovered == true && q.ToUs is { } end && q.Reason.StartsWith("recovered by REST overlap", StringComparison.Ordinal))
                {
                    Gaps = Math.Max(0, Gaps - 1);
                    GapSeconds = Math.Max(0, GapSeconds - (Math.Max(0, end - q.FromUs) / 1_000_000.0));
                }
            }

            if (q.State is not StreamState.Normal) LastIssue = q.Reason;
        }

        public void Emit(in EventMeta trigger, StreamState state, long fromUs, long? toUs, string reason, bool? recovered)
            => Publish(new QualityEvent
            {
                Instrument = Binding.Key.Instrument,
                SpecVersion = _owner.Spec.SpecVersion,
                Meta = new EventMeta(trigger.EventTimeUs, null, trigger.RecvTimeUs, trigger.RecvSeq, EventSource.Derived),
                Stream = Binding.Key,
                State = state,
                FromUs = fromUs,
                ToUs = toUs,
                Reason = reason,
                Recovered = recovered,
            });

        public void OnRestAnswered()
        {
            SnapshotPendingSinceUs = 0;
            RetryDelayUs = 0;
            NextRequestAllowedUs = 0;
            if (BackfillPendingSinceUs != 0 && Trades is not null)
            {
                BackfillPendingSinceUs = 0;
                var (gapId, fromSeq) = BackfillGap;
                foreach (var gap in Trades.Gaps)
                {
                    // Ответ не сдвинул начало разрыва: REST эти номера уже не отдаёт (Binance — только 48 ч). Пропуск остаётся.
                    if (gap.Id == gapId && gap.FromSeq == fromSeq)
                    {
                        AbandonedGaps.Add(gapId);
                        LastIssue = string.Create(CultureInfo.InvariantCulture, $"backfill gave nothing for {gap.FromSeq}..{gap.ToSeq}, gap stays");
                    }
                }
            }
        }

        public void UpdateRate(long nowUs)
        {
            if (_rateStartUs == 0)
            {
                _rateStartUs = nowUs;
                _rateFrames = Frames;
                return;
            }

            var elapsed = nowUs - _rateStartUs;
            if (elapsed < 1_000_000) return;
            _framesPerSecond = (Frames - _rateFrames) * 1_000_000.0 / elapsed;
            _rateStartUs = nowUs;
            _rateFrames = Frames;
        }

        public StreamHealth Health()
        {
            var (state, reason) = CurrentState();
            var (p50, p99) = Latency.Percentiles();
            return new StreamHealth
            {
                Stream = Binding.Key,
                Role = Binding.Role,
                State = state,
                Connected = Connected,
                Reason = reason,
                Frames = Frames,
                Events = Events,
                FramesPerSecond = _framesPerSecond,
                LatencyP50Ms = p50 / 1000.0,
                LatencyP99Ms = p99 / 1000.0,
                Gaps = Gaps,
                GapSeconds = GapSeconds,
                Resyncs = Book?.Counters.Resyncs ?? 0,
                Duplicates = Book?.Counters.Dropped ?? Trades?.Counters.Duplicates ?? 0,
                Late = Trades?.Counters.Late ?? 0,
                ParseErrors = ParseErrors,
                Backfilled = Trades?.Counters.Backfilled ?? 0,
                LastEventTimeUs = LastEventTimeUs,
            };
        }

        private (StreamState State, string? Reason) CurrentState()
        {
            if (!Connected) return (StreamState.Disconnected, Frames == 0 && DisconnectReason is null ? "connecting" : DisconnectReason);
            if (Book is { } book)
            {
                return book.State switch
                {
                    BookState.Live => (StreamState.Normal, LastIssue),
                    BookState.Stale => (StreamState.Stale, LastIssue),
                    BookState.Unverified => (StreamState.Unverified, LastIssue),
                    BookState.Resyncing => (StreamState.Gap, book.LastResyncReason),
                    _ => (StreamState.Syncing, "waiting for snapshot"),
                };
            }

            if (Frames == 0) return (StreamState.Syncing, "waiting for first message");
            if (StaleSinceUs != 0) return (StreamState.Stale, LastIssue);
            if (Trades is { } trades)
            {
                var open = trades.Gaps.Count(g => !AbandonedGaps.Contains(g.Id));
                if (open > 0) return (StreamState.Gap, string.Create(CultureInfo.InvariantCulture, $"backfilling {open} gap(s)"));
                if (trades.Uncertain is not null) return (StreamState.Gap, "checking trades lost during disconnect");
            }

            return (StreamState.Normal, LastIssue);
        }
    }
}

/// <summary>Последние N задержек в мкс; процентили — для окна «Диагностика».</summary>
public sealed class LatencyWindow
{
    private readonly long[] _values;
    private int _next;
    private int _count;

    public LatencyWindow(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _values = new long[capacity];
    }

    public int Count => _count;

    public void Add(long valueUs)
    {
        _values[_next] = valueUs;
        _next = (_next + 1) % _values.Length;
        if (_count < _values.Length) _count++;
    }

    /// <summary>Медиана и 99-й процентиль (ближайший ранг); <c>null</c>, пока нет замеров.</summary>
    public (double? P50, double? P99) Percentiles()
    {
        if (_count == 0) return (null, null);
        var copy = new long[_count];
        Array.Copy(_values, copy, _count);
        Array.Sort(copy);
        return (copy[Rank(0.50)], copy[Rank(0.99)]);

        int Rank(double p) => Math.Clamp((int)Math.Ceiling(p * _count) - 1, 0, _count - 1);
    }
}
