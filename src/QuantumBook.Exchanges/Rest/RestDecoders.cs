using System.Globalization;
using System.Text.Json;
using QuantumBook.Exchanges.Json;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;

namespace QuantumBook.Exchanges.Rest;

/// <summary>
/// Ответ <c>GET /fapi/v1/aggTrades?fromId=…</c> (Binance USDⓈ-M): массив агрегатов тех же полей, что и поток
/// <c>@aggTrade</c>, без <c>e</c>, <c>E</c>, <c>s</c>. Догрузка — флаг <c>backfill</c>; работает только 48 ч назад.
/// </summary>
public sealed class BinanceAggTradesRestDecoder(InstrumentSpec spec) : JsonFrameDecoder(spec)
{
    protected override void DecodeRoot(JsonElement root, in RawFrame frame, List<MarketEvent> output)
    {
        if (root.ValueKind != JsonValueKind.Array) throw Fail(ErrorOf(root) ?? "ответ должен быть массивом");
        foreach (var p in root.EnumerateArray())
        {
            var id = Number(p, "a");
            output.Add(new TradeEvent
            {
                Instrument = Spec.Id,
                SpecVersion = Spec.SpecVersion,
                Meta = Meta(frame, MsToUs(Number(p, "T")), null, EventFlags.Backfill),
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

    /// <summary>Ошибка Binance: <c>{"code":-1121,"msg":"Invalid symbol."}</c>.</summary>
    internal static string? ErrorOf(JsonElement root)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty("code", out var code)
            ? $"code {code.GetRawText()}: {(root.TryGetProperty("msg", out var msg) ? msg.GetString() : string.Empty)}"
            : null;
}

/// <summary>
/// Ответ <c>GET /v5/market/recent-trade</c> (Bybit): последние до 1 000 сделок, новые первыми; числа строками.
/// Идёт в проверку перекрытия после обрыва (<c>TradeFeed.ApplyRecent</c>), флаг <c>backfill</c>.
/// </summary>
public sealed class BybitRecentTradesDecoder(InstrumentSpec spec) : JsonFrameDecoder(spec)
{
    protected override void DecodeRoot(JsonElement root, in RawFrame frame, List<MarketEvent> output)
    {
        var code = Number(root, "retCode");
        if (code != 0) throw Fail($"retCode {code}: {(TryField(root, "retMsg", out var msg) ? msg.GetString() : string.Empty)}");
        var list = Field(Field(root, "result"), "list");
        if (list.ValueKind != JsonValueKind.Array) throw Fail("«list» должно быть массивом");
        foreach (var t in list.EnumerateArray())
        {
            CheckSymbol(t, "symbol");
            var flags = EventFlags.Backfill;
            if (Bool(t, "isBlockTrade")) flags |= EventFlags.Block;
            if (Bool(t, "isRPITrade")) flags |= EventFlags.Rpi;
            output.Add(new TradeEvent
            {
                Instrument = Spec.Id,
                SpecVersion = Spec.SpecVersion,
                Meta = Meta(frame, MsToUs(Number(t, "time")), null, flags),
                TradeId = Text(t, "execId"),
                VenueSeq = OptNumber(t, "seq"),
                Price = Price(t, "price"),
                Qty = Qty(t, "size"),
                Aggressor = Text(t, "side") switch { "Buy" => Aggressor.Buy, "Sell" => Aggressor.Sell, var s => throw Fail($"сторона «{s}»") },
                IsAggregate = false,
            });
        }
    }
}
