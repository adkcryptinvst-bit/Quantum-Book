using System.Text.Json;
using QuantumBook.MarketData.Instruments;
using QuantumBook.Recorder;
using QuantumBook.Storage.Catalog;
using QuantumBook.Storage.RawJournal;
using QuantumBook.Storage.Segments;

namespace QuantumBook.MarketData.Tests;

/// <summary>
/// Окно «Данные» (план 4А.9б, утверждён ADK 2026-12-10 «строго»): знаки и подсказки календаря, полоса суток, отрезки,
/// итог сверки, «что удалится» с новым бюджетом и подтверждение, очередь загрузок, команды канала окна.
/// </summary>
public sealed class DataWindowViewTests : IDisposable
{
    private const long Gb = 1L << 30;
    private const long S = 1_000_000;
    private static readonly InstrumentId Btc = Specs.BinancePerp.Id;
    private static readonly DateOnly Day = new(2026, 12, 2);
    private static readonly long Start = DataCalendar.DayStartUs(Day);
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "qb-view-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static CalendarCell Cell(DayState state, bool filled = false, bool unverified = false, bool live = false, long missingUs = 0, string text = "")
        => new(Day, state, missingUs, 3 * Gb / 2, filled, unverified, live, text);

    // ---------- Календарь ----------

    [Fact]
    public void Знак_клетки_не_держится_на_одном_цвете()
    {
        Assert.Equal("✓", DataWindowText.Symbol(DayState.Full));
        Assert.Equal("!", DataWindowText.Symbol(DayState.Partial));
        Assert.Equal("×", DataWindowText.Symbol(DayState.Problem));
        Assert.Equal("⌫", DataWindowText.Symbol(DayState.Removed));
        Assert.Equal(string.Empty, DataWindowText.Symbol(DayState.NoData));

        Assert.Equal("А?", DataWindowText.Marks(Cell(DayState.Partial, filled: true, unverified: true)));
        Assert.Equal("А", DataWindowText.Marks(Cell(DayState.Full, filled: true)));
        Assert.Equal(string.Empty, DataWindowText.Marks(Cell(DayState.NoData, unverified: true)));
    }

    [Fact]
    public void Подсказка_клетки_говорит_что_сколько_и_почему()
    {
        var tip = DataWindowText.Tip(Btc.ToString(), DataKind.Book, "diff",
            Cell(DayState.Partial, live: true, missingUs: 200 * S, text: "книга неизвестна 3 мин 20 с за день: 10:00:00–10:03:20 запись не работала"));

        Assert.StartsWith("Binance BTCUSDT · стакан diff · 02.12.2026 (UTC)\nС пропусками · день идёт · нет данных 3 мин 20 с · 1,50 ГБ", tip, StringComparison.Ordinal);
        Assert.Contains("\nКнига неизвестна 3 мин 20 с", tip, StringComparison.Ordinal);

        var trades = DataWindowText.Tip(Btc.ToString(), DataKind.Trades, "agg", Cell(DayState.Full, filled: true, unverified: true));
        Assert.Contains("А — день дозаполнен из архива биржи", trades, StringComparison.Ordinal);
        Assert.Contains("? — сделки ещё не сверены с архивом биржи", trades, StringComparison.Ordinal);
    }

