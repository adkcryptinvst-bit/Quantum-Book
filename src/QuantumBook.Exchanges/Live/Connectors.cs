using System.Globalization;
using System.Text.Json;
using QuantumBook.Exchanges.Binance;
using QuantumBook.Exchanges.Bybit;
using QuantumBook.Exchanges.Rest;
using QuantumBook.Exchanges.Transport;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;

namespace QuantumBook.Exchanges.Live;

/// <summary>
/// Binance USDⓈ-M perpetual (EXCHANGE_CAPABILITY_MATRIX.md §2.1). С 2026-04-23 потоки разнесены по путям:
/// стакан — <c>/public</c>, сделки, mark price и ликвидации — <c>/market</c>. Соединение живёт 24 ч: меняем его
/// заранее с перекрытием. Снимок стакана — <c>/fapi/v1/depth?limit=1000</c>, догрузка — <c>/fapi/v1/aggTrades?fromId</c>.
/// </summary>
public sealed class BinancePerpConnector : VenueConnector
{
    public const string WsBase = "wss://fstream.binance.com";
    public const string RestBase = "https://fapi.binance.com";

    private readonly Dictionary<string, StreamKey> _byWireName = new(StringComparer.Ordinal);
    private readonly string _symbol;

    public BinancePerpConnector(InstrumentSpec spec, LiveContext context)
        : base(spec, context)
    {
        if (spec.Id.Venue != Venue.Binance || spec.Id.Market != MarketType.LinearPerp) throw new ArgumentException("нужен Binance USDⓈ-M perpetual", nameof(spec));
        _symbol = spec.Id.Symbol;
        Streams = Feeds(spec);
        foreach (var s in Streams) _byWireName.Add(s.WireName, s.Binding.Key);

        Endpoints =
        [
            new WsEndpoint
            {
                Name = "public",
                Uri = new Uri($"{WsBase}/public/stream?streams={string.Join('/', Streams.Where(s => s.Endpoint == "public").Select(s => s.WireName))}"),
                RotateAfter = TimeSpan.FromHours(23) + TimeSpan.FromMinutes(40),
                SilenceTimeout = TimeSpan.FromSeconds(30),
            },
            new WsEndpoint
            {
                Name = "market",
                Uri = new Uri($"{WsBase}/market/stream?streams={string.Join('/', Streams.Where(s => s.Endpoint == "market").Select(s => s.WireName))}"),
                RotateAfter = TimeSpan.FromHours(23) + TimeSpan.FromMinutes(45),
                SilenceTimeout = TimeSpan.FromSeconds(30),
            },
        ];
    }


    /// <summary>Потоки Binance perp с их декодерами (живой режим, повтор журнала, эталоны — одни и те же).</summary>
    public static IReadOnlyList<VenueFeed> Feeds(InstrumentSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var lower = spec.Id.Symbol.ToLowerInvariant();
        var book = new StreamKey(spec.Id, "book", "diff");
        var trades = new StreamKey(spec.Id, "trade", "agg");
        var mark = new StreamKey(spec.Id, "funding", "mark");
        var liquidations = new StreamKey(spec.Id, "liquidation", "force");
        return
        [
            new VenueFeed(new StreamBinding
            {
                Key = book,
                Role = StreamRole.Book,
                Decoder = new BinanceDepthDecoder(spec),
                RestDecoder = new BinanceDepthSnapshotDecoder(spec, 1000),
                BookRule = ExchangeStreams.BookRule(Venue.Binance, MarketType.LinearPerp, BookKind.Diff),
            }, lower + "@depth@100ms", "public"),
            new VenueFeed(new StreamBinding
            {
                Key = trades,
                Role = StreamRole.Trades,
                Decoder = new BinanceAggTradeDecoder(spec),
                RestDecoder = new BinanceAggTradesRestDecoder(spec),
                TradeMode = ExchangeStreams.TradeMode(Venue.Binance),
            }, lower + "@aggTrade", "market"),
            new VenueFeed(new StreamBinding
            {
                Key = mark,
                Role = StreamRole.Ticker,
                Decoder = new BinanceMarkPriceDecoder(spec),
                StaleAfterUs = 10_000_000,
            }, lower + "@markPrice@1s", "market"),
            new VenueFeed(new StreamBinding
            {
                Key = liquidations,
                Role = StreamRole.Liquidations,
                Decoder = new BinanceForceOrderDecoder(spec),
                StaleAfterUs = long.MaxValue / 4, // ликвидаций может не быть часами — это не обрыв
            }, lower + "@forceOrder", "market"),
        ];
    }

