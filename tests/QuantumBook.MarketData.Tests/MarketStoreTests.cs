using System.Collections.Immutable;
using QuantumBook.Exchanges;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.OrderBook;
using QuantumBook.MarketData.Pipeline;
using QuantumBook.Exchanges.Live;
using QuantumBook.Storage.Segments;

namespace QuantumBook.MarketData.Tests;

/// <summary>
/// Хранилище этапа 4А (DATABASE_DESIGN.md §3, §7, §8): запись → чтение даёт те же канонические события, книга по файлу
/// совпадает с книгой живого потока, день файла — по времени биржи, повреждённый хвост отрезается.
/// </summary>
public sealed class MarketStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "qb-store-" + Guid.NewGuid().ToString("N"));
    private static readonly InstrumentId Btc = Specs.BinancePerp.Id;
    private static readonly DateOnly Day = new(2026, 12, 2);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static TradeEvent Trade(long timeUs, string id, long price, long qty, Aggressor side = Aggressor.Buy, long? venueSeq = null, bool aggregate = true) => new()
    {
        Instrument = Btc,
        Meta = new EventMeta(timeUs, timeUs + 3, timeUs + 41_000, timeUs / 1000, EventSource.Ws),
        TradeId = id,
        VenueSeq = venueSeq,
        Price = price,
        Qty = qty,
        Aggressor = side,
        IsAggregate = aggregate,
    };

    [Fact]
    public async Task Сделки_читаются_такими_же_как_записаны()
    {
        var t0 = Specs.Day + 3_600_000_000;
        List<TradeEvent> trades =
        [
            Trade(t0, "5000000001", 934_215, 1_250, venueSeq: 5_000_000_001) with { FirstTradeId = 7_000_000_010, LastTradeId = 7_000_000_012, NormalQty = 1_000 },
            Trade(t0, "5000000002", 934_214, 3, Aggressor.Sell, 5_000_000_002) with { FirstTradeId = 7_000_000_013, LastTradeId = 7_000_000_013 },
            Trade(t0 + 1_500, "5000000003", 934_300, 99_999, Aggressor.Unknown, 5_000_000_003) with { Meta = new EventMeta(t0 + 1_500, null, t0 + 1_900, 77, EventSource.Rest, EventFlags.Backfill | EventFlags.GapBefore) },
            Trade(t0 + 1_400, "0099", 934_000, 1, aggregate: true) with { SpecVersion = 2, Meta = new EventMeta(t0 + 1_400, null, t0 + 2_000, 78, EventSource.Ws, EventFlags.Late) },
            Trade(t0 + 9_000, "7d3c1e2a-9b4f-4c61-8a2e-0f1b2c3d4e5f", 1, long.MaxValue / 4, venueSeq: 42),
            Trade(t0 + 9_000, "ABC-123 ü", 2_000_000_000_000, 5, venueSeq: 41),
        ];

        await using (var store = new MarketStore(_root, Btc))
        {
            foreach (var t in trades) store.Publish(t);
        }

        var path = SegmentFormat.FilePath(_root, Btc, Day, SegmentKind.Trades, "agg");
        var read = SegmentReader.ReadTrades(path).ToList();
        Assert.Equal(trades, read);
        var scan = SegmentReader.Scan(path);
        Assert.Null(scan.Problem);
        Assert.Equal(trades.Count, scan.Records);
        Assert.Equal(new SegmentHeader(SegmentKind.Trades, Btc, Day, "agg"), scan.Header);
    }

    [Fact]
    public async Task События_читаются_такими_же_как_записаны()
    {
        var t0 = Specs.Day + 60_000_000;
        var stream = new StreamKey(Btc, "trade", "agg");
        List<MarketEvent> events =
        [
            new FundingEvent { Instrument = Btc, Meta = new EventMeta(t0, t0, t0 + 10, 1, EventSource.Ws), Rate = 0.000100m, NextFundingTimeUs = t0 + 28_800_000_000, IntervalHours = 8, Predicted = true, MarkPrice = 93421.53m, IndexPrice = 93420.01000000m },
            new FundingEvent { Instrument = Btc, Meta = new EventMeta(t0 + 1, null, t0 + 11, 2, EventSource.Rest), Rate = -0.0000375m },
            new OpenInterestEvent { Instrument = Btc, Meta = new EventMeta(t0 + 2, null, t0 + 12, 3, EventSource.Rest), OpenInterest = 81234.567m, OpenInterestValue = 7_589_123_456.78m, Granularity = OpenInterestGranularity.Poll },
            new LiquidationEvent { Instrument = Btc, Meta = new EventMeta(t0 + 3, t0 + 3, t0 + 13, 4, EventSource.Ws, EventFlags.Incomplete), LiquidatedSide = PositionSide.LongPosition, Price = 933_000, Qty = 12, PriceKind = LiquidationPriceKind.Average, Completeness = LiquidationCompleteness.Sampled },
            new QualityEvent { Instrument = Btc, Meta = new EventMeta(t0 + 4, null, t0 + 14, 5, EventSource.Derived), Stream = stream, State = StreamState.Gap, FromUs = t0 - 5_000_000, ToUs = t0 + 4, Reason = "пропуск 3 агрегатов", Recovered = false },
            new QualityEvent { Instrument = Btc, Meta = new EventMeta(t0 + 5, null, t0 + 15, 6, EventSource.Derived), Stream = stream, State = StreamState.Syncing, FromUs = t0 + 5, Reason = "subscribe" },
        ];

        await using (var store = new MarketStore(_root, Btc))
        {
            foreach (var e in events) store.Publish(e);
            store.Publish(new CandleEvent { Instrument = Btc, Meta = new EventMeta(t0, null, t0, 9, EventSource.Rest), Interval = "1m", OpenTimeUs = t0, Open = 1, High = 1, Low = 1, Close = 1, Volume = 1, IsClosed = true, Origin = CandleOrigin.Exchange });
        }

        var read = SegmentReader.ReadEvents(SegmentFormat.FilePath(_root, Btc, Day, SegmentKind.Events, string.Empty)).ToList();
        Assert.Equal(events, read);
        Assert.Equal(0.000100m.ToString(System.Globalization.CultureInfo.InvariantCulture), ((FundingEvent)read[0]).Rate.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task День_файла_по_времени_биржи()
    {
        var beforeMidnight = Specs.Day + 86_400_000_000 - 1_000;
        var afterMidnight = Specs.Day + 86_400_000_000 + 1_000;
        await using (var store = new MarketStore(_root, Btc))
        {
            store.Publish(Trade(beforeMidnight, "1", 100, 1));
            store.Publish(Trade(afterMidnight, "2", 100, 1));
            store.Publish(Trade(beforeMidnight + 500, "3", 100, 1) with { Meta = new EventMeta(beforeMidnight + 500, null, afterMidnight + 9_000, 3, EventSource.Rest) });
            store.Publish(Trade(afterMidnight, "4", 100, 1, aggregate: false));
        }

        Assert.Equal(["1", "3"], SegmentReader.ReadTrades(SegmentFormat.FilePath(_root, Btc, Day, SegmentKind.Trades, "agg")).Select(t => t.TradeId));
        Assert.Equal(["2"], SegmentReader.ReadTrades(SegmentFormat.FilePath(_root, Btc, Day.AddDays(1), SegmentKind.Trades, "agg")).Select(t => t.TradeId));
        Assert.Equal(["4"], SegmentReader.ReadTrades(SegmentFormat.FilePath(_root, Btc, Day.AddDays(1), SegmentKind.Trades, "raw")).Select(t => t.TradeId));
        Assert.Equal(2, SegmentReader.DayFiles(_root, Btc, Day.AddDays(1)).Count);
    }

    [Fact]
    public async Task Повреждённый_хвост_отрезается_и_запись_продолжается()
    {
        var t0 = Specs.Day + 1_000_000;
        var path = SegmentFormat.FilePath(_root, Btc, Day, SegmentKind.Trades, "agg");
        await using (var store = new MarketStore(_root, Btc))
        {
            store.Publish(Trade(t0, "1", 100, 1));
            store.Publish(Trade(t0 + 1, "2", 101, 1));
        }

        var goodLength = new FileInfo(path).Length;
        await using (var tail = new FileStream(path, FileMode.Append))
        {
            await tail.WriteAsync(new byte[] { 0x51, 0x53, 0x42, 0x31, 9, 9, 9 }, TestContext.Current.CancellationToken); // обрыв на заголовке блока
        }

        Assert.Equal("незаконченный заголовок блока", SegmentReader.Scan(path).Problem);
        MarketStoreStatus status;
        await using (var store = new MarketStore(_root, Btc))
        {
            store.Publish(Trade(t0 + 2, "3", 102, 1));
            await WaitUntil(() => store.Status.Recovered is not null);
            status = store.Status;
        }

        Assert.Contains("отрезан повреждённый хвост 7 байт", status.Recovered, StringComparison.Ordinal);
        Assert.Equal(["1", "2", "3"], SegmentReader.ReadTrades(path).Select(t => t.TradeId));
        var scan = SegmentReader.Scan(path);
        Assert.Null(scan.Problem);
        Assert.True(scan.ValidLength > goodLength);
        Assert.Equal(2, scan.Blocks);
    }

    [Fact]
    public async Task Повреждённый_блок_не_читается_дальше()
    {
        var t0 = Specs.Day + 1_000_000;
        var path = SegmentFormat.FilePath(_root, Btc, Day, SegmentKind.Trades, "agg");
        await using (var store = new MarketStore(_root, Btc))
        {
            store.Publish(Trade(t0, "1", 100, 1));
        }

        var bytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);
        Assert.Equal("CRC блока не совпадает", SegmentReader.Scan(path).Problem);
        Assert.Empty(SegmentReader.ReadTrades(path));
    }

    [Theory]
    [InlineData("binance-futures")]
    [InlineData("bybit-full")]
    public async Task Книга_по_файлу_совпадает_с_живой(string ruleName)
    {
        for (var run = 0; run < 40; run++)
        {
            var root = Path.Combine(_root, ruleName + run);
            var (numbering, spec, kind, rule) = ruleName == "binance-futures"
                ? (Numbering.BinanceFutures, Specs.BinancePerp, BookKind.Diff, (IBookSyncRule)new BinanceFuturesDiffRule())
                : (Numbering.Bybit, Specs.BybitPerp, BookKind.Full, new BybitFullRule());
            var rng = Seeds.For(run);
            var sim = new BookSimulator(rng, numbering, spec, kind);
            var key = Specs.Key(spec, "book", kind.ToString());
            BookFeed feed;
            var resynced = false;
            await using (var store = new MarketStore(root, spec.Id, options: new MarketStoreOptions { CheckpointEveryUs = 150 + rng.Next(0, 300), BlockRecords = 7 + rng.Next(0, 50) }))
            {
                BookFeed? holder = null;
                var listener = store.CreateBookListener(key, () => holder!.Book);
                feed = new BookFeed(key, 1, rule, new EventCollector(), listener: listener);
                holder = feed;

                long seq = 0;
                feed.Handle(sim.Snapshot(++seq));
                var damageAt = rng.Next(20, 60);
                for (var i = 0; i < 120; i++)
                {
                    var delta = sim.NextDelta(++seq);
                    if (i == damageAt) continue; // потеря события → пересинхронизация
                    feed.Handle(delta);
                    if (feed.State == BookState.Resyncing && feed.SnapshotRequested && i > damageAt + 3)
                    {
                        resynced = true;
                        feed.Handle(sim.Snapshot(++seq));
                    }
                }
            }

            Assert.True(resynced, $"прогон {run}: пересинхронизации не было");
            Assert.Equal(BookState.Live, feed.State);
            var path = SegmentFormat.FilePath(root, spec.Id, RawJournalDay(), SegmentKind.Book, kind.ToString());
            var records = SegmentReader.ReadBook(path).ToList();
            Assert.IsType<BookCheckpoint>(records[0]);
            Assert.Contains(records, r => r is BookCheckpoint { Reason: BookCheckpointReason.Cleared });
            Assert.Contains(records, r => r is BookCheckpoint { Reason: BookCheckpointReason.Periodic });

            // Остановка записи: книга «очищена» на время последнего события — дальше она неизвестна.
            var end = Assert.IsType<BookCheckpoint>(records[^1]);
            Assert.Equal(BookCheckpointReason.Cleared, end.Reason);
            Assert.Equal(EventSource.Derived, end.Meta.Source);
            Assert.Equal(records[^2].Meta.EventTimeUs, end.Meta.EventTimeUs);

            var replay = new BookReplay(kind.ToString());
            foreach (var r in records.SkipLast(1)) replay.Apply(r);
            replay.Complete();
            Assert.True(replay.Known);
            Assert.Equal(feed.Epoch, replay.Epoch);
            Assert.Equal(feed.Book.Bids.Levels(), replay.Book.Bids.Levels());
            Assert.Equal(feed.Book.Asks.Levels(), replay.Book.Asks.Levels());
        }
    }

    /// <summary>Время симулятора стакана — микросекунды от 1970-01-01.</summary>
    private static DateOnly RawJournalDay() => new(1970, 1, 1);

    [Fact]
    public async Task Новый_день_книги_начинается_с_контрольного_снимка()
    {
        var key = new StreamKey(Btc, "book", "depth_2");
        var book = new L2Book();
        book.Load([new PriceLevel(100, 5), new PriceLevel(99, 7)], [new PriceLevel(101, 3), new PriceLevel(102, 4)]);
        var t0 = Specs.Day + 86_400_000_000 - 10;
        await using (var store = new MarketStore(_root, Btc))
        {
            var listener = store.CreateBookListener(key, () => book)!;
            listener.OnBookReset(1, new EventMeta(t0, null, t0, 1, EventSource.Ws));
            Change(listener, book, true, 100, 6, t0 + 5, 2);
            Change(listener, book, false, 101, 0, t0 + 20, 3); // уже следующий день
            Change(listener, book, true, 98, 1, t0 + 20, 3); // то же событие: третий бид выйдет за глубину 2
            Change(listener, book, true, 99, 8, t0 + 1, 4); // позднее событие прошлого дня — в текущий файл
        }

        var first = SegmentReader.ReadBook(SegmentFormat.FilePath(_root, Btc, Day, SegmentKind.Book, "depth_2")).ToList();
        Assert.Equal(2, first.Count);
        Assert.Equal(BookCheckpointReason.Snapshot, ((BookCheckpoint)first[0]).Reason);
        Assert.Equal(new BookChange(new EventMeta(t0 + 5, null, t0 + 5, 2, EventSource.Ws), true, 100, 6), first[1]);

        var second = SegmentReader.ReadBook(SegmentFormat.FilePath(_root, Btc, Day.AddDays(1), SegmentKind.Book, "depth_2")).ToList();
        var start = Assert.IsType<BookCheckpoint>(second[0]);
        Assert.Equal(BookCheckpointReason.FileStart, start.Reason);
        Assert.Equal([new PriceLevel(102, 4)], start.Asks.ToArray()); // снимок уже включает изменение, на котором сделан
        Assert.Equal(4, second.Count);
        Assert.Equal(BookCheckpointReason.Cleared, ((BookCheckpoint)second[^1]).Reason);

        var replay = new BookReplay("depth_2");
        foreach (var r in second.SkipLast(1)) replay.Apply(r);
        replay.Complete();
        Assert.True(replay.Known);
        Assert.Equal([new PriceLevel(100, 6), new PriceLevel(99, 8)], replay.Book.Bids.Levels());
        replay.Apply(second[^1]);
        Assert.False(replay.Known);
    }

    private static void Change(IBookChangeListener listener, L2Book book, bool isBid, long price, long qty, long timeUs, long seq)
    {
        var old = (isBid ? book.Bids : book.Asks).Set(price, qty);
        listener.OnLevelChanged(isBid, price, old, qty, new EventMeta(timeUs, null, timeUs, seq, EventSource.Ws));
    }

    private static string Ms(long us) => (us / 1000).ToString(System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task Актор_пишет_в_хранилище_то_же_что_видит_сам()
    {
        var spec = Specs.BinancePerp;
        var t0 = Specs.Day + 1_000_000;
        var book = Specs.Key(spec, "book", "diff");
        var trades = Specs.Key(spec, "trade", "agg");
        var output = new EventCollector();
        InstrumentActor actor;
        await using (var store = new MarketStore(_root, spec.Id))
        {
            actor = new InstrumentActor(spec, LiveFeeds.For(spec).Select(f => f.Binding), new FakeRequests(), new FanOutSink(output, store), new InstrumentActorOptions { BookListeners = store });
            actor.Process(ActorInput.Up(book, t0), t0);
            actor.Process(ActorInput.Up(trades, t0), t0);
            actor.Process(ActorInput.OfFrame(Frames.Of(book, t0 + 100_000, 1, Depth(101, 110, 100, t0 + 50_000, """["60000.0","1.000"]""", """["60000.1","2.000"]"""))), t0 + 100_000);
            actor.Process(ActorInput.OfFrame(Frames.Of(book, t0 + 200_000, 2, """{"lastUpdateId":105,"E":1796169601150,"T":1796169601150,"bids":[["59999.9","1.000"]],"asks":[["60000.2","3.000"]]}""", EventSource.Rest)), t0 + 200_000);
            actor.Process(ActorInput.OfFrame(Frames.Of(book, t0 + 300_000, 3, Depth(111, 115, 110, t0 + 250_000, """["60000.0","1.500"]""", """["60000.1","0"]"""))), t0 + 300_000);
            actor.Process(ActorInput.OfFrame(Frames.Of(trades, t0 + 310_000, 4, Agg(1000, t0 + 305_000, "60000.0", "0.010", false))), t0 + 310_000);
            actor.Process(ActorInput.OfFrame(Frames.Of(trades, t0 + 320_000, 5, Agg(1001, t0 + 315_000, "60000.1", "0.020", true))), t0 + 320_000);
            actor.Process(ActorInput.Tick(t0 + 400_000), t0 + 400_000);
        }

        var stored = SegmentReader.ReadTrades(SegmentFormat.FilePath(_root, spec.Id, Day, SegmentKind.Trades, "agg")).ToList();
        Assert.Equal(output.Events.OfType<TradeEvent>(), stored);
        Assert.Equal(2, stored.Count);
        var events = SegmentReader.ReadEvents(SegmentFormat.FilePath(_root, spec.Id, Day, SegmentKind.Events, string.Empty)).ToList();
        Assert.Equal(output.Events.Where(e => e is QualityEvent), events);

        var records = SegmentReader.ReadBook(SegmentFormat.FilePath(_root, spec.Id, Day, SegmentKind.Book, "diff")).ToList();
        var replay = new BookReplay("diff");
        foreach (var r in records.SkipLast(1)) replay.Apply(r);
        replay.Complete();
        var live = actor.BookOf(book)!.Book;
        Assert.Equal(live.Bids.Levels(), replay.Book.Bids.Levels());
        Assert.Equal(live.Asks.Levels(), replay.Book.Asks.Levels());
        Assert.Equal([new PriceLevel(600_000, 1_500), new PriceLevel(599_999, 1_000)], replay.Book.Bids.Levels());
    }

    private static string Depth(long u0, long u1, long pu, long timeUs, string bid, string ask)
        => $$$"""{"stream":"btcusdt@depth@100ms","data":{"e":"depthUpdate","E":{{{Ms(timeUs)}}},"T":{{{Ms(timeUs)}}},"s":"BTCUSDT","U":{{{u0}}},"u":{{{u1}}},"pu":{{{pu}}},"b":[{{{bid}}}],"a":[{{{ask}}}]}}""";

    private static string Agg(long id, long timeUs, string price, string qty, bool buyerMaker)
        => $$$"""{"stream":"btcusdt@aggTrade","data":{"e":"aggTrade","E":{{{Ms(timeUs)}}},"a":{{{id}}},"s":"BTCUSDT","p":"{{{price}}}","q":"{{{qty}}}","f":{{{id * 3}}},"l":{{{id * 3}}},"T":{{{Ms(timeUs)}}},"m":{{{(buyerMaker ? "true" : "false")}}}}}""";

    [Fact]
    public void Заголовок_файла_проверяется()
    {
        var header = SegmentFormat.FileHeader(SegmentKind.Book, Btc, Day, "diff");
        Assert.Equal(header.Length, SegmentFormat.ReadFileHeader(header, out var parsed));
        Assert.Equal(new SegmentHeader(SegmentKind.Book, Btc, Day, "diff"), parsed);
        Assert.Equal(-1, SegmentFormat.ReadFileHeader(header.AsSpan(0, header.Length - 1), out _));
        Assert.Equal(-1, SegmentFormat.ReadFileHeader(SegmentFormat.FileHeader(SegmentKind.Book, Btc, Day, string.Empty), out _));
        Assert.Throws<ArgumentException>(() => SegmentFormat.FileName(SegmentKind.Trades, "../x"));
        Assert.Equal(Path.Combine(_root, "binance", "linear_perp", "BTCUSDT", "2026", "12", "02", "book-diff.qbb"), SegmentFormat.FilePath(_root, Btc, Day, SegmentKind.Book, "diff"));
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(10, TestContext.Current.CancellationToken);
    }
}