    [Fact]
    public void Месяц_календаря_и_подписи()
    {
        Assert.Equal((new DateOnly(2028, 2, 1), new DateOnly(2028, 2, 29)), DataWindowText.Month(new DateOnly(2028, 2, 17)));
        Assert.Equal((new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)), DataWindowText.Month(new DateOnly(2026, 12, 31)));
        Assert.Equal("Декабрь 2026", DataWindowText.MonthTitle(new DateOnly(2026, 12, 10)));
        Assert.Equal("Bybit BTCUSDT", DataWindowText.Instrument(Specs.BybitPerp.Id.ToString()));
        Assert.Equal("что-то", DataWindowText.Instrument("что-то"));
        Assert.Equal("сделки agg", DataWindowText.Stream(DataKind.Trades, "agg"));
        Assert.Equal("сырой журнал", DataWindowText.Stream(DataKind.Journal, string.Empty));
        Assert.True(RecorderService.MaxCalendarDays >= 31); // месяц — одним запросом
    }

    // ---------- День ----------

    [Fact]
    public void Полоса_суток_пропуск_поверх_записи_и_ещё_не_видимое_у_сегодняшнего_дня()
    {
        var spans = new List<DaySpan>
        {
            new(Start + (12 * 3600 * S), Start + (12 * 3600 * S) + 1, SpanKind.Missing, "пропуск: …"), // 1 мкс — всё равно виден
            new(Start, Start + (6 * 3600 * S), SpanKind.Recorded, null),
            new(Start + (6 * 3600 * S), Start + (18 * 3600 * S), SpanKind.Filled, null),
        };
        var line = new DayLine(DataKind.Trades, "agg", Cell(DayState.Partial), spans, [], null);

        var parts = DataWindowText.Strip(line, Now);
        Assert.Equal([StripKind.Recorded, StripKind.Filled, StripKind.Missing], parts.Select(p => p.Kind)); // порядок рисования
        Assert.Equal((0, 0.25), (parts[0].From, parts[0].To));
        Assert.Equal((0.25, 0.75), (parts[1].From, parts[1].To));
        Assert.Equal(0.5, parts[2].From, 9);

        // Сегодня: правее последнего отрезка каталог ещё ничего не видел — отдельный вид, не «нет данных».
        var live = line with { Cell = Cell(DayState.Partial, live: true) };
        var liveParts = DataWindowText.Strip(live, Now);
        Assert.Equal(StripKind.Ahead, liveParts[0].Kind);
        Assert.Equal((0.75, 1d), (liveParts[0].From, liveParts[0].To));

        // Сырой журнал: отрезков нет — файл есть, вся полоса «записано» (у сегодняшнего дня — до сейчас).
        var journal = new DayLine(DataKind.Journal, string.Empty, new CalendarCell(DateOnly.FromDateTime(Now), DayState.Full, 0, 1, false, false, true, "есть"), [], [], null);
        var journalParts = DataWindowText.Strip(journal, Now);
        Assert.Equal([StripKind.Ahead, StripKind.Recorded], journalParts.Select(p => p.Kind));
        Assert.Equal(0.5, journalParts[1].To, 9);
        Assert.Empty(DataWindowText.Strip(journal with { Cell = journal.Cell with { State = DayState.NoData, Live = false } }, Now));
    }

    [Fact]
    public void Отрезки_дня_по_времени_с_причиной_и_не_больше_предела()
    {
        var spans = new List<DaySpan>
        {
            new(Start, Start + (86_400 * S), SpanKind.Recorded, null),
            new(Start + (3600 * S), Start + (3725 * S), SpanKind.Missing, "запись не работала (сбой)"),
            new(Start + (60 * S), Start + (120 * S), SpanKind.Filled, null),
            new(Start + (86_000 * S), Start + (86_400 * S), SpanKind.Missing, "запись кончилась в 23:53:20"),
        };
        var line = new DayLine(DataKind.Trades, "agg", Cell(DayState.Partial), spans, [], null);

        Assert.Equal(
            [
                "00:01:00–00:02:00 · 1 мин 0 с · дозаполнено из архива биржи",
                "01:00:00–01:02:05 · 2 мин 5 с · пропуск: запись не работала (сбой)",
                "23:53:20–24:00:00 · 6 мин 40 с · пропуск: запись кончилась в 23:53:20",
            ],
            DataWindowText.Spans(line));
        Assert.Equal(["00:01:00–00:02:00 · 1 мин 0 с · дозаполнено из архива биржи", "… и ещё отрезков: 2"], DataWindowText.Spans(line, max: 1));
        Assert.Equal(["пропусков нет: весь день — наша запись"], DataWindowText.Spans(line with { Spans = [spans[0]] }));
    }

    [Fact]
    public void Файлы_и_итог_сверки_дня()
    {
        var files = new List<DayFile>
        {
            new("binance/linear_perp/BTCUSDT/2026/12/02/trade-agg.qbt", 3 * Gb / 2, 1_234_567, CatalogSource.Recorded, null, false),
            new("binance/linear_perp/BTCUSDT/2026/12/02/trade-agg.archive.qbt", 512 * 1024, 10, CatalogSource.Archive, "CRC блока не сошёлся", true),
        };
        var line = new DayLine(DataKind.Trades, "agg", Cell(DayState.Problem), [], files, null);
        Assert.Equal(
            [
                "binance/linear_perp/BTCUSDT/2026/12/02/trade-agg.qbt · 1,50 ГБ · записей 1 234 567",
                "binance/linear_perp/BTCUSDT/2026/12/02/trade-agg.archive.qbt · 512 КБ · записей 10 · из архива биржи · ПРОПАЛ С ДИСКА · ПРОБЛЕМА: CRC блока не сошёлся",
            ],
            DataWindowText.Files(line).Select(f => f.Replace('\u00A0', ' ')));

        Assert.Empty(DataWindowText.Reconciliation(null));
        var mark = new CompletenessMark
        {
            AtUtc = Now,
            Day = Day,
            Variant = "agg",
            Archive = "BTCUSDT-aggTrades-2026-12-02.zip",
            ArchiveTrades = 1000,
            Matched = 990,
            Filled = 7,
            Unexplained = 3,
            UnexplainedRanges = 1,
            FinerPrice = 3,
        };
        var lines = DataWindowText.Reconciliation(mark).Select(l => l.Replace('\u00A0', ' ')).ToList();
        Assert.StartsWith("Архив биржи BTCUSDT-aggTrades-2026-12-02.zip: сделок 1 000 · сверено ", lines[0], StringComparison.Ordinal);
        Assert.Equal("Совпало с нашей записью: 990 (99,000 %)", lines[1]);
        Assert.Equal("Дозаполнено из архива: 7 · после дозаполнения 99,700 %", lines[2]);
        Assert.Equal("НЕОБЪЯСНЁННЫХ пропусков: 3 (отрезков 1)", lines[3]);
        Assert.Equal("Не хранятся: 3 (цена мельче шага цены — 3, TD35)", lines[4]);
        Assert.Equal(2, DataWindowText.Reconciliation(mark with { Problem = "архив повреждён" }).Count);
    }

    // ---------- Бюджет ----------

    private static string Rel(string path) => Path.GetRelativePath("R", path).Replace('\\', '/');

    private static CatalogFile Journal(int ago, long bytes)
    {
        var day = DateOnly.FromDateTime(Now).AddDays(-ago);
        return new CatalogFile(Rel(RawJournalFormat.FilePath("R", Btc, day)), CatalogKind.Journal, Btc, day, string.Empty, CatalogSource.Recorded, bytes,
            day.AddDays(1).ToDateTime(new TimeOnly(1, 0), DateTimeKind.Utc), 1, 1, bytes, null, null, null, true, "sha", Now, null);
    }

    [Fact]
    public void Новый_бюджет_показывает_что_и_сколько_удалится_до_подтверждения()
    {
        // 60 дней сырого журнала по 1 ГБ = 60 ГБ; с бюджетом 50 ГБ (120 %) удалится самое старое до ≤ 45 ГБ.
        var files = Enumerable.Range(3, 60).Select(ago => Journal(ago, Gb)).ToList();
        var done = files.Select(f => (f.Instrument, f.Day)).ToHashSet();
        var inputs = new MarketHost.BudgetInputs(files, [], 60 * Gb, done, null, Now);

        var preview = MarketHost.Preview(inputs, 50 * Gb, 400 * Gb, Now, clockProblem: null);
        Assert.Equal((BudgetLevel.Critical, 15, 15 * Gb, false), (preview.Level, preview.RemoveFiles, preview.RemoveBytes, preview.Exceeded));
        Assert.Equal(15, preview.Remove.Count);
        Assert.StartsWith("сырой журнал Binance BTCUSDT " + DateOnly.FromDateTime(Now).AddDays(-62).ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture), preview.Remove[0].What, StringComparison.Ordinal);
        var confirm = DataWindowText.Confirm(preview)!.Replace('\u00A0', ' ');
        Assert.StartsWith("С бюджетом 50 ГБ занято будет 120 % (≥ 95 %): запись удалит самое старое из разрешённого, пока не станет ≤ 90 % — файлов 15, 15,00 ГБ.", confirm, StringComparison.Ordinal);
        Assert.Contains("Сделки, события, спецификации, каталог и история свечей не удаляются никогда.", confirm, StringComparison.Ordinal);
        Assert.DoesNotContain("превышен", confirm, StringComparison.Ordinal);

        // Файлов больше, чем строк: остальные — одной строкой (60 → 18 ГБ: 42 файла).
        var many = MarketHost.Preview(inputs, 20 * Gb, 400 * Gb, Now, clockProblem: null);
        Assert.Equal((BudgetPreview.MaxLines, 42, false), (many.Remove.Count, many.RemoveFiles, many.Exceeded));
        var lines = DataWindowText.ConfirmLines(many);
        Assert.Equal(BudgetPreview.MaxLines + 1, lines.Count);
        Assert.Equal("… и ещё файлов: 2 (2,00 ГБ)", lines[^1].Replace('\u00A0', ' '));

        // Сделки и прочее под защитой: даже после удаления всего разрешённого журнала бюджет превышен — это видно до подтверждения.
        var heavy = MarketHost.Preview(inputs with { UsedBytes = 100 * Gb }, 40 * Gb, 400 * Gb, Now, clockProblem: null);
        Assert.Equal((60, true), (heavy.RemoveFiles, heavy.Exceeded));
        Assert.Contains("Даже после этого бюджет останется превышен", DataWindowText.Confirm(heavy), StringComparison.Ordinal);

        // Часы ПК расходятся с биржей: удаление будет отложено — и это видно до подтверждения.
        var clock = MarketHost.Preview(inputs, 50 * Gb, 400 * Gb, Now, "часы ПК расходятся с биржей на 2 ч");
        Assert.Contains("Удаление будет отложено: часы ПК расходятся с биржей на 2 ч.", DataWindowText.Confirm(clock), StringComparison.Ordinal);

        // Удалять нечего — подтверждение не нужно, итог — уровень с новым бюджетом.
        var calm = MarketHost.Preview(inputs, 70 * Gb, 400 * Gb, Now, clockProblem: null);
        Assert.Null(DataWindowText.Confirm(calm));
        Assert.Equal("Бюджет 70 ГБ применён: занято 85 % — жёлтое предупреждение, с 95 % начнётся удаление самого старого.", DataWindowText.Applied(calm));
        Assert.Equal("Бюджет 100 ГБ применён: занято 60 %.", DataWindowText.Applied(MarketHost.Preview(inputs, 100 * Gb, null, Now, null)));
    }

    [Fact]
    public async Task Что_удалится_и_последние_сверки_через_канал_записи()
    {
        var root = Path.Combine(_root, "host");
        var data = Path.Combine(root, "data");
        await using var host = new MarketHost(data, Path.Combine(root, "logs"), "test");
        using var service = new RecorderService(host, new RecorderIdentity("dev", 0, "x", 1, 0), Path.Combine(root, "app"), () => (false, false), _ => { }, () => { });
        var request = new RecorderRequest { Op = RecorderOp.BudgetPreview, BudgetGb = 200 };

        var early = service.Handle(request);
        Assert.False(early.Ok);
        Assert.Contains("ещё не проверялся", early.Error, StringComparison.Ordinal);
        Assert.False(service.Handle(request with { BudgetGb = RecorderService.MaxBudgetGb + 1 }).Ok);

        await host.RefreshCatalogAsync(full: false, progress: null, TestContext.Current.CancellationToken);
        var response = service.Handle(request);
        Assert.True(response.Ok, response.Error);
        Assert.Equal((200 * Gb, 0, BudgetLevel.Normal), (response.Preview!.BudgetBytes, response.Preview.RemoveFiles, response.Preview.Level));
        Assert.NotNull(response.Preview.CheckedUtc);
        Assert.Equal(300, host.BudgetGb); // только посмотреть: бюджет не изменился
        Assert.Equal(response.Preview, RecorderProtocol.ParseResponse(RecorderProtocol.Serialize(response))!.Preview! with { Remove = response.Preview.Remove });

        // «Сверить день заново»: после сверки каталог проверяется сразу — итог виден в окне без ожидания 10 минут.
        var before = host.Storage.Summary!.RefreshedUtc;
        await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.True(service.Handle(new RecorderRequest { Op = RecorderOp.CheckCompleteness, Day = "2026-12-01" }).Ok);
        for (var i = 0; i < 200 && service.Snapshot().JobRunning; i++) await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(service.Snapshot().JobRunning);
        Assert.True(host.Storage.Summary!.RefreshedUtc > before, service.Snapshot().Job);
    }

    [Fact]
    public void Последние_сверки_свежие_первыми_с_итогом()
    {
        var data = Path.Combine(_root, "data");
        for (var i = 0; i < 7; i++)
        {
            CompletenessLog.Append(data, Btc, new CompletenessMark
            {
                AtUtc = Now.AddHours(i),
                Day = Day.AddDays(i % 4 == 3 ? -10 : i), // день 3 сверен раньше остальных по времени — порядок по времени сверки
                Variant = "agg",
                Archive = "a.zip",
                ArchiveTrades = 10,
                Matched = 10,
                Problem = i == 5 ? "архив повреждён" : null,
            });
        }

        using var gate = new SemaphoreSlim(1, 1);
        using var backfill = new ArchiveBackfill(data, Path.Combine(_root, "reports"), gate, () => null);
        var recent = backfill.Recent(Btc);
        Assert.Equal(ArchiveBackfill.RecentShown, recent.Count);
        Assert.Equal([Day.AddDays(6), Day.AddDays(5), Day.AddDays(4), Day.AddDays(-10), Day.AddDays(2)], recent.Select(r => r.Day));
        Assert.StartsWith("ПРОБЛЕМА: архив повреждён · сверено ", recent[1].Text, StringComparison.Ordinal);
        Assert.StartsWith("записано 100,000 %, с дозаполнением 100,000 %, необъяснённых пропусков нет · сверено ", recent[0].Text.Replace('\u00A0', ' '), StringComparison.Ordinal);

        // Снимок записи со списком проходит через канал; у записи старше 4А.9б его нет — null.
        var queue = new ArchiveDownloads(null, [], null, Now, recent);
        var snapshot = new RecorderResponse { Ok = true, Snapshot = SnapshotWith(queue) };
        var bytes = RecorderProtocol.Serialize(snapshot);
        Assert.Equal(recent, RecorderProtocol.ParseResponse(bytes)!.Snapshot!.Venues[0].Queue!.Checked);
        var old = System.Text.Json.Nodes.JsonNode.Parse(bytes)!;
        Assert.True(old["snapshot"]!["venues"]![0]!["queue"]!.AsObject().Remove("checked"));
        Assert.Null(RecorderProtocol.ParseResponse(System.Text.Encoding.UTF8.GetBytes(old.ToJsonString()))!.Snapshot!.Venues[0].Queue!.Checked);
    }

    private static RecorderSnapshot SnapshotWith(ArchiveDownloads queue) => new()
    {
        Version = "dev",
        Exe = "x",
        DataRoot = "d",
        LogsDirectory = "l",
        Venues = [new VenueSnapshot("Binance", Btc.ToString(), "BTCUSDT", null, new RawJournalStatus(null, 0, 0, 0, 0, 0, null, null, 0), null, Queue: queue)],
    };

    [Fact]
    public void Старая_запись_не_знает_команды_окна_и_окно_это_понимает()
    {
        // Неизвестная команда не разбирается — сервер канала отвечает «запрос не разобран: …» (RecorderPipe).
        var unknown = System.Text.Encoding.UTF8.GetBytes("{\"op\":\"SomethingNew\",\"protocol\":1}");
        var exception = Assert.ThrowsAny<JsonException>(() => RecorderProtocol.ParseRequest(unknown));
        Assert.True(DataWindowText.IsOldRecorder("запрос не разобран: " + exception.Message));
        Assert.True(DataWindowText.IsOldRecorder("неизвестный запрос BudgetPreview"));
        Assert.False(DataWindowText.IsOldRecorder("каталог хранилища ещё не проверен"));
        Assert.False(DataWindowText.IsOldRecorder(null));
    }

    [Fact]
    public void Строка_удаления_и_бюджет_в_окне()
    {
        var removed = new RemovedFile(Now, "binance/linear_perp/BTCUSDT/2026/11/01/book-diff.qbb", CatalogCategory.Book, new DateOnly(2026, 11, 1), 3 * Gb / 2, "sha", RemovalHistory.Budget);
        var line = DataWindowText.Removed(removed);
        Assert.Contains(" · стакан за 01.11.2026 · 1,50 ГБ · по бюджету · binance/linear_perp/BTCUSDT/2026/11/01/book-diff.qbb", line, StringComparison.Ordinal);
        Assert.Contains("по сроку хранения", DataWindowText.Removed(removed with { Reason = RemovalHistory.Age }), StringComparison.Ordinal);

        var budget = new BudgetSnapshot(290 * Gb, 300 * Gb, 15 * Gb, BudgetLevel.Critical, true, true, [], [new BudgetLine("сырой журнал …", Gb, Now, "файл занят")], "удаление отложено: нет замера часов биржи (нет связи)");
        Assert.Equal("Занято 290 ГБ из 300 ГБ (96 %) · на диске свободно 15 ГБ", DataWindowText.Used(budget));
        var warnings = DataWindowText.Warnings(budget);
        Assert.StartsWith("БЮДЖЕТ ПРЕВЫШЕН", warnings[0], StringComparison.Ordinal);
        Assert.StartsWith("МАЛО МЕСТА НА ДИСКЕ", warnings[1], StringComparison.Ordinal);
        Assert.Equal("Удаление отложено: нет замера часов биржи (нет связи)", warnings[2]);
        Assert.Equal("Не удалён: сырой журнал … — файл занят", warnings[3]);
        Assert.Empty(DataWindowText.Warnings(budget with { UsedBytes = 10 * Gb, Level = BudgetLevel.Normal, LowDisk = false, Exceeded = false, Recent = [], Error = null }));
    }
}
