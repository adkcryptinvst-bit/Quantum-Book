using System.Text;
using System.Text.Json;
using QuantumBook.MarketData.Instruments;
using QuantumBook.Storage.Catalog;
using QuantumBook.Storage.RawJournal;
using QuantumBook.Storage.Segments;

namespace QuantumBook.MarketData.Tests;

/// <summary>
/// Бюджет диска (план 4А.7, утверждён ADK 2026-12-10): пороги 80 / 95 / 90 %, порядок «временные → сырой журнал →
/// стакан», защита последних дней и дней, ждущих пересборки, что не удаляется никогда, отметки удалений до удаления.
/// </summary>
public sealed class DiskBudgetTests : IDisposable
{
    private const long Gb = 1L << 30;
    private const long Budget = 100 * Gb;
    private static readonly InstrumentId Btc = Specs.BinancePerp.Id;
    private static readonly InstrumentId Bybit = Specs.BybitPerp.Id;
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Today = DateOnly.FromDateTime(Now);
    private static readonly HashSet<(InstrumentId Instrument, DateOnly Day)> NothingAwaits = [];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "qb-budget-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static string Rel(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    /// <summary>Файл каталога: <paramref name="ago"/> дней назад, закрыт и давно не менялся, если не сказано иное.</summary>
    private static CatalogFile File(CatalogKind kind, int ago, long bytes, InstrumentId? instrument = null, string variant = "diff", bool closed = true, DateTime? modified = null)
    {
        var id = instrument ?? Btc;
        var day = Today.AddDays(-ago);
        var path = kind switch
        {
            CatalogKind.Journal => Rel("R", RawJournalFormat.FilePath("R", id, day)),
            CatalogKind.Trades => Rel("R", SegmentFormat.FilePath("R", id, day, SegmentKind.Trades, "agg")),
            CatalogKind.Events => Rel("R", SegmentFormat.FilePath("R", id, day, SegmentKind.Events, string.Empty)),
            _ => Rel("R", SegmentFormat.FilePath("R", id, day, SegmentKind.Book, variant)),
        };
        return new CatalogFile(path, kind, id, day, kind == CatalogKind.Book ? variant : string.Empty, CatalogSource.Recorded, bytes,
            modified ?? day.AddDays(1).ToDateTime(new TimeOnly(1, 0), DateTimeKind.Utc), 1, 1, bytes, null, null, null, closed, "sha-" + path, Now, null);
    }

    private static CatalogLoose Loose(string path, long bytes, double hoursAgo, string category = CatalogCategory.Temp)
        => new(path, category, bytes, Now.AddHours(-hoursAgo));

    private static BudgetPlan Plan(IReadOnlyList<CatalogFile> files, long used, IReadOnlyList<CatalogLoose>? loose = null, long? free = 500 * Gb, IReadOnlySet<(InstrumentId, DateOnly)>? awaiting = null)
        => DiskBudget.Plan(files, loose ?? [], used, Budget, free, Now, awaiting ?? NothingAwaits);

    [Fact]
    public void Пороги_80_95_и_удаление_до_90()
    {
        var files = Enumerable.Range(3, 20).Select(ago => File(CatalogKind.Journal, ago, 2 * Gb)).ToList();

        var below = Plan(files, 79 * Gb + (Gb / 2));
        Assert.Equal((BudgetLevel.Normal, 0), (below.Level, below.Remove.Count));
        Assert.Equal(BudgetLevel.Warning, Plan(files, 80 * Gb).Level);
        var warning = Plan(files, 95 * Gb - 1);
        Assert.Equal((BudgetLevel.Warning, 0), (warning.Level, warning.Remove.Count));

        // 95 % ровно: удаляется самое старое, пока не станет ≤ 90 % — 3 файла по 2 ГБ (95 → 93 → 91 → 89).
        var critical = Plan(files, 95 * Gb);
        Assert.Equal(BudgetLevel.Critical, critical.Level);
        Assert.Equal([Today.AddDays(-22), Today.AddDays(-21), Today.AddDays(-20)], critical.Remove.Select(r => r.Day!.Value));
        Assert.Equal(89 * Gb, critical.UsedAfter);
        Assert.False(critical.Exceeded);

        // Ровно 90 % после удаления — достаточно, лишнего не удаляем.
        var exact = Plan(files, 96 * Gb);
        Assert.Equal(3, exact.Remove.Count);
        Assert.Equal(90 * Gb, exact.UsedAfter);
    }

