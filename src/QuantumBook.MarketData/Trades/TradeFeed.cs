using System.IO.Hashing;
using System.Text;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;

namespace QuantumBook.MarketData.Trades;

/// <summary>Как биржа нумерует сделки потока.</summary>
public enum TradeSequenceMode
{
    /// <summary>Номер растёт ровно на 1 (Binance aggTrade <c>a</c>, spot trade <c>t</c>): разрыв и повтор видны по номеру.</summary>
    Contiguous = 1,
    /// <summary>Сквозного номера сделки нет (Bybit: строковый <c>i</c>, общий <c>seq</c> на пачку): повторы — по ключу в окне.</summary>
    Unsequenced,
}

public sealed record TradeFeedOptions
{
    /// <summary>Окно поиска повторов по времени биржи (DATA_QUALITY.md §4).</summary>
    public long DedupWindowUs { get; init; } = 10 * 60 * 1_000_000L;

    /// <summary>Жёсткий предел ключей в окне (урок v1: неограниченная память обрывала запись).</summary>
    public int MaxDedupEntries { get; init; } = 1_000_000;

    /// <summary>Сколько открытых разрывов по номерам помнить для склейки догрузкой.</summary>
    public int MaxOpenGaps { get; init; } = 1024;
}

/// <summary>Открытый разрыв номеров сделок: что догрузить и с какого времени нет данных.</summary>
public readonly record struct TradeGap(long Id, long FromSeq, long ToSeq, long FromUs, long ToUs, string Reason);

/// <summary>Интервал после обрыва в потоке без сквозного номера (Bybit): потерю нельзя ни доказать, ни исключить без догрузки.</summary>
public readonly record struct UncertainInterval(long FromUs, long ToUs, string Reason);

public sealed class TradeFeedCounters
{
    public long Accepted { get; internal set; }
    public long Duplicates { get; internal set; }
    public long Late { get; internal set; }
    public long GapsOpened { get; internal set; }
    public long GapsClosed { get; internal set; }
    public long GapsForgotten { get; internal set; }
    public long MissingSequence { get; internal set; }
    public long SeqRegressions { get; internal set; }
    public long DedupEvicted { get; internal set; }
    public long Backfilled { get; internal set; }
}

/// <summary>
/// Приём сделок одного потока без потерь и двойного счёта (подсистема 6): повторы, разрывы по номерам биржи,
/// поздние сделки, склейка разрывов догрузкой. Память ограничена. Однопоточный (актор инструмента).
/// </summary>
public sealed class TradeFeed
{
    private readonly ICanonicalSink _output;
    private readonly TradeFeedOptions _options;
    private readonly List<SeqGap> _gaps = [];
    private readonly HashSet<UInt128> _seen = [];
    private readonly Queue<(long TimeUs, UInt128 Key)> _seenOrder = new();

    private long? _lastSeq;
    private long _lastEventTimeUs;
    private long _maxEventTimeUs;
    private long? _disconnectedFromUs;
    private string? _disconnectReason;
    private long _gapIds;
    private UncertainInterval? _uncertain;

    public TradeFeed(StreamKey stream, int specVersion, TradeSequenceMode mode, ICanonicalSink output, TradeFeedOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        Stream = stream;
        SpecVersion = specVersion;
        Mode = mode;
        _output = output;
        _options = options ?? new TradeFeedOptions();
    }

    public StreamKey Stream { get; }

    public int SpecVersion { get; }

    public TradeSequenceMode Mode { get; }

    public TradeFeedCounters Counters { get; } = new();

    /// <summary>Открытые разрывы номеров: что догрузить (Binance <c>fromId</c>).</summary>
    public IReadOnlyList<(long FromSeq, long ToSeq)> OpenGaps => _gaps.Select(g => (g.FromSeq, g.ToSeq)).ToList();

    /// <summary>Открытые разрывы номеров с их номерами (часть разрыва после частичной догрузки сохраняет номер).</summary>
    public IReadOnlyList<TradeGap> Gaps => _gaps.Select(g => new TradeGap(g.Id, g.FromSeq, g.ToSeq, g.FromUs, g.ToUs, g.Reason)).ToList();

    /// <summary>
    /// Поток без сквозного номера: интервал после обрыва ждёт проверки последними сделками REST
    /// (<see cref="ApplyRecent"/>); <c>null</c> — проверять нечего.
    /// </summary>
    public UncertainInterval? Uncertain => _uncertain;

    public long? LastSeq => _lastSeq;

    public void Handle(TradeEvent t)
    {
        ArgumentNullException.ThrowIfNull(t);
        if (t.Instrument != Stream.Instrument) throw new ArgumentException($"сделка {t.Instrument} не относится к потоку {Stream}", nameof(t));
        if (Mode == TradeSequenceMode.Contiguous) HandleContiguous(t);
        else HandleUnsequenced(t);
    }