    public override Venue Venue => Venue.Binance;

    public override IReadOnlyList<VenueFeed> Streams { get; }

    protected override IReadOnlyList<WsEndpoint> Endpoints { get; }

    protected override string RestHost => new Uri(RestBase).Host;

    protected override Uri ServerTimeUri => new($"{RestBase}/fapi/v1/time");

    public static Uri InstrumentsUri => new($"{RestBase}/fapi/v1/exchangeInfo");

    protected override long ParseServerTimeUs(ReadOnlyMemory<byte> body) => ServerTime.ParseBinance(body);

    protected override StreamKey? Route(WsEndpoint endpoint, ReadOnlySpan<byte> message)
        => TopLevelString(message, "stream"u8) is { } name && _byWireName.TryGetValue(name, out var key) ? key : null;

    protected override Uri SnapshotUri(StreamKey stream) => new($"{RestBase}/fapi/v1/depth?symbol={_symbol}&limit=1000");

    protected override Uri? BackfillUri(StreamKey stream, long fromSeq)
        => new(string.Create(CultureInfo.InvariantCulture, $"{RestBase}/fapi/v1/aggTrades?symbol={_symbol}&fromId={fromSeq}&limit=1000"));
}

/// <summary>
/// Bybit v5 linear perpetual: одно соединение <c>/v5/public/linear</c>, подписка по теме, пинг <c>{"op":"ping"}</c>
/// раз в 20 с. Стакан — <c>orderbook.full</c> (только изменения, строго <c>u+1</c>) со снимком REST
/// <c>/v5/market/full_orderbook</c> (до 10 000 уровней); после обрыва сделок — проверка <c>/v5/market/recent-trade</c>.
/// </summary>
public sealed class BybitLinearConnector : VenueConnector
{
    public const string WsUrl = "wss://stream.bybit.com/v5/public/linear";
    public const string RestBase = "https://api.bybit.com";
    public const int FullBookSnapshotLevels = 10_000;

    private readonly Dictionary<string, StreamKey> _byTopic = new(StringComparer.Ordinal);
    private readonly string _symbol;

    public BybitLinearConnector(InstrumentSpec spec, LiveContext context)
        : base(spec, context)
    {
        if (spec.Id.Venue != Venue.Bybit || spec.Id.Market != MarketType.LinearPerp) throw new ArgumentException("нужен Bybit linear perpetual", nameof(spec));
        _symbol = spec.Id.Symbol;
        Streams = Feeds(spec);
        foreach (var s in Streams) _byTopic.Add(s.WireName, s.Binding.Key);

        Endpoints =
        [
            new WsEndpoint
            {
                Name = "linear",
                Uri = new Uri(WsUrl),
                SubscribeMessages = [.. Streams.Select(s => $"{{\"req_id\":\"{s.WireName}\",\"op\":\"subscribe\",\"args\":[\"{s.WireName}\"]}}")],
                PingMessage = "{\"req_id\":\"ping\",\"op\":\"ping\"}",
                PingInterval = TimeSpan.FromSeconds(20),
                SilenceTimeout = TimeSpan.FromSeconds(30),
            },
        ];
    }


