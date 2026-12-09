using System.Globalization;
using QuantumBook.Exchanges.Live;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;

namespace QuantumBook.MarketData.Tests;

/// <summary>
/// Актор инструмента (DATA_FLOW.md §2) на настоящих декодерах бирж: синхронизация стакана со снимком REST, догрузка
/// пропуска сделок Binance, проверка обрыва сделок Bybit перекрытием REST, переполнение очереди — видимый пропуск.
/// </summary>
public sealed class InstrumentActorTests
{
    private const long T0 = Specs.Day + 1_000_000;

    private static (InstrumentActor Actor, FakeRequests Requests, EventCollector Output) Create(InstrumentSpec spec)
    {
        var requests = new FakeRequests();
        var output = new EventCollector();
        var actor = new InstrumentActor(spec, LiveFeeds.For(spec).Select(f => f.Binding), requests, output);
        return (actor, requests, output);
    }

    private static string Ms(long us) => (us / 1000).ToString(CultureInfo.InvariantCulture);

    private static string BinanceDepth(long u0, long u1, long pu, long timeUs, string bid, string ask)
        => $$$"""{"stream":"btcusdt@depth@100ms","data":{"e":"depthUpdate","E":{{{Ms(timeUs)}}},"T":{{{Ms(timeUs)}}},"s":"BTCUSDT","U":{{{u0}}},"u":{{{u1}}},"pu":{{{pu}}},"b":[{{{bid}}}],"a":[{{{ask}}}]}}""";

    private static string BinanceAgg(long id, long timeUs, string price, string qty, bool buyerMaker)
        => $$$"""{"stream":"btcusdt@aggTrade","data":{"e":"aggTrade","E":{{{Ms(timeUs)}}},"a":{{{id}}},"s":"BTCUSDT","p":"{{{price}}}","q":"{{{qty}}}","f":{{{id * 3}}},"l":{{{id * 3}}},"T":{{{Ms(timeUs)}}},"m":{{{(buyerMaker ? "true" : "false")}}}}}""";

    private static string BinanceAggRest(long id, long timeUs, string price, string qty)
        => $$"""{"a":{{id}},"p":"{{price}}","q":"{{qty}}","f":{{id * 3}},"l":{{id * 3}},"T":{{Ms(timeUs)}},"m":false}""";

    private static string BybitTrades(long timeUs, long seq, params (string Id, string Price, string Qty, string Side)[] trades)
        => $$"""{"topic":"publicTrade.BTCUSDT","type":"snapshot","ts":{{Ms(timeUs)}},"data":[{{string.Join(",", trades.Select(t => $$"""{"T":{{Ms(timeUs)}},"s":"BTCUSDT","S":"{{t.Side}}","v":"{{t.Qty}}","p":"{{t.Price}}","L":"PlusTick","i":"{{t.Id}}","BT":false,"seq":{{seq}}}"""))}}]}""";

    private static string BybitRecentItem(string id, long timeUs, string price, string qty, long seq)
        => $$"""{"execId":"{{id}}","symbol":"BTCUSDT","price":"{{price}}","size":"{{qty}}","side":"Buy","time":"{{Ms(timeUs)}}","isBlockTrade":false,"isRPITrade":false,"seq":"{{seq}}"}""";

    [Fact]
    public void Стакан_Binance_синхронизируется_со_снимком_REST()
    {
        var spec = Specs.BinancePerp;
        var (actor, requests, _) = Create(spec);
        var book = Specs.Key(spec, "book", "diff");

        actor.Process(ActorInput.Up(book, T0), T0);
        Assert.Empty(requests.Calls); // снимок просим, когда в буфере есть первое изменение

        actor.Process(ActorInput.OfFrame(Frames.Of(book, T0 + 100_000, 1, BinanceDepth(101, 110, 100, T0 + 50_000, """["60000.0","1.000"]""", """["60000.1","2.000"]"""))), T0 + 100_000);
        Assert.Equal(["snapshot book/diff"], requests.Calls);

        var snapshot = """{"lastUpdateId":105,"E":1796169601150,"T":1796169601150,"bids":[["59999.9","1.000"]],"asks":[["60000.2","3.000"]]}""";
        actor.Process(ActorInput.OfFrame(Frames.Of(book, T0 + 200_000, 2, snapshot, EventSource.Rest)), T0 + 200_000);
        actor.Process(ActorInput.OfFrame(Frames.Of(book, T0 + 300_000, 3, BinanceDepth(111, 115, 110, T0 + 250_000, """["60000.0","1.500"]""", ""))), T0 + 300_000);
        actor.Process(ActorInput.Tick(T0 + 400_000), T0 + 400_000);

        var frame = actor.Latest!;
        var health = frame.Streams.Single(s => s.Stream == book);
        Assert.Equal(StreamState.Normal, health.State);
        Assert.True(health.Connected);
        Assert.Equal(3, health.Frames);
        Assert.Equal(50.0, health.LatencyP50Ms); // получение − публикация биржей (E), только кадры WS
        Assert.NotNull(frame.Book);
        Assert.True(frame.Book!.IsTrusted);
        Assert.Equal(FixedDecimalUnits(spec, "60000.0"), frame.Book.Bids[0].Price);
        Assert.Equal(1_500, frame.Book.Bids[0].Qty);
        Assert.Single(requests.Calls);
    }