    /// <summary>Транспорт потерял соединение: следующая сделка покажет, были ли потери.</summary>
    public void OnDisconnected(in EventMeta meta, string reason)
    {
        _disconnectedFromUs ??= _lastEventTimeUs != 0 ? _lastEventTimeUs : meta.EventTimeUs;
        _disconnectReason = reason;
        EmitQuality(meta, StreamState.Disconnected, _disconnectedFromUs.Value, null, "disconnected: " + reason, false);
    }

    private void HandleContiguous(TradeEvent t)
    {
        if (t.VenueSeq is not { } seq)
        {
            Counters.MissingSequence++;
            Accept(t, EventFlags.None);
            return;
        }

        if (_lastSeq is not { } last)
        {
            _lastSeq = seq;
            CloseDisconnect(t, lost: false);
            Accept(t, EventFlags.None);
            return;
        }

        if (seq == last + 1)
        {
            _lastSeq = seq;
            CloseDisconnect(t, lost: false);
            Accept(t, EventFlags.None);
            return;
        }

        if (seq > last + 1)
        {
            var reason = $"seq jump {last} -> {seq}";
            OpenGap(new SeqGap(++_gapIds, last + 1, seq - 1, _lastEventTimeUs, t.Meta.EventTimeUs, reason), t.Meta);
            _lastSeq = seq;
            CloseDisconnect(t, lost: true);
            Accept(t, EventFlags.GapBefore);
            return;
        }

        // seq <= last: либо закрывает известный разрыв (догрузка), либо повтор.
        var index = _gaps.FindIndex(g => g.FromSeq <= seq && seq <= g.ToSeq);
        if (index < 0)
        {
            Counters.Duplicates++;
            return;
        }

        FillGap(index, seq, t.Meta);
        Accept(t, EventFlags.Late);
    }

    private void HandleUnsequenced(TradeEvent t)
    {
        var key = KeyOf(t.TradeId);
        Evict(t.Meta.EventTimeUs);
        if (_seen.Contains(key))
        {
            Counters.Duplicates++;
            return;
        }

        _seen.Add(key);
        _seenOrder.Enqueue((t.Meta.EventTimeUs, key));
        while (_seen.Count > _options.MaxDedupEntries)
        {
            _seen.Remove(_seenOrder.Dequeue().Key);
            Counters.DedupEvicted++;
        }

        var flags = EventFlags.None;
        if (t.VenueSeq is { } seq)
        {
            if (_lastSeq is { } last && seq < last)
            {
                Counters.SeqRegressions++;
                flags |= EventFlags.Late;
            }
            else
            {
                _lastSeq = seq;
            }
        }

        if (_disconnectedFromUs is { } from)
        {
            // Без сквозного номера потерю доказать нельзя: интервал остаётся пропуском, пока его не закроет
            // перекрытие догрузки или дневной архив (2Б, DATA_QUALITY.md §3).
            var reason = "disconnected, trades may be lost: " + _disconnectReason;
            EmitQuality(t.Meta, StreamState.Gap, from, t.Meta.EventTimeUs, reason, false);
            _uncertain = new UncertainInterval(from, t.Meta.EventTimeUs, reason);
            _disconnectedFromUs = null;
            _disconnectReason = null;
            flags |= EventFlags.GapBefore;
        }

        Accept(t, flags);
    }

    /// <summary>
    /// Последние сделки из REST (Bybit <c>recent-trade</c>, до 1 000) после обрыва. Новые принимаются с флагами
    /// <c>backfill</c> и <c>late</c>, известные — повторы. Интервал после обрыва закрывается как восстановленный,
    /// только если пачка перекрывает его с обеих сторон: в ней есть уже виденная сделка не позже начала интервала
    /// и сделка не раньше его конца. Иначе интервал остаётся пропуском (его закроет дневной архив, этап 4).
    /// </summary>
    public RecentTradesResult ApplyRecent(IReadOnlyList<TradeEvent> batch, in EventMeta trigger)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (Mode != TradeSequenceMode.Unsequenced) throw new InvalidOperationException("последние сделки REST — только для потока без сквозного номера");

        var interval = _uncertain;
        var ordered = batch
            .Where(t => t.Instrument == Stream.Instrument)
            .OrderBy(t => t.Meta.EventTimeUs)
            .ThenBy(t => t.VenueSeq ?? 0)
            .ThenBy(t => t.TradeId, StringComparer.Ordinal)
            .ToList();

        var overlapBefore = false;
        var restored = 0;
        foreach (var t in ordered)
        {
            var key = KeyOf(t.TradeId);
            if (interval is { } i && t.Meta.EventTimeUs <= i.FromUs && _seen.Contains(key)) overlapBefore = true;
            var accepted = Counters.Accepted;
            HandleUnsequenced(t with { Meta = t.Meta.WithFlags(EventFlags.Backfill) });
            if (Counters.Accepted > accepted) restored++;
        }