    [Fact]
    public void Порядок_временные_потом_журнал_потом_стакан_от_старых_дней()
    {
        List<CatalogFile> files =
        [
            File(CatalogKind.Book, 40, 3 * Gb),
            File(CatalogKind.Journal, 5, 2 * Gb),
            File(CatalogKind.Book, 50, 3 * Gb, Bybit),
            File(CatalogKind.Journal, 9, 2 * Gb, Bybit),
            File(CatalogKind.Journal, 9, 2 * Gb),
        ];
        var loose = new[] { Loose("tmp/download.part", Gb, 30), Loose("binance/linear_perp/BTCUSDT/2026/11/01/trade-agg.qbt.merge", Gb, 48) };

        var plan = Plan(files, 99 * Gb, loose);

        Assert.Equal(
            [
                "binance/linear_perp/BTCUSDT/2026/11/01/trade-agg.qbt.merge",
                "tmp/download.part",
                files[4].Path,
                files[3].Path,
                files[1].Path,
                files[2].Path,
            ],
            plan.Remove.Select(r => r.Path));
        Assert.Equal(
            [CatalogCategory.Temp, CatalogCategory.Temp, CatalogCategory.Journal, CatalogCategory.Journal, CatalogCategory.Journal, CatalogCategory.Book],
            plan.Remove.Select(r => r.Category));
        Assert.Equal(88 * Gb, plan.UsedAfter);
        Assert.Equal(plan.Remove.Take(DiskBudget.NextShown).Select(r => r.Path), plan.Next.Select(n => n.Path));
    }

    [Fact]
    public void Последние_3_дня_журнала_и_30_дней_стакана_и_ждущие_пересборки_защищены()
    {
        List<CatalogFile> files =
        [
            File(CatalogKind.Journal, 0, Gb, closed: false, modified: Now),
            File(CatalogKind.Journal, 1, Gb),
            File(CatalogKind.Journal, 2, Gb),
            File(CatalogKind.Journal, 3, Gb),
            File(CatalogKind.Journal, 4, Gb),
            File(CatalogKind.Book, 29, Gb),
            File(CatalogKind.Book, 30, Gb),
        ];
        var awaiting = new HashSet<(InstrumentId, DateOnly)> { (Btc, Today.AddDays(-4)) };

        var plan = Plan(files, 200 * Gb, awaiting: awaiting);

        Assert.Equal([files[3].Path, files[6].Path], plan.Remove.Select(r => r.Path));
        Assert.True(plan.Exceeded);

        // Дни, ждущие пересборки, узнать не удалось — сырой журнал не удаляется вовсе.
        var unknown = DiskBudget.Plan(files, [], 200 * Gb, Budget, null, Now, awaitingRebuild: null);
        Assert.Equal([files[6].Path], unknown.Remove.Select(r => r.Path));
    }

    [Fact]
    public void Незакрытый_или_недавно_изменённый_файл_не_удаляется_а_день_стакана_только_целиком()
    {
        List<CatalogFile> files =
        [
            File(CatalogKind.Journal, 10, Gb, closed: false),
            File(CatalogKind.Journal, 11, Gb, modified: Now.AddMinutes(-5)),
            File(CatalogKind.Book, 40, Gb, variant: "diff"),
            File(CatalogKind.Book, 40, Gb, variant: "snap", closed: false),
            File(CatalogKind.Book, 41, 6 * Gb, variant: "diff"),
            File(CatalogKind.Book, 41, Gb, variant: "snap"),
        ];

        var plan = Plan(files, 95 * Gb);

        // Хватило бы одного файла, но день 41 уходит целиком; день 40 ждёт, пока закроется второй файл.
        Assert.Equal([files[4].Path, files[5].Path], plan.Remove.Select(r => r.Path));
        Assert.Equal(88 * Gb, plan.UsedAfter);
    }