    [Fact]
    public void Пропуск_сделок_Binance_догружается_через_REST()
    {
        var spec = Specs.BinancePerp;
        var (actor, requests, _) = Create(spec);
        var trades = Specs.Key(spec, "trade", "agg");
        actor.Process(ActorInput.Up(trades, T0), T0);
        actor.Process(ActorInput.OfFrame(Frames.Of(trades, T0 + 1_000, 1, BinanceAgg(1000, T0 + 500, "60000.0", "0.010", false))), T0 + 1_000);
        actor.Process(ActorInput.OfFrame(Frames.Of(trades, T0 + 2_000, 2, BinanceAgg(1001, T0 + 1_500, "60000.1", "0.020", true))), T0 + 2_000);
        actor.Process(ActorInput.OfFrame(Frames.Of(trades, T0 + 9_000, 3, BinanceAgg(1005, T0 + 8_500, "60000.5", "0.050", false))), T0 + 9_000);

        Assert.Equal(["backfill 1002..1004"], requests.Calls);
        actor.Process(ActorInput.Tick(T0 + 10_000), T0 + 10_000);
        Assert.Equal(StreamState.Gap, actor.Latest!.Streams.Single(s => s.Stream == trades).State);

        var rest = "[" + string.Join(",", BinanceAggRest(1002, T0 + 2_500, "60000.2", "0.001"), BinanceAggRest(1003, T0 + 3_500, "60000.3", "0.002"), BinanceAggRest(1004, T0 + 4_500, "60000.4", "0.003")) + "]";
        actor.Process(ActorInput.OfFrame(Frames.Of(trades, T0 + 20_000, 4, rest, EventSource.Rest)), T0 + 20_000);
        actor.Process(ActorInput.Tick(T0 + 30_000), T0 + 30_000);

        var frame = actor.Latest!;
        var health = frame.Streams.Single(s => s.Stream == trades);
        Assert.Equal(StreamState.Normal, health.State);
        Assert.Equal(3, health.Backfilled);
        Assert.Equal(1, health.Gaps);
        Assert.Equal(6, frame.Tape.Length);
        Assert.Contains(frame.Tape, t => t.TradeId == "1003" && (t.Meta.Flags & EventFlags.Backfill) != 0);
        Assert.Single(requests.Calls);
    }

