using System.Globalization;
using System.Text.Json;
using QuantumBook.Exchanges.Json;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;

namespace QuantumBook.Exchanges.Bybit;

/// <summary>
/// Общая часть декодеров Bybit v5: <c>{"topic":"…","type":"snapshot|delta","ts":…,"data":…}</c>.
/// Служебные кадры без <c>topic</c> (ответ на подписку, pong) событий не дают — их разбирает транспорт.
/// </summary>
public abstract class BybitDecoder(InstrumentSpec spec, string topicPrefix) : JsonFrameDecoder(spec)
{
    protected string TopicPrefix { get; } = topicPrefix;

    protected sealed override void DecodeRoot(JsonElement root, in RawFrame frame, List<MarketEvent> output)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("topic", out var topicElement)) return;
        var topic = topicElement.GetString() ?? string.Empty;
        if (!topic.StartsWith(TopicPrefix, StringComparison.Ordinal) || !topic.EndsWith("." + Spec.Id.Symbol, StringComparison.Ordinal))
        {
            throw Fail($"тема «{topic}» не для этого декодера ({TopicPrefix}…{Spec.Id.Symbol})");
        }

        DecodeMessage(root, topic, frame, output);
    }

    protected abstract void DecodeMessage(JsonElement root, string topic, in RawFrame frame, List<MarketEvent> output);
}

/// <summary><c>publicTrade.{symbol}</c>: до 1 024 сделок в сообщении; <c>S</c> — сторона агрессора; <c>i</c> — строковый id; <c>seq</c> общий для пачки.</summary>
public sealed class BybitTradeDecoder(InstrumentSpec spec) : BybitDecoder(spec, "publicTrade.")
{
    protected override void DecodeMessage(JsonElement root, string topic, in RawFrame frame, List<MarketEvent> output)
    {
        var publish = MsToUs(Number(root, "ts"));
        var data = Field(root, "data");
        if (data.ValueKind != JsonValueKind.Array) throw Fail("«data» должно быть массивом");
        foreach (var t in data.EnumerateArray())
        {
            CheckSymbol(t, "s");
            var flags = EventFlags.None;
            if (Bool(t, "BT")) flags |= EventFlags.Block;
            if (Bool(t, "RPI")) flags |= EventFlags.Rpi;
            output.Add(new TradeEvent
            {
                Instrument = Spec.Id,
                SpecVersion = Spec.SpecVersion,
                Meta = Meta(frame, MsToUs(Number(t, "T")), publish, flags),
                TradeId = Text(t, "i"),
                VenueSeq = OptNumber(t, "seq"),
                Price = Price(t, "p"),
                Qty = Qty(t, "v"),
                Aggressor = Text(t, "S") switch { "Buy" => Aggressor.Buy, "Sell" => Aggressor.Sell, var s => throw Fail($"сторона «{s}»") },
                IsAggregate = false,
            });
        }
    }
}

/// <summary>
/// <c>orderbook.{N|full|rpi}.{symbol}</c>: <c>snapshot</c> заменяет книгу, <c>delta</c> — изменения (абсолютное
/// количество, 0 — удалить). <c>u = 1</c> — перезапуск сервиса биржи. Время события — <c>cts</c> (движок сопоставления).
/// </summary>
public sealed class BybitOrderbookDecoder(InstrumentSpec spec) : BybitDecoder(spec, "orderbook.")
{
    protected override void DecodeMessage(JsonElement root, string topic, in RawFrame frame, List<MarketEvent> output)
    {
        var kind = KindOf(topic, Spec.Id.Symbol);
        var type = Text(root, "type");
        var isSnapshot = type switch
        {
            "snapshot" => true,
            "delta" => false,
            _ => throw Fail($"тип сообщения «{type}»"),
        };
        var publish = MsToUs(Number(root, "ts"));
        var eventTime = OptNumber(root, "cts") is { } cts ? MsToUs(cts) : publish;
        var data = Field(root, "data");
        CheckSymbol(data, "s");
        var u = Number(data, "u");
        output.Add(new BookEvent
        {
            Instrument = Spec.Id,
            SpecVersion = Spec.SpecVersion,
            Meta = Meta(frame, eventTime, publish),
            IsSnapshot = isSnapshot,
            BookKind = kind,
            FirstUpdateId = u,
            LastUpdateId = u,
            CrossSeq = OptNumber(data, "seq"),
            IsReset = u == 1,
            DepthLimit = isSnapshot && kind.Type == BookKindType.Depth ? kind.Depth : null,
            Bids = Levels(data, "b"),
            Asks = Levels(data, "a"),
        });
    }

    internal static BookKind KindOf(string topic, string symbol)
    {
        var middle = topic["orderbook.".Length..^(symbol.Length + 1)];
        return middle switch
        {
            "full" => BookKind.Full,
            "rpi" => BookKind.Rpi,
            _ when int.TryParse(middle, NumberStyles.None, CultureInfo.InvariantCulture, out var depth) && depth > 0 => BookKind.DepthOf(depth),
            _ => throw new FrameParseException($"глубина «{middle}» в теме {topic}"),
        };
    }
}

