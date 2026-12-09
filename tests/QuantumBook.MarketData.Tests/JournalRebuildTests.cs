using System.Globalization;
using QuantumBook.Exchanges.Live;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;
using QuantumBook.Recorder;
using QuantumBook.Storage.RawJournal;
using QuantumBook.Storage.Segments;

namespace QuantumBook.MarketData.Tests;

/// <summary>
/// Пересборка хранилища из сырого журнала (STAGE_04.md, 4А.5): то же, что вживую (ADR-0004); новая сессия записи —
/// новый актор и книга «очищена» между ними; день перехода — только часть до живой записи, она ставится первой.
/// </summary>
public sealed class JournalRebuildTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "qb-rebuild-" + Guid.NewGuid().ToString("N"));
    private static readonly InstrumentSpec Spec = Specs.BinancePerp;
    private static readonly DateOnly Day = new(2026, 12, 2);
    private static readonly StreamKey Book = Specs.Key(Spec, "book", "diff");
    private static readonly StreamKey Trades = Specs.Key(Spec, "trade", "agg");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static string Ms(long us) => (us / 1000).ToString(CultureInfo.InvariantCulture);

    private static string Depth(long u0, long u1, long pu, long timeUs, string bid, string ask)
        => $$$"""{"stream":"btcusdt@depth@100ms","data":{"e":"depthUpdate","E":{{{Ms(timeUs)}}},"T":{{{Ms(timeUs)}}},"s":"BTCUSDT","U":{{{u0}}},"u":{{{u1}}},"pu":{{{pu}}},"b":[{{{bid}}}],"a":[{{{ask}}}]}}""";

    private static string Snapshot(long id, long timeUs, string bid, string ask)
        => $$$"""{"lastUpdateId":{{{id}}},"E":{{{Ms(timeUs)}}},"T":{{{Ms(timeUs)}}},"bids":[{{{bid}}}],"asks":[{{{ask}}}]}""";

    private static string Agg(long id, long timeUs, string price, string qty)
        => $$$"""{"stream":"btcusdt@aggTrade","data":{"e":"aggTrade","E":{{{Ms(timeUs)}}},"a":{{{id}}},"s":"BTCUSDT","p":"{{{price}}}","q":"{{{qty}}}","f":{{{id * 3}}},"l":{{{id * 3}}},"T":{{{Ms(timeUs)}}},"m":false}}""";

    /// <summary>Одна сессия записи: подключение (номера 1 и 2), стакан со снимком, сделки (номера с 3).</summary>
    private static List<ActorInput> Session(long t0, long firstTrade, long u0)
    {
        var seq = 2L;
        RawFrame F(StreamKey s, long dt, string json, EventSource source = EventSource.Ws) => Frames.Of(s, t0 + dt, ++seq, json, source);
        return
        [
            ActorInput.Up(Book, t0),
            ActorInput.Up(Trades, t0),
            ActorInput.OfFrame(F(Book, 100_000, Depth(u0 + 1, u0 + 10, u0, t0 + 50_000, """["60000.0","1.000"]""", """["60000.1","2.000"]"""))),
            ActorInput.OfFrame(F(Book, 200_000, Snapshot(u0 + 5, t0 + 150_000, """["59999.9","1.000"]""", """["60000.2","3.000"]"""), EventSource.Rest)),
            ActorInput.OfFrame(F(Book, 300_000, Depth(u0 + 11, u0 + 15, u0 + 10, t0 + 250_000, """["60000.0","1.500"]""", """["60000.1","0"]"""))),
            ActorInput.OfFrame(F(Trades, 310_000, Agg(firstTrade, t0 + 305_000, "60000.0", "0.010"))),
            ActorInput.OfFrame(F(Trades, 2_500_000, Agg(firstTrade + 1, t0 + 2_400_000, "60000.1", "0.020"))),
            ActorInput.OfFrame(F(Book, 3_000_000, Depth(u0 + 16, u0 + 20, u0 + 15, t0 + 2_900_000, """["59999.8","4.000"]""", ""))),
        ];
    }

    private async Task WriteJournal(params List<ActorInput>[] sessions)
    {
        await using var journal = new RawJournalWriter(_root, Spec.Id, options: new RawJournalOptions { KeepDays = 100_000 });
        foreach (var session in sessions)
        {
            var seq = 0L;
            foreach (var input in session)
            {
                seq++;
                if (input.Kind == ActorInputKind.Frame) journal.Write(input.Frame);
                else journal.WriteControl(input, seq);
            }
        }
    }

    /// <summary>Как вживую: тот же актор, те же входы, такты раз в секунду.</summary>
    private static (List<TradeEvent> Trades, MarketData.OrderBook.L2Book Book) Live(List<ActorInput> session)
    {
        var output = new EventCollector();
        var actor = new InstrumentActor(Spec, LiveFeeds.For(Spec).Select(f => f.Binding), new FakeRequests(), output);
        var next = session[0].TimeUs + 1_000_000;
        foreach (var input in session)
        {
            while (next <= input.TimeUs)
            {
                actor.Process(ActorInput.Tick(next), next);
                next += 1_000_000;
            }

            actor.Process(input, input.TimeUs);
        }

        return ([.. output.Events.OfType<TradeEvent>()], actor.BookOf(Book)!.Book);
    }

    [Fact]
    public async Task День_без_хранилища_пересобирается_целиком_по_сессиям()
    {
        var first = Session(Specs.Day + 3_600_000_000, 1000, 100);
        var second = Session(Specs.Day + 7_200_000_000, 2000, 500);
        await WriteJournal(first, second);

        var plan = JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), DateTime.UtcNow);
        Assert.Equal([new RebuildDay(Day, null)], plan);
        Assert.Empty(JournalRebuild.Plan(_root, Spec.Id, Day, DateTime.UtcNow)); // сегодняшний день не трогаем

        var result = JournalRebuild.Rebuild(_root, Spec, plan, cancel: TestContext.Current.CancellationToken);
        Assert.Empty(result.Problems);
        Assert.Equal(2, result.Sessions);
        Assert.Equal(first.Count + second.Count, result.Records);
        Assert.Empty(Directory.GetDirectories(Path.Combine(_root, JournalRebuild.TempDirectory)));

        var trades = SegmentReader.ReadTrades(SegmentFormat.FilePath(_root, Spec.Id, Day, SegmentKind.Trades, "agg")).ToList();
        var (liveFirst, _) = Live(first);
        var (liveSecond, bookSecond) = Live(second);
        Assert.Equal([.. liveFirst, .. liveSecond], trades);

        var records = SegmentReader.ReadBook(SegmentFormat.FilePath(_root, Spec.Id, Day, SegmentKind.Book, "diff")).ToList();
        var reasons = records.OfType<BookCheckpoint>().Select(c => c.Reason).ToList();
        Assert.Equal([BookCheckpointReason.Snapshot, BookCheckpointReason.Cleared, BookCheckpointReason.Snapshot, BookCheckpointReason.Cleared], reasons);

        var replay = new BookReplay("diff");
        foreach (var r in records.SkipLast(1)) replay.Apply(r);
        replay.Complete();
        Assert.Equal(bookSecond.Bids.Levels(), replay.Book.Bids.Levels());
        Assert.Equal(bookSecond.Asks.Levels(), replay.Book.Asks.Levels());

        // Повторно уже нечего: в дне есть файл стакана, и он начат с начала журнала.
        Assert.Empty(JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), DateTime.UtcNow.AddHours(1)));
    }

    [Fact]
    public async Task День_перехода_пересобирается_до_живой_записи_и_ставится_первым()
    {
        var before = Session(Specs.Day + 3_600_000_000, 1000, 100);
        var liveStart = Specs.Day + 7_200_000_000;
        var live = Session(liveStart, 2000, 500);
        await WriteJournal(before, live);

        // Живая запись новой версии (хранилище) началась со второй сессии.
        await using (var store = new MarketStore(_root, Spec.Id))
        {
            var actor = new InstrumentActor(Spec, LiveFeeds.For(Spec).Select(f => f.Binding), new FakeRequests(), store, new InstrumentActorOptions { BookListeners = store });
            foreach (var input in live) actor.Process(input, input.TimeUs);
        }

        var tradeFile = SegmentFormat.FilePath(_root, Spec.Id, Day, SegmentKind.Trades, "agg");
        var firstLive = SegmentReader.ReadTrades(tradeFile).First().Meta.RecvTimeUs;
        var plan = JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), DateTime.UtcNow.AddHours(1));
        var part = Assert.Single(plan);
        Assert.Equal(Day, part.Day);
        Assert.True(part.BeforeRecvUs <= firstLive);
        Assert.Empty(JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), DateTime.UtcNow)); // файлы только что менялись — позже

        var result = JournalRebuild.Rebuild(_root, Spec, plan, cancel: TestContext.Current.CancellationToken);
        Assert.Empty(result.Problems);
        Assert.Equal(1, result.Sessions);
        Assert.Equal(before.Count, result.Records);

        Assert.Equal(["1000", "1001", "2000", "2001"], SegmentReader.ReadTrades(tradeFile).Select(t => t.TradeId));
        var book = SegmentReader.ReadBook(SegmentFormat.FilePath(_root, Spec.Id, Day, SegmentKind.Book, "diff")).ToList();
        Assert.Equal(
            [BookCheckpointReason.Snapshot, BookCheckpointReason.Cleared, BookCheckpointReason.Snapshot, BookCheckpointReason.Cleared],
            book.OfType<BookCheckpoint>().Select(c => c.Reason));
        var split = book.FindIndex(r => r.Meta.RecvTimeUs >= liveStart);
        Assert.True(split > 0);
        Assert.All(book.Take(split), r => Assert.True(r.Meta.RecvTimeUs < liveStart)); // восстановленная часть — первой
        Assert.All(book.Skip(split), r => Assert.True(r.Meta.RecvTimeUs >= liveStart));
        Assert.Empty(JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), DateTime.UtcNow.AddHours(1)));
    }

    [Fact]
    public void Без_журнала_пересобирать_нечего()
    {
        Assert.Empty(JournalRebuild.Plan(_root, Spec.Id, Day, DateTime.UtcNow));
        var result = JournalRebuild.Rebuild(_root, Spec, [], cancel: TestContext.Current.CancellationToken);
        Assert.Empty(result.Days);
    }
}