    [Fact]
    public void Сделки_события_и_прочее_не_удаляются_никогда_даже_при_200_процентах()
    {
        List<CatalogFile> files =
        [
            File(CatalogKind.Trades, 400, 50 * Gb),
            File(CatalogKind.Events, 400, Gb),
            File(CatalogKind.Trades, 40, 50 * Gb, Bybit),
        ];
        var loose = new[]
        {
            Loose("history/binance/linear_perp/BTCUSDT/candles/1h/x.tmp", Gb, 1000),
            Loose("fixtures/20261209/trades.jsonl.tmp", Gb, 1000),
            Loose("binance/linear_perp/BTCUSDT/rebuild.json", Gb, 1000, CatalogCategory.Rebuild),
        };

        var plan = Plan(files, 200 * Gb, loose);

        Assert.Empty(plan.Remove);
        Assert.Empty(plan.Next);
        Assert.Equal(BudgetLevel.Critical, plan.Level);
        Assert.True(plan.Exceeded);
    }

    [Fact]
    public void Временные_удаляются_только_старше_суток_и_остатки_пересборки_тоже()
    {
        var loose = new[]
        {
            Loose("tmp/fresh.part", Gb, 23),
            Loose(".rebuild/binance-linear_perp-BTCUSDT/binance/linear_perp/BTCUSDT/2026/12/01/trade-agg.qbt", Gb, 25, CatalogCategory.Rebuild),
            Loose("binance/linear_perp/BTCUSDT/rebuild.json.tmp", Gb, 26),
        };

        var plan = Plan([], 99 * Gb, loose);

        Assert.Equal([loose[2].Path, loose[1].Path], plan.Remove.Select(r => r.Path));
        Assert.All(plan.Remove, r => Assert.Null(r.Instrument));
    }

    [Fact]
    public void Мало_места_на_диске_только_предупреждение()
    {
        var files = new[] { File(CatalogKind.Journal, 10, Gb) };

        var plan = Plan(files, 10 * Gb, free: 19 * Gb);

        Assert.True(plan.LowDisk);
        Assert.Equal(BudgetLevel.Normal, plan.Level);
        Assert.Empty(plan.Remove);
        Assert.Equal([files[0].Path], plan.Next.Select(n => n.Path));
        Assert.False(Plan(files, 10 * Gb, free: 20 * Gb).LowDisk);
        Assert.False(Plan(files, 10 * Gb, free: null).LowDisk);
    }

    private string Put(string relative, int bytes, DateTime modifiedUtc)
    {
        var path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllBytes(path, new byte[bytes]);
        System.IO.File.SetLastWriteTimeUtc(path, modifiedUtc);
        return path;
    }

    [Fact]
    public void Удаление_пишет_отметку_и_журнал_до_удаления_и_пропускает_свежее()
    {
        var old = Now.AddDays(-5);
        var journal = File(CatalogKind.Journal, 20, 100);
        var book = File(CatalogKind.Book, 40, 200);
        var fresh = File(CatalogKind.Journal, 19, 50);
        var gone = File(CatalogKind.Journal, 18, 70);
        Put(journal.Path, 100, old);
        Put(book.Path, 200, old);
        Put(fresh.Path, 50, Now.AddMinutes(-3)); // в каталоге закрыт, а на диске только что изменился
        Put("tmp/x.part", 10, old);
        var logs = Path.Combine(_root, "logs");
        var plan = new BudgetPlan(96 * Gb, Budget, null, BudgetLevel.Critical, false,
            [new BudgetItem("tmp/x.part", CatalogCategory.Temp, null, null, 10, null), Item(journal), Item(book), Item(fresh), Item(gone)], []);

        var run = DiskBudget.Apply(_root, logs, plan, Now, TestContext.Current.CancellationToken);

        Assert.Equal(["tmp/x.part", journal.Path, book.Path], run.Removed.Select(r => r.Path));
        Assert.Equal(310, run.Bytes);
        var kept = Assert.Single(run.Kept);
        Assert.Equal(fresh.Path, kept.Item.Path);
        Assert.Contains("10 минут", kept.Error, StringComparison.Ordinal);
        Assert.False(System.IO.File.Exists(Path.Combine(_root, journal.Path)));
        Assert.True(System.IO.File.Exists(Path.Combine(_root, fresh.Path)));

        var (marks, bad) = RemovalHistory.Read(_root, Btc);
        Assert.Equal(0, bad);
        Assert.Equal([journal.Path, book.Path], marks.Select(m => m.Path));
        Assert.Equal((Now, CatalogCategory.Book, book.Day, 200L, book.Sha256, RemovalHistory.Budget), (marks[1].AtUtc, marks[1].Category, marks[1].Day, marks[1].Bytes, marks[1].Sha256, marks[1].Reason));

        var log = System.IO.File.ReadAllLines(Path.Combine(logs, "storage-2026-12.jsonl"));
        Assert.Equal(3, log.Length);
        using var first = JsonDocument.Parse(log[1]);
        Assert.Equal("remove", first.RootElement.GetProperty("action").GetString());
        Assert.Equal(journal.Path, first.RootElement.GetProperty("path").GetString());
        Assert.Equal(96 * Gb - 10, first.RootElement.GetProperty("used").GetInt64());
        Assert.Equal(95, first.RootElement.GetProperty("percent").GetInt32());
    }

