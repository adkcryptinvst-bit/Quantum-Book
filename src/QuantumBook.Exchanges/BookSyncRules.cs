using System.Globalization;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.OrderBook;
using QuantumBook.MarketData.Trades;

namespace QuantumBook.Exchanges;

/// <summary>
/// Binance USDⓈ-M и COIN-M <c>@depth</c> (документация «How to manage a local order book correctly», фьючерсы):
/// отбросить <c>u &lt; lastUpdateId</c>; первое применённое — <c>U ≤ lastUpdateId ≤ u</c>; дальше <c>pu</c> = <c>u</c> предыдущего.
/// </summary>
public sealed class BinanceFuturesDiffRule : IBookSyncRule
{
    public string Name => "binance-futures-diff";
    public bool SnapshotInStream => false;
    public bool GuaranteesContinuity => true;

    public SyncDecision OnSnapshot(BookEvent snapshot, in BookSyncState state)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        // Если даже первое отложенное изменение начинается после снимка — снимок устарел, ни одно событие не сойдётся.
        if (state.FirstBufferedFirstUpdateId is { } firstU && snapshot.LastUpdateId < firstU)
        {
            return SyncDecision.Resync(Inv($"snapshot {snapshot.LastUpdateId} older than stream U {firstU}"));
        }

        return SyncDecision.Apply;
    }

    public SyncDecision OnDelta(BookEvent delta, in BookSyncState state)
    {
        ArgumentNullException.ThrowIfNull(delta);
        if (!state.HasSnapshot) return SyncDecision.Buffer;
        if (!state.FirstDeltaApplied)
        {
            if (delta.LastUpdateId < state.SnapshotUpdateId) return SyncDecision.DropOld("before snapshot");
            if (delta.FirstUpdateId <= state.SnapshotUpdateId && state.SnapshotUpdateId <= delta.LastUpdateId) return SyncDecision.Apply;
            return SyncDecision.Resync(Inv($"first event U {delta.FirstUpdateId} > snapshot {state.SnapshotUpdateId}"));
        }

        if (delta.LastUpdateId <= state.LastUpdateId) return SyncDecision.DropOld("duplicate");
        if (delta.PrevUpdateId is not { } pu) return SyncDecision.Resync("no pu");
        return pu == state.LastUpdateId
            ? SyncDecision.Apply
            : SyncDecision.Resync(Inv($"pu {pu} != last u {state.LastUpdateId}"));
    }

    private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Binance spot <c>@depth</c> (документация spot, 2025): снимок не старше первого <c>U</c>; событие с
/// <c>u ≤ id</c> пропускается; <c>U &gt; id + 1</c> — разрыв.
/// </summary>
public sealed class BinanceSpotDiffRule : IBookSyncRule
{
    public string Name => "binance-spot-diff";
    public bool SnapshotInStream => false;
    public bool GuaranteesContinuity => true;

    public SyncDecision OnSnapshot(BookEvent snapshot, in BookSyncState state)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (state.FirstBufferedFirstUpdateId is { } firstU && snapshot.LastUpdateId < firstU)
        {
            return SyncDecision.Resync(string.Create(CultureInfo.InvariantCulture, $"snapshot {snapshot.LastUpdateId} older than stream U {firstU}"));
        }

        return SyncDecision.Apply;
    }

    public SyncDecision OnDelta(BookEvent delta, in BookSyncState state)
    {
        ArgumentNullException.ThrowIfNull(delta);
        if (!state.HasSnapshot) return SyncDecision.Buffer;
        if (delta.LastUpdateId <= state.LastUpdateId) return SyncDecision.DropOld(state.FirstDeltaApplied ? "duplicate" : "before snapshot");
        if (delta.FirstUpdateId > state.LastUpdateId + 1)
        {
            return SyncDecision.Resync(string.Create(CultureInfo.InvariantCulture, $"U {delta.FirstUpdateId} > id+1 {state.LastUpdateId + 1}"));
        }

        return SyncDecision.Apply;
    }
}