    [Fact]
    public void Пустой_ответ_догрузки_оставляет_пропуск_видимым_и_не_зацикливает_запросы()
    {
        var spec = Specs.BinancePerp;
        var (actor, requests, _) = Create(spec);
        var trades = Specs.Key(spec, "trade", "agg");
        actor.Process(ActorInput.Up(trades, T0), T0);
        actor.Process(ActorInput.OfFrame(Frames.Of(trades, T0 + 1_000, 1, BinanceAgg(1000, T0 + 500, "60000.0", "0.010", false))), T0 + 1_000);
        actor.Process(ActorInput.OfFrame(Frames.Of(trades, T0 + 2_000, 2, BinanceAgg(1003, T0 + 1_500, "60000.1", "0.020", true))), T0 + 2_000);
        actor.Process(ActorInput.OfFrame(Frames.Of(trades, T0 + 3_000, 3, "[]", EventSource.Rest)), T0 + 3_000);
        for (var i = 1; i <= 5; i++) actor.Process(ActorInput.Tick(T0 + (i * 1_000_000)), T0 + (i * 1_000_000));

        var health = actor.Latest!.Streams.Single(s => s.Stream == trades);
        Assert.Single(requests.Calls); // пропуск брошен: повторять бесполезно (REST Binance — только 48 ч)
        Assert.Equal(1, health.Gaps);
        Assert.Contains("gap stays", health.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Обрыв_сделок_Bybit_закрывается_перекрытием_REST()
    {
        var spec = Specs.BybitPerp;
        var (actor, requests, output) = Create(spec);
        var trades = Specs.Key(spec, "trade", "public");
        const string A = "00000000-0000-4000-8000-00000000000a";
        const string B = "00000000-0000-4000-8000-00000000000b";
        const string C = "00000000-0000-4000-8000-00000000000c";
        const string D = "00000000-0000-4000-8000-00000000000d";
        actor.Process(ActorInput.Up(trades, T0), T0);
        actor.Process(ActorInput.OfFrame(Frames.Of(trades, T0 + 1_000, 1, BybitTrades(T0 + 500, 10, (A, "60000.0", "0.010", "Buy")))), T0 + 1_000);
        actor.Process(ActorInput.Down(trades, T0 + 2_000_000, "network"), T0 + 2_000_000);
        actor.Process(ActorInput.Up(trades, T0 + 5_000_000), T0 + 5_000_000);
        Assert.Empty(requests.Calls);

        actor.Process(ActorInput.OfFrame(Frames.Of(trades, T0 + 6_000_000, 2, BybitTrades(T0 + 5_900_000, 40, (D, "60000.3", "0.040", "Sell")))), T0 + 6_000_000);
        Assert.Equal(["recent"], requests.Calls);
        actor.Process(ActorInput.Tick(T0 + 6_100_000), T0 + 6_100_000);
        Assert.Equal(StreamState.Gap, actor.Latest!.Streams.Single(s => s.Stream == trades).State);

        var rest = $$"""{"retCode":0,"retMsg":"OK","result":{"category":"linear","list":[{{BybitRecentItem(D, T0 + 5_900_000, "60000.3", "0.040", 40)}},{{BybitRecentItem(C, T0 + 3_000_000, "60000.2", "0.030", 30)}},{{BybitRecentItem(B, T0 + 2_500_000, "60000.1", "0.020", 20)}},{{BybitRecentItem(A, T0 + 500, "60000.0", "0.010", 10)}}]},"retExtInfo":{},"time":1}""";
        actor.Process(ActorInput.OfFrame(Frames.Of(trades, T0 + 6_500_000, 3, rest, EventSource.Rest)), T0 + 6_500_000);
        actor.Process(ActorInput.Tick(T0 + 7_000_000), T0 + 7_000_000);

        var health = actor.Latest!.Streams.Single(s => s.Stream == trades);
        Assert.Equal(StreamState.Normal, health.State);
        Assert.Equal(2, health.Backfilled);
        Assert.Equal(0, health.Gaps);
        Assert.Contains(output.OfKind<QualityEvent>(), q => q.Recovered == true && q.Reason.StartsWith("recovered by REST overlap, 2", StringComparison.Ordinal));
    }

    [Fact]
    public void Обрыв_Bybit_без_перекрытия_остаётся_пропуском()
    {
        var spec = Specs.BybitPerp;
        var (actor, _, output) = Create(spec);
        var trades = Specs.Key(spec, "trade", "public");
        actor.Process(ActorInput.Up(trades, T0), T0);
        actor.Process(ActorInput.OfFrame(Frames.Of(trades, T0 + 1_000, 1, BybitTrades(T0 + 500, 10, ("00000000-0000-4000-8000-00000000000a", "60000.0", "0.010", "Buy")))), T0 + 1_000);
        actor.Process(ActorInput.Down(trades, T0 + 2_000_000, "network"), T0 + 2_000_000);
        actor.Process(ActorInput.Up(trades, T0 + 5_000_000), T0 + 5_000_000);
        actor.Process(ActorInput.OfFrame(Frames.Of(trades, T0 + 6_000_000, 2, BybitTrades(T0 + 5_900_000, 40, ("00000000-0000-4000-8000-00000000000d", "60000.3", "0.040", "Sell")))), T0 + 6_000_000);
        actor.Process(ActorInput.Failed(trades, T0 + 6_500_000, "HTTP 503"), T0 + 6_500_000);
        actor.Process(ActorInput.Tick(T0 + 7_000_000), T0 + 7_000_000);

        var health = actor.Latest!.Streams.Single(s => s.Stream == trades);
        Assert.Equal(StreamState.Normal, health.State); // поток идёт; интервал остался пропуском в журнале качества
        Assert.Equal(1, health.Gaps);
        Assert.Contains(output.OfKind<QualityEvent>(), q => q.Recovered == false && q.Reason.Contains("daily archive needed", StringComparison.Ordinal));
    }

    [Fact]
    public void Поток_без_кадров_дольше_порога_нет_обновлений_и_восстановление_видно()
    {
        var spec = Specs.BinancePerp;
        var (actor, _, output) = Create(spec);
        var mark = Specs.Key(spec, "funding", "mark");
        actor.Process(ActorInput.Up(mark, T0), T0);
        var json = $$$"""{"stream":"btcusdt@markPrice@1s","data":{"e":"markPriceUpdate","E":{{{Ms(T0)}}},"s":"BTCUSDT","p":"60000.00","i":"60001.00","P":"60000.50","r":"0.00010000","T":1796198400000}}""";
        actor.Process(ActorInput.OfFrame(Frames.Of(mark, T0 + 1_000, 1, json)), T0 + 1_000);
        actor.Process(ActorInput.Tick(T0 + 12_000_000), T0 + 12_000_000);
        Assert.Equal(StreamState.Stale, actor.Latest!.Streams.Single(s => s.Stream == mark).State);
        actor.Process(ActorInput.OfFrame(Frames.Of(mark, T0 + 13_000_000, 2, json)), T0 + 13_000_000);
        actor.Process(ActorInput.Tick(T0 + 13_100_000), T0 + 13_100_000);
        Assert.Equal(StreamState.Normal, actor.Latest!.Streams.Single(s => s.Stream == mark).State);
        Assert.Contains(output.OfKind<QualityEvent>(), q => q.State == StreamState.Stale && q.Reason == "updates resumed");
    }

    [Fact]
    public void Ошибка_обработки_не_останавливает_актор_и_видна()
    {
        var spec = Specs.BinancePerp;
        var requests = new FakeRequests();
        var actor = new InstrumentActor(spec, LiveFeeds.For(spec).Select(f => f.Binding), requests, new ThrowingSink());
        var trades = Specs.Key(spec, "trade", "agg");
        actor.Process(ActorInput.Up(trades, T0), T0);
        actor.Process(ActorInput.OfFrame(Frames.Of(trades, T0 + 1_000, 1, BinanceAgg(1, T0, "60000.0", "0.001", false))), T0 + 1_000);
        actor.Process(ActorInput.Tick(T0 + 2_000), T0 + 2_000);
        Assert.True(actor.ProcessingErrors >= 1);
        Assert.Contains("InvalidOperationException", actor.LastProcessingError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Переполнение_очереди_становится_видимым_пропуском()
    {
        var spec = Specs.BinancePerp;
        var requests = new FakeRequests();
        var output = new EventCollector();
        var actor = new InstrumentActor(spec, LiveFeeds.For(spec).Select(f => f.Binding), requests, output);
        var trades = Specs.Key(spec, "trade", "agg");
        long now = T0;
        await using var runner = new ActorRunner(actor, () => now, capacity: 4, tick: TimeSpan.FromHours(1));
        runner.PostControl(ActorInput.Up(trades, T0));
        for (var i = 0; i < 6; i++) runner.Post(Frames.Of(trades, T0 + i, i + 1, BinanceAgg(100 + i, T0 + i, "60000.0", "0.001", false)));
        Assert.Equal(1, runner.Overflows);

        runner.Start();
        await Eventually.True(() => runner.QueueLength == 0, "очередь разобрана");
        runner.Post(Frames.Of(trades, T0 + 100, 10, BinanceAgg(110, T0 + 100, "60000.0", "0.001", false)));
        await Eventually.True(() => output.Events.ToArray().OfType<QualityEvent>().Any(q => q.Reason.Contains(ActorRunner.OverflowReason, StringComparison.Ordinal)), "отметка «queue overflow»");
        await Eventually.True(() => requests.Calls.Contains("backfill 103..109"), "догрузка потерянных номеров");
    }

    private static long FixedDecimalUnits(InstrumentSpec spec, string price) => QuantumBook.MarketData.Numerics.FixedDecimal.Parse(price, spec.PriceDecimals);

    private sealed class ThrowingSink : ICanonicalSink
    {
        public void Publish(MarketEvent marketEvent)
        {
            if (marketEvent is TradeEvent) throw new InvalidOperationException("sink failed in test");
        }
    }
}
