using System.Globalization;
using System.Text;
using QuantumBook.Exchanges;
using QuantumBook.Exchanges.Binance;
using QuantumBook.MarketData.Determinism;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.OrderBook;
using QuantumBook.MarketData.Pipeline;
using QuantumBook.MarketData.Serialization;
using QuantumBook.MarketData.Trades;

namespace QuantumBook.MarketData.Tests;

/// <summary>
/// Сквозной путь «сырые кадры → декодер → стакан и сделки → хэш» (ADR-0004, ADR-0008): один код для live и повтора,
/// одинаковый вход — одинаковый хэш.
/// </summary>
public sealed class PipelineTests
{
    private static readonly InstrumentSpec Spec = Specs.BinancePerp;
    private static readonly StreamKey BookKey = Specs.Key(Spec, "book", "diff");
    private static readonly StreamKey TradeKey = Specs.Key(Spec, "trade", "agg");

    /// <summary>Сессия Binance perp: кадры WebSocket (стакан и aggTrade) и снимок REST, как их записал бы транспорт.</summary>
    internal static (List<RawFrame> Frames, BookSimulator Sim) Session(int seed, int events = 300)
    {
        var rng = Seeds.For(seed);
        var sim = new BookSimulator(rng, Numbering.BinanceFutures, Spec, BookKind.Diff);
        var frames = new List<RawFrame>();
        long seq = 0;
        long aggId = 5_000_000;
        var snapshotAt = 5;
        for (var i = 0; i < events; i++)
        {
            var d = sim.NextDelta(0);
            var recv = Specs.Day + (i * 100_000L);
            frames.Add(new RawFrame(1, recv, ++seq, BookKey, EventSource.Ws, Encoding.UTF8.GetBytes(DepthJson(d))));
            if (i == snapshotAt)
            {
                var (bids, asks) = sim.States[d.LastUpdateId];
                frames.Add(new RawFrame(2, recv + 50, ++seq, BookKey, EventSource.Rest, Encoding.UTF8.GetBytes(SnapshotJson(d.LastUpdateId, bids, asks))));
            }

            if (rng.Next(3) == 0)
            {
                aggId++;
                var t = (recv / 1000) - 1;
                var json = string.Create(CultureInfo.InvariantCulture,
                    $"{{\"e\":\"aggTrade\",\"E\":{t + 1},\"a\":{aggId},\"s\":\"BTCUSDT\",\"p\":\"{Spec.FormatPrice(1000 + rng.Next(140))}\",\"q\":\"{Spec.FormatQty(1 + rng.Next(5000))}\",\"f\":{aggId * 3},\"l\":{(aggId * 3) + 2},\"T\":{t},\"m\":{(rng.Next(2) == 0 ? "true" : "false")}}}");
                frames.Add(new RawFrame(1, recv + 10, ++seq, TradeKey, EventSource.Ws, Encoding.UTF8.GetBytes(json)));
            }
        }

        return (frames, sim);
    }

    private static string Levels(IEnumerable<PriceLevel> levels)
        => "[" + string.Join(',', levels.Select(l => $"[\"{Spec.FormatPrice(l.Price)}0\",\"{Spec.FormatQty(l.Qty)}\"]")) + "]";

    private static string DepthJson(BookEvent d)
        => string.Create(CultureInfo.InvariantCulture,
            $"{{\"stream\":\"btcusdt@depth@100ms\",\"data\":{{\"e\":\"depthUpdate\",\"E\":{d.Meta.EventTimeUs + 2},\"T\":{d.Meta.EventTimeUs},\"s\":\"BTCUSDT\",\"U\":{d.FirstUpdateId},\"u\":{d.LastUpdateId},\"pu\":{d.PrevUpdateId},\"b\":{Levels(d.Bids)},\"a\":{Levels(d.Asks)}}}}}");

    private static string SnapshotJson(long id, PriceLevel[] bids, PriceLevel[] asks)
        => string.Create(CultureInfo.InvariantCulture, $"{{\"lastUpdateId\":{id},\"E\":{id * 10 + 3},\"T\":{id * 10},\"bids\":{Levels(bids)},\"asks\":{Levels(asks)}}}");

    /// <summary>Актор инструмента в миниатюре: декодеры по ключу потока, книга, сделки, хэш всех выходов.</summary>
    internal sealed class Runner : ICanonicalSink
    {
        private readonly BinanceDepthDecoder _depth = new(Spec);
        private readonly BinanceDepthSnapshotDecoder _snapshot = new(Spec, 1000);
        private readonly BinanceAggTradeDecoder _trades = new(Spec);
        private readonly RunHasher _hash = new();
        private readonly EventCollector _all = new();

