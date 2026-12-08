using System.Collections.Immutable;
using QuantumBook.Exchanges;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.OrderBook;

namespace QuantumBook.MarketData.Tests;

/// <summary>Сценарии стакана по правилам бирж (ORDERBOOK_ENGINE.md §2–§5).</summary>
public sealed class BookFeedTests
{
    private static readonly InstrumentId Perp = Specs.BinancePerp.Id;

    private static BookEvent Delta(long first, long last, long? pu, PriceLevel[] bids, PriceLevel[] asks, long time = 0, InstrumentId? id = null, BookKind? kind = null, bool reset = false)
        => new()
        {
            Instrument = id ?? Perp,
            Meta = new EventMeta(time == 0 ? last * 10 : time, null, time == 0 ? last * 10 : time, last, EventSource.Ws),
            IsSnapshot = false,
            BookKind = kind ?? BookKind.Diff,
            FirstUpdateId = first,
            LastUpdateId = last,
            PrevUpdateId = pu,
            IsReset = reset,
            Bids = [.. bids],
            Asks = [.. asks],
        };

    private static BookEvent Snap(long id, PriceLevel[] bids, PriceLevel[] asks, InstrumentId? instrument = null, BookKind? kind = null, int? depthLimit = null, long time = 0)
        => new()
        {
            Instrument = instrument ?? Perp,
            Meta = new EventMeta(time == 0 ? id * 10 : time, null, time == 0 ? id * 10 : time, id, EventSource.Rest),
            IsSnapshot = true,
            BookKind = kind ?? BookKind.Diff,
            FirstUpdateId = id,
            LastUpdateId = id,
            DepthLimit = depthLimit,
            IsReset = id == 1,
            Bids = [.. bids],
            Asks = [.. asks],
        };

    private static PriceLevel L(long price, long qty) => new(price, qty);

    private static (BookFeed Feed, EventCollector Quality) Binance(BookFeedOptions? options = null, IBookChangeListener? listener = null)
    {
        var quality = new EventCollector();
        return (new BookFeed(Specs.Key(Specs.BinancePerp, "book", "diff"), 1, new BinanceFuturesDiffRule(), quality, options, listener), quality);
    }

    [Fact]
    public void Binance_фьючерсы_полный_цикл_синхронизации()
    {
        var (feed, quality) = Binance();
        feed.Handle(Delta(90, 95, 89, [L(100, 1)], [L(101, 1)]));      // до снимка → буфер
        feed.Handle(Delta(96, 105, 95, [L(100, 2)], [L(102, 5)]));    // накрывает снимок 100
        Assert.Equal(BookState.Buffering, feed.State);
        Assert.True(feed.SnapshotRequested);
        Assert.Equal(2, feed.BufferedCount);

        feed.Handle(Snap(100, [L(100, 1), L(99, 3)], [L(101, 1)]));
        Assert.Equal(BookState.Live, feed.State);
        Assert.Equal(105, feed.LastUpdateId);
        Assert.Equal(2, feed.Book.Bids.Get(100));
        Assert.Equal(5, feed.Book.Asks.Get(102));
        Assert.Equal(1, feed.Counters.Dropped); // событие 90..95 старше снимка

        feed.Handle(Delta(106, 110, 105, [L(99, 0)], []));
        Assert.Equal(0, feed.Book.Bids.Get(99));
        Assert.False(feed.SnapshotRequested);

        Assert.Equal(["syncing", "normal"], quality.OfKind<QualityEvent>().Select(q => Serialization.CanonicalJson.StateName(q.State)));
    }

