using System.Globalization;
using System.Text.Json;
using QuantumBook.Exchanges.Json;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;

namespace QuantumBook.Exchanges.Binance;

/// <summary>В чём Binance присылает время: фьючерсы — миллисекунды; spot — миллисекунды или микросекунды (<c>timeUnit=MICROSECOND</c>).</summary>
public enum BinanceTimeUnit
{
    Milliseconds = 1,
    Microseconds,
}

/// <summary>Общая часть декодеров Binance: обёртка комбинированного потока <c>{"stream":…,"data":{…}}</c> и единицы времени.</summary>
public abstract class BinanceDecoder(InstrumentSpec spec, BinanceTimeUnit timeUnit) : JsonFrameDecoder(spec)
{
    public BinanceTimeUnit TimeUnit { get; } = timeUnit;

    protected long TimeUs(long value) => TimeUnit == BinanceTimeUnit.Microseconds ? value : MsToUs(value);

    protected sealed override void DecodeRoot(JsonElement root, in RawFrame frame, List<MarketEvent> output)
    {
        var payload = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) && root.TryGetProperty("stream", out _)
            ? data
            : root;
        DecodePayload(payload, frame, output);
    }

    protected abstract void DecodePayload(JsonElement p, in RawFrame frame, List<MarketEvent> output);

    protected static void ExpectEvent(JsonElement payload, string eventType)
    {
        var e = Text(payload, "e");
        if (e != eventType) throw Fail($"событие «{e}», ожидается «{eventType}»");
    }
}

/// <summary>
/// <c>@aggTrade</c> (USDⓈ-M, COIN-M, spot): канонический поток сделок Binance perp (ADR-0013).
/// <c>m = true</c> — покупатель мейкер, значит агрессор — продавец. Непрерывность — по номеру агрегата <c>a</c>.
/// </summary>
public sealed class BinanceAggTradeDecoder(InstrumentSpec spec, BinanceTimeUnit timeUnit = BinanceTimeUnit.Milliseconds) : BinanceDecoder(spec, timeUnit)
{
    protected override void DecodePayload(JsonElement p, in RawFrame frame, List<MarketEvent> output)
    {
        ExpectEvent(p, "aggTrade");
        CheckSymbol(p, "s");
        var id = Number(p, "a");
        output.Add(new TradeEvent
        {
            Instrument = Spec.Id,
            SpecVersion = Spec.SpecVersion,
            Meta = Meta(frame, TimeUs(Number(p, "T")), TimeUs(Number(p, "E"))),
            TradeId = id.ToString(CultureInfo.InvariantCulture),
            VenueSeq = id,
            Price = Price(p, "p"),
            Qty = Qty(p, "q"),
            Aggressor = Bool(p, "m") ? Aggressor.Sell : Aggressor.Buy,
            IsAggregate = true,
            FirstTradeId = OptNumber(p, "f"),
            LastTradeId = OptNumber(p, "l"),
            NormalQty = OptQty(p, "nq"),
        });
    }
}

/// <summary>Spot <c>@trade</c>: отдельные сделки с номером <c>t</c>.</summary>
public sealed class BinanceTradeDecoder(InstrumentSpec spec, BinanceTimeUnit timeUnit = BinanceTimeUnit.Milliseconds) : BinanceDecoder(spec, timeUnit)
{
    protected override void DecodePayload(JsonElement p, in RawFrame frame, List<MarketEvent> output)
    {
        ExpectEvent(p, "trade");
        CheckSymbol(p, "s");
        var id = Number(p, "t");
        output.Add(new TradeEvent
        {
            Instrument = Spec.Id,
            SpecVersion = Spec.SpecVersion,
            Meta = Meta(frame, TimeUs(Number(p, "T")), TimeUs(Number(p, "E"))),
            TradeId = id.ToString(CultureInfo.InvariantCulture),
            VenueSeq = id,
            Price = Price(p, "p"),
            Qty = Qty(p, "q"),
            Aggressor = Bool(p, "m") ? Aggressor.Sell : Aggressor.Buy,
            IsAggregate = false,
        });
    }
}

/// <summary>
/// <c>@depth</c> — изменения стакана. Фьючерсы: <c>T</c> (время биржи), <c>E</c>, <c>U</c>, <c>u</c>, <c>pu</c>.
/// Spot: только <c>E</c> — он идёт и во время события, и во время отправки.
/// </summary>
public sealed class BinanceDepthDecoder(InstrumentSpec spec, BinanceTimeUnit timeUnit = BinanceTimeUnit.Milliseconds) : BinanceDecoder(spec, timeUnit)
{
    protected override void DecodePayload(JsonElement p, in RawFrame frame, List<MarketEvent> output)
    {
        ExpectEvent(p, "depthUpdate");
        CheckSymbol(p, "s");
        var publish = TimeUs(Number(p, "E"));
        var eventTime = OptNumber(p, "T") is { } t ? TimeUs(t) : publish;
        output.Add(new BookEvent
        {
            Instrument = Spec.Id,
            SpecVersion = Spec.SpecVersion,
            Meta = Meta(frame, eventTime, publish),
            IsSnapshot = false,
            BookKind = BookKind.Diff,
            FirstUpdateId = Number(p, "U"),
            LastUpdateId = Number(p, "u"),
            PrevUpdateId = OptNumber(p, "pu"),
            Bids = Levels(p, "b"),
            Asks = Levels(p, "a"),
        });
    }
}