/// <summary>
/// Bybit <c>orderbook.{1,50,200,1000}</c>: снимок приходит в потоке и заменяет книгу (в том числе <c>u = 1</c>);
/// изменения применяются по возрастанию <c>u</c>. Непрерывность <c>u</c> для этих потоков документацией не обещана,
/// поэтому книга периодически сверяется со снимком REST (<see cref="GuaranteesContinuity"/> = false).
/// </summary>
public sealed class BybitDepthRule : IBookSyncRule
{
    public string Name => "bybit-depth";
    public bool SnapshotInStream => true;
    public bool GuaranteesContinuity => false;

    public SyncDecision OnSnapshot(BookEvent snapshot, in BookSyncState state) => SyncDecision.Apply;

    public SyncDecision OnDelta(BookEvent delta, in BookSyncState state)
    {
        ArgumentNullException.ThrowIfNull(delta);
        if (!state.HasSnapshot) return SyncDecision.DropOld("waiting for snapshot in stream");
        if (delta.IsReset) return SyncDecision.Resync("u=1 exchange restart in delta");
        return delta.LastUpdateId <= state.LastUpdateId ? SyncDecision.DropOld("duplicate") : SyncDecision.Apply;
    }
}

/// <summary>
/// Bybit <c>orderbook.full</c>: только изменения; снимок — REST (до 10 000 уровней на сторону); строго <c>u + 1</c>.
/// Разрыв или <c>u = 1</c> — новый снимок REST.
/// </summary>
public sealed class BybitFullRule : IBookSyncRule
{
    public string Name => "bybit-full";
    public bool SnapshotInStream => false;
    public bool GuaranteesContinuity => true;

    public SyncDecision OnSnapshot(BookEvent snapshot, in BookSyncState state)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (state.FirstBufferedLastUpdateId is { } firstU && snapshot.LastUpdateId + 1 < firstU)
        {
            return SyncDecision.Resync(string.Create(CultureInfo.InvariantCulture, $"snapshot {snapshot.LastUpdateId} older than stream u {firstU}"));
        }

        return SyncDecision.Apply;
    }

    public SyncDecision OnDelta(BookEvent delta, in BookSyncState state)
    {
        ArgumentNullException.ThrowIfNull(delta);
        if (delta.IsReset && state.HasSnapshot) return SyncDecision.Resync("u=1 exchange restart");
        if (!state.HasSnapshot) return SyncDecision.Buffer;
        if (delta.LastUpdateId <= state.LastUpdateId) return SyncDecision.DropOld(state.FirstDeltaApplied ? "duplicate" : "before snapshot");
        return delta.LastUpdateId == state.LastUpdateId + 1
            ? SyncDecision.Apply
            : SyncDecision.Resync(string.Create(CultureInfo.InvariantCulture, $"u jump {state.LastUpdateId} -> {delta.LastUpdateId}"));
    }
}

/// <summary>Какое правило стакана и какой режим сделок у потока биржи. Единственное место выбора (EXCHANGE_ADAPTER_CONTRACT.md).</summary>
public static class ExchangeStreams
{
    public static IBookSyncRule BookRule(Venue venue, MarketType market, BookKind kind) => (venue, kind.Type) switch
    {
        (Venue.Binance, BookKindType.Diff) when market == MarketType.Spot => new BinanceSpotDiffRule(),
        (Venue.Binance, BookKindType.Diff) => new BinanceFuturesDiffRule(),
        (Venue.Bybit, BookKindType.Depth) => new BybitDepthRule(),
        (Venue.Bybit, BookKindType.Full) => new BybitFullRule(),
        _ => throw new NotSupportedException($"нет правила стакана для {venue} {market} {kind}"),
    };

    /// <summary>Binance: номер агрегата <c>a</c> (perp) или сделки <c>t</c> (spot) непрерывен; Bybit: сквозного номера нет.</summary>
    public static TradeSequenceMode TradeMode(Venue venue) => venue switch
    {
        Venue.Binance => TradeSequenceMode.Contiguous,
        Venue.Bybit => TradeSequenceMode.Unsequenced,
        _ => throw new NotSupportedException($"нет режима сделок для {venue}"),
    };
}