    [Fact]
    public void Разрыв_pu_очищает_книгу_и_ждёт_снимок()
    {
        var (feed, quality) = Binance();
        feed.Handle(Snap(100, [L(100, 1)], [L(101, 1)]));
        feed.Handle(Delta(95, 105, 90, [L(100, 2)], []));
        feed.Handle(Delta(120, 130, 115, [L(100, 3)], [])); // pu 115 ≠ 105

        Assert.Equal(BookState.Resyncing, feed.State);
        Assert.Equal("pu 115 != last u 105", feed.LastResyncReason);
        Assert.Equal(0, feed.Book.Bids.Count);
        Assert.True(feed.SnapshotRequested);
        Assert.Equal(1, feed.BufferedCount); // событие разрыва сохранено для новой синхронизации

        var gap = quality.OfKind<QualityEvent>().Last();
        Assert.Equal(StreamState.Gap, gap.State);
        Assert.False(gap.Recovered);
        Assert.Equal(1050, gap.FromUs); // от последнего верного события

        feed.Handle(Snap(125, [L(100, 3)], [L(101, 1)]));
        Assert.Equal(BookState.Live, feed.State);
        var closed = quality.OfKind<QualityEvent>().Last();
        Assert.Equal(StreamState.Gap, closed.State);
        Assert.True(closed.Recovered);
        Assert.Equal(1050, closed.FromUs);
        Assert.Equal(1300, closed.ToUs);
        Assert.Equal(1, feed.Counters.Resyncs);
        Assert.Equal(2, feed.Epoch);
    }

    [Fact]
    public void Снимок_старше_потока_отклоняется()
    {
        var (feed, _) = Binance();
        feed.Handle(Delta(200, 210, 199, [L(100, 1)], []));
        feed.Handle(Snap(150, [L(100, 1)], [L(101, 1)]));
        Assert.Equal(BookState.Resyncing, feed.State);
        Assert.Equal("snapshot 150 older than stream U 200", feed.LastResyncReason);
    }

    [Fact]
    public void Первое_событие_после_снимка_должно_его_накрывать()
    {
        var (feed, _) = Binance();
        feed.Handle(Snap(100, [L(100, 1)], [L(101, 1)]));
        feed.Handle(Delta(102, 110, 101, [L(100, 2)], []));
        Assert.Equal(BookState.Resyncing, feed.State);
        Assert.Equal("first event U 102 > snapshot 100", feed.LastResyncReason);
    }

    [Fact]
    public void Пересечённая_книга_пересинхронизация()
    {
        var (feed, _) = Binance();
        feed.Handle(Snap(100, [L(100, 1)], [L(101, 1)]));
        feed.Handle(Delta(100, 105, 99, [L(101, 1)], []));
        Assert.Equal(BookState.Resyncing, feed.State);
        Assert.Equal("crossed", feed.LastResyncReason);
        Assert.Equal(1, feed.Counters.Crossed);
    }

    [Fact]
    public void Пересечённый_снимок_не_принимается()
    {
        var (feed, _) = Binance();
        feed.Handle(Snap(100, [L(102, 1)], [L(101, 1)]));
        Assert.Equal(BookState.Resyncing, feed.State);
        Assert.Equal("crossed snapshot", feed.LastResyncReason);
    }

    [Fact]
    public void Переполнение_буфера_видимый_пропуск()
    {
        var (feed, quality) = Binance(new BookFeedOptions { BufferCapacity = 3 });
        for (long i = 0; i < 5; i++) feed.Handle(Delta((i * 10) + 1, (i * 10) + 10, i * 10, [L(100, i + 1)], []));
        Assert.Equal(1, feed.Counters.BufferOverflows);
        Assert.Equal(BookState.Resyncing, feed.State);
        Assert.Contains(quality.OfKind<QualityEvent>(), q => q.Reason == "buffer_overflow");
        Assert.True(feed.BufferedCount <= 3);
    }

    [Fact]
    public void Обрыв_соединения_книга_не_выдаётся_за_текущую()
    {
        var (feed, _) = Binance();
        feed.Handle(Snap(100, [L(100, 1)], [L(101, 1)]));
        feed.Handle(Delta(100, 105, 99, [], []));
        feed.OnDisconnected(new EventMeta(2000, null, 2000, 0, EventSource.Derived), "socket closed");
        Assert.Equal(BookState.Resyncing, feed.State);
        var frame = feed.CreateFrame(10);
        Assert.False(frame.IsTrusted);
        Assert.Empty(frame.Bids);
    }