    private static BudgetItem Item(CatalogFile f) => new(f.Path, CatalogCategory.Of(f.Kind), f.Instrument, f.Day, f.Bytes, f.Sha256);

    [Fact]
    public void Отметка_не_записалась_файл_остаётся()
    {
        var journal = File(CatalogKind.Journal, 20, 100);
        Put(journal.Path, 100, Now.AddDays(-5));
        Directory.CreateDirectory(RemovalHistory.PathOf(_root, Btc)); // на месте removed.jsonl — папка
        var plan = new BudgetPlan(96 * Gb, Budget, null, BudgetLevel.Critical, false, [Item(journal)], []);

        var run = DiskBudget.Apply(_root, Path.Combine(_root, "logs"), plan, Now, TestContext.Current.CancellationToken);

        Assert.Empty(run.Removed);
        Assert.StartsWith("не записана отметка удаления", Assert.Single(run.Kept).Error, StringComparison.Ordinal);
        Assert.True(System.IO.File.Exists(Path.Combine(_root, journal.Path)));
        Assert.False(Directory.Exists(Path.Combine(_root, "logs")));
    }

    [Fact]
    public void Занятый_файл_остаётся_и_удаление_идёт_дальше()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "открытый файл мешает удалению только в Windows");
        var busy = File(CatalogKind.Journal, 21, 100);
        var next = File(CatalogKind.Journal, 20, 100);
        Put(busy.Path, 100, Now.AddDays(-5));
        Put(next.Path, 100, Now.AddDays(-5));
        var plan = new BudgetPlan(96 * Gb, Budget, null, BudgetLevel.Critical, false, [Item(busy), Item(next)], []);

        BudgetRun run;
        using (new FileStream(Path.Combine(_root, busy.Path), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            run = DiskBudget.Apply(_root, Path.Combine(_root, "logs"), plan, Now, TestContext.Current.CancellationToken);
        }

        Assert.Equal([next.Path], run.Removed.Select(r => r.Path));
        Assert.Equal(busy.Path, Assert.Single(run.Kept).Item.Path);
        var log = System.IO.File.ReadAllLines(Path.Combine(_root, "logs", "storage-2026-12.jsonl"));
        Assert.Equal(["remove", "kept", "remove"], log.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("action").GetString()));
    }

    [Fact]
    public void Путь_вне_папки_данных_не_удаляется()
    {
        var outside = Path.Combine(Path.GetTempPath(), "qb-budget-outside-" + Guid.NewGuid().ToString("N") + ".qraw");
        System.IO.File.WriteAllBytes(outside, [1]);
        try
        {
            Directory.CreateDirectory(_root);
            var plan = new BudgetPlan(96 * Gb, Budget, null, BudgetLevel.Critical, false,
                [new BudgetItem("../" + Path.GetFileName(outside), CatalogCategory.Temp, null, null, 1, null)], []);

            var run = DiskBudget.Apply(_root, Path.Combine(_root, "logs"), plan, Now, TestContext.Current.CancellationToken);

            Assert.Empty(run.Removed);
            Assert.True(System.IO.File.Exists(outside));
        }
        finally
        {
            System.IO.File.Delete(outside);
        }
    }

    [Fact]
    public void Каталог_после_удаления_не_видит_файлов_а_отметки_объясняют_пропуск()
    {
        var old = Now.AddDays(-2);
        var journalOld = Put(Rel(_root, RawJournalFormat.FilePath(_root, Btc, Today.AddDays(-10))), 4096, old);
        var journalNew = Put(Rel(_root, RawJournalFormat.FilePath(_root, Btc, Today.AddDays(-1))), 4096, old);
        Put(".rebuild/binance-linear_perp-BTCUSDT/x/trade-agg.qbt", 100, old);
        Put("tmp/archive.part", 100, old);
        Put("binance/linear_perp/BTCUSDT/rebuild.json", 10, old);
        Put("history/binance/linear_perp/BTCUSDT/candles/1h/a.csv", 100, old);

        using var catalog = MarketCatalog.Open(_root, new FixedClock(Now));
        var refresh = catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);
        Assert.Equal(
            [".rebuild/binance-linear_perp-BTCUSDT/x/trade-agg.qbt", "tmp/archive.part"],
            (refresh.Loose ?? []).Select(l => l.Path).Order(StringComparer.Ordinal));

        // Бюджет 10 КБ: всё занятое — больше 95 %; удаляется всё разрешённое, кроме последних 3 дней журнала.
        var plan = DiskBudget.Plan(catalog.Files(), refresh.Loose!, refresh.Summary.TotalBytes, 10 * 1024, null, Now, NothingAwaits);
        Assert.Equal(3, plan.Remove.Count);
        DiskBudget.Apply(_root, Path.Combine(_root, "logs"), plan, Now, TestContext.Current.CancellationToken);
        catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);

        Assert.Equal([Rel(_root, journalNew)], catalog.Files().Select(f => f.Path));
        Assert.False(System.IO.File.Exists(journalOld));
        Assert.True(System.IO.File.Exists(Path.Combine(_root, "binance", "linear_perp", "BTCUSDT", "rebuild.json")));
        Assert.Equal([Rel(_root, journalOld)], RemovalHistory.Read(_root, Btc).Files.Select(f => f.Path));
        var usage = catalog.Summary.Usage.ToDictionary(u => u.Category, u => u.Files);
        Assert.Equal(1, usage[CatalogCategory.Instruments]); // removed.jsonl считается справочником инструмента, не «прочим»
    }

    private sealed class FixedClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
    }

    [Fact]
    public void Срок_журнала_тоже_оставляет_отметку()
    {
        Directory.CreateDirectory(RawJournalFormat.Directory(_root, Btc));
        for (var d = 0; d < 4; d++) System.IO.File.WriteAllText(RawJournalFormat.FilePath(_root, Btc, Today.AddDays(-d)), "xyz");

        Assert.Equal(2, RawJournalRetention.DeleteOlderThan(_root, Btc, Today, keepDays: 2, utcNow: Now));

        var marks = RemovalHistory.Read(_root, Btc).Files;
        Assert.Equal([Today.AddDays(-3), Today.AddDays(-2)], marks.Select(m => m.Day!.Value).Order());
        Assert.All(marks, m => Assert.Equal((RemovalHistory.Age, CatalogCategory.Journal, 3L, Now), (m.Reason, m.Category, m.Bytes, m.AtUtc)));
        Assert.All(marks, m => Assert.StartsWith("raw/", m.Path, StringComparison.Ordinal));
    }

    [Fact]
    public void Оборванная_строка_отметок_не_мешает_следующей()
    {
        var path = RemovalHistory.PathOf(_root, Btc);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, """{"at":"2026-12-01T00:00:00.000Z","path":"a","cat""", new UTF8Encoding(false));

        RemovalHistory.Append(_root, Btc, new RemovedFile(Now, "raw/x.qraw", CatalogCategory.Journal, Today, 5, null, RemovalHistory.Age));

        var (files, bad) = RemovalHistory.Read(_root, Btc);
        Assert.Equal(1, bad);
        Assert.Equal(new RemovedFile(Now, "raw/x.qraw", CatalogCategory.Journal, Today, 5, null, RemovalHistory.Age), Assert.Single(files));
        Assert.Empty(RemovalHistory.Read(_root, Bybit).Files);
    }

    [Fact]
    public void Название_файла_для_окна()
    {
        Assert.Equal("сырой журнал Binance BTCUSDT 20.11.2026", DiskBudget.Describe(Item(File(CatalogKind.Journal, 20, 1))));
        Assert.Equal("стакан Bybit BTCUSDT 31.10.2026 book-diff.qbb", DiskBudget.Describe(Item(File(CatalogKind.Book, 40, 1, Bybit))));
        Assert.Equal("временные tmp/x.part", DiskBudget.Describe(new BudgetItem("tmp/x.part", CatalogCategory.Temp, null, null, 1, null)));
        Assert.Equal((0, 95, 999), (DiskBudget.Percent(1, 0), DiskBudget.Percent(95 * Gb, Budget), DiskBudget.Percent(long.MaxValue, 1)));
    }
}