/// <summary>
/// Снимок REST <c>GET /fapi/v1/depth</c>, <c>/dapi/v1/depth</c>, <c>/api/v3/depth</c>. У spot в ответе нет времени
/// биржи: тогда время события = время получения, и это видно по отсутствию <c>publishTimeUs</c>.
/// </summary>
public sealed class BinanceDepthSnapshotDecoder(InstrumentSpec spec, int requestedLimit, BinanceTimeUnit timeUnit = BinanceTimeUnit.Milliseconds) : BinanceDecoder(spec, timeUnit)
{
    protected override void DecodePayload(JsonElement p, in RawFrame frame, List<MarketEvent> output)
    {
        var id = Number(p, "lastUpdateId");
        var publish = OptNumber(p, "E") is { } e ? TimeUs(e) : (long?)null;
        var eventTime = OptNumber(p, "T") is { } t ? TimeUs(t) : publish ?? frame.RecvTimeUs;
        output.Add(new BookEvent
        {
            Instrument = Spec.Id,
            SpecVersion = Spec.SpecVersion,
            Meta = Meta(frame, eventTime, publish),
            IsSnapshot = true,
            BookKind = BookKind.Diff,
            FirstUpdateId = id,
            LastUpdateId = id,
            DepthLimit = requestedLimit,
            Bids = Levels(p, "bids"),
            Asks = Levels(p, "asks"),
        });
    }
}

/// <summary><c>@markPrice</c> (фьючерсы): ставка <c>r</c>, время следующего расчёта <c>T</c>, mark <c>p</c>, index <c>i</c>.</summary>
public sealed class BinanceMarkPriceDecoder(InstrumentSpec spec) : BinanceDecoder(spec, BinanceTimeUnit.Milliseconds)
{
    protected override void DecodePayload(JsonElement p, in RawFrame frame, List<MarketEvent> output)
    {
        ExpectEvent(p, "markPriceUpdate");
        CheckSymbol(p, "s");
        var rate = OptDec(p, "r");
        if (rate is null) return; // у срочных контрактов ставки нет
        var time = TimeUs(Number(p, "E"));
        output.Add(new FundingEvent
        {
            Instrument = Spec.Id,
            SpecVersion = Spec.SpecVersion,
            Meta = Meta(frame, time, time),
            Rate = rate.Value,
            NextFundingTimeUs = OptNumber(p, "T") is { } next and > 0 ? TimeUs(next) : null,
            IntervalHours = Spec.FundingIntervalHours,
            Predicted = true,
            MarkPrice = OptDec(p, "p"),
            IndexPrice = OptDec(p, "i"),
        });
    }
}

/// <summary>
/// <c>@forceOrder</c>: заявка ликвидации. <c>SELL</c> закрывает лонг. Поток выборочный (не больше одного события в
/// секунду на символ), поэтому <see cref="LiquidationCompleteness.Sampled"/> и флаг <c>incomplete</c>.
/// Цена — средняя исполнения <c>ap</c>; если её нет или она не ложится на шаг цены — цена заявки <c>p</c>.
/// </summary>
public sealed class BinanceForceOrderDecoder(InstrumentSpec spec) : BinanceDecoder(spec, BinanceTimeUnit.Milliseconds)
{
    protected override void DecodePayload(JsonElement p, in RawFrame frame, List<MarketEvent> output)
    {
        ExpectEvent(p, "forceOrder");
        var o = Field(p, "o");
        CheckSymbol(o, "s");
        var side = Text(o, "S") switch
        {
            "SELL" => PositionSide.LongPosition,
            "BUY" => PositionSide.ShortPosition,
            var s => throw Fail($"сторона «{s}»"),
        };
        var filled = OptQty(o, "z") ?? 0;
        var qty = filled > 0 ? filled : Qty(o, "q");
        long price;
        LiquidationPriceKind kind;
        if (TryField(o, "ap", out var ap) && TryFixedOf(ap, Spec.PriceDecimals, out var avg, out _) && avg > 0)
        {
            price = avg;
            kind = LiquidationPriceKind.Average;
        }
        else
        {
            price = Price(o, "p");
            kind = LiquidationPriceKind.Order;
        }

        output.Add(new LiquidationEvent
        {
            Instrument = Spec.Id,
            SpecVersion = Spec.SpecVersion,
            Meta = Meta(frame, TimeUs(Number(o, "T")), TimeUs(Number(p, "E")), EventFlags.Incomplete),
            LiquidatedSide = side,
            Price = price,
            Qty = qty,
            PriceKind = kind,
            Completeness = LiquidationCompleteness.Sampled,
        });
    }
}