    [Fact]
    public void Нет_обновлений_и_возврат()
    {
        var (feed, quality) = Binance(new BookFeedOptions { StaleAfterUs = 3_000_000 });
        feed.Handle(Snap(100, [L(100, 1)], [L(101, 1)], time: 1_000_000));
        feed.Handle(Delta(100, 105, 99, [], [], time: 1_000_000));
        feed.OnClock(3_500_000);
        Assert.Equal(BookState.Live, feed.State);
        feed.OnClock(4_100_000);
        Assert.Equal(BookState.Stale, feed.State);
        feed.Handle(Delta(106, 110, 105, [L(100, 2)], [], time: 4_200_000));
        Assert.Equal(BookState.Live, feed.State);
        var resumed = quality.OfKind<QualityEvent>().Last();
        Assert.Equal(StreamState.Stale, resumed.State);
        Assert.True(resumed.Recovered);
        Assert.Equal(4_200_000, resumed.ToUs);
    }

    [Fact]
    public void Наблюдатель_получает_изменения_уровней()
    {
        var listener = new RecordingListener();
        var (feed, _) = Binance(listener: listener);
        feed.Handle(Snap(100, [L(100, 5)], [L(101, 1)]));
        feed.Handle(Delta(100, 105, 99, [L(100, 3), L(99, 0)], [L(101, 4)]));
        Assert.Equal(new[] { (true, 100L, 5L, 3L), (false, 101L, 1L, 4L) }, listener.Changes); // удаление неизвестного уровня 99 — не изменение
        Assert.Equal(1L, Assert.Single(listener.Resets));
    }

    [Fact]
    public void Кадр_для_UI_верх_книги_и_граница_известной_глубины()
    {
        var quality = new EventCollector();
        var feed = new BookFeed(Specs.Key(Specs.BybitPerp, "book", "full"), 1, new BybitFullRule(), quality);
        var id = Specs.BybitPerp.Id;
        feed.Handle(Snap(500, [L(1000, 1), L(999, 2)], [L(1001, 1), L(1002, 2)], id, BookKind.Full, depthLimit: 2));
        feed.Handle(Delta(501, 501, null, [L(998, 7)], [], id: id, kind: BookKind.Full));
        var frame = feed.CreateFrame(10);
        Assert.True(frame.IsTrusted);
        Assert.Equal(new[] { L(1000, 1), L(999, 2), L(998, 7) }, frame.Bids);
        Assert.Equal(999, frame.BidKnownFloor);   // глубже 999 книга не известна, а не пуста
        Assert.Equal(1002, frame.AskKnownCeiling);
        Assert.Equal(2, feed.CreateFrame(2).Bids.Length);
    }

    [Fact]
    public void Bybit_full_разрыв_u_и_сброс_биржи()
    {
        var quality = new EventCollector();
        var feed = new BookFeed(Specs.Key(Specs.BybitPerp, "book", "full"), 1, new BybitFullRule(), quality);
        var id = Specs.BybitPerp.Id;
        feed.Handle(Snap(500, [L(1000, 1)], [L(1001, 1)], id, BookKind.Full));
        Assert.Equal(BookState.Syncing, feed.State);
        feed.Handle(Delta(501, 501, null, [L(1000, 2)], [], id: id, kind: BookKind.Full));
        Assert.Equal(BookState.Live, feed.State);
        feed.Handle(Delta(501, 501, null, [L(1000, 9)], [], id: id, kind: BookKind.Full)); // повтор
        Assert.Equal(2, feed.Book.Bids.Get(1000));
        feed.Handle(Delta(505, 505, null, [], [], id: id, kind: BookKind.Full));
        Assert.Equal("u jump 501 -> 505", feed.LastResyncReason);

        feed.Handle(Snap(505, [L(1000, 1)], [L(1001, 1)], id, BookKind.Full));
        Assert.Equal(BookState.Syncing, feed.State); // буферное 505 = снимок → отброшено, ждём 506
        feed.Handle(Delta(1, 1, null, [], [], id: id, kind: BookKind.Full, reset: true));
        Assert.Equal("u=1 exchange restart", feed.LastResyncReason);
    }

