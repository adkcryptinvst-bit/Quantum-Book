using System.Buffers;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.OrderBook;
using QuantumBook.Recorder;
using QuantumBook.Storage.Catalog;
using QuantumBook.Storage.Segments;

namespace QuantumBook.MarketData.Tests;

/// <summary>
/// Запись и каталог для окна «Данные» (план 4А.9а, утверждён ADK 2026-12-10 «строго»): дыры в данных по заголовкам
/// блоков, блок закрывается на скачке времени биржи, каталог версии 3 (дыры, итоги сверки, удаления, пропавшие файлы
/// закрытых дней), простой записи после остановки и сбоя (TD27), статусы календаря без допусков, команды канала.
/// </summary>
public sealed class DataWindowTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "qb-window-" + Guid.NewGuid().ToString("N"));
    private static readonly InstrumentId Btc = Specs.BinancePerp.Id;
    private static readonly DateOnly Day = new(2026, 12, 2);
    private const long S = 1_000_000;

    /// <summary>Время файлов «давно не менялись» — для закрытых дней.</summary>
    private static readonly DateTime Old = new(2026, 12, 3, 1, 0, 0, DateTimeKind.Utc);

    /// <summary>Сейчас для каталога: день <see cref="Day"/> закрыт, 2026-12-03 идёт.</summary>
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 2, 0, 0, TimeSpan.Zero);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static long Us(DateOnly day, long seconds) => DataCalendar.DayStartUs(day) + (seconds * S);

    /// <summary>Сегмент из блоков; запись — один байт, время записи — в заголовке блока. Дописывает, если файл есть.</summary>
    private string Segment(SegmentKind kind, string variant, DateOnly day, params long[][] blocks)
    {
        var path = SegmentFormat.FilePath(_root, Btc, day, kind, variant);
        using var appender = SegmentAppender.Open(path, kind, Btc, day, variant, 3);
        foreach (var block in blocks)
        {
            foreach (var t in block) appender.Add(t, 0, (_, buffer) => buffer.Write([(byte)7]));
            appender.CloseBlock();
        }

        return path;
    }

    private void Age(DateTime modifiedUtc)
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            if (!Path.GetFileName(file).StartsWith(MarketCatalog.FileName, StringComparison.Ordinal)) File.SetLastWriteTimeUtc(file, modifiedUtc);
        }
    }

    private string Rel(string path) => Path.GetRelativePath(_root, path).Replace('\\', '/');

    private static TradeEvent Trade(long timeUs, long id) => new()
    {
        Instrument = Btc,
        Meta = new EventMeta(timeUs, timeUs, timeUs + 1_000, id, EventSource.Ws),
        TradeId = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
        VenueSeq = id,
        Price = 934_215,
        Qty = 3,
        Aggressor = Aggressor.Buy,
        IsAggregate = true,
    };

    private static void Change(IBookChangeListener listener, L2Book book, bool isBid, long price, long qty, long timeUs, long seq)
    {
        var old = (isBid ? book.Bids : book.Asks).Set(price, qty);
        listener.OnLevelChanged(isBid, price, old, qty, new EventMeta(timeUs, null, timeUs, seq, EventSource.Ws));
    }

    private static List<(long From, long To)> Blocks(string path)
    {
        var blocks = new List<(long, long)>();
        SegmentReader.WalkBlocks(path, long.MaxValue, (_, from, to) => blocks.Add((from, to)), TestContext.Current.CancellationToken);
        return blocks;
    }

    private static CompletenessMark Mark(DateOnly day, long recordedBytes, long archive, long matched, long filled = 0, long mismatched = 0, long finer = 0, string? problem = null) => new()
    {
        AtUtc = Now.UtcDateTime,
        Day = day,
        Variant = "agg",
        Archive = $"BTCUSDT-aggTrades-{day:yyyy-MM-dd}.zip",
        RecordedBytes = recordedBytes,
        ArchiveTrades = archive,
        Matched = matched,
        Filled = filled,
        Mismatched = mismatched,
        FinerPrice = finer,
        Problem = problem,
    };

    // ---------- Дыры по заголовкам блоков ----------

    [Fact]
    public void Дыры_считаются_по_блокам_в_любом_порядке_и_только_длиннее_допуска()
    {
        var holes = new DataHoles(5);
        holes.Add(100, 110);
        holes.Add(200, 210); // дыра 110…200
        holes.Add(60, 50); // концы наоборот; раньше первого блока: дыра 60…100
        holes.Add(150, 152); // делит 110…200
        holes.Add(112, 113); // 110…112 (2) — не дыра, 113…150 — дыра
        holes.Add(215, 220); // 210…215 — ровно допуск, не дыра
        Assert.Equal([new DataHole(60, 100), new DataHole(113, 150), new DataHole(152, 200)], holes.Holes);
        Assert.Equal((50L, 220L), (holes.FirstUs, holes.LastUs));

        // Продолжение с прошлых краёв и дыр — то же, что всё заново.
        var resumed = new DataHoles(5, holes.FirstUs, holes.LastUs, holes.Holes);
        resumed.Add(97, 160); // дозаполнение закрывает дыры: от 60…100 остаётся 60…97, 152…200 → 160…200
        resumed.Add(400, 401);
        Assert.Equal([new DataHole(60, 97), new DataHole(160, 200), new DataHole(220, 400)], resumed.Holes);

        resumed.Reset();
        Assert.Empty(resumed.Holes);
        Assert.Null(resumed.FirstUs);
        Assert.Equal((DataHoles.BookToleranceUs, DataHoles.TradeToleranceUs), (DataHoles.ToleranceFor(CatalogKind.Book), DataHoles.ToleranceFor(CatalogKind.Trades)));
        Assert.Null(DataHoles.ToleranceFor(CatalogKind.Events));
    }

    [Fact]
    public async Task Блок_сделок_и_стакана_закрывается_на_скачке_времени_биржи_больше_2_с_в_любую_сторону()
    {
        var t0 = Us(Day, 3600);
        var key = new StreamKey(Btc, "book", "diff");
        var book = new L2Book();
        book.Load([new PriceLevel(100, 5)], [new PriceLevel(101, 3)]);
        List<TradeEvent> trades = [Trade(t0, 1), Trade(t0 + S, 2), Trade(t0 + (3 * S), 3), Trade(t0 + (5_500_000), 4), Trade(t0 + S, 5), Trade(t0 + 1_500_000, 6)];
        await using (var store = new MarketStore(_root, Btc, options: new MarketStoreOptions { FlushEvery = TimeSpan.FromHours(1) }))
        {
            foreach (var trade in trades) store.Publish(trade);
            var listener = store.CreateBookListener(key, () => book)!;
            listener.OnBookReset(1, new EventMeta(t0, null, t0, 1, EventSource.Ws));
            Change(listener, book, true, 100, 6, t0 + (2 * S), 2); // +2 с ровно — тот же блок
            Change(listener, book, true, 99, 1, t0 + (9 * S), 3); // +7 с — новый блок
        }

        var tradePath = SegmentFormat.FilePath(_root, Btc, Day, SegmentKind.Trades, "agg");
        Assert.Equal(trades, SegmentReader.ReadTrades(tradePath).ToList());
        // +1 с, +2 с (ровно) — один блок; +2,5 с — новый; −4,5 с (поздняя сделка) — новый; +0,5 с — тот же.
        Assert.Equal([(t0, t0 + (3 * S)), (t0 + 5_500_000, t0 + 5_500_000), (t0 + S, t0 + 1_500_000)], Blocks(tradePath));

        var bookPath = SegmentFormat.FilePath(_root, Btc, Day, SegmentKind.Book, "diff");
        Assert.Equal([(t0, t0 + (2 * S)), (t0 + (9 * S), t0 + (9 * S))], Blocks(bookPath)); // «очищена» при остановке — во втором блоке
        Assert.Equal(4, SegmentReader.ReadBook(bookPath).Count());
    }

    // ---------- Каталог версии 3 ----------

    [Fact]
    public void Дыры_в_каталоге_продолжение_проверки_равно_полной()
    {
        var path = Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 0), Us(Day, 1)], [Us(Day, 30), Us(Day, 31)]);
        var book = Segment(SegmentKind.Book, "diff", Day, [Us(Day, 0), Us(Day, 4)], [Us(Day, 10)], [Us(Day, 15)]);
        using var catalog = MarketCatalog.Open(_root, new Clock(Now));
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        var holes = catalog.Holes(Btc, Day, Day);
        Assert.Equal([new DataHole(Us(Day, 1), Us(Day, 30))], holes[Rel(path)]); // 29 с > 10 с
        Assert.Equal([new DataHole(Us(Day, 4), Us(Day, 10))], holes[Rel(book)]); // 6 с > 5 с; 5 с — не дыра

        // Дописаны блоки: новый после конца и поздний внутри дыры (дозаполнение) — проверка продолжается с прошлого места.
        Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 100)], [Us(Day, 15)]);
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        List<DataHole> expected = [new(Us(Day, 1), Us(Day, 15)), new(Us(Day, 15), Us(Day, 30)), new(Us(Day, 31), Us(Day, 100))];
        Assert.Equal(expected, catalog.Holes(Btc, Day, Day)[Rel(path)]);

        catalog.Refresh(full: true, cancel: TestContext.Current.CancellationToken);
        Assert.Equal(expected, catalog.Holes(Btc, Day, Day)[Rel(path)]);
        Assert.Equal([new DataHole(Us(Day, 4), Us(Day, 10))], catalog.Holes(Btc, Day, Day)[Rel(book)]);
    }

    [Fact]
    public void Каталог_версии_2_переходит_на_3_без_новой_проверки_и_считает_дыры_по_заголовкам()
    {
        var path = Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 0)], [Us(Day, 60)]);
        Age(Old);
        string? sha;
        using (var catalog = MarketCatalog.Open(_root, new Clock(Now)))
        {
            var first = catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
            Assert.Equal(1, first.Hashed);
            sha = catalog.Files(Btc).Single().Sha256;
            Assert.NotNull(sha);
        }

        // Каталог прошлой версии: без новых столбцов и таблиц.
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={MarketCatalog.PathOf(_root)};Pooling=false"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                DROP TABLE holes; DROP TABLE completeness; DROP TABLE removed;
                ALTER TABLE files DROP COLUMN missing; ALTER TABLE files DROP COLUMN holes_known; ALTER TABLE gaps DROP COLUMN at_us;
                DELETE FROM meta WHERE key LIKE 'log:%';
                PRAGMA user_version=2;
                """;
            command.ExecuteNonQuery();
        }

        using (var catalog = MarketCatalog.Open(_root, new Clock(Now)))
        {
            Assert.Null(catalog.Recovered); // не отложен: перешёл на новую версию
            var file = catalog.Files(Btc).Single();
            Assert.Equal((sha, false), (file.Sha256, file.HolesKnown));
            Assert.Empty(catalog.Holes(Btc, Day, Day));
            // Дыры ещё не посчитаны — день не «полный».
            var cell = DataCalendar.Build(catalog, [Btc], Day, Day, Now.UtcDateTime).Rows.Single(r => r.Stream == DataKind.Trades).Cells.Single();
            Assert.Equal((DayState.Partial, true), (cell.State, cell.Unverified));
            Assert.Contains("дыры в данных ещё не посчитаны", cell.Text, StringComparison.Ordinal);

            var refresh = catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
            Assert.Empty(refresh.Problems);
            Assert.Equal(0, refresh.Hashed); // SHA-256 закрытого дня не пересчитывался
            Assert.Equal([new DataHole(Us(Day, 0), Us(Day, 60))], catalog.Holes(Btc, Day, Day)[Rel(path)]);
            Assert.Equal((sha, true), (catalog.Files(Btc).Single().Sha256, catalog.Files(Btc).Single().HolesKnown));
        }

        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={MarketCatalog.PathOf(_root)};Pooling=false"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version;";
            Assert.Equal(MarketCatalog.SchemaVersion, Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public void Файл_закрытого_дня_пропал_без_отметки_удаления_остаётся_проблемой_до_возвращения()
    {
        var path = Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 0), Us(Day, 86_399)]);
        var today = Segment(SegmentKind.Trades, "agg", Day.AddDays(1), [Us(Day.AddDays(1), 0)]);
        Age(Old);
        File.SetLastWriteTimeUtc(today, Now.UtcDateTime);
        var clock = new Clock(Now);
        using var catalog = MarketCatalog.Open(_root, clock);
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        var bytes = File.ReadAllBytes(path);
        var checkedFile = catalog.Files(Btc).Single(f => f.Day == Day);
        Assert.True(checkedFile.Closed);

        // Файл идущего дня пропал — каталог его просто забывает (пересборка, перенос); закрытый — «пропал».
        File.Delete(path);
        File.Delete(today);
        clock.Now = Now.AddMinutes(10);
        var refresh = catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        Assert.Equal([$"{Rel(path)}: пропал с диска без отметки удаления (образец SHA-256 сохранён)"], refresh.Problems);
        Assert.Empty(catalog.Files(Btc));
        var missing = catalog.Files(Btc, withMissing: true).Single();
        Assert.Equal((Rel(path), clock.Now.UtcDateTime, checkedFile.Sha256), (missing.Path, missing.MissingSinceUtc, missing.Sha256));
        Assert.Equal((0, 0, 1), (catalog.Summary.Files, catalog.Summary.Days, catalog.Summary.Problems));
        var cell = DataCalendar.Build(catalog, [Btc], Day, Day, clock.Now.UtcDateTime).Rows.Single(r => r.Stream == DataKind.Trades).Cells.Single();
        Assert.Equal(DayState.Problem, cell.State);
        Assert.StartsWith("файл пропал с диска без отметки удаления (trade-agg.qbt, с 03.12 02:10 UTC)", cell.Text, StringComparison.Ordinal);

        // Следующая проверка: всё ещё «пропал», время — прежнее.
        clock.Now = Now.AddMinutes(20);
        Assert.Single(catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken).Problems);
        Assert.Equal(Now.AddMinutes(10).UtcDateTime, catalog.Files(Btc, withMissing: true).Single().MissingSinceUtc);

        // Вернулся другим (тот же размер, другое содержимое) — проблема SHA-256.
        var changed = (byte[])bytes.Clone();
        changed[^1] ^= 0xFF;
        File.WriteAllBytes(path, changed);
        File.SetLastWriteTimeUtc(path, Old);
        var back = catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        Assert.Contains(back.Problems, p => p.Contains("SHA-256 не совпал", StringComparison.Ordinal));
        Assert.Null(catalog.Files(Btc).Single().MissingSinceUtc);

        // Вернулся прежним (из копии) — проблем нет.
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, Old.AddMinutes(-30));
        Assert.Empty(catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken).Problems);
        Assert.Equal(checkedFile.Sha256, catalog.Files(Btc).Single().Sha256);
        Assert.Equal(0, catalog.Summary.Problems);
    }

    [Fact]
    public void Удалённый_по_бюджету_файл_каталог_забывает_а_календарь_показывает_удалённым()
    {
        var book = Segment(SegmentKind.Book, "diff", Day, [Us(Day, 0), Us(Day, 86_399)]);
        var trades = Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 0), Us(Day, 86_399)]);
        Age(Old);
        var clock = new Clock(Now);
        using var catalog = MarketCatalog.Open(_root, clock);
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        var bytes = new FileInfo(book).Length;

        clock.Now = Now.AddMinutes(5);
        RemovalHistory.Append(_root, Btc, new RemovedFile(clock.Now.UtcDateTime, Rel(book), CatalogCategory.Book, Day, bytes, null, RemovalHistory.Budget));
        File.Delete(book);
        var refresh = catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        Assert.Empty(refresh.Problems);
        Assert.Equal(1, refresh.Removed);
        Assert.Equal([Rel(trades)], catalog.Files(Btc, withMissing: true).Select(f => f.Path));
        var removed = Assert.Single(catalog.Removed(Btc, Day, Day));
        Assert.Equal((Rel(book), RemovalHistory.Budget, bytes), (removed.Path, removed.Reason, removed.Bytes));
        Assert.Equal(removed, catalog.RecentRemovals(10).Single());

        var row = DataCalendar.Build(catalog, [Btc], Day, Day, clock.Now.UtcDateTime).Rows.Single(r => r.Stream == DataKind.Book);
        Assert.Equal("diff", row.Variant); // строка стакана есть, хотя файлов больше нет
        Assert.Equal(DayState.Removed, row.Cells.Single().State);
        Assert.StartsWith("удалён по бюджету диска 03.12 02:05 UTC", row.Cells.Single().Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Итоги_сверки_в_каталоге_последние_за_день()
    {
        Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 0)]);
        CompletenessLog.Append(_root, Btc, Mark(Day, 10, 100, 90));
        CompletenessLog.Append(_root, Btc, Mark(Day, 10, 100, 100) with { AtUtc = Now.UtcDateTime.AddHours(1) });
        CompletenessLog.Append(_root, Btc, Mark(Day.AddDays(-1), 10, 5, 5));
        using var catalog = MarketCatalog.Open(_root, new Clock(Now));
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        var marks = catalog.Completeness(Btc, Day.AddDays(-1), Day);
        Assert.Equal([(Day.AddDays(-1), 5L), (Day, 100L)], marks.Select(m => (m.Day, m.Matched)));

        // Файл итогов дописан — проекция обновляется; удалён — пустеет.
        CompletenessLog.Append(_root, Btc, Mark(Day, 10, 100, 99) with { AtUtc = Now.UtcDateTime.AddHours(2) });
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        Assert.Equal(99, catalog.Completeness(Btc, Day, Day).Single().Matched);
        File.Delete(CompletenessLog.PathOf(_root, Btc));
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        Assert.Empty(catalog.Completeness(Btc, Day.AddDays(-1), Day));
    }

    [Fact]
    public void Закрытый_каталог_не_открывает_соединение_для_чтения_заново()
    {
        var catalog = MarketCatalog.Open(_root, new Clock(Now));
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        Assert.Empty(catalog.Files());
        catalog.Dispose();
        Assert.Throws<ObjectDisposedException>(() => catalog.Files());
    }

    // ---------- Простой записи (TD27) ----------

    private static int Cleared(string bookPath) => SegmentReader.ReadBook(bookPath).Count(r => r is BookCheckpoint { Reason: BookCheckpointReason.Cleared });

    [Fact]
    public async Task Простой_записи_отмечен_после_остановки_и_после_сбоя_книга_очищается_только_после_сбоя()
    {
        var bookKey = new StreamKey(Btc, "book", "diff");
        var tradeKey = new StreamKey(Btc, "trade", "agg");
        var funding = new StreamKey(Btc, "funding", "mark");
        StreamKey[] streams = [bookKey, tradeKey, funding, new StreamKey(Specs.BybitPerp.Id, "trade", "raw")];
        var marker = Path.Combine(SegmentFormat.InstrumentDirectory(_root, Btc), MarketStore.SessionFileName);
        var bookPath = SegmentFormat.FilePath(_root, Btc, Day, SegmentKind.Book, "diff");
        var eventsPath = SegmentFormat.FilePath(_root, Btc, Day, SegmentKind.Events, string.Empty);
        var book = new L2Book();
        book.Load([new PriceLevel(100, 5)], [new PriceLevel(101, 3)]);
        var t1 = Us(Day, 3600);
        var t2 = Us(Day, 4200);
        var t3 = Us(Day, 4800);

        // Первый запуск: данных нет — простоя нет; отметка «запись идёт» есть, пока запись работает.
        await using (var store = new MarketStore(_root, Btc))
        {
            Assert.Null(store.BeginLiveSession(streams, t1));
            Assert.True(File.Exists(marker));
            var listener = store.CreateBookListener(bookKey, () => book)!;
            listener.OnBookReset(1, new EventMeta(t1, null, t1, 1, EventSource.Ws));
            Change(listener, book, true, 100, 6, t1 + S, 2);
            store.Publish(Trade(t1 + (2 * S), 1));
        }

        Assert.False(File.Exists(marker)); // обычная остановка снимает отметку
        Assert.Equal(1, Cleared(bookPath)); // книга «очищена» при остановке

        // Второй запуск после обычной остановки: простой с последних данных у каждого потока инструмента, книгу не трогаем.
        await using (var store = new MarketStore(_root, Btc))
        {
            Assert.Equal(new LiveSessionStart(t1 + (2 * S), false, 3), store.BeginLiveSession(streams, t2));
            var listener = store.CreateBookListener(bookKey, () => book)!;
            listener.OnBookReset(2, new EventMeta(t2, null, t2, 3, EventSource.Ws));
            Change(listener, book, true, 99, 1, t2 + S, 4);
            store.Publish(Trade(t2 + (3 * S), 2));
        }

        Assert.Equal(2, Cleared(bookPath));

        // Сбой: отметка «запись идёт» осталась. Третий запуск «очищает» книгу на время её последних данных.
        File.WriteAllText(marker, "{}");
        await using (var store = new MarketStore(_root, Btc))
        {
            Assert.Equal(new LiveSessionStart(t2 + (3 * S), true, 3), store.BeginLiveSession(streams, t3));
        }

        var records = SegmentReader.ReadBook(bookPath).ToList();
        Assert.Equal(3, Cleared(bookPath));
        Assert.Equal(BookCheckpointReason.Cleared, Assert.IsType<BookCheckpoint>(records[^1]).Reason);
        Assert.Equal(t2 + S, records[^1].Meta.EventTimeUs);
        Assert.False(File.Exists(marker));

        // Отметки простоя: открываются при запуске, закрываются первыми данными потока (книга — снимок, сделки — первая
        // сделка); поток funding в тесте не подключался — его отметка открыта. Третий запуск данных не получил.
        var marks = SegmentReader.ReadEvents(eventsPath).OfType<QualityEvent>().ToList();
        Assert.All(marks, m => Assert.Equal((StreamState.Disconnected, (bool?)false), (m.State, m.Recovered)));
        const string Stopped = "запись не работала: запись была остановлена";
        const string Crashed = "запись не работала: прошлый запуск записи оборвался (сбой, отключение питания или перезагрузка)";
        Assert.Equal(
            [
                (bookKey, t1 + (2 * S), (long?)null, Stopped), (tradeKey, t1 + (2 * S), null, Stopped), (funding, t1 + (2 * S), null, Stopped),
                (bookKey, t1 + (2 * S), t2, Stopped), (tradeKey, t1 + (2 * S), t2 + (3 * S), Stopped),
                (bookKey, t2 + (3 * S), null, Crashed), (tradeKey, t2 + (3 * S), null, Crashed), (funding, t2 + (3 * S), null, Crashed),
            ],
            marks.Select(m => (m.Stream, m.FromUs, m.ToUs, m.Reason)));
        Assert.Equal(t2, marks[3].Meta.EventTimeUs); // закрытая отметка — на время первых данных

        // Календарь: простой виден у стакана как время без книги с причиной.
        using var catalog = MarketCatalog.Open(_root, new Clock(Now));
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        var view = DataCalendar.Day(catalog, Btc, Day, Now.UtcDateTime);
        var bookLine = view.Streams.Single(s => s.Stream == DataKind.Book);
        Assert.Equal(DayState.Partial, bookLine.Cell.State);
        var stopped = bookLine.Spans.Single(s => s.Kind == SpanKind.Missing && s.FromUs == t1 + S);
        Assert.Equal(t2, stopped.ToUs); // до новых данных книги
        Assert.Contains("запись не работала: запись была остановлена", stopped.Reason, StringComparison.Ordinal);
        var crashed = bookLine.Spans.Single(s => s.Kind == SpanKind.Missing && s.FromUs == t2 + S);
        Assert.Equal(DataCalendar.DayStartUs(Day.AddDays(1)), crashed.ToUs);
        Assert.Contains("прошлый запуск записи оборвался", crashed.Reason, StringComparison.Ordinal);
        Assert.Equal([(t1, t1 + S), (t2, t2 + S)], bookLine.Spans.Where(s => s.Kind == SpanKind.Recorded).Select(s => (s.FromUs, s.ToUs)));
        Assert.Contains("книга неизвестна", bookLine.Cell.Text, StringComparison.Ordinal);
    }

    // ---------- Календарь: правила статуса без допусков ----------

    [Fact]
    public void Стакан_весь_день_полный_дыра_6_с_с_пропусками_будущий_день_без_данных()
    {
        var next = Day.AddDays(1);
        Segment(SegmentKind.Book, "diff", Day, [Us(Day, 0), Us(Day, 43_200)], [Us(Day, 43_205), Us(Day, 86_399)]);
        Segment(SegmentKind.Book, "diff", Day.AddDays(-1), [Us(Day.AddDays(-1), 0), Us(Day.AddDays(-1), 40_000)], [Us(Day.AddDays(-1), 40_006), Us(Day.AddDays(-1), 86_399)]);
        Age(Old);
        using var catalog = MarketCatalog.Open(_root, new Clock(Now));
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        var view = DataCalendar.Build(catalog, [Btc], Day.AddDays(-1), next.AddDays(1), Now.UtcDateTime);

        Assert.Equal([(DataKind.Trades, string.Empty), (DataKind.Book, "diff"), (DataKind.Events, string.Empty), (DataKind.Journal, string.Empty)], view.Rows.Select(r => (r.Stream, r.Variant)));
        var cells = view.Rows.Single(r => r.Stream == DataKind.Book).Cells;
        Assert.Equal((DayState.Partial, 6 * S), (cells[0].State, cells[0].MissingUs));
        Assert.Equal("книга неизвестна 6 с за день: 11:06:40–11:06:46 нет данных 6 с", cells[0].Text);
        Assert.Equal((DayState.Full, 0L, "пропусков нет"), (cells[1].State, cells[1].MissingUs, cells[1].Text));
        Assert.True(cells[2].Live);
        Assert.Equal((DayState.NoData, "день идёт, данных пока нет"), (cells[2].State, cells[2].Text));
        Assert.Equal((DayState.NoData, "день ещё не наступил"), (cells[3].State, cells[3].Text));
        Assert.All(view.Rows.Single(r => r.Stream == DataKind.Trades).Cells.Take(2), c => Assert.Equal((DayState.NoData, "нет данных"), (c.State, c.Text)));
    }

    [Fact]
    public void Сделки_сверенные_с_архивом_полные_только_если_есть_каждая_сделка_архива()
    {
        // Дни 1…6 — весь день записан; итог сверки у каждого свой.
        var days = Enumerable.Range(0, 6).Select(i => Day.AddDays(-6 + i)).ToList();
        var sizes = new Dictionary<DateOnly, long>();
        foreach (var d in days) sizes[d] = new FileInfo(Segment(SegmentKind.Trades, "agg", d, [Us(d, 0), Us(d, 86_399)])).Length;
        CompletenessLog.Append(_root, Btc, Mark(days[0], sizes[days[0]], 100, 90, filled: 10));
        CompletenessLog.Append(_root, Btc, Mark(days[1], sizes[days[1]], 100, 100, mismatched: 2));
        CompletenessLog.Append(_root, Btc, Mark(days[2], sizes[days[2]], 100, 97, finer: 3));
        CompletenessLog.Append(_root, Btc, Mark(days[3], sizes[days[3]] - 1, 100, 100)); // файл дописан после сверки
        CompletenessLog.Append(_root, Btc, Mark(days[4], sizes[days[4]], 100, 99));
        Age(Old);
        using var catalog = MarketCatalog.Open(_root, new Clock(Now));
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        var cells = DataCalendar.Build(catalog, [Btc], days[0], days[^1], Now.UtcDateTime).Rows.Single(r => r.Stream == DataKind.Trades).Cells;

        Assert.Equal((DayState.Full, true, false), (cells[0].State, cells[0].Filled, cells[0].Unverified));
        Assert.Equal("сверено с архивом: все 100 сделок есть, из них дозаполнено из архива 10", cells[0].Text);
        Assert.Equal(DayState.Problem, cells[1].State);
        Assert.Equal("у 2 сделок цена, количество или сторона не совпали с архивом", cells[1].Text);
        Assert.Equal(DayState.Partial, cells[2].State);
        Assert.Equal("сверено с архивом: нет 3 из 100 сделок; 3 сделок архива не хранятся (3 — цена мельче шага цены, TD35)", cells[2].Text);
        Assert.Equal((DayState.Full, true), (cells[3].State, cells[3].Unverified));
        Assert.Equal("файл дописан после сверки, сверка повторится; по нашим данным пропусков нет", cells[3].Text);
        Assert.Equal((DayState.Partial, false), (cells[4].State, cells[4].Unverified)); // одной сделки нет — уже не «полный»
        Assert.StartsWith("сверено с архивом: нет 1 из 100 сделок", cells[4].Text, StringComparison.Ordinal);
        Assert.Equal((DayState.Full, true, "ещё не сверено с архивом; по нашим данным пропусков нет"), (cells[5].State, cells[5].Unverified, cells[5].Text));
    }

    [Fact]
    public void Сделки_без_записи_со_сбоем_сверки_проблема_а_с_дозаполнением_с_пропусками()
    {
        var fill = Day.AddDays(-1);
        CompletenessLog.Append(_root, Btc, Mark(Day, 0, 0, 0, problem: "архив не скачался: 404"));
        var archive = SegmentFormat.FilePath(_root, Btc, fill, SegmentKind.Trades, "agg" + SegmentFormat.ArchiveSuffix);
        using (var appender = SegmentAppender.Open(archive, SegmentKind.Trades, Btc, fill, "agg" + SegmentFormat.ArchiveSuffix, 3))
        {
            appender.Add(Us(fill, 0), 0, (_, buffer) => buffer.Write([(byte)7]));
            appender.Add(Us(fill, 86_399), 0, (_, buffer) => buffer.Write([(byte)7]));
            appender.CloseBlock();
        }

        Age(Old);
        using var catalog = MarketCatalog.Open(_root, new Clock(Now));
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        var day = DataCalendar.Day(catalog, Btc, Day, Now.UtcDateTime).Streams.Single(s => s.Stream == DataKind.Trades);
        Assert.Equal((DayState.Problem, "сверка с архивом не удалась: архив не скачался: 404"), (day.Cell.State, day.Cell.Text));

        var filled = DataCalendar.Day(catalog, Btc, fill, Now.UtcDateTime).Streams.Single(s => s.Stream == DataKind.Trades);
        Assert.Equal("agg", filled.Variant);
        Assert.Equal((DayState.Partial, true, true), (filled.Cell.State, filled.Cell.Filled, filled.Cell.Unverified));
        Assert.Equal("нашей записи нет; ещё не сверено с архивом", filled.Cell.Text);
        Assert.Equal([SpanKind.Filled], filled.Spans.Select(s => s.Kind));
        Assert.Equal(CatalogSource.Archive, filled.Files.Single().Source);
    }

    [Fact]
    public async Task Открытая_отметка_длится_до_следующих_данных_а_у_событий_до_следующей_отметки()
    {
        var t = Us(Day, 36_000);
        Segment(SegmentKind.Book, "diff", Day, [Us(Day, 0), t], [t + (600 * S), Us(Day, 86_399)]);
        var bookKey = new StreamKey(Btc, "book", "diff");
        var funding = new StreamKey(Btc, "funding", "mark");
        QualityEvent Q(StreamKey stream, StreamState state, long from, long? to, string reason) => new()
        {
            Instrument = Btc,
            Meta = new EventMeta(from, null, from, 1, EventSource.Derived),
            Stream = stream,
            State = state,
            FromUs = from,
            ToUs = to,
            Reason = reason,
        };
        await using (var store = new MarketStore(_root, Btc))
        {
        store.Publish(new FundingEvent { Instrument = Btc, Meta = new EventMeta(Us(Day, 0), Us(Day, 0), Us(Day, 0), 1, EventSource.Ws), Rate = 0.0001m });
        store.Publish(Q(bookKey, StreamState.Disconnected, t - (2 * S), null, "сеть пропала")); // открыта; часы ПК на 2 с раньше биржи
        store.Publish(Q(bookKey, StreamState.Syncing, t + (700 * S), null, "subscribe")); // подключение — не пропуск
        store.Publish(Q(funding, StreamState.Disconnected, t, null, "сеть пропала"));
        store.Publish(Q(funding, StreamState.Syncing, t + (60 * S), null, "connected")); // закрывает обрыв событий
        store.Publish(new FundingEvent { Instrument = Btc, Meta = new EventMeta(Us(Day, 86_399), Us(Day, 86_399), Us(Day, 86_399), 2, EventSource.Ws), Rate = 0.0001m });
        }

        Age(Old);
        using var catalog = MarketCatalog.Open(_root, new Clock(Now));
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        var lines = DataCalendar.Day(catalog, Btc, Day, Now.UtcDateTime).Streams;

        var book = lines.Single(s => s.Stream == DataKind.Book);
        var missing = Assert.Single(book.Spans, s => s.Kind == SpanKind.Missing);
        Assert.Equal((t - (2 * S), t + (600 * S)), (missing.FromUs, missing.ToUs)); // обрыв до новых данных, склеен с дырой
        Assert.Equal("обрыв: сеть пропала; нет данных 10 мин 0 с", missing.Reason);
        Assert.Equal((DayState.Partial, 602 * S), (book.Cell.State, book.Cell.MissingUs));

        var events = lines.Single(s => s.Stream == DataKind.Events);
        var gap = Assert.Single(events.Spans, s => s.Kind == SpanKind.Missing);
        Assert.Equal((t, t + (60 * S), "обрыв: сеть пропала"), (gap.FromUs, gap.ToUs, gap.Reason));
        Assert.Equal((DayState.Partial, "нет данных 1 мин 0 с за день: 10:00:00–10:01:00 обрыв: сеть пропала"), (events.Cell.State, events.Cell.Text));
    }

    [Fact]
    public void Склейка_пропусков_собирает_причины_но_не_больше_трёх()
    {
        List<DaySpan> spans =
        [
            new(10, 20, SpanKind.Missing, "a"),
            new(10, 20, SpanKind.Missing, "b"),
            new(15, 30, SpanKind.Missing, "c"),
            new(25, 26, SpanKind.Missing, "d"),
            new(26, 27, SpanKind.Missing, "e"),
            new(40, 50, SpanKind.Missing, "f"),
            new(-5, 5, SpanKind.Missing, "g"),
        ];
        var merged = DataCalendar.Merge(spans, 0, 45);
        Assert.Equal([new DaySpan(0, 5, SpanKind.Missing, "g"), new DaySpan(10, 30, SpanKind.Missing, "a; b; c; …"), new DaySpan(40, 45, SpanKind.Missing, "f")], merged);
    }

    // ---------- Замечания независимого обзора (раунд 1) ----------

    private static QualityEvent Q(StreamKey stream, StreamState state, long from, long? to, string reason, bool? recovered = null, long? at = null) => new()
    {
        Instrument = Btc,
        Meta = new EventMeta(at ?? to ?? from, null, at ?? to ?? from, 1, EventSource.Derived),
        Stream = stream,
        State = state,
        FromUs = from,
        ToUs = to,
        Reason = reason,
        Recovered = recovered,
    };

    private async Task<IReadOnlyList<DayLine>> DayAsync(DateOnly day, Action<MarketStore> write, DateTimeOffset? now = null)
    {
        await using (var store = new MarketStore(_root, Btc))
        {
            write(store);
        }

        Age(Old);
        using var catalog = MarketCatalog.Open(_root, new Clock(now ?? Now));
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        return DataCalendar.Day(catalog, Btc, day, (now ?? Now).UtcDateTime).Streams;
    }

    [Fact]
    public async Task Пересинхронизация_стакана_короче_5_с_с_восстановлением_это_пропуск()
    {
        Segment(SegmentKind.Book, "diff", Day, [Us(Day, 0), Us(Day, 43_200)], [Us(Day, 43_203), Us(Day, 86_399)]);
        var book = new StreamKey(Btc, "book", "diff");
        var trades = new StreamKey(Btc, "trade", "agg");
        var lines = await DayAsync(Day, store =>
        {
            // Разрыв номеров в 12:00, новый снимок через 3 с: отметка закрыта «восстановлено» — книга 3 с была неизвестна.
            store.Publish(Q(book, StreamState.Gap, Us(Day, 43_200), Us(Day, 43_203), "разрыв номеров", recovered: true));
            store.Publish(Q(book, StreamState.Stale, Us(Day, 50_000), Us(Day, 50_004), "updates resumed", recovered: true)); // номера без разрыва — книга верна
            store.Publish(Q(trades, StreamState.Gap, Us(Day, 60_000), Us(Day, 60_005), "догружено", recovered: true)); // сделки догружены — не пропуск
        });

        var line = lines.Single(l => l.Stream == DataKind.Book);
        Assert.Equal((DayState.Partial, 3 * S), (line.Cell.State, line.Cell.MissingUs));
        Assert.Equal("книга неизвестна 3 с за день: 12:00:00–12:00:03 пропуск: разрыв номеров", line.Cell.Text);
    }

    [Fact]
    public async Task Открытый_пропуск_сделок_посреди_данных_делает_день_неполным()
    {
        Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 0), Us(Day, 86_399)]);
        var lines = await DayAsync(Day, store => store.Publish(Q(new StreamKey(Btc, "trade", "agg"), StreamState.Gap, Us(Day, 36_000), null, "пропуск номеров 5")));
        var trades = lines.Single(l => l.Stream == DataKind.Trades);
        Assert.Equal((DayState.Partial, true), (trades.Cell.State, trades.Cell.Unverified));
        Assert.Contains("10:00:00–10:00:00 пропуск: пропуск номеров 5", trades.Cell.Text, StringComparison.Ordinal);
    }

    /// <summary>Хранилище без деления блоков по времени: один блок на весь день (дыр по заголовкам нет).</summary>
    private static readonly MarketStoreOptions OneBlock = new() { SplitBlockOnJumpUs = long.MaxValue, FlushEvery = TimeSpan.FromHours(1) };

    [Fact]
    public async Task Короткий_простой_записи_меньше_допуска_виден_до_первых_данных()
    {
        var tradeKey = new StreamKey(Btc, "trade", "agg");
        var t = Us(Day, 3600);
        await using (var store = new MarketStore(_root, Btc, options: OneBlock))
        {
            store.Publish(Trade(Us(Day, 0), 1));
            store.Publish(Trade(t, 2));
        }

        await using (var store = new MarketStore(_root, Btc, options: OneBlock))
        {
            Assert.NotNull(store.BeginLiveSession([tradeKey], t + S));
            store.Publish(Trade(t + (4 * S), 3)); // 4 с без сделок — меньше допуска дыр 10 с
            store.Publish(Trade(Us(Day, 86_399), 4));
        }

        Age(Old);
        using var catalog = MarketCatalog.Open(_root, new Clock(Now));
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        var trades = DataCalendar.Day(catalog, Btc, Day, Now.UtcDateTime).Streams.Single(l => l.Stream == DataKind.Trades);
        Assert.Equal((DayState.Partial, 4 * S), (trades.Cell.State, trades.Cell.MissingUs));
        Assert.Contains("01:00:00–01:00:04 запись не работала: запись была остановлена", trades.Cell.Text, StringComparison.Ordinal);
        Assert.Empty(catalog.Holes(Btc, Day, Day));
    }

    [Fact]
    public async Task Простой_дольше_суток_виден_в_дне_возобновления()
    {
        var bookKey = new StreamKey(Btc, "book", "diff");
        var before = Day.AddDays(-2);
        var book = new L2Book();
        book.Load([new PriceLevel(100, 5)], [new PriceLevel(101, 3)]);
        await using (var store = new MarketStore(_root, Btc, options: OneBlock))
        {
            var listener = store.CreateBookListener(bookKey, () => book)!;
            listener.OnBookReset(1, new EventMeta(Us(before, 86_000), null, Us(before, 86_000), 1, EventSource.Ws));
        }

        await using (var store = new MarketStore(_root, Btc, options: OneBlock))
        {
            Assert.NotNull(store.BeginLiveSession([bookKey], Us(Day, 0)));
            var listener = store.CreateBookListener(bookKey, () => book)!;
            listener.OnBookReset(2, new EventMeta(Us(Day, 3), null, Us(Day, 3), 2, EventSource.Ws)); // книга снова известна в 00:00:03
            Change(listener, book, true, 100, 6, Us(Day, 86_399), 3);
        }

        Age(Old);
        using var catalog = MarketCatalog.Open(_root, new Clock(Now));
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        var line = DataCalendar.Day(catalog, Btc, Day, Now.UtcDateTime).Streams.Single(l => l.Stream == DataKind.Book);
        Assert.Equal((DayState.Partial, 3 * S), (line.Cell.State, line.Cell.MissingUs)); // край 3 с меньше допуска, но это простой
        Assert.Contains("запись не работала: запись была остановлена", line.Cell.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Файл_без_единого_целого_блока_не_полный()
    {
        var path = SegmentFormat.FilePath(_root, Btc, Day, SegmentKind.Book, "diff");
        SegmentAppender.Open(path, SegmentKind.Book, Btc, Day, "diff", 3).Dispose(); // только заголовок файла
        Age(Old);
        using var catalog = MarketCatalog.Open(_root, new Clock(Now));
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        var line = DataCalendar.Day(catalog, Btc, Day, Now.UtcDateTime).Streams.Single(l => l.Stream == DataKind.Book);
        Assert.Equal((DayState.Partial, 86_400 * S), (line.Cell.State, line.Cell.MissingUs));
        Assert.Contains("в файле нет ни одного целого блока", line.Cell.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Непроверенное_каталогом_время_не_полное()
    {
        Segment(SegmentKind.Book, "diff", Day, [Us(Day, 0), Us(Day, 86_279)]); // данные до 23:57:59
        var checkedAt = new DateTimeOffset(2026, 12, 2, 23, 58, 0, TimeSpan.Zero);
        using var catalog = MarketCatalog.Open(_root, new Clock(checkedAt));
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);

        // Первые минуты после полуночи: конец вчерашнего дня каталог ещё не видел.
        var cell = DataCalendar.Build(catalog, [Btc], Day, Day, checkedAt.AddMinutes(7).UtcDateTime).Rows.Single(r => r.Stream == DataKind.Book).Cells.Single();
        Assert.Equal((DayState.Partial, false, 120 * S), (cell.State, cell.Live, cell.MissingUs));
        Assert.Equal("книга неизвестна 2 мин 0 с за день: 23:58:00–24:00:00 каталог ещё не проверял это время (последняя проверка 02.12 23:58 UTC)", cell.Text);

        // До проверки: сегодня полный до последней проверки; завтра, которое каталог ещё не видел, — не полное.
        var during = DataCalendar.Build(catalog, [Btc], Day, Day, checkedAt.AddMinutes(1).UtcDateTime).Rows.Single(r => r.Stream == DataKind.Book).Cells.Single();
        Assert.Equal((DayState.Full, true, "день идёт; пропусков нет до последней проверки каталога"), (during.State, during.Live, during.Text));
        var next = DataCalendar.Build(catalog, [Btc], Day.AddDays(1), Day.AddDays(1), checkedAt.AddMinutes(7).UtcDateTime).Rows.Single(r => r.Stream == DataKind.Book).Cells.Single();
        Assert.Equal(DayState.NoData, next.State); // файла нет — «нет данных», не «полный»
    }

    [Fact]
    public async Task Обрыв_ликвидаций_начинается_когда_его_заметили()
    {
        var liquidations = new StreamKey(Btc, "liquidation", "force");
        var lines = await DayAsync(Day, store =>
        {
            store.Publish(new FundingEvent { Instrument = Btc, Meta = new EventMeta(Us(Day, 0), Us(Day, 0), Us(Day, 0), 1, EventSource.Ws), Rate = 0.0001m });
            // Последняя ликвидация в 01:00, обрыв замечен в 05:00, подключение в 05:01.
            store.Publish(Q(liquidations, StreamState.Disconnected, Us(Day, 3600), null, "disconnected: сеть", recovered: false, at: Us(Day, 18_000)));
            store.Publish(Q(liquidations, StreamState.Syncing, Us(Day, 18_060), null, "connected"));
            store.Publish(new FundingEvent { Instrument = Btc, Meta = new EventMeta(Us(Day, 86_399), Us(Day, 86_399), Us(Day, 86_399), 2, EventSource.Ws), Rate = 0.0001m });
        });

        var events = lines.Single(l => l.Stream == DataKind.Events);
        Assert.Equal((DayState.Partial, 60 * S), (events.Cell.State, events.Cell.MissingUs));
        Assert.Equal("нет данных 1 мин 0 с за день: 05:00:00–05:01:00 обрыв: disconnected: сеть", events.Cell.Text);
    }

    [Fact]
    public void Последние_блоки_ищутся_по_хвосту_файла_так_же_как_с_начала()
    {
        var blocks = Enumerable.Range(0, 400).Select(i => new[] { Us(Day, i * 3), Us(Day, (i * 3) + 1) }).ToArray();
        var path = Segment(SegmentKind.Trades, "agg", Day, blocks);
        List<long> Walk(long tail)
        {
            var seen = new List<long>();
            Assert.True(SegmentReader.WalkTail(path, tail, (_, to) => seen.Add(to)));
            return seen;
        }

        var all = new List<long>();
        SegmentReader.WalkBlocks(path, long.MaxValue, (_, _, to) => all.Add(to), TestContext.Current.CancellationToken);
        Assert.Equal(all, Walk(1L << 30)); // весь файл в хвосте
        var tail = Walk(2_000);
        Assert.InRange(tail.Count, 5, all.Count - 1);
        Assert.Equal(all.TakeLast(tail.Count), tail);

        // Недописанный последний блок (сбой посреди записи) — хвост тот же, без него.
        var bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, bytes[..^3]);
        Assert.Equal(all.SkipLast(1).TakeLast(Walk(2_000).Count), Walk(2_000));
        // Мусор в конце — цепочки нет: обход с начала.
        File.WriteAllBytes(path, [.. bytes, .. new byte[100]]);
        Assert.False(SegmentReader.WalkTail(path, 2_000, (_, _) => { }));
    }

    [Fact]
    public void Вернувшийся_больше_образца_файл_сверяется_с_образцом_по_началу()
    {
        var path = Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 0)], [Us(Day, 1)]);
        Age(Old);
        var clock = new Clock(Now);
        using var catalog = MarketCatalog.Open(_root, clock);
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        var original = File.ReadAllBytes(path);
        File.Delete(path);
        Assert.Single(catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken).Problems);

        // Вернулся другим и длиннее (другое начало, лишний блок) — проблема; прежним и длиннее — рост принимается.
        Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 5)], [Us(Day, 1)], [Us(Day, 2)]);
        File.SetLastWriteTimeUtc(path, Old);
        Assert.Contains(catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken).Problems, p => p.Contains("не совпал с образцом SHA-256 (начало файла другое)", StringComparison.Ordinal));

        File.WriteAllBytes(path, original);
        Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 2)]);
        File.SetLastWriteTimeUtc(path, Old.AddMinutes(-5));
        Assert.Empty(catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken).Problems);
        Assert.Equal(3, catalog.Files(Btc).Single().Blocks);
    }

    [Fact]
    public void Дозаполнение_тоже_делит_блоки_на_скачках_времени()
    {
        var writer = TradeFillWriter.Begin(_root, Btc, Day, "agg");
        foreach (var (time, id) in new[] { (Us(Day, 10), 1L), (Us(Day, 11), 2L), (Us(Day, 20), 3L) }) writer.Add(Trade(time, id) with { Meta = new EventMeta(time, null, time, id, EventSource.Rest, EventFlags.Archive) });
        var commit = writer.Commit();
        Assert.Equal([(Us(Day, 10), Us(Day, 11)), (Us(Day, 20), Us(Day, 20))], Blocks(commit.Path));
    }

    [Fact]
    public async Task Окно_читает_календарь_во_время_проверки_каталога()
    {
        for (var d = 0; d < 20; d++) Segment(SegmentKind.Trades, "agg", Day.AddDays(-d), [Us(Day.AddDays(-d), 0), Us(Day.AddDays(-d), 86_399)]);
        using var catalog = MarketCatalog.Open(_root, new Clock(Now));
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        using var stop = new CancellationTokenSource();
        var refresher = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested) catalog.Refresh(full: true, cancel: CancellationToken.None);
        }, TestContext.Current.CancellationToken);
        for (var i = 0; i < 30; i++)
        {
            var view = DataCalendar.Build(catalog, [Btc], Day.AddDays(-19), Day, Now.UtcDateTime);
            Assert.All(view.Rows.Single(r => r.Stream == DataKind.Trades).Cells, c => Assert.Equal(DayState.Full, c.State));
        }

        await stop.CancelAsync();
        await refresher;
    }

    // ---------- Замечания независимого обзора (раунд 2) ----------

    [Fact]
    public async Task Каталог_версии_3_без_столбца_отметок_дополняется_на_месте()
    {
        Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 0)]);
        using (var catalog = MarketCatalog.Open(_root, new Clock(Now)))
        {
            catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        }

        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={MarketCatalog.PathOf(_root)};Pooling=false"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE gaps DROP COLUMN at_us;"; // пробная сборка PR: версия 3 без этого столбца
            command.ExecuteNonQuery();
        }

        using (var catalog = MarketCatalog.Open(_root, new Clock(Now)))
        {
            Assert.Null(catalog.Recovered);
            await using (var store = new MarketStore(_root, Btc))
            {
                store.Publish(Q(new StreamKey(Btc, "trade", "agg"), StreamState.Gap, Us(Day, 10), Us(Day, 20), "пропуск"));
            }

            Assert.Empty(catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken).Problems);
            Assert.Equal(Us(Day, 20), catalog.Gaps(Btc, Day, Day).Single().AtUs);
        }
    }

    [Fact]
    public void Вернувшийся_не_тем_файл_остаётся_проблемой_и_после_полной_проверки_и_свежий_ждёт_сверки()
    {
        var path = Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 0)], [Us(Day, 1)]);
        Age(Old);
        var clock = new Clock(Now);
        using var catalog = MarketCatalog.Open(_root, clock);
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        var original = File.ReadAllBytes(path);
        File.Delete(path);
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);

        // Вернулся «свежим» (только что изменён): сверка с образцом — когда остынет; до того — проблема.
        Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 5)], [Us(Day, 1)], [Us(Day, 2)]);
        File.SetLastWriteTimeUtc(path, Now.UtcDateTime);
        Assert.Contains(catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken).Problems, p => p.Contains("вернулся после пропажи", StringComparison.Ordinal));

        // Остыл: начало не совпало с образцом — проблема; полная проверка её не снимает.
        clock.Now = Now.AddMinutes(30);
        Assert.Contains(catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken).Problems, p => p.Contains("не совпал с образцом", StringComparison.Ordinal));
        Assert.Contains(catalog.Refresh(full: true, cancel: TestContext.Current.CancellationToken).Problems, p => p.Contains("не совпал с образцом", StringComparison.Ordinal));
        Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 3)]); // и дальше растёт — всё равно сверяется с образцом
        File.SetLastWriteTimeUtc(path, Old);
        Assert.Contains(catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken).Problems, p => p.Contains("не совпал с образцом", StringComparison.Ordinal));

        // Вернули прежний (из копии) — снова чисто.
        File.WriteAllBytes(path, original);
        File.SetLastWriteTimeUtc(path, Old.AddMinutes(-3));
        Assert.Empty(catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken).Problems);
        Assert.Empty(catalog.Refresh(full: true, cancel: TestContext.Current.CancellationToken).Problems);
    }

    [Fact]
    public async Task Отметка_закрытая_после_полуночи_видна_закрытой_и_в_дне()
    {
        var next = Day.AddDays(1);
        Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 0), Us(Day, 86_399)]);
        Segment(SegmentKind.Trades, "agg", next, [Us(next, 0), Us(next, 86_399)]);
        var key = new StreamKey(Btc, "trade", "agg");
        var lines = await DayAsync(Day, store =>
        {
            store.Publish(Q(key, StreamState.Gap, Us(Day, 86_395), null, "разрыв")); // открыт в 23:59:55
            store.Publish(Q(key, StreamState.Gap, Us(Day, 86_395), Us(next, 5), "разрыв", recovered: true)); // догружен после полуночи
        });

        Assert.Equal((DayState.Full, 0L), (lines.Single(l => l.Stream == DataKind.Trades).Cell.State, lines.Single(l => l.Stream == DataKind.Trades).Cell.MissingUs));
    }

    [Fact]
    public async Task Простой_потока_ликвидаций_закрывается_подключением_и_виден_целиком()
    {
        var liquidations = new StreamKey(Btc, "liquidation", "force");
        await using (var store = new MarketStore(_root, Btc))
        {
            store.Publish(new FundingEvent { Instrument = Btc, Meta = new EventMeta(Us(Day, 0), Us(Day, 0), Us(Day, 0), 1, EventSource.Ws), Rate = 0.0001m });
            store.Publish(new FundingEvent { Instrument = Btc, Meta = new EventMeta(Us(Day, 3600), Us(Day, 3600), Us(Day, 3600), 2, EventSource.Ws), Rate = 0.0001m });
        }

        await using (var store = new MarketStore(_root, Btc))
        {
            Assert.NotNull(store.BeginLiveSession([liquidations], Us(Day, 18_000)));
            store.Publish(Q(liquidations, StreamState.Syncing, Us(Day, 18_000), null, "connected")); // подключение через 4 ч
            store.Publish(new FundingEvent { Instrument = Btc, Meta = new EventMeta(Us(Day, 86_399), Us(Day, 86_399), Us(Day, 86_399), 3, EventSource.Ws), Rate = 0.0001m });
        }

        Age(Old);
        using var catalog = MarketCatalog.Open(_root, new Clock(Now));
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        var closed = catalog.Gaps(Btc, Day, Day).Single(g => g.ToUs is not null);
        Assert.Equal((Us(Day, 3600), Us(Day, 18_000)), (closed.FromUs, closed.ToUs!.Value));
        var events = DataCalendar.Day(catalog, Btc, Day, Now.UtcDateTime).Streams.Single(l => l.Stream == DataKind.Events);
        Assert.Equal((DayState.Partial, 14_400 * S), (events.Cell.State, events.Cell.MissingUs));
        Assert.Contains("запись не работала: запись была остановлена", events.Cell.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Перезапуск_при_часах_ПК_впереди_биржи_всё_равно_не_полный()
    {
        var bookKey = new StreamKey(Btc, "book", "diff");
        var book = new L2Book();
        book.Load([new PriceLevel(100, 5)], [new PriceLevel(101, 3)]);
        await using (var store = new MarketStore(_root, Btc, options: OneBlock))
        {
            var listener = store.CreateBookListener(bookKey, () => book)!;
            listener.OnBookReset(1, new EventMeta(Us(Day, 0), null, Us(Day, 0), 1, EventSource.Ws));
            Change(listener, book, true, 100, 6, Us(Day, 3600), 2);
            // Отметка качества по часам ПК — на 3 с позже последних данных книги.
            store.Publish(Q(new StreamKey(Btc, "funding", "mark"), StreamState.Syncing, Us(Day, 3603), null, "connected"));
        }

        await using (var store = new MarketStore(_root, Btc, options: OneBlock))
        {
            Assert.Equal(Us(Day, 3603), store.BeginLiveSession([bookKey], Us(Day, 3602))!.LastUs);
            var listener = store.CreateBookListener(bookKey, () => book)!;
            listener.OnBookReset(2, new EventMeta(Us(Day, 3602), null, Us(Day, 3602), 3, EventSource.Ws)); // снимок через 2 с — «раньше» отметки
            Change(listener, book, true, 100, 7, Us(Day, 86_399), 4);
        }

        Age(Old);
        using var catalog = MarketCatalog.Open(_root, new Clock(Now));
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        var line = DataCalendar.Day(catalog, Btc, Day, Now.UtcDateTime).Streams.Single(l => l.Stream == DataKind.Book);
        Assert.Equal(DayState.Partial, line.Cell.State);
        Assert.Contains("запись не работала", line.Cell.Text, StringComparison.Ordinal);
    }

    // ---------- Команды канала ----------

    [Fact]
    public async Task Календарь_день_и_бюджет_через_канал_записи()
    {
        var root = Path.Combine(_root, "host");
        var data = Path.Combine(root, "data");
        await using var host = new MarketHost(data, Path.Combine(root, "logs"), "test");
        using var service = new RecorderService(host, new RecorderIdentity("dev", 0, "x", 1, 0), Path.Combine(root, "app"), () => (false, false), _ => { }, () => { });
        var month = new RecorderRequest { Op = RecorderOp.Calendar, From = "2026-11-01", To = "2026-11-30" };

        var early = service.Handle(month);
        Assert.False(early.Ok);
        Assert.Contains("ещё не проверен", early.Error, StringComparison.Ordinal);
        Assert.False(service.Handle(month with { From = "2026-11-30", To = "2026-11-01" }).Ok);
        Assert.False(service.Handle(month with { From = "2026-01-01" }).Ok); // больше 62 дней
        Assert.False(service.Handle(month with { To = "30.11.2026" }).Ok);

        await host.RefreshCatalogAsync(full: false, progress: null, TestContext.Current.CancellationToken);
        var response = service.Handle(month);
        Assert.True(response.Ok, response.Error);
        Assert.Equal(MarketHost.Instruments.Length * 4, response.Calendar!.Rows.Count);
        Assert.All(response.Calendar.Rows, r => Assert.Equal(30, r.Cells.Count));
        Assert.All(response.Calendar.Rows.SelectMany(r => r.Cells), c => Assert.Equal(DayState.NoData, c.State));
        Assert.NotNull(response.Removals);

        // Ответ проходит через канал (JSON) без потерь.
        var parsed = RecorderProtocol.ParseResponse(RecorderProtocol.Serialize(response))!;
        Assert.Equal(response.Calendar.Rows[1].Cells[3], parsed.Calendar!.Rows[1].Cells[3]);
        Assert.Equal((response.Calendar.From, response.Calendar.To, response.Calendar.Rows[1].Stream), (parsed.Calendar.From, parsed.Calendar.To, parsed.Calendar.Rows[1].Stream));

        var day = service.Handle(new RecorderRequest { Op = RecorderOp.Day, Instrument = Btc.ToString(), Day = "2026-11-05" });
        Assert.True(day.Ok, day.Error);
        Assert.Equal(4, day.DayView!.Streams.Count);
        Assert.Null(day.Report);
        Assert.Equal(day.DayView.Streams[0].Cell, RecorderProtocol.ParseResponse(RecorderProtocol.Serialize(day))!.DayView!.Streams[0].Cell);
        Assert.False(service.Handle(new RecorderRequest { Op = RecorderOp.Day, Instrument = "kraken:spot:XBTUSD", Day = "2026-11-05" }).Ok);
        Assert.False(service.Handle(new RecorderRequest { Op = RecorderOp.Day, Instrument = Btc.ToString(), Day = "вчера" }).Ok);

        // Бюджет: пределы как в настройках; новый действует сразу, без перезапуска записи (TD32).
        Assert.False(service.Handle(new RecorderRequest { Op = RecorderOp.SetBudget, BudgetGb = RecorderService.MinBudgetGb - 1 }).Ok);
        Assert.False(service.Handle(new RecorderRequest { Op = RecorderOp.SetBudget }).Ok);
        Assert.Equal(300, host.BudgetGb);
        var budget = service.Handle(new RecorderRequest { Op = RecorderOp.SetBudget, BudgetGb = 120 });
        Assert.True(budget.Ok, budget.Error);
        Assert.Equal(120, host.BudgetGb);
        Assert.Equal(120L << 30, host.Storage.Budget!.BudgetBytes);
        for (var i = 0; i < 200 && service.Snapshot().JobRunning; i++) await Task.Delay(50, TestContext.Current.CancellationToken);
        var snapshot = service.Snapshot();
        Assert.False(snapshot.JobRunning);
        Assert.StartsWith("Бюджет диска 120 ГБ применён.", snapshot.Job, StringComparison.Ordinal);
        Assert.Equal(120L << 30, snapshot.Storage!.Budget!.BudgetBytes);
    }
}
