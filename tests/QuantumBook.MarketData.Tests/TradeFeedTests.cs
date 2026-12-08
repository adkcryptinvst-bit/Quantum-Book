using System.Globalization;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Trades;

namespace QuantumBook.MarketData.Tests;

/// <summary>Сделки без потерь и двойного счёта (DATA_QUALITY.md §2–§4).</summary>
public sealed class TradeFeedTests
{
    private static TradeEvent Agg(long a, long timeUs, InstrumentSpec? spec = null, EventSource source = EventSource.Ws)
        => new()
        {
            Instrument = (spec ?? Specs.BinancePerp).Id,
            Meta = new EventMeta(timeUs, timeUs, timeUs + 10, a, source),
            TradeId = a.ToString(CultureInfo.InvariantCulture),
            VenueSeq = a,
            Price = 596680,
            Qty = 1,
            Aggressor = Aggressor.Buy,
            IsAggregate = true,
        };

    private static TradeEvent Bybit(string id, long seq, long timeUs)
        => new()
        {
            Instrument = Specs.BybitPerp.Id,
            Meta = new EventMeta(timeUs, timeUs, timeUs + 10, seq, EventSource.Ws),
            TradeId = id,
            VenueSeq = seq,
            Price = 596680,
            Qty = 1,
            Aggressor = Aggressor.Sell,
            IsAggregate = false,
        };

    private static (TradeFeed Feed, EventCollector Out) Binance(TradeFeedOptions? options = null)
    {
        var output = new EventCollector();
        return (new TradeFeed(Specs.Key(Specs.BinancePerp, "trade", "agg"), 1, TradeSequenceMode.Contiguous, output, options), output);
    }

    private static (TradeFeed Feed, EventCollector Out) BybitFeed(TradeFeedOptions? options = null)
    {
        var output = new EventCollector();
        return (new TradeFeed(Specs.Key(Specs.BybitPerp, "trade", "public"), 1, TradeSequenceMode.Unsequenced, output, options), output);
    }

    [Fact]
    public void Подряд_без_флагов()
    {
        var (feed, output) = Binance();
        for (long a = 100; a < 110; a++) feed.Handle(Agg(a, a * 1000));
        Assert.Equal(10, output.OfKind<TradeEvent>().Count());
        Assert.All(output.OfKind<TradeEvent>(), t => Assert.Equal(EventFlags.None, t.Meta.Flags));
        Assert.Empty(output.OfKind<QualityEvent>());
    }

    [Fact]
    public void Повтор_по_номеру_отбрасывается()
    {
        var (feed, output) = Binance();
        feed.Handle(Agg(100, 1000));
        feed.Handle(Agg(101, 2000));
        feed.Handle(Agg(101, 2000));
        feed.Handle(Agg(100, 1000));
        Assert.Equal(2, output.OfKind<TradeEvent>().Count());
        Assert.Equal(2, feed.Counters.Duplicates);
    }

    [Fact]
    public void Разрыв_номера_отмечается_и_склеивается_догрузкой()
    {
        var (feed, output) = Binance();
        feed.Handle(Agg(100, 1000));
        feed.Handle(Agg(105, 6000)); // потеряны 101..104
        Assert.Equal(new[] { (101L, 104L) }, feed.OpenGaps);
        var gap = Assert.Single(output.OfKind<QualityEvent>());
        Assert.Equal("seq jump 100 -> 105", gap.Reason);
        Assert.Equal(1000, gap.FromUs);
        Assert.Equal(EventFlags.GapBefore, output.OfKind<TradeEvent>().Last().Meta.Flags);

        // Догрузка REST в произвольном порядке, с повтором.
        foreach (var a in new long[] { 103, 101, 104, 103, 102 }) feed.Handle(Agg(a, 1000 + ((a - 100) * 1000), source: EventSource.Rest));
        Assert.Empty(feed.OpenGaps);
        Assert.Equal(1, feed.Counters.Duplicates);
        Assert.Equal(6, output.OfKind<TradeEvent>().Count());
        Assert.All(output.OfKind<TradeEvent>().Skip(2), t => Assert.True(t.Meta.Flags.HasFlag(EventFlags.Late)));

        var closed = output.OfKind<QualityEvent>().Last();
        Assert.True(closed.Recovered);
        Assert.Equal(1000, closed.FromUs);
        Assert.Equal(6000, closed.ToUs);
        Assert.Equal(1, feed.Counters.GapsClosed);
    }

    [Fact]
    public void Открытых_разрывов_не_больше_предела()
    {
        var (feed, _) = Binance(new TradeFeedOptions { MaxOpenGaps = 3 });
        long a = 0;
        for (var i = 0; i < 10; i++)
        {
            a += 2;
            feed.Handle(Agg(a, a * 1000));
        }

        Assert.Equal(3, feed.OpenGaps.Count);
        Assert.Equal(6, feed.Counters.GapsForgotten);
        feed.Handle(Agg(1, 1)); // забытый разрыв: считается повтором, не двойным счётом
        Assert.Equal(1, feed.Counters.Duplicates);
    }