    [Fact]
    public void Bybit_full_снимок_старше_потока()
    {
        var feed = new BookFeed(Specs.Key(Specs.BybitPerp, "book", "full"), 1, new BybitFullRule(), new EventCollector());
        var id = Specs.BybitPerp.Id;
        feed.Handle(Delta(510, 510, null, [], [], id: id, kind: BookKind.Full));
        feed.Handle(Snap(500, [L(1000, 1)], [L(1001, 1)], id, BookKind.Full));
        Assert.Equal("snapshot 500 older than stream u 510", feed.LastResyncReason);
    }

    [Fact]
    public void Bybit_depth_снимок_в_потоке_сброс_и_обрезка_глубины()
    {
        var feed = new BookFeed(Specs.Key(Specs.BybitPerp, "book", "depth_1"), 1, new BybitDepthRule(), new EventCollector());
        var id = Specs.BybitPerp.Id;
        var kind = BookKind.DepthOf(1);
        feed.Handle(Delta(10, 10, null, [L(1000, 1)], [], id: id, kind: kind)); // до снимка — пропуск
        Assert.Equal(1, feed.Counters.Dropped);
        feed.Handle(Snap(20, [L(1000, 1)], [L(1001, 1)], id, kind, depthLimit: 1));
        Assert.Equal(BookState.Live, feed.State);
        Assert.False(feed.SnapshotRequested);
        feed.Handle(Delta(21, 21, null, [L(999, 5)], [], id: id, kind: kind));
        Assert.Equal(1, feed.Book.Bids.Count); // глубина 1: уровень 999 за пределом
        feed.Handle(Delta(22, 22, null, [L(1000, 0), L(999, 5)], [], id: id, kind: kind));
        Assert.Equal(L(999, 5), feed.Book.Bids[0]);

        feed.Handle(Snap(1, [L(2000, 1)], [L(2001, 1)], id, kind, depthLimit: 1)); // u=1 — перезапуск биржи
        Assert.Equal(BookState.Live, feed.State);
        Assert.Equal(1, feed.LastUpdateId);
        Assert.Equal(L(2000, 1), feed.Book.Bids[0]);
    }

    [Fact]
    public void Bybit_depth_без_сверки_становится_не_сверенным()
    {
        var quality = new EventCollector();
        var feed = new BookFeed(Specs.Key(Specs.BybitPerp, "book", "depth_50"), 1, new BybitDepthRule(), quality, new BookFeedOptions { VerifyEveryUs = 300_000_000, StaleAfterUs = long.MaxValue / 2 });
        var id = Specs.BybitPerp.Id;
        var kind = BookKind.DepthOf(50);
        feed.Handle(Snap(20, [L(1000, 1)], [L(1001, 1)], id, kind, 50, time: 1_000_000));
        Assert.False(feed.VerificationDue(200_000_000));
        Assert.True(feed.VerificationDue(302_000_000));
        feed.OnClock(302_000_000);
        Assert.Equal(BookState.Unverified, feed.State);
        Assert.True(feed.SnapshotRequested);
        feed.Handle(Delta(21, 21, null, [L(1000, 2)], [], 303_000_000, id, kind));
        Assert.Equal(BookState.Unverified, feed.State); // изменения применяются, но книга помечена

        Assert.Equal(SnapshotCheckResult.NotComparable, feed.Verify(Snap(20, [L(1000, 1)], [L(1001, 1)], id, kind, 50)));
        Assert.Equal(SnapshotCheckResult.Match, feed.Verify(Snap(21, [L(1000, 2)], [L(1001, 1)], id, kind, 50, time: 304_000_000)));
        Assert.Equal(BookState.Live, feed.State);
        var passed = quality.OfKind<QualityEvent>().Last();
        Assert.Equal(StreamState.Unverified, passed.State);
        Assert.True(passed.Recovered);
    }

    [Fact]
    public void Несовпадение_со_снимком_пишет_расхождения_в_причину()
    {
        var feed = new BookFeed(Specs.Key(Specs.BybitPerp, "book", "depth_50"), 1, new BybitDepthRule(), new EventCollector());
        var id = Specs.BybitPerp.Id;
        var kind = BookKind.DepthOf(50);
        feed.Handle(Snap(20, [L(596700, 2511), L(596699, 310)], [L(596701, 1002)], id, kind, 50));
        var result = feed.Verify(Snap(20, [L(596700, 2500), L(596699, 310)], [L(596701, 1002), L(596702, 5)], id, kind, 50), Specs.Catalog());
        Assert.Equal(SnapshotCheckResult.Mismatch, result);
        Assert.Equal(BookState.Resyncing, feed.State);
        Assert.Equal("snapshot_mismatch (2): bid 59670.0: local 2.511, snapshot 2.500; ask 59670.2: local 0, snapshot 0.005", feed.LastResyncReason);
    }

