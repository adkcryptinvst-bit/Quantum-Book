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
        // Порядок рисования: пропуск поверх записи, дозаполнение из архива — поверх пропуска (время закрыто архивом).
        Assert.Equal([StripKind.Recorded, StripKind.Missing, StripKind.Filled], parts.Select(p => p.Kind));
        Assert.Equal((0, 0.25), (parts[0].From, parts[0].To));
        Assert.Equal(0.5, parts[1].From, 9);
        Assert.Equal((0.25, 0.75), (parts[2].From, parts[2].To));

        // Сегодня: правее последнего отрезка каталог ещё ничего не видел — отдельный вид, не «нет данных».
        var live = line with { Cell = Cell(DayState.Partial, live: true) };
        var liveParts = DataWindowText.Strip(live, Now);
        Assert.Equal(StripKind.Ahead, liveParts[0].Kind);
        Assert.Equal((0.75, 1d), (liveParts[0].From, liveParts[0].To));

        // Сегодня без данных: до последней проверки каталога — «нет данных» (фон), правее — «ещё не видно».
        var today = DateOnly.FromDateTime(Now);
        var empty = new DayLine(DataKind.Book, "diff", new CalendarCell(today, DayState.NoData, 0, 0, false, false, true, "день идёт, данных пока нет"), [], [], null);
        var emptyParts = DataWindowText.Strip(empty, Now, checkedUtc: Now.AddHours(-1));
        Assert.Equal(StripKind.Ahead, Assert.Single(emptyParts).Kind);
        Assert.Equal(11d / 24, emptyParts[0].From, 9);

        // Сырой журнал: от первой до последней записи (у сегодняшнего дня правее — «ещё не видно»).
        var todayStart = DataCalendar.DayStartUs(today);
        var journal = new DayLine(DataKind.Journal, string.Empty, new CalendarCell(today, DayState.Full, 0, 1, false, false, true, "есть"),
            [new DaySpan(todayStart + (3600 * S), todayStart + (11 * 3600 * S), SpanKind.Recorded, null)], [], null);
        var journalParts = DataWindowText.Strip(journal, Now, checkedUtc: Now.AddHours(-1));
        Assert.Equal([StripKind.Ahead, StripKind.Recorded], journalParts.Select(p => p.Kind));
        Assert.Equal((11d / 24, 1d), (journalParts[0].From, journalParts[0].To));
        Assert.Equal((1d / 24, 11d / 24), (journalParts[1].From, journalParts[1].To));
        Assert.Empty(DataWindowText.Strip(journal with { Spans = [], Cell = journal.Cell with { State = DayState.NoData, Live = false } }, Now));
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

        // «Пропусков нет» — только у полного дня; у неполного без отрезков причина — в строке состояния (сверка, отметка).
        var whole = line with { Spans = [spans[0]] };
        Assert.Equal(["пропусков нет: весь день — наша запись"], DataWindowText.Spans(whole with { Cell = Cell(DayState.Full) }));
        Assert.Equal(["пропусков нет до последней проверки каталога"], DataWindowText.Spans(whole with { Cell = Cell(DayState.Full, live: true) }));
        Assert.Equal(["отрезков без данных по времени нет — причина неполноты в строке состояния выше"], DataWindowText.Spans(whole));
        Assert.Empty(DataWindowText.Spans(whole with { Spans = [] }));
    }

    private static CatalogFile Recorded(CatalogKind kind, string path, string variant, long firstUs, long lastUs, bool holesKnown = true)
        => new(path, kind, Btc, Day, variant, CatalogSource.Recorded, Gb, Now, 1, 100, Gb, firstUs, lastUs, null, true, "sha", Now, null, HolesKnown: holesKnown);

    private static DataCalendar.Facts Facts(params CatalogFile[] files) => Facts(files, []);

    private static DataCalendar.Facts Facts(IReadOnlyList<CatalogFile> files, IReadOnlyList<CompletenessMark> completeness) => new()
    {
        Instrument = Btc,
        Files = files,
        Holes = new Dictionary<string, IReadOnlyList<DataHole>>(),
        Marks = [],
        Completeness = completeness,
        Removed = [],
    };

    [Fact]
    public void Непосчитанные_дыры_не_выглядят_записью_а_журнал_рисуется_по_времени_записей()
    {
        // Стакан весь день, но дыры файла ещё не посчитаны: не «полный», полоса — «не проверено», а не «наша запись».
        var book = Recorded(CatalogKind.Book, "binance/linear_perp/BTCUSDT/2026/12/02/book-diff.qbb", "diff", Start, Start + (86_400 * S) - 1, holesKnown: false);
        var unknown = DataCalendar.Evaluate(Facts(book), DataKind.Book, "diff", Day, Now, Now);
        Assert.Equal(DayState.Partial, unknown.Cell.State);
        Assert.DoesNotContain(unknown.Spans, s => s.Kind == SpanKind.Recorded);
        Assert.Equal([StripKind.Unknown], DataWindowText.Strip(unknown, Now, Now).Select(p => p.Kind));
        Assert.EndsWith("данные есть, дыры в них ещё не посчитаны (идёт проверка каталога)", Assert.Single(DataWindowText.Spans(unknown)), StringComparison.Ordinal);

        // Дыры посчитаны, их нет: полный, полоса — наша запись.
        var known = DataCalendar.Evaluate(Facts(book with { HolesKnown = true }), DataKind.Book, "diff", Day, Now, Now);
        Assert.Equal(DayState.Full, known.Cell.State);
        Assert.Equal([StripKind.Recorded], DataWindowText.Strip(known, Now, Now).Select(p => p.Kind));
        Assert.Equal(["пропусков нет: весь день — наша запись"], DataWindowText.Spans(known));

        // Сырой журнал: полоса — от первой до последней записи, а не весь день; журнал не весь день — не «полный».
        var raw = Recorded(CatalogKind.Journal, "raw/binance/linear_perp/BTCUSDT/2026-12-02.qbj", string.Empty, Start + (3600 * S), Start + (7200 * S));
        var journal = DataCalendar.Evaluate(Facts(raw), DataKind.Journal, string.Empty, Day, Now, Now);
        Assert.Equal((DayState.Partial, 23 * 3600 * S), (journal.Cell.State, journal.Cell.MissingUs));
        var parts = DataWindowText.Strip(journal, Now, Now);
        Assert.Equal([StripKind.Recorded, StripKind.Missing, StripKind.Missing], parts.Select(p => p.Kind));
        Assert.Equal((1d / 24, 2d / 24), (parts[0].From, parts[0].To));
        Assert.Equal(
            [
                "записи журнала 01:00:00–02:00:00 (дыры внутри сырого журнала не считаются)",
                "00:00:00–01:00:00 · 1 ч 0 мин · пропуск: журнал начался в 01:00:00",
                "02:00:00–24:00:00 · 22 ч 0 мин · пропуск: журнал кончился в 02:00:00",
            ],
            DataWindowText.Spans(journal));

        // Журнал от начала до конца дня (края до минуты) — «полный».
        var whole = DataCalendar.Evaluate(Facts(raw with { FirstTimeUs = Start + (10 * S), LastTimeUs = Start + (86_370 * S) }), DataKind.Journal, string.Empty, Day, Now, Now);
        Assert.Equal(DayState.Full, whole.Cell.State);
        Assert.Equal(["записи журнала 00:00:10–23:59:30 (дыры внутри сырого журнала не считаются)"], DataWindowText.Spans(whole));

        // Сделки, сверенные с архивом по тому же размеру файла, проверены сверкой: их время — запись, даже если дыры не посчитаны.
        var trades = Recorded(CatalogKind.Trades, "binance/linear_perp/BTCUSDT/2026/12/02/trade-agg.qbt", "agg", Start, Start + (86_400 * S) - 1, holesKnown: false);
        var mark = new CompletenessMark { AtUtc = Now, Day = Day, Variant = "agg", Archive = "a.zip", ArchiveTrades = 10, Matched = 10, RecordedBytes = trades.Bytes };
        var verified = DataCalendar.Evaluate(Facts([trades], [mark]), DataKind.Trades, "agg", Day, Now, Now);
        Assert.Equal(DayState.Full, verified.Cell.State);
        Assert.Equal([StripKind.Recorded], DataWindowText.Strip(verified, Now, Now).Select(p => p.Kind));

        // Сверка с расхождениями не проверила время: при непосчитанных дырах оно — «не проверено».
        var mismatched = DataCalendar.Evaluate(Facts([trades], [mark with { Mismatched = 1 }]), DataKind.Trades, "agg", Day, Now, Now);
        Assert.Equal(DayState.Problem, mismatched.Cell.State);
        Assert.Equal([StripKind.Unknown], DataWindowText.Strip(mismatched, Now, Now).Select(p => p.Kind));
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

        // Файл записи дописан после сверки: итог помечен «УСТАРЕЛО» (сверка повторится), а не выдаётся за текущий.
        Assert.StartsWith("Архив биржи", DataWindowText.Reconciliation(mark with { RecordedBytes = Gb }, Gb)[0], StringComparison.Ordinal);
        Assert.StartsWith("УСТАРЕЛО: файл записи дописан после сверки", DataWindowText.Reconciliation(mark with { RecordedBytes = Gb }, Gb + 1)[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Отчёт_полноты_открывается_только_из_папки_отчётов_окна()
    {
        var logs = Path.Combine(_root, "logs");
        var reports = Path.Combine(logs, "reports");
        var good = Path.Combine(reports, "completeness-binance-BTCUSDT-2026-12-02.md");
        Assert.Equal(Path.GetFullPath(good), DataWindowText.ReportFile(good, logs));
        Assert.Null(DataWindowText.ReportFile(Path.Combine(reports, "sub", "completeness-x.md"), logs));
        Assert.Null(DataWindowText.ReportFile(Path.Combine(reports, "..", "completeness-x.md"), logs));
        Assert.Null(DataWindowText.ReportFile(Path.Combine(_root, "other", "reports", "completeness-x.md"), logs));
        Assert.Null(DataWindowText.ReportFile(Path.Combine(reports, "notes.md"), logs));
        Assert.Null(DataWindowText.ReportFile(Path.Combine(reports, "completeness-x.exe"), logs));
        Assert.Null(DataWindowText.ReportFile(Path.Combine(reports, "completeness-x:stream.md"), logs));
        Assert.Null(DataWindowText.ReportFile(null, logs));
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
    public void Пока_новый_бюджет_из_окна_не_применён_удаляется_только_подтверждённое()
    {
        var day = new DateOnly(2026, 11, 1);
        var journal = new BudgetItem("raw/binance/linear_perp/BTCUSDT/2026-11-01.qbj", CatalogCategory.Journal, Btc, day, Gb, null);
        var diff = new BudgetItem("binance/linear_perp/BTCUSDT/2026/11/01/book-diff.qbb", CatalogCategory.Book, Btc, day, Gb, null);
        var depth = diff with { Path = "binance/linear_perp/BTCUSDT/2026/11/01/book-depth.qbb" };
        var plan = new BudgetPlan(100 * Gb, 100 * Gb, null, BudgetLevel.Critical, false, [journal, diff, depth], []);

        // Подтверждены журнал и один файл стакана: день стакана удаляется целиком или никак — остаётся только журнал.
        var guard = new BudgetGuard(100 * Gb, new HashSet<string> { journal.Path, diff.Path }, Now);
        var (allowed, held) = MarketHost.Guarded(plan, guard);
        Assert.Equal([journal], allowed.Remove);
        Assert.Contains("удаляется только показанное в окне; ещё файлов 2 (2,0 ГБ) не показаны", held, StringComparison.Ordinal);

        // Без подтверждения (окно старой версии) — ничего; подтверждено всё — план как есть; подтверждения нет — обычные правила.
        Assert.Empty(MarketHost.Guarded(plan, guard with { Paths = new HashSet<string>() }).Plan.Remove);
        Assert.Equal((plan, null), MarketHost.Guarded(plan, guard with { Paths = new HashSet<string> { journal.Path, diff.Path, depth.Path } }));
        Assert.Equal((plan, null), MarketHost.Guarded(plan, null));

        // Бюджет плана не тот, что подтверждён (сменился посреди проверки), — не удаляется ничего; срока у подтверждения нет.
        var other = MarketHost.Guarded(plan, guard with { BudgetBytes = 50 * Gb, SetUtc = Now.AddDays(-3) });
        Assert.Empty(other.Plan.Remove);
        Assert.Contains("бюджет только что изменён", other.Held, StringComparison.Ordinal);

        // После проверки, применившей бюджет: бюджету больше ничего не нужно — подтверждение снимается, дальше обычные правила.
        var after = plan with { UsedBytes = 89 * Gb, Level = BudgetLevel.Warning, Remove = [] };
        Assert.Equal((true, null), MarketHost.Settle(guard, after));

        // Нужно ещё, и это показанное (файл был занят) — подтверждение остаётся, следующая проверка удалит показанное.
        Assert.Equal((false, null), MarketHost.Settle(guard, plan with { Remove = [journal] }));

        // Нужно ещё непоказанное — подтверждение остаётся: следующая проверка не удалит его, пока ADK не посмотрит в окне.
        var (consume, note) = MarketHost.Settle(guard, plan with { Remove = [journal, depth] });
        Assert.False(consume);
        Assert.Contains("нужно удалить ещё файлов 1 (1,0 ГБ), которых окно не показывало — нажмите «Применить»", note, StringComparison.Ordinal);
        Assert.Equal([journal], MarketHost.Guarded(plan with { Remove = [journal, depth] }, guard).Plan.Remove);
    }

    [Fact]
    public void Подтверждение_бюджета_на_диске_переживает_перезапуск_а_испорченное_не_удаляет_ничего()
    {
        var data = Path.Combine(_root, "confirm");
        var guard = new BudgetGuard(200 * Gb, new HashSet<string> { "raw/a.qbj", "b/book-diff.qbb" }, Now);
        BudgetConfirmation.Save(data, guard);
        var read = BudgetConfirmation.Read(data, 300 * Gb, Now)!;
        Assert.Equal((guard.BudgetBytes, guard.SetUtc), (read.BudgetBytes, read.SetUtc));
        Assert.Equal(guard.Paths.Order(StringComparer.Ordinal), read.Paths.Order(StringComparer.Ordinal));

        File.WriteAllText(BudgetConfirmation.PathOf(data), "{ испорчен");
        var broken = BudgetConfirmation.Read(data, 300 * Gb, Now)!;
        Assert.Equal((300 * Gb, 0), (broken.BudgetBytes, broken.Paths.Count)); // подтверждено «ничего»: непоказанное не удалится
        Assert.True(File.Exists(BudgetConfirmation.PathOf(data) + ".bad"));
        Assert.Null(BudgetConfirmation.Read(data, 300 * Gb, Now));
    }

    [Fact]
    public async Task Новый_бюджет_принимается_только_по_тому_расчёту_что_показан()
    {
        var root = Path.Combine(_root, "host");
        await using var host = new MarketHost(Path.Combine(root, "data"), Path.Combine(root, "logs"), "test");
        using var service = new RecorderService(host, new RecorderIdentity("dev", 0, "x", 1, 0), Path.Combine(root, "app"), () => (false, false), _ => { }, () => { });
        await host.RefreshCatalogAsync(full: false, progress: null, TestContext.Current.CancellationToken);

        var preview = host.PreviewBudget(200)!;
        Assert.NotNull(host.SetBudget(250, preview.CheckedUtc)); // считали 200, применяют 250
        Assert.Equal(300, host.BudgetGb);
        Assert.Null(host.SetBudget(200, preview.CheckedUtc));
        Assert.Equal(200, host.BudgetGb);

        // Подтверждение — на диске до проверки, которая применит бюджет; удалять нечего — проверка его снимает.
        Assert.NotNull(host.Guard);
        Assert.True(File.Exists(BudgetConfirmation.PathOf(Path.Combine(root, "data"))));
        await host.RefreshCatalogAsync(full: false, progress: null, TestContext.Current.CancellationToken);
        Assert.Null(host.Guard);
        Assert.False(File.Exists(BudgetConfirmation.PathOf(Path.Combine(root, "data"))));

        // Каталог проверен заново после расчёта: показанное устарело — бюджет не меняется, окно считает заново.
        var second = host.PreviewBudget(150)!;
        await Task.Delay(20, TestContext.Current.CancellationToken);
        await host.RefreshCatalogAsync(full: false, progress: null, TestContext.Current.CancellationToken);
        var request = new RecorderRequest { Op = RecorderOp.SetBudget, BudgetGb = 150, ConfirmedCheckedUtc = second.CheckedUtc };
        var refused = service.Handle(RecorderProtocol.ParseRequest(RecorderProtocol.Serialize(request))!); // время проверки проходит канал без потерь
        Assert.False(refused.Ok);
        Assert.Contains("каталог проверен заново", refused.Error, StringComparison.Ordinal);
        Assert.Equal(200, host.BudgetGb);
        Assert.False(service.Snapshot().JobRunning);

        // Тот же запрос по свежему расчёту принимается — время проверки проходит канал без потерь.
        var third = host.PreviewBudget(150)!;
        var accepted = service.Handle(RecorderProtocol.ParseRequest(RecorderProtocol.Serialize(request with { ConfirmedCheckedUtc = third.CheckedUtc }))!);
        Assert.True(accepted.Ok, accepted.Error);
        Assert.Equal(150, host.BudgetGb);
        for (var i = 0; i < 200 && service.Snapshot().JobRunning; i++) await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(service.Snapshot().JobRunning);
    }

    [Fact]
    public async Task Неприменённое_подтверждение_бюджета_действует_и_после_перезапуска_записи()
    {
        var root = Path.Combine(_root, "restart");
        var data = Path.Combine(root, "data");
        BudgetConfirmation.Save(data, new BudgetGuard(200 * Gb, new HashSet<string> { "raw/a.qbj" }, Now));

        // Запись перезапустилась с тем же бюджетом из настроек: подтверждение снова в силе.
        await using (var same = new MarketHost(data, Path.Combine(root, "logs"), "test", diskBudgetGb: 200))
        {
            Assert.Equal(["raw/a.qbj"], same.Guard!.Paths);
        }

        // С другим бюджетом (настройка не сохранилась) — подтверждение уже не о нём: снимается.
        await using (var other = new MarketHost(data, Path.Combine(root, "logs"), "test", diskBudgetGb: 300))
        {
            Assert.Null(other.Guard);
        }

        Assert.False(File.Exists(BudgetConfirmation.PathOf(data)));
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