    /// <summary>Потоки Bybit linear с их декодерами (живой режим, повтор журнала, эталоны — одни и те же).</summary>
    public static IReadOnlyList<VenueFeed> Feeds(InstrumentSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var symbol = spec.Id.Symbol;
        return
        [
            new VenueFeed(new StreamBinding
            {
                Key = new StreamKey(spec.Id, "book", "full"),
                Role = StreamRole.Book,
                Decoder = new BybitOrderbookDecoder(spec),
                RestDecoder = new BybitOrderbookSnapshotDecoder(spec, BookKind.Full, FullBookSnapshotLevels),
                BookRule = ExchangeStreams.BookRule(Venue.Bybit, MarketType.LinearPerp, BookKind.Full),
            }, "orderbook.full." + symbol, "linear"),
            new VenueFeed(new StreamBinding
            {
                Key = new StreamKey(spec.Id, "trade", "public"),
                Role = StreamRole.Trades,
                Decoder = new BybitTradeDecoder(spec),
                RestDecoder = new BybitRecentTradesDecoder(spec),
                TradeMode = ExchangeStreams.TradeMode(Venue.Bybit),
            }, "publicTrade." + symbol, "linear"),
            new VenueFeed(new StreamBinding
            {
                Key = new StreamKey(spec.Id, "ticker", "main"),
                Role = StreamRole.Ticker,
                Decoder = new BybitTickerDecoder(spec),
            }, "tickers." + symbol, "linear"),
            new VenueFeed(new StreamBinding
            {
                Key = new StreamKey(spec.Id, "liquidation", "all"),
                Role = StreamRole.Liquidations,
                Decoder = new BybitLiquidationDecoder(spec),
                StaleAfterUs = long.MaxValue / 4,
            }, "allLiquidation." + symbol, "linear"),
        ];
    }

    public override Venue Venue => Venue.Bybit;

    public override IReadOnlyList<VenueFeed> Streams { get; }

    protected override IReadOnlyList<WsEndpoint> Endpoints { get; }

    protected override string RestHost => new Uri(RestBase).Host;

    protected override Uri ServerTimeUri => new($"{RestBase}/v5/market/time");

    public static Uri InstrumentsUri(string symbol) => new($"{RestBase}/v5/market/instruments-info?category=linear&symbol={symbol}");

    protected override long ParseServerTimeUs(ReadOnlyMemory<byte> body) => ServerTime.ParseBybit(body);

    protected override StreamKey? Route(WsEndpoint endpoint, ReadOnlySpan<byte> message)
        => TopLevelString(message, "topic"u8) is { } topic && _byTopic.TryGetValue(topic, out var key) ? key : null;

    /// <summary>Ответ на подписку: при <c>success = false</c> поток помечается обрывом с причиной биржи.</summary>
    protected override void OnControlMessage(WsEndpoint endpoint, ReadOnlySpan<byte> message)
    {
        try
        {
            using var doc = JsonDocument.Parse(message.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (!root.TryGetProperty("op", out var op) || op.GetString() != "subscribe") return;
            if (root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
            {
                var reqId = root.TryGetProperty("req_id", out var r) ? r.GetString() : null;
                var reason = "subscribe failed: " + (root.TryGetProperty("ret_msg", out var m) ? m.GetString() : "unknown");
                if (reqId is not null && _byTopic.TryGetValue(reqId, out var stream)) ReportStreamDown(stream, reason);
            }
        }
        catch (JsonException)
        {
        }
    }

    protected override Uri SnapshotUri(StreamKey stream) => new($"{RestBase}/v5/market/full_orderbook?category=linear&symbol={_symbol}");

    protected override Uri? RecentTradesUri(StreamKey stream) => new($"{RestBase}/v5/market/recent-trade?category=linear&symbol={_symbol}&limit=1000");
}

/// <summary>Потоки инструмента по бирже — для повтора журнала, эталонов и отчётов без живого соединения.</summary>
public static class LiveFeeds
{
    public static IReadOnlyList<VenueFeed> For(InstrumentSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return spec.Id switch
        {
            { Venue: Venue.Binance, Market: MarketType.LinearPerp } => BinancePerpConnector.Feeds(spec),
            { Venue: Venue.Bybit, Market: MarketType.LinearPerp } => BybitLinearConnector.Feeds(spec),
            _ => throw new NotSupportedException($"{spec.Id}: потоки не описаны"),
        };
    }
}
