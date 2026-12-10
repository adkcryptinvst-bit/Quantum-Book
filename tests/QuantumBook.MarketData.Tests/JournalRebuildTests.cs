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
/// новый актор и книга «очищена» между ними; день перехода — только часть до живой записи, она ставится первой;
/// повтор и прерванный перенос ничего не задваивают и не теряют.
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

    /// <summary>
    /// Одна сессия записи: подключение (номера 1 и 2), стакан со снимком, сделки (номера с 3). <paramref name="skewUs"/> —
    /// насколько часы биржи впереди часов ПК.
    /// </summary>
    private static List<ActorInput> Session(long t0, long firstTrade, long u0, long skewUs = 0)
    {
        var seq = 2L;
        var x = t0 + skewUs;
        RawFrame F(StreamKey s, long dt, string json, EventSource source = EventSource.Ws) => Frames.Of(s, t0 + dt, ++seq, json, source);
        return
        [
            ActorInput.Up(Book, t0),
            ActorInput.Up(Trades, t0),
            ActorInput.OfFrame(F(Book, 100_000, Depth(u0 + 1, u0 + 10, u0, x + 50_000, """["60000.0","1.000"]""", """["60000.1","2.000"]"""))),
            ActorInput.OfFrame(F(Book, 200_000, Snapshot(u0 + 5, x + 150_000, """["59999.9","1.000"]""", """["60000.2","3.000"]"""), EventSource.Rest)),
            ActorInput.OfFrame(F(Book, 300_000, Depth(u0 + 11, u0 + 15, u0 + 10, x + 250_000, """["60000.0","1.500"]""", """["60000.1","0"]"""))),
            ActorInput.OfFrame(F(Trades, 310_000, Agg(firstTrade, x + 305_000, "60000.0", "0.010"))),
            ActorInput.OfFrame(F(Trades, 2_500_000, Agg(firstTrade + 1, x + 2_400_000, "60000.1", "0.020"))),
            ActorInput.OfFrame(F(Book, 3_000_000, Depth(u0 + 16, u0 + 20, u0 + 15, x + 2_900_000, """["59999.8","4.000"]""", ""))),
        ];
    }

    private async Task RecordLive(List<ActorInput> live)
    {
        await using var store = new MarketStore(_root, Spec.Id);
        var actor = new InstrumentActor(Spec, LiveFeeds.For(Spec).Select(f => f.Binding), new FakeRequests(), store, new InstrumentActorOptions { BookListeners = store });
        foreach (var input in live) actor.Process(input, input.TimeUs);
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

    private static readonly long TickUs = ActorRunner.DefaultTick.Ticks / 10;

    /// <summary>Как вживую: тот же актор, те же входы, такты с шагом живого таймера.</summary>
    private static (List<TradeEvent> Trades, MarketData.OrderBook.L2Book Book) Live(List<ActorInput> session)
    {
        var output = new EventCollector();
        var actor = new InstrumentActor(Spec, LiveFeeds.For(Spec).Select(f => f.Binding), new FakeRequests(), output);
        var next = session[0].TimeUs + TickUs;
        foreach (var input in session)
        {
            while (next <= input.TimeUs)
            {
                actor.Process(ActorInput.Tick(next), next);
                next += TickUs;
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

        var plan = JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), DateTime.UtcNow.AddHours(1));
        Assert.Equal([new RebuildDay(Day, null)], plan);
        Assert.Empty(JournalRebuild.Plan(_root, Spec.Id, Day, DateTime.UtcNow.AddHours(1))); // сегодняшний день не трогаем
        Assert.Empty(JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), DateTime.UtcNow)); // журнал только что писался — позже

        var result = await JournalRebuild.RebuildAsync(_root, Spec, plan, cancel: TestContext.Current.CancellationToken);
        Assert.Empty(result.Problems);
        Assert.Empty(result.Notes);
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

        // Повторно уже нечего: день отмечен перенесённым, а без отметки файлы дня начаты с начала журнала.
        Assert.Empty(JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), DateTime.UtcNow.AddHours(1)));
        File.Delete(RebuildMarks.PathOf(_root, Spec.Id));
        Assert.Empty(JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), DateTime.UtcNow.AddHours(1)));
    }

    [Fact]
    public async Task Дозаполнение_из_архива_не_делает_день_неполным_и_не_запускает_пересборку()
    {
        var session = Session(Specs.Day + 3_600_000_000, 1000, 100);
        await WriteJournal(session);
        await RecordLive(session); // живая запись с начала журнала
        foreach (var file in Directory.GetFiles(SegmentFormat.DayDirectory(_root, Spec.Id, Day))) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-2));
        File.SetLastWriteTimeUtc(RawJournalFormat.FilePath(_root, Spec.Id, Day), DateTime.UtcNow.AddHours(-2));
        Assert.Empty(JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), DateTime.UtcNow));
        Assert.Contains(Day, JournalRebuild.Settled(_root, Spec.Id, Day.AddDays(1)));

        // Дозаполнение начинается с недостающей сделки вечером (и только что записано) — это не поздний старт записи.
        using (var fill = TradeFillWriter.Begin(_root, Spec.Id, Day, "agg"))
        {
            fill.Add(Exchanges.Archive.TradeArchives.ToEvent(Spec, new Exchanges.Archive.ArchiveTrade(5000, Specs.Day + (20 * 3_600_000_000L), 600_000, 10, Aggressor.Buy, "5000")));
            fill.Commit();
        }

        Assert.Empty(JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), DateTime.UtcNow));
        Assert.Contains(Day, JournalRebuild.Settled(_root, Spec.Id, Day.AddDays(1)));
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

        var result = await JournalRebuild.RebuildAsync(_root, Spec, plan, cancel: TestContext.Current.CancellationToken);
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
    public async Task Бюджет_удаляет_журнал_только_за_дни_целиком_в_хранилище()
    {
        await WriteJournal(Session(Specs.Day + 3_600_000_000, 1000, 100));
        Assert.Empty(JournalRebuild.Settled(_root, Spec.Id, Day.AddDays(1))); // хранилища дня нет

        var plan = JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), DateTime.UtcNow.AddHours(1));
        await JournalRebuild.RebuildAsync(_root, Spec, plan, cancel: TestContext.Current.CancellationToken);
        Assert.Equal([Day], JournalRebuild.Settled(_root, Spec.Id, Day.AddDays(1))); // перенесён
        Assert.Empty(JournalRebuild.Settled(_root, Spec.Id, Day)); // сегодняшний — никогда

        // Без отметок: файлы дня начаты с начала журнала — годится; файл дня не читается — нет (решение по дню
        // запоминается по размерам и времени файлов и пересматривается, когда они меняются).
        File.Delete(RebuildMarks.PathOf(_root, Spec.Id));
        var cache = new Dictionary<(InstrumentId, DateOnly), (string Key, bool Settled)>();
        Assert.Equal([Day], JournalRebuild.Settled(_root, Spec.Id, Day.AddDays(1), cache));
        Assert.True(Assert.Single(cache).Value.Settled);
        Assert.Equal([Day], JournalRebuild.Settled(_root, Spec.Id, Day.AddDays(1), cache));
        var trades = SegmentFormat.FilePath(_root, Spec.Id, Day, SegmentKind.Trades, "agg");
        var bytes = File.ReadAllBytes(trades);
        bytes[0] ^= 0xFF;
        File.WriteAllBytes(trades, bytes);
        File.SetLastWriteTimeUtc(trades, DateTime.UtcNow.AddMinutes(1));
        Assert.Empty(JournalRebuild.Settled(_root, Spec.Id, Day.AddDays(1), cache));
        Assert.False(Assert.Single(cache).Value.Settled);
    }

    [Fact]
    public async Task Испорченные_отметки_запрещают_удаление_журнала()
    {
        await WriteJournal(Session(Specs.Day + 3_600_000_000, 1000, 100));
        await RecordLive(Session(Specs.Day + 3_600_000_000, 1000, 100));
        Assert.Equal([Day], JournalRebuild.Settled(_root, Spec.Id, Day.AddDays(1)));

        // Прерванный перенос без отметки не отличить от полного: пока лежит rebuild.json.bad, журнал не удаляется.
        File.WriteAllText(RebuildMarks.PathOf(_root, Spec.Id), "{ испорчено");
        Assert.Empty(JournalRebuild.Settled(_root, Spec.Id, Day.AddDays(1)));
        Assert.True(File.Exists(RebuildMarks.PathOf(_root, Spec.Id) + ".bad"));
        Assert.Empty(JournalRebuild.Settled(_root, Spec.Id, Day.AddDays(1)));
    }

    [Fact]
    public async Task День_перехода_и_прерванный_перенос_не_годятся_для_удаления_журнала()
    {
        var before = Session(Specs.Day + 3_600_000_000, 1000, 100);
        var live = Session(Specs.Day + 7_200_000_000, 2000, 500);
        await WriteJournal(before, live);
        await RecordLive(live);

        Assert.Empty(JournalRebuild.Settled(_root, Spec.Id, Day.AddDays(1))); // живая запись началась позже журнала
        RebuildMarks.Save(_root, Spec.Id, new RebuildMark(Day, Specs.Day + 7_200_000_000, Done: false));
        Assert.Empty(JournalRebuild.Settled(_root, Spec.Id, Day.AddDays(1)));
        RebuildMarks.Save(_root, Spec.Id, new RebuildMark(Day, Specs.Day + 7_200_000_000, Done: true));
        Assert.Equal([Day], JournalRebuild.Settled(_root, Spec.Id, Day.AddDays(1)));
    }

    [Fact]
    public async Task Без_журнала_пересобирать_нечего()
    {
        Assert.Empty(JournalRebuild.Plan(_root, Spec.Id, Day, DateTime.UtcNow));
        var result = await JournalRebuild.RebuildAsync(_root, Spec, [], cancel: TestContext.Current.CancellationToken);
        Assert.Empty(result.Days);
    }

    [Fact]
    public void Номера_не_по_порядку_внутри_сессии_не_новая_сессия()
    {
        // Два соединения берут номера из одного счётчика: в журнале 101 может прийти после 102 в ту же миллисекунду.
        Assert.False(JournalRebuild.IsNewSession(101, 5_000_000, 102, 5_000_100));
        Assert.False(JournalRebuild.IsNewSession(90_000, 5_000_000, 100_000, 5_000_000));
        // Новый запуск записи: номера с начала и перерыв по времени — или падение номера на сотни тысяч.
        Assert.True(JournalRebuild.IsNewSession(1, 20_000_000, 5_000, 5_000_000));
        Assert.True(JournalRebuild.IsNewSession(1, 5_000_100, 5_000_000, 5_000_000));
        Assert.False(JournalRebuild.IsNewSession(103, 5_000_000, 102, 4_000_000));
    }

    [Fact]
    public async Task Переставленные_номера_в_журнале_не_рвут_книгу()
    {
        var session = Session(Specs.Day + 3_600_000_000, 1000, 100);
        // Сделка взяла номер раньше стакана, а в журнал попала после: номер в журнале «назад».
        var book = session[4].Frame;
        var trade = session[5].Frame;
        session[4] = ActorInput.OfFrame(book with { RecvSeq = trade.RecvSeq });
        session[5] = ActorInput.OfFrame(trade with { RecvSeq = book.RecvSeq });
        await using (var journal = new RawJournalWriter(_root, Spec.Id, options: new RawJournalOptions { KeepDays = 100_000 }))
        {
            var seq = 0L;
            foreach (var input in session)
            {
                seq++;
                if (input.Kind == ActorInputKind.Frame) journal.Write(input.Frame);
                else journal.WriteControl(input, seq);
            }
        }

        var result = await JournalRebuild.RebuildAsync(_root, Spec, JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), DateTime.UtcNow.AddHours(1)), cancel: TestContext.Current.CancellationToken);
        Assert.Empty(result.Problems);
        Assert.Equal(1, result.Sessions);
        var reasons = SegmentReader.ReadBook(SegmentFormat.FilePath(_root, Spec.Id, Day, SegmentKind.Book, "diff")).OfType<BookCheckpoint>().Select(c => c.Reason);
        Assert.Equal([BookCheckpointReason.Snapshot, BookCheckpointReason.Cleared], reasons);
    }

    [Fact]
    public async Task День_без_стакана_при_повторе_не_задваивает_сделки()
    {
        // Сессия без снимка стакана: книга так и не загрузилась, файла стакана нет — только сделки и отметки.
        var session = Session(Specs.Day + 3_600_000_000, 1000, 100).Where(i => i.Kind != ActorInputKind.Frame || i.Frame.Stream == Trades).ToList();
        await WriteJournal(session);
        var tradeFile = SegmentFormat.FilePath(_root, Spec.Id, Day, SegmentKind.Trades, "agg");
        var later = DateTime.UtcNow.AddHours(1);

        await JournalRebuild.RebuildAsync(_root, Spec, JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), later), cancel: TestContext.Current.CancellationToken);
        Assert.False(File.Exists(SegmentFormat.FilePath(_root, Spec.Id, Day, SegmentKind.Book, "diff")));
        Assert.Equal(["1000", "1001"], SegmentReader.ReadTrades(tradeFile).Select(t => t.TradeId));

        Assert.Empty(JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), later));
        File.Delete(RebuildMarks.PathOf(_root, Spec.Id));
        Assert.Empty(JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), later));

        // Даже заказанный заново целиком день не соединяется второй раз.
        var again = await JournalRebuild.RebuildAsync(_root, Spec, [new RebuildDay(Day, null)], cancel: TestContext.Current.CancellationToken);
        Assert.Empty(again.Problems);
        Assert.Equal(["1000", "1001"], SegmentReader.ReadTrades(tradeFile).Select(t => t.TradeId));
    }

    [Fact]
    public async Task Прерванный_перенос_дня_доделывается_с_той_же_границей()
    {
        var before = Session(Specs.Day + 3_600_000_000, 1000, 100);
        var liveStart = Specs.Day + 7_200_000_000;
        var live = Session(liveStart, 2000, 500);
        await WriteJournal(before, live);
        await using (var store = new MarketStore(_root, Spec.Id))
        {
            var actor = new InstrumentActor(Spec, LiveFeeds.For(Spec).Select(f => f.Binding), new FakeRequests(), store, new InstrumentActorOptions { BookListeners = store });
            foreach (var input in live) actor.Process(input, input.TimeUs);
        }

        // Перенос сделок падает (на месте временного файла — папка): стакан и события уже соединены, сделки — нет.
        var tradeFile = SegmentFormat.FilePath(_root, Spec.Id, Day, SegmentKind.Trades, "agg");
        var blocker = tradeFile + SegmentMerge.MergedSuffix;
        Directory.CreateDirectory(blocker);
        var later = DateTime.UtcNow.AddHours(1);
        var plan = JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), later);
        var cut = Assert.Single(plan).BeforeRecvUs;
        var first = await JournalRebuild.RebuildAsync(_root, Spec, plan, cancel: TestContext.Current.CancellationToken);
        Assert.Single(first.Problems);
        Assert.Equal(["2000", "2001"], SegmentReader.ReadTrades(tradeFile).Select(t => t.TradeId));
        var bookFile = SegmentFormat.FilePath(_root, Spec.Id, Day, SegmentKind.Book, "diff");
        var bookAfterFirst = SegmentReader.ReadBook(bookFile).Select(r => (r.GetType().Name, r.Meta)).ToList();

        // Следующий план берёт ту же границу из отметки, хотя стакан уже начинается с начала журнала.
        Directory.Delete(blocker);
        var resume = Assert.Single(JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), later));
        Assert.Equal(new RebuildDay(Day, cut), resume);
        var second = await JournalRebuild.RebuildAsync(_root, Spec, [resume], cancel: TestContext.Current.CancellationToken);
        Assert.Empty(second.Problems);
        Assert.Equal(["1000", "1001", "2000", "2001"], SegmentReader.ReadTrades(tradeFile).Select(t => t.TradeId));
        Assert.Equal(bookAfterFirst, SegmentReader.ReadBook(bookFile).Select(r => (r.GetType().Name, r.Meta)).ToList()); // стакан не задвоен
        Assert.Empty(JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), later));
    }

    [Fact]
    public async Task Замена_файла_дня_идёт_в_потоке_живой_записи()
    {
        var before = Session(Specs.Day + 3_600_000_000, 1000, 100);
        var liveStart = Specs.Day + 7_200_000_000;
        var live = Session(liveStart, 2000, 500);
        await WriteJournal(before, live);

        await using var store = new MarketStore(_root, Spec.Id, options: new MarketStoreOptions { CloseIdleAfter = TimeSpan.FromHours(1) });
        var actor = new InstrumentActor(Spec, LiveFeeds.For(Spec).Select(f => f.Binding), new FakeRequests(), store, new InstrumentActorOptions { BookListeners = store });
        foreach (var input in live) actor.Process(input, input.TimeUs);
        var tradeFile = SegmentFormat.FilePath(_root, Spec.Id, Day, SegmentKind.Trades, "agg");
        await WaitUntil(() => File.Exists(tradeFile) && SegmentReader.Scan(tradeFile).Records == 2);

        // Файл сделок дня открыт живой записью; пересборка соединяет его через её поток.
        var plan = JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), DateTime.UtcNow.AddHours(1));
        var result = await JournalRebuild.RebuildAsync(_root, Spec, plan, store, cancel: TestContext.Current.CancellationToken);
        Assert.Empty(result.Problems);

        // Поздняя сделка того же дня после соединения дописывается в соединённый файл.
        var late = Frames.Of(Trades, liveStart + 5_000_000, 100, Agg(2002, liveStart + 4_900_000, "60000.2", "0.030"));
        actor.Process(ActorInput.OfFrame(late), late.RecvTimeUs);
        await store.DisposeAsync();
        Assert.Equal(["1000", "1001", "2000", "2001", "2002"], SegmentReader.ReadTrades(tradeFile).Select(t => t.TradeId));
    }

    [Fact]
    public async Task Старая_сессия_перед_живой_и_часы_биржи_впереди_не_теряются()
    {
        // Старая версия: сессия в 01:00 и сессия за 8 с до живой записи (часы биржи на 10 с впереди ПК).
        var first = Session(Specs.Day + 3_600_000_000, 1000, 100);
        var liveStart = Specs.Day + 3_700_000_000;
        var second = Session(liveStart - 8_000_000, 1500, 300, skewUs: 10_000_000);
        var live = Session(liveStart, 2000, 500);
        await WriteJournal(first, second, live);
        await RecordLive(live);
        var eventsFile = SegmentFormat.FilePath(_root, Spec.Id, Day, SegmentKind.Events, string.Empty);
        var liveEvents = SegmentReader.Scan(eventsFile).Records;

        var later = DateTime.UtcNow.AddHours(1);
        var result = await JournalRebuild.RebuildAsync(_root, Spec, JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), later), cancel: TestContext.Current.CancellationToken);
        Assert.Empty(result.Problems);
        Assert.Equal(2, result.Sessions);
        Assert.Equal(
            ["1000", "1001", "1500", "1501", "2000", "2001"],
            SegmentReader.ReadTrades(SegmentFormat.FilePath(_root, Spec.Id, Day, SegmentKind.Trades, "agg")).Select(t => t.TradeId));
        var events = SegmentReader.ReadEvents(eventsFile).ToList();
        Assert.True(events.Count > liveEvents); // отметки старых сессий соединены, хотя время биржи у них позже живых
        Assert.True(events[0].Meta.RecvTimeUs < liveStart);
        Assert.Empty(JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), later));
    }

    [Fact]
    public async Task Испорченные_отметки_откладываются_а_план_строится_по_файлам()
    {
        var before = Session(Specs.Day + 3_600_000_000, 1000, 100);
        var live = Session(Specs.Day + 7_200_000_000, 2000, 500);
        await WriteJournal(before, live);
        await RecordLive(live);
        var tradeFile = SegmentFormat.FilePath(_root, Spec.Id, Day, SegmentKind.Trades, "agg");
        var blocker = tradeFile + SegmentMerge.MergedSuffix;
        Directory.CreateDirectory(blocker);
        var later = DateTime.UtcNow.AddHours(1);
        Assert.Single((await JournalRebuild.RebuildAsync(_root, Spec, JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), later), cancel: TestContext.Current.CancellationToken)).Problems);
        Directory.Delete(blocker);

        // Отметки испорчены, а от сбоя осталась копия соединения: копия убирается, день находится по файлу сделок.
        var marks = RebuildMarks.PathOf(_root, Spec.Id);
        await File.WriteAllTextAsync(marks, "{\"days\": [", TestContext.Current.CancellationToken);
        var stale = SegmentFormat.FilePath(_root, Spec.Id, Day, SegmentKind.Book, "diff") + SegmentMerge.MergedSuffix;
        await File.WriteAllTextAsync(stale, "x", TestContext.Current.CancellationToken);
        var plan = JournalRebuild.Plan(_root, Spec.Id, Day.AddDays(1), later);
        Assert.True(File.Exists(marks + ".bad"));
        Assert.False(File.Exists(stale));
        Assert.NotNull(Assert.Single(plan).BeforeRecvUs);

        var bookFile = SegmentFormat.FilePath(_root, Spec.Id, Day, SegmentKind.Book, "diff");
        var book = SegmentReader.ReadBook(bookFile).Select(r => (r.GetType().Name, r.Meta)).ToList();
        var result = await JournalRebuild.RebuildAsync(_root, Spec, plan, cancel: TestContext.Current.CancellationToken);
        Assert.Empty(result.Problems);
        Assert.Equal(["1000", "1001", "2000", "2001"], SegmentReader.ReadTrades(tradeFile).Select(t => t.TradeId));
        Assert.Equal(book, SegmentReader.ReadBook(bookFile).Select(r => (r.GetType().Name, r.Meta)).ToList());
    }

    [Fact]
    public void У_каждой_биржи_своя_временная_папка()
    {
        var binance = JournalRebuild.TempPath(_root, Specs.BinancePerp.Id);
        var bybit = JournalRebuild.TempPath(_root, Specs.BybitPerp.Id);
        Assert.NotEqual(binance, bybit);
        Directory.CreateDirectory(binance);
        Directory.CreateDirectory(bybit);
        JournalRebuild.CleanTemp(_root, Specs.BinancePerp.Id);
        Assert.False(Directory.Exists(binance));
        Assert.True(Directory.Exists(bybit));
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(25, TestContext.Current.CancellationToken);
        Assert.True(condition());
    }
}