        if (interval is not { } gap) return new RecentTradesResult(false, false, restored);

        _uncertain = null;
        var coverAfter = ordered.Count > 0 && ordered[^1].Meta.EventTimeUs >= gap.ToUs;
        if (overlapBefore && coverAfter)
        {
            EmitQuality(trigger, StreamState.Gap, gap.FromUs, gap.ToUs, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"recovered by REST overlap, {restored} trades restored"), true);
            return new RecentTradesResult(true, true, restored);
        }

        EmitQuality(trigger, StreamState.Gap, gap.FromUs, gap.ToUs, overlapBefore ? "REST does not reach the reconnect" : "REST does not reach back to the disconnect, daily archive needed", false);
        return new RecentTradesResult(true, false, restored);
    }

    private void Evict(long nowEventUs)
    {
        var horizon = Math.Max(_maxEventTimeUs, nowEventUs) - _options.DedupWindowUs;
        while (_seenOrder.Count > 0 && _seenOrder.Peek().TimeUs < horizon)
        {
            _seen.Remove(_seenOrder.Dequeue().Key);
        }
    }

    private static UInt128 KeyOf(string tradeId)
    {
        Span<byte> buffer = stackalloc byte[256];
        var bytes = Encoding.UTF8.GetByteCount(tradeId) <= buffer.Length ? buffer[..Encoding.UTF8.GetBytes(tradeId, buffer)] : Encoding.UTF8.GetBytes(tradeId);
        return XxHash128.HashToUInt128(bytes);
    }

    private void Accept(TradeEvent t, EventFlags add)
    {
        if (t.Meta.EventTimeUs < _maxEventTimeUs) add |= EventFlags.Late;
        if ((add & EventFlags.Late) != 0) Counters.Late++;
        _maxEventTimeUs = Math.Max(_maxEventTimeUs, t.Meta.EventTimeUs);
        if ((add & EventFlags.Late) == 0) _lastEventTimeUs = t.Meta.EventTimeUs;
        Counters.Accepted++;
        if ((t.Meta.Flags & EventFlags.Backfill) != 0) Counters.Backfilled++;
        _output.Publish(add == EventFlags.None ? t : t with { Meta = t.Meta.WithFlags(add) });
    }

    private void OpenGap(SeqGap gap, in EventMeta meta)
    {
        Counters.GapsOpened++;
        if (_gaps.Count >= _options.MaxOpenGaps)
        {
            // Самый старый разрыв больше не ждём: он остаётся пропуском навсегда (уже записан как gap).
            _gaps.RemoveAt(0);
            Counters.GapsForgotten++;
        }

        _gaps.Add(gap);
        EmitQuality(meta, StreamState.Gap, gap.FromUs, null, gap.Reason, false);
    }

    private void FillGap(int index, long seq, in EventMeta meta)
    {
        var gap = _gaps[index];
        if (gap.FromSeq == gap.ToSeq) _gaps.RemoveAt(index);
        else if (seq == gap.FromSeq) _gaps[index] = gap with { FromSeq = seq + 1 };
        else if (seq == gap.ToSeq) _gaps[index] = gap with { ToSeq = seq - 1 };
        else
        {
            _gaps[index] = gap with { ToSeq = seq - 1 };
            _gaps.Insert(index + 1, gap with { FromSeq = seq + 1 });
            if (_gaps.Count > _options.MaxOpenGaps)
            {
                _gaps.RemoveAt(0);
                Counters.GapsForgotten++;
            }
        }

        // Разрыв закрыт, когда догружены все его номера (части после расщепления — один разрыв).
        if (!_gaps.Exists(g => g.Id == gap.Id))
        {
            Counters.GapsClosed++;
            EmitQuality(meta, StreamState.Gap, gap.FromUs, gap.ToUs, gap.Reason, true);
        }
    }

    private void CloseDisconnect(TradeEvent t, bool lost)
    {
        if (_disconnectedFromUs is not { } from) return;
        EmitQuality(t.Meta, StreamState.Disconnected, from, t.Meta.EventTimeUs, lost ? "reconnected, sequence gap" : "reconnected, no trades lost", !lost);
        _disconnectedFromUs = null;
        _disconnectReason = null;
    }

    private void EmitQuality(in EventMeta trigger, StreamState state, long fromUs, long? toUs, string reason, bool? recovered)
    {
        _output.Publish(new QualityEvent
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

    private readonly record struct SeqGap(long Id, long FromSeq, long ToSeq, long FromUs, long ToUs, string Reason);
}

/// <summary>Итог применения последних сделок REST: был ли интервал, закрыт ли он, сколько сделок восстановлено.</summary>
public readonly record struct RecentTradesResult(bool HadInterval, bool Recovered, int Restored);