    [Fact]
    public void Поздняя_сделка_по_времени_биржи()
    {
        var (feed, output) = Binance();
        feed.Handle(Agg(100, 5000));
        feed.Handle(Agg(101, 4000));
        Assert.True(output.OfKind<TradeEvent>().Last().Meta.Flags.HasFlag(EventFlags.Late));
        Assert.Equal(1, feed.Counters.Late);
    }

    [Fact]
    public void Обрыв_без_потерь()
    {
        var (feed, output) = Binance();
        feed.Handle(Agg(100, 1000));
        feed.OnDisconnected(new EventMeta(1500, null, 1500, 0, EventSource.Derived), "socket closed");
        feed.Handle(Agg(101, 3000));
        var q = output.OfKind<QualityEvent>().ToList();
        Assert.Equal(2, q.Count);
        Assert.Equal(StreamState.Disconnected, q[1].State);
        Assert.True(q[1].Recovered);
        Assert.Equal("reconnected, no trades lost", q[1].Reason);
        Assert.Equal(3000, q[1].ToUs);
    }

    [Fact]
    public void Bybit_повтор_по_ключу_в_окне()
    {
        var (feed, output) = BybitFeed();
        feed.Handle(Bybit("a", 10, 1000));
        feed.Handle(Bybit("b", 10, 1000)); // тот же seq у пачки — не повтор
        feed.Handle(Bybit("a", 10, 1000));
        Assert.Equal(2, output.OfKind<TradeEvent>().Count());
        Assert.Equal(1, feed.Counters.Duplicates);
    }

    [Fact]
    public void Bybit_окно_по_времени_и_жёсткий_предел_памяти()
    {
        var (feed, _) = BybitFeed(new TradeFeedOptions { DedupWindowUs = 10_000, MaxDedupEntries = 100 });
        feed.Handle(Bybit("old", 1, 0));
        for (var i = 0; i < 300; i++) feed.Handle(Bybit("t" + i.ToString(CultureInfo.InvariantCulture), 2 + i, 20_000 + i));
        Assert.True(feed.Counters.DedupEvicted >= 200);
        feed.Handle(Bybit("old", 400, 20_400)); // вне окна: принимается как новая (окно ограничено сознательно)
        Assert.Equal(0, feed.Counters.Duplicates);
    }

    [Fact]
    public void Bybit_обрыв_без_номера_остаётся_пропуском()
    {
        var (feed, output) = BybitFeed();
        feed.Handle(Bybit("a", 10, 1000));
        feed.OnDisconnected(new EventMeta(1500, null, 1500, 0, EventSource.Derived), "ping timeout");
        feed.Handle(Bybit("b", 20, 9000));
        var gap = output.OfKind<QualityEvent>().Last();
        Assert.Equal(StreamState.Gap, gap.State);
        Assert.False(gap.Recovered);
        Assert.Equal(1000, gap.FromUs);
        Assert.Equal(9000, gap.ToUs);
        Assert.True(output.OfKind<TradeEvent>().Last().Meta.Flags.HasFlag(EventFlags.GapBefore));
    }

    [Fact]
    public void Bybit_убывающий_seq_поздняя_сделка()
    {
        var (feed, output) = BybitFeed();
        feed.Handle(Bybit("a", 20, 2000));
        feed.Handle(Bybit("b", 19, 2000));
        Assert.True(output.OfKind<TradeEvent>().Last().Meta.Flags.HasFlag(EventFlags.Late));
        Assert.Equal(1, feed.Counters.SeqRegressions);
    }

    [Fact]
    public void Случайные_повторы_и_перестановки_не_дают_двойного_счёта()
    {
        for (var run = 0; run < 200; run++)
        {
            var rng = Seeds.For(run);
            var (feed, output) = Binance();
            var all = Enumerable.Range(1, 300).Select(i => Agg(i, i * 1000L)).ToList();
            var stream = new List<TradeEvent>();
            foreach (var t in all)
            {
                stream.Add(t);
                if (rng.Next(10) == 0) stream.Add(t); // повтор
            }

            // Перестановка соседних в 5 местах (кроме первой сделки).
            for (var k = 0; k < 5; k++)
            {
                var i = rng.Next(1, stream.Count - 1);
                (stream[i], stream[i + 1]) = (stream[i + 1], stream[i]);
            }

            foreach (var t in stream) feed.Handle(t);
            var ids = output.OfKind<TradeEvent>().Select(t => t.VenueSeq!.Value).Order().ToList();
            Assert.Equal(Enumerable.Range(1, 300).Select(i => (long)i), ids);
            Assert.Empty(feed.OpenGaps);
        }
    }
}
