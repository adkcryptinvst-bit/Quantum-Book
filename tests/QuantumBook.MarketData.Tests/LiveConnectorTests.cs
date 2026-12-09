using System.Net;
using System.Text;
using QuantumBook.Exchanges.Live;
using QuantumBook.Exchanges.Rest;
using QuantumBook.Exchanges.Transport;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;

namespace QuantumBook.MarketData.Tests;

/// <summary>
/// Живые коннекторы без сети (EXCHANGE_ADAPTER_CONTRACT.md §2, FAILURE_RECOVERY.md №1, №2): подписки, маршрутизация
/// кадров, снимок стакана по запросу актора, журнал, обрыв и переподключение, плановая замена соединения, лимиты REST,
/// спецификация с биржи и из кэша.
/// </summary>
public sealed class LiveConnectorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "qb-live-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private const string BinanceExchangeInfo = """
        {"timezone":"UTC","serverTime":1796169600000,"symbols":[
          {"symbol":"ETHUSDT","status":"TRADING","contractType":"PERPETUAL","baseAsset":"ETH","quoteAsset":"USDT","marginAsset":"USDT","filters":[{"filterType":"PRICE_FILTER","tickSize":"0.01"},{"filterType":"LOT_SIZE","stepSize":"0.001","minQty":"0.001"}]},
          {"symbol":"BTCUSDT","status":"TRADING","contractType":"PERPETUAL","baseAsset":"BTC","quoteAsset":"USDT","marginAsset":"USDT","filters":[{"filterType":"PRICE_FILTER","minPrice":"261.10","maxPrice":"809484","tickSize":"0.10"},{"filterType":"LOT_SIZE","stepSize":"0.001","minQty":"0.001","maxQty":"1000"}]}]}
        """;

    private const string BybitInstruments = """
        {"retCode":0,"retMsg":"OK","result":{"category":"linear","list":[{"symbol":"BTCUSDT","contractType":"LinearPerpetual","status":"Trading","baseCoin":"BTC","quoteCoin":"USDT","settleCoin":"USDT","priceFilter":{"minPrice":"0.10","maxPrice":"1999999.80","tickSize":"0.10"},"lotSizeFilter":{"maxOrderQty":"1190.000","minOrderQty":"0.001","qtyStep":"0.001"},"fundingInterval":480}]},"retExtInfo":{},"time":1796169600000}
        """;

    private static (LiveContext Context, FakeSockets Sockets, FakeRest Http, MemoryJournal Journal) Context()
    {
        var sockets = new FakeSockets();
        var rest = new FakeRest();
        var journal = new MemoryJournal();
        var context = new LiveContext { Clock = new RecvClock(), Sequence = new RecvSequence(), Sockets = sockets, Rest = rest, Journal = journal };
        return (context, sockets, rest, journal);
    }

    [Fact]
    public async Task Binance_вживую_стакан_со_снимком_сделки_журнал_обрыв_и_переподключение()
    {
        var (context, sockets, rest, journal) = Context();
        rest.On("/fapi/v1/exchangeInfo", BinanceExchangeInfo);
        rest.On("/fapi/v1/time", """{"serverTime":1796169600000}""");
        rest.On("/fapi/v1/depth", """{"lastUpdateId":105,"E":1796169601150,"T":1796169601150,"bids":[["59999.9","1.000"]],"asks":[["60000.2","3.000"]]}""");
        var id = new InstrumentId(Venue.Binance, MarketType.LinearPerp, "BTCUSDT");
        var options = new MarketSessionOptions { DataRoot = _root };

        await using var session = await VenueSession.StartAsync(id, context, options, cancel: TestContext.Current.CancellationToken);
        Assert.Equal("биржа", session.SpecSource);
        Assert.Equal(Specs.BinancePerp.TickUnits, session.Spec.TickUnits);
        Assert.True(File.Exists(InstrumentLoader.CachePath(_root, id)));

        var bookSocket = await sockets.WaitConnectedAsync("/public/stream?streams=btcusdt@depth@100ms");
        var marketSocket = await sockets.WaitConnectedAsync("/market/stream?streams=btcusdt@aggTrade/btcusdt@markPrice@1s/btcusdt@forceOrder");
        bookSocket.Push("""{"stream":"btcusdt@depth@100ms","data":{"e":"depthUpdate","E":1796169601100,"T":1796169601100,"s":"BTCUSDT","U":101,"u":110,"pu":100,"b":[["60000.0","1.000"]],"a":[]}}""");
        marketSocket.Push("""{"stream":"btcusdt@aggTrade","data":{"e":"aggTrade","E":1796169601200,"a":5000,"s":"BTCUSDT","p":"60000.1","q":"0.250","f":1,"l":2,"T":1796169601199,"m":false}}""");

        var book = new StreamKey(id, "book", "diff");
        var trades = new StreamKey(id, "trade", "agg");
        await Eventually.True(() => session.Latest?.Streams.Single(s => s.Stream == book).State == StreamState.Normal, "стакан в норме после снимка");
        await Eventually.True(() => session.Latest?.Tape.Length == 1, "сделка в ленте");
        Assert.Contains(rest.Requests, u => u.AbsolutePath == "/fapi/v1/depth" && u.Query.Contains("limit=1000", StringComparison.Ordinal));
        Assert.Contains(journal.Frames, f => f.Source == EventSource.Rest && f.Stream == book);
        Assert.Contains(journal.Frames, f => f.Source == EventSource.Ws && f.Stream == trades);
        Assert.Contains(journal.Controls, c => c.Kind == ActorInputKind.StreamUp && c.Stream == trades);

        marketSocket.CloseFromServer("1008 test");
        await Eventually.True(() => journal.Controls.Any(c => c.Kind == ActorInputKind.StreamDown && c.Stream == trades && c.Reason!.Contains("closed by exchange", StringComparison.Ordinal)), "обрыв сделок записан");
        await Eventually.True(() => sockets.Created.Count(s => s.Uri!.ToString().Contains("/market/", StringComparison.Ordinal) && s.WasOpened) == 2, "переподключение", 5000);
        await Eventually.True(() => journal.Controls.Count(c => c.Kind == ActorInputKind.StreamUp && c.Stream == trades) == 2, "поток снова на связи");
        Assert.Equal(StreamState.Normal, session.Latest!.Streams.Single(s => s.Stream == book).State); // стакан — другое соединение, не затронут
        Assert.Contains("подключено", session.Status.Connections.Single(c => c.Name == "market").Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bybit_подписка_по_темам_и_отказ_подписки_виден_как_обрыв()
    {
        var (context, sockets, rest, _) = Context();
        rest.On("/v5/market/instruments-info", BybitInstruments);
        rest.On("/v5/market/time", """{"retCode":0,"retMsg":"OK","result":{"timeSecond":"1796169600","timeNano":"1796169600123456789"},"time":1796169600123}""");
        var id = new InstrumentId(Venue.Bybit, MarketType.LinearPerp, "BTCUSDT");
        await using var session = await VenueSession.StartAsync(id, context, new MarketSessionOptions { DataRoot = _root }, cancel: TestContext.Current.CancellationToken);
        Assert.Equal(8, session.Spec.FundingIntervalHours);

        var socket = await sockets.WaitConnectedAsync("wss://stream.bybit.com/v5/public/linear");
        await Eventually.True(() => socket.Sent.Count >= 4, "подписки отправлены");
        Assert.Equal(
            ["orderbook.full.BTCUSDT", "publicTrade.BTCUSDT", "tickers.BTCUSDT", "allLiquidation.BTCUSDT"],
            socket.Sent.Take(4).Select(m => System.Text.Json.JsonDocument.Parse(m).RootElement.GetProperty("args")[0].GetString()));

        socket.Push("""{"success":false,"ret_msg":"error:handler not found","conn_id":"x","req_id":"allLiquidation.BTCUSDT","op":"subscribe"}""");
        var liquidations = new StreamKey(id, "liquidation", "all");
        await Eventually.True(() => session.Latest?.Streams.Single(s => s.Stream == liquidations) is { State: StreamState.Disconnected } h && h.Reason!.Contains("subscribe failed", StringComparison.Ordinal), "отказ подписки виден");
        await Eventually.True(() => session.Status.ClockOffsetMs is not null, "замер часов");
    }

    [Fact]
    public async Task Нет_связи_с_биржей_спецификация_из_кэша()
    {
        var (context, _, rest, _) = Context();
        var id = Specs.BinancePerp.Id;
        InstrumentLoader.WriteCache(_root, Specs.BinancePerp);
        rest.On("/fapi/v1/exchangeInfo", "", status: 503);
        var messages = new List<string>();
        var (spec, source) = await InstrumentLoader.LoadAsync(id, context, new MarketSessionOptions { DataRoot = _root }, messages.Add, TestContext.Current.CancellationToken);
        Assert.Equal("кэш", source);
        Assert.Equal(Specs.BinancePerp, spec);
        Assert.Contains(messages, m => m.Contains("взята спецификация из кэша", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Смена_шага_цены_на_бирже_даёт_новую_версию_спецификации()
    {
        var (context, _, rest, _) = Context();
        var id = Specs.BinancePerp.Id;
        InstrumentLoader.WriteCache(_root, Specs.BinancePerp);
        rest.On("/fapi/v1/exchangeInfo", BinanceExchangeInfo.Replace("\"tickSize\":\"0.10\"", "\"tickSize\":\"0.01\"", StringComparison.Ordinal));
        var (spec, source) = await InstrumentLoader.LoadAsync(id, context, new MarketSessionOptions { DataRoot = _root }, null, TestContext.Current.CancellationToken);
        Assert.Equal(2, spec.SpecVersion);
        Assert.Equal(2, spec.PriceDecimals);
        Assert.Contains("новая версия 2", source, StringComparison.Ordinal);
        Assert.Equal(spec, InstrumentLoader.ReadCache(_root, id));

        rest.On("/fapi/v1/exchangeInfo", BinanceExchangeInfo.Replace("\"tickSize\":\"0.10\"", "\"tickSize\":\"0.01\"", StringComparison.Ordinal));
        var (again, _) = await InstrumentLoader.LoadAsync(id, context, new MarketSessionOptions { DataRoot = _root }, null, TestContext.Current.CancellationToken);
        Assert.Equal(2, again.SpecVersion); // шаг тот же — версия не растёт
    }

    [Fact]
    public async Task Плановая_замена_соединения_с_перекрытием_без_обрыва_потоков()
    {
        var sockets = new FakeSockets();
        var listener = new RecordingListener();
        var endpoint = new WsEndpoint { Name = "test", Uri = new Uri("wss://example.test/stream"), RotateAfter = TimeSpan.FromMilliseconds(300) };
        var connection = new WsConnection(endpoint, sockets, new RecvClock(), new RecvSequence(), listener);
        using var stop = new CancellationTokenSource();
        var run = Task.Run(() => connection.RunAsync(stop.Token), TestContext.Current.CancellationToken);

        var first = await sockets.WaitConnectedAsync("example.test");
        first.Push("""{"n":1}""");
        await Eventually.True(() => sockets.Created.Count(s => s.WasOpened) == 2, "второе соединение поднято заранее");
        Assert.True(first.IsOpen); // старое живо, пока новое не получило данных
        var second = sockets.Created.Last(s => s.WasOpened);
        second.Push("""{"n":2}""");
        await Eventually.True(() => !first.IsOpen, "старое закрыто после первого сообщения нового");
        await Eventually.True(() => listener.Closed.Any(c => c.Planned), "закрытие отмечено плановым");
        Assert.Equal(2, listener.Opened.Count);
        Assert.All(listener.Closed, c => Assert.True(c.Planned));

        await stop.CancelAsync();
        await run;
        Assert.Equal("остановлено", connection.Status);
    }

    [Fact]
    public async Task Неудачное_подключение_повторяется_с_паузой()
    {
        var sockets = new FakeSockets { FailNextConnects = 1 };
        var listener = new RecordingListener();
        var endpoint = new WsEndpoint { Name = "test", Uri = new Uri("wss://example.test/stream") };
        var connection = new WsConnection(endpoint, sockets, new RecvClock(), new RecvSequence(), listener);
        using var stop = new CancellationTokenSource();
        var run = Task.Run(() => connection.RunAsync(stop.Token), TestContext.Current.CancellationToken);
        await Eventually.True(() => connection.Status.StartsWith("нет связи: refused in test; повтор через 1 с", StringComparison.Ordinal), "пауза после отказа", 2000);
        await sockets.WaitConnectedAsync("example.test");
        Assert.Single(listener.Opened);
        await stop.CancelAsync();
        await run;
    }

    [Fact]
    public async Task REST_ограничение_биржи_не_обходим_и_ждём_Retry_After()
    {
        using var handler = new ScriptedHandler(
            new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30)) } },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        var clock = new RecvClock();
        using var transport = new HttpRestTransport(clock, "QuantumBook/test", handler);
        var uri = new Uri("https://fapi.binance.com/fapi/v1/time");

        var limited = await transport.GetAsync(uri, TestContext.Current.CancellationToken);
        Assert.False(limited.Ok);
        Assert.Equal(429, limited.Status);
        Assert.Equal(TimeSpan.FromSeconds(30), limited.RetryAfter);
        Assert.NotNull(transport.BlockedUntilUs("fapi.binance.com"));

        var blocked = await transport.GetAsync(uri, TestContext.Current.CancellationToken);
        Assert.False(blocked.Ok);
        Assert.Contains("limited by exchange", blocked.Error, StringComparison.Ordinal);
        Assert.Equal(1, handler.Sent); // второй запрос на биржу не ушёл
        Assert.Null(transport.BlockedUntilUs("api.bybit.com")); // другая биржа не затронута
    }

    [Fact]
    public async Task REST_вес_Binance_близко_к_лимиту_пауза_до_следующей_минуты()
    {
        var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        ok.Headers.Add("X-MBX-USED-WEIGHT-1M", "2100");
        using var handler = new ScriptedHandler(ok);
        using var transport = new HttpRestTransport(new RecvClock(), "QuantumBook/test", handler);
        var response = await transport.GetAsync(new Uri("https://fapi.binance.com/fapi/v1/depth?symbol=BTCUSDT&limit=1000"), TestContext.Current.CancellationToken);
        Assert.True(response.Ok);
        var until = transport.BlockedUntilUs("fapi.binance.com");
        Assert.NotNull(until);
        Assert.Equal(0, until!.Value % 60_000_000);
    }

    [Fact]
    public void Время_сервера_и_смещение_часов()
    {
        Assert.Equal(1796169600123_000, ServerTime.ParseBinance(Encoding.UTF8.GetBytes("""{"serverTime":1796169600123}""")));
        Assert.Equal(1796169600123456, ServerTime.ParseBybit(Encoding.UTF8.GetBytes("""{"retCode":0,"result":{"timeSecond":"1796169600","timeNano":"1796169600123456789"}}""")));
        var estimator = new ClockOffsetEstimator();
        estimator.Add(1_000_000, 1_200_000, 1_150_000); // путь 200 мс: смещение +50 мс
        estimator.Add(2_000_000, 2_020_000, 2_015_000); // путь 20 мс — точнее: смещение +5 мс
        Assert.Equal((5_000L, 20_000L), estimator.Best);
    }

    private sealed class RecordingListener : IWsListener
    {
        public List<int> Opened { get; } = [];
        public List<(int Conn, string Reason, bool Planned)> Closed { get; } = [];

        public void OnOpen(WsEndpoint endpoint, int connId, long timeUs)
        {
            lock (Opened) Opened.Add(connId);
        }

        public void OnMessage(WsEndpoint endpoint, int connId, ReadOnlySpan<byte> bytes, long recvTimeUs, long recvSeq)
        {
        }

        public void OnClosed(WsEndpoint endpoint, int connId, long timeUs, string reason, bool planned)
        {
            lock (Closed) Closed.Add((connId, reason, planned));
        }
    }

    private sealed class ScriptedHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private int _next;

        public int Sent => _next;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responses[Math.Min(_next++, responses.Length - 1)]);
    }
}