    [Fact]
    public void Сверка_обрезанным_снимком_сравнивает_только_его_глубину()
    {
        var feed = new BookFeed(Specs.Key(Specs.BybitPerp, "book", "depth_50"), 1, new BybitDepthRule(), new EventCollector());
        var id = Specs.BybitPerp.Id;
        var kind = BookKind.DepthOf(50);
        feed.Handle(Snap(20, [L(1000, 1), L(999, 2), L(998, 3)], [L(1001, 1), L(1002, 2), L(1003, 3)], id, kind, 50));
        Assert.Equal(SnapshotCheckResult.Match, feed.Verify(Snap(20, [L(1000, 1), L(999, 2)], [L(1001, 1), L(1002, 2)], id, kind, depthLimit: 2)));
    }

    [Fact]
    public void Binance_spot_правило()
    {
        var quality = new EventCollector();
        var feed = new BookFeed(Specs.Key(Specs.BinanceSpot, "book", "diff"), 1, new BinanceSpotDiffRule(), quality);
        var id = Specs.BinanceSpot.Id;
        feed.Handle(Delta(95, 101, null, [L(100, 1)], [], id: id));
        feed.Handle(Delta(102, 104, null, [L(100, 2)], [], id: id));
        feed.Handle(Snap(101, [L(100, 1)], [L(105, 1)], id));
        Assert.Equal(BookState.Live, feed.State);
        Assert.Equal(104, feed.LastUpdateId);
        feed.Handle(Delta(106, 108, null, [], [], id: id)); // U 106 > 104 + 1
        Assert.Equal("U 106 > id+1 105", feed.LastResyncReason);
    }

    [Fact]
    public void Событие_чужого_инструмента_ошибка_программы()
    {
        var (feed, _) = Binance();
        Assert.Throws<ArgumentException>(() => feed.Handle(Snap(1, [], [], Specs.BybitPerp.Id)));
    }

    [Fact]
    public void Сторона_книги_базовые_операции()
    {
        var book = new L2Book();
        Assert.Equal(0, book.Bids.Set(100, 5));
        Assert.Equal(5, book.Bids.Set(100, 7));
        Assert.Equal(0, book.Bids.Set(50, 0)); // удаление неизвестного уровня
        book.Bids.Set(101, 1);
        book.Bids.Set(99, 1);
        Assert.True(book.Bids.TryGetBest(out var best));
        Assert.Equal(L(101, 1), best);
        Assert.Equal(99, book.Bids.WorstPrice);
        book.Asks.Set(103, 1);
        book.Asks.Set(102, 2);
        Assert.Equal(L(102, 2), book.Asks[0]);
        Assert.False(book.IsCrossed);
        book.Asks.Set(101, 1);
        Assert.True(book.IsCrossed);
        Assert.Equal(1, book.Bids.TrimTo(2));
        Assert.Equal(new[] { L(101, 1), L(100, 7) }, book.Bids.Levels());

        book.Bids.Load(ImmutableArray.Create(L(10, 1), L(12, 0), L(11, 3), L(10, 4)));
        Assert.Equal(new[] { L(11, 3), L(10, 4) }, book.Bids.Levels()); // ноль пропущен, повтор цены — последняя запись
    }

    private sealed class RecordingListener : IBookChangeListener
    {
        public List<(bool, long, long, long)> Changes { get; } = [];
        public List<long> Resets { get; } = [];

        public void OnLevelChanged(bool isBid, long price, long oldQty, long newQty, in EventMeta meta) => Changes.Add((isBid, price, oldQty, newQty));

        public void OnBookReset(long epoch, in EventMeta meta) => Resets.Add(epoch);
    }
}