        public Runner()
        {
            Book = new BookFeed(BookKey, 1, ExchangeStreams.BookRule(Venue.Binance, MarketType.LinearPerp, BookKind.Diff), new FanOutSink(_hash, _all));
            Trades = new TradeFeed(TradeKey, 1, ExchangeStreams.TradeMode(Venue.Binance), new FanOutSink(_hash, _all));
        }

        public BookFeed Book { get; }
        public TradeFeed Trades { get; }
        public string Hash => _hash.Hex;
        public IReadOnlyList<MarketEvent> Output => _all.Events;

        public void Feed(in RawFrame frame)
        {
            if (frame.Stream == TradeKey) _trades.Decode(frame, this);
            else if (frame.Source == EventSource.Rest) _snapshot.Decode(frame, this);
            else _depth.Decode(frame, this);
        }

        public void Publish(MarketEvent marketEvent)
        {
            switch (marketEvent)
            {
                case BookEvent b:
                    _hash.Publish(b);
                    Book.Handle(b);
                    break;
                case TradeEvent t:
                    Trades.Handle(t);
                    break;
                default:
                    _hash.Publish(marketEvent);
                    _all.Publish(marketEvent);
                    break;
            }
        }
    }

    [Fact]
    public void Сырые_кадры_Binance_через_декодер_дают_верную_книгу()
    {
        var (frames, sim) = Session(1);
        var runner = new Runner();
        foreach (var f in frames) runner.Feed(f);
        Assert.Equal(BookState.Live, runner.Book.State);
        Assert.True(sim.Matches(runner.Book, out var diff), diff);
        Assert.DoesNotContain(runner.Output.OfType<QualityEvent>(), q => q.State == StreamState.Gap);
        Assert.True(runner.Trades.Counters.Accepted > 50);
    }

    [Fact]
    public void Повтор_записи_даёт_тот_же_хэш()
    {
        var (frames, _) = Session(2);
        var live = new Runner();
        foreach (var f in frames) live.Feed(f);
        var replay = new Runner();
        foreach (var f in frames) replay.Feed(f);
        Assert.Equal(live.Hash, replay.Hash);
        Assert.Equal(16, live.Hash.Length);
    }

    [Fact]
    public void Хэш_чувствителен_к_любому_изменению()
    {
        var (frames, _) = Session(3);
        var original = new Runner();
        foreach (var f in frames) original.Feed(f);

        var changed = new Runner();
        var victim = frames.FindIndex(f => f.Stream == TradeKey);
        for (var i = 0; i < frames.Count; i++)
        {
            var f = frames[i];
            changed.Feed(i == victim ? f with { RecvTimeUs = f.RecvTimeUs + 1 } : f);
        }

        Assert.NotEqual(original.Hash, changed.Hash);
    }

    [Fact]
    public void Хэш_не_зависит_от_разбиения_на_пакеты()
    {
        var (frames, _) = Session(4);
        var runner = new Runner();
        foreach (var f in frames) runner.Feed(f);

        // Тот же поток выходных событий, захэшированный «пакетом» после прогона.
        var batch = new RunHasher();
        foreach (var e in runner.Output.Where(e => e is not BookEvent)) batch.Publish(e);
        var byOne = new RunHasher();
        foreach (var e in runner.Output.Where(e => e is not BookEvent).ToList()) byOne.Publish(e);
        Assert.Equal(batch.Hex, byOne.Hex);
    }

    [Fact]
    public void Канонический_JSON_журнал_не_теряет_ничего()
    {
        var (frames, _) = Session(5, 100);
        var runner = new Runner();
        foreach (var f in frames) runner.Feed(f);
        var catalog = Specs.Catalog();
        var direct = new RunHasher();
        var viaJson = new RunHasher();
        foreach (var e in runner.Output)
        {
            direct.Publish(e);
            viaJson.Publish(CanonicalJson.Deserialize(CanonicalJson.Serialize(e, catalog), catalog));
        }

        Assert.Equal(direct.Hex, viaJson.Hex);
    }

    [Fact]
    public void Потеря_кадра_стакана_видна_и_книга_не_врёт()
    {
        var (frames, sim) = Session(6);
        var runner = new Runner();
        var dropped = frames.FindIndex(150, f => f.Stream == BookKey && f.Source == EventSource.Ws);
        for (var i = 0; i < frames.Count; i++)
        {
            if (i != dropped) runner.Feed(frames[i]);
            if (runner.Book.State == BookState.Live) Assert.True(sim.Matches(runner.Book, out var diff), diff);
        }

        Assert.Equal(BookState.Resyncing, runner.Book.State);
        Assert.StartsWith("pu ", runner.Book.LastResyncReason, StringComparison.Ordinal);
        Assert.True(runner.Book.SnapshotRequested);
    }
}