/// <summary>
/// Снимок REST <c>GET /v5/market/orderbook</c>: <c>result {s, b, a, ts, u, seq, cts}</c>. Для <c>orderbook.full</c> —
/// до 10 000 уровней на сторону; для сверки <c>orderbook.1000</c> — тот же <c>u</c>, что в потоке.
/// </summary>
public sealed class BybitOrderbookSnapshotDecoder(InstrumentSpec spec, BookKind kind, int requestedLimit) : JsonFrameDecoder(spec)
{
    protected override void DecodeRoot(JsonElement root, in RawFrame frame, List<MarketEvent> output)
    {
        var code = Number(root, "retCode");
        if (code != 0) throw Fail($"retCode {code}: {(TryField(root, "retMsg", out var msg) ? msg.GetString() : string.Empty)}");
        var r = Field(root, "result");
        CheckSymbol(r, "s");
        var publish = MsToUs(Number(r, "ts"));
        var eventTime = OptNumber(r, "cts") is { } cts ? MsToUs(cts) : publish;
        var u = Number(r, "u");
        output.Add(new BookEvent
        {
            Instrument = Spec.Id,
            SpecVersion = Spec.SpecVersion,
            Meta = Meta(frame, eventTime, publish),
            IsSnapshot = true,
            BookKind = kind,
            FirstUpdateId = u,
            LastUpdateId = u,
            CrossSeq = OptNumber(r, "seq"),
            IsReset = false,
            DepthLimit = requestedLimit,
            Bids = Levels(r, "b"),
            Asks = Levels(r, "a"),
        });
    }
}

/// <summary>
/// <c>allLiquidation.{symbol}</c>: все ликвидации, цена банкротства. <c>S = Buy</c> — ликвидирован лонг
/// (EXCHANGE_CAPABILITY_MATRIX.md). Цена вне шага цены — ошибка разбора (не округляем).
/// </summary>
public sealed class BybitLiquidationDecoder(InstrumentSpec spec) : BybitDecoder(spec, "allLiquidation.")
{
    protected override void DecodeMessage(JsonElement root, string topic, in RawFrame frame, List<MarketEvent> output)
    {
        var publish = MsToUs(Number(root, "ts"));
        var data = Field(root, "data");
        if (data.ValueKind != JsonValueKind.Array) throw Fail("«data» должно быть массивом");
        foreach (var l in data.EnumerateArray())
        {
            CheckSymbol(l, "s");
            output.Add(new LiquidationEvent
            {
                Instrument = Spec.Id,
                SpecVersion = Spec.SpecVersion,
                Meta = Meta(frame, MsToUs(Number(l, "T")), publish),
                LiquidatedSide = Text(l, "S") switch { "Buy" => PositionSide.LongPosition, "Sell" => PositionSide.ShortPosition, var s => throw Fail($"сторона «{s}»") },
                Price = Price(l, "p"),
                Qty = Qty(l, "v"),
                PriceKind = LiquidationPriceKind.Bankruptcy,
                Completeness = LiquidationCompleteness.Full,
            });
        }
    }
}

/// <summary>
/// <c>tickers.{symbol}</c> (деривативы, 100 мс): <c>snapshot</c> или <c>delta</c> только с изменившимися полями.
/// Даёт funding (если в сообщении есть <c>fundingRate</c>) и OI (если есть <c>openInterest</c>).
/// Опорные цены без ставки отдельным событием пока не выдаются (TECHNICAL_DEBT TD12).
/// </summary>
public sealed class BybitTickerDecoder(InstrumentSpec spec) : BybitDecoder(spec, "tickers.")
{
    protected override void DecodeMessage(JsonElement root, string topic, in RawFrame frame, List<MarketEvent> output)
    {
        var time = MsToUs(Number(root, "ts"));
        var data = Field(root, "data");
        CheckSymbol(data, "symbol");
        if (OptDec(data, "fundingRate") is { } rate)
        {
            output.Add(new FundingEvent
            {
                Instrument = Spec.Id,
                SpecVersion = Spec.SpecVersion,
                Meta = Meta(frame, time, time),
                Rate = rate,
                NextFundingTimeUs = OptNumber(data, "nextFundingTime") is { } next and > 0 ? MsToUs(next) : null,
                IntervalHours = OptNumber(data, "fundingIntervalHour") is { } hours ? (int)hours : Spec.FundingIntervalHours,
                Predicted = true,
                MarkPrice = OptDec(data, "markPrice"),
                IndexPrice = OptDec(data, "indexPrice"),
            });
        }

        if (OptDec(data, "openInterest") is { } oi)
        {
            output.Add(new OpenInterestEvent
            {
                Instrument = Spec.Id,
                SpecVersion = Spec.SpecVersion,
                Meta = Meta(frame, time, time),
                OpenInterest = oi,
                OpenInterestValue = OptDec(data, "openInterestValue"),
                Granularity = OpenInterestGranularity.Tick,
            });
        }
    }
}
