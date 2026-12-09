using System.Buffers;
using System.Text;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;
using QuantumBook.Storage.Catalog;
using QuantumBook.Storage.RawJournal;
using QuantumBook.Storage.Segments;

namespace QuantumBook.MarketData.Tests;

/// <summary>
/// Каталог <c>market.db</c> (DATABASE_DESIGN.md §1, §7; STAGE_04.md, 4А.6): какие файлы рынка лежат на диске и что в них,
/// продолжение проверки равно полной, SHA-256 закрытого дня, незаконченный хвост, пропавшие файлы, испорченный каталог,
/// интервалы пропусков, версии спецификаций. Рыночные файлы каталог только читает.
/// </summary>
public sealed class MarketCatalogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "qb-catalog-" + Guid.NewGuid().ToString("N"));
    private static readonly InstrumentId Btc = Specs.BinancePerp.Id;
    private static readonly DateOnly Day = new(2026, 12, 2);
    private static readonly DateTimeOffset DayStart = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Время файлов «давно не менялись» — для закрытых дней.</summary>
    private static readonly DateTime Old = new(2026, 12, 3, 1, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Сегмент из блоков; запись — одно число, время записи — в заголовке блока.</summary>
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

    private static long Us(DateOnly day, int seconds) => ((day.ToDateTime(TimeOnly.MinValue) - DateTime.UnixEpoch).Ticks / 10) + (seconds * 1_000_000L);

    private static QualityEvent Quality(long atUs, StreamState state, long fromUs, long? toUs, string reason = "пропуск") => new()
    {
        Instrument = Btc,
        Meta = new EventMeta(atUs, null, atUs, 1, EventSource.Derived),
        Stream = new StreamKey(Btc, "trade", "agg"),
        State = state,
        FromUs = fromUs,
        ToUs = toUs,
        Reason = reason,
    };

    private async Task<string> JournalAsync(DateOnly day, int frames)
    {
        var writer = new RawJournalWriter(_root, Btc, options: new RawJournalOptions { BlockRecords = 2, KeepDays = 100_000 });
        await using (writer)
        {
            for (var i = 0; i < frames; i++)
            {
                writer.Write(new RawFrame(7, Us(day, 10 + i), i + 1, new StreamKey(Btc, "trade", "agg"), EventSource.Ws, Encoding.UTF8.GetBytes($$"""{"i":{{i}}}""")));
            }
        }

        return RawJournalFormat.FilePath(_root, Btc, day);
    }

    private void Other(string relative, int bytes)
    {
        var path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
    }

    private void Age(DateTime modifiedUtc)
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            if (!Path.GetFileName(file).StartsWith(MarketCatalog.FileName, StringComparison.Ordinal)) File.SetLastWriteTimeUtc(file, modifiedUtc);
        }
    }

    private static string Rel(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    [Fact]
    public async Task Все_файлы_рынка_попадают_в_каталог_с_видом_днём_и_записями()
    {
        var trades = Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 1), Us(Day, 2), Us(Day, 3)], [Us(Day, 4), Us(Day, 5)]);
        var book = Segment(SegmentKind.Book, "diff", Day, [Us(Day, 2), Us(Day, 9)]);
        await using (var store = new MarketStore(_root, Btc))
        {
            store.Publish(Quality(Us(Day, 20), StreamState.Gap, Us(Day, 15), Us(Day, 20)));
        }

        var journal = await JournalAsync(Day, 5);
        Other("history/binance/linear_perp/BTCUSDT/candles/1h/BTCUSDT-1h-2026-11.zip", 300);
        Other("fixtures/20261209-1200/trades.jsonl", 40);
        Other(".rebuild/binance-linear_perp-BTCUSDT/binance/linear_perp/BTCUSDT/2026/12/02/trade-agg.qbt", 50);
        Other("binance/linear_perp/BTCUSDT/instrument.json", 20);
        Other("binance/linear_perp/BTCUSDT/2026/12/02/book-diff.qbb.bad", 10);

        using var catalog = MarketCatalog.Open(_root, new Clock(DayStart.AddDays(1)));
        var refresh = catalog.Refresh(full: false, cancel: TestContext.Current.CancellationToken);

        Assert.Empty(refresh.Problems);
        Assert.Equal(4, refresh.Files);
        var files = catalog.Files(Btc);
        Assert.Equal([CatalogKind.Book, CatalogKind.Events, CatalogKind.Trades, CatalogKind.Journal], files.OrderBy(f => f.Path.StartsWith("raw", StringComparison.Ordinal)).ThenBy(f => f.Path, StringComparer.Ordinal).Select(f => f.Kind));
        var trade = files.Single(f => f.Kind == CatalogKind.Trades);
        Assert.Equal((Rel(_root, trades), "agg", Day, 2, 5L, Us(Day, 1), Us(Day, 5)), (trade.Path, trade.Variant, trade.Day, trade.Blocks, trade.Records, trade.FirstTimeUs, trade.LastTimeUs));
        Assert.Equal(new FileInfo(trades).Length, trade.Bytes);
        Assert.Equal((Rel(_root, book), "diff", 1, 2L), files.Single(f => f.Kind == CatalogKind.Book) is var b ? (b.Path, b.Variant, b.Blocks, b.Records) : default);
        var raw = files.Single(f => f.Kind == CatalogKind.Journal);
        Assert.Equal((Rel(_root, journal), 5L, Day), (raw.Path, raw.Records, raw.Day));
        Assert.All(files, f => Assert.Equal(CatalogSource.Recorded, f.Source));

        var summary = catalog.Summary;
        Assert.Equal((4, 1, Day, Day, 0, 1), (summary.Files, summary.Days, summary.FirstDay, summary.LastDay, summary.Problems, summary.Gaps));
        var usage = summary.Usage.ToDictionary(u => u.Category, u => u.Bytes);
        Assert.Equal(300, usage[CatalogCategory.History]);
        Assert.Equal(40, usage[CatalogCategory.Fixtures]);
        Assert.Equal(50, usage[CatalogCategory.Rebuild]);
        Assert.Equal(20, usage[CatalogCategory.Instruments]);
        Assert.Equal(10, usage[CatalogCategory.SetAside]);
        Assert.True(usage[CatalogCategory.Catalog] > 0);
        Assert.Equal(new FileInfo(trades).Length, usage[CatalogCategory.Trades]);
        Assert.Equal(summary.Usage.Sum(u => u.Bytes), summary.TotalBytes);
        Assert.NotNull(summary.RefreshedUtc);
        Assert.Null(summary.FullCheckUtc);
    }

    [Fact]
    public void Обычная_проверка_продолжает_с_прошлого_конца_полная_читает_всё()
    {
        // Первый блок больше 64 КБ: начало файла (по нему видно, что файл не заменён) не меняется при дописывании.
        var noise = new byte[70_000];
        new Random(5).NextBytes(noise);
        var path = SegmentFormat.FilePath(_root, Btc, Day, SegmentKind.Trades, "agg");
        using (var appender = SegmentAppender.Open(path, SegmentKind.Trades, Btc, Day, "agg", 3))
        {
            appender.Add(Us(Day, 1), 0, (_, buffer) => buffer.Write(noise));
            appender.Add(Us(Day, 2), 0, (_, buffer) => buffer.Write([(byte)1]));
            appender.CloseBlock();
        }

        using var catalog = MarketCatalog.Open(_root, new Clock(DayStart.AddHours(12)));
        Assert.Equal(1, catalog.Refresh(false, cancel: TestContext.Current.CancellationToken).Scanned);
        Assert.Equal(0, catalog.Refresh(false, cancel: TestContext.Current.CancellationToken).Scanned); // ничего не менялось

        using (var appender = SegmentAppender.Open(path, SegmentKind.Trades, Btc, Day, "agg", 3))
        {
            appender.Add(Us(Day, 0), 0, (_, buffer) => buffer.Write([(byte)1])); // запоздавшая запись в новом блоке
            appender.Add(Us(Day, 8), 0, (_, buffer) => buffer.Write([(byte)1]));
            appender.CloseBlock();
        }

        Assert.Equal(1, catalog.Refresh(false, cancel: TestContext.Current.CancellationToken).Scanned);
        var resumed = catalog.Files().Single();
        var full = SegmentReader.Scan(path);
        Assert.Equal((full.Blocks, full.Records, full.ValidLength, full.FirstTimeUs, full.LastTimeUs), (resumed.Blocks, resumed.Records, resumed.ValidLength, resumed.FirstTimeUs, resumed.LastTimeUs));
        Assert.Equal((2, 4L, Us(Day, 0), Us(Day, 8)), (resumed.Blocks, resumed.Records, resumed.FirstTimeUs, resumed.LastTimeUs));

        // Порча внутри старого блока за первыми 64 КБ: обычная проверка читает только новое и её не видит, полная — видит.
        using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            file.Position = 66_000;
            var b = file.ReadByte();
            file.Position = 66_000;
            file.WriteByte((byte)(b ^ 0xFF));
        }

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        Assert.Empty(catalog.Refresh(false, cancel: TestContext.Current.CancellationToken).Problems);
        Assert.NotNull(SegmentReader.Scan(path).Problem);
        Assert.Single(catalog.Refresh(true, cancel: TestContext.Current.CancellationToken).Problems);
        Assert.Equal(1, catalog.Summary.Problems);
    }

    [Fact]
    public void Файл_заменённый_с_новым_началом_проверяется_заново_целиком()
    {
        var path = Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 100), Us(Day, 101)]);
        using var catalog = MarketCatalog.Open(_root, new Clock(DayStart.AddHours(12)));
        catalog.Refresh(false, cancel: TestContext.Current.CancellationToken);

        // Пересборка ставит восстановленную часть спереди: файл длиннее, но прежний конец уже не конец.
        var merged = path + ".merge";
        File.Move(path, merged);
        Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 1), Us(Day, 2), Us(Day, 3)], [Us(Day, 100), Us(Day, 101)]);
        File.Delete(merged);

        catalog.Refresh(false, cancel: TestContext.Current.CancellationToken);
        var entry = catalog.Files().Single();
        Assert.Equal((2, 5L, Us(Day, 1), Us(Day, 101), (string?)null), (entry.Blocks, entry.Records, entry.FirstTimeUs, entry.LastTimeUs, entry.Problem));
    }

    [Fact]
    public void Закрытый_день_хэшируется_один_раз_а_подмена_видна_при_полной_проверке()
    {
        var path = Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 1), Us(Day, 2)]);
        Age(Old);
        using var catalog = MarketCatalog.Open(_root, new Clock(DayStart.AddDays(2)));
        var first = catalog.Refresh(false, cancel: TestContext.Current.CancellationToken);
        Assert.Equal(1, first.Hashed);
        var entry = catalog.Files().Single();
        Assert.True(entry.Closed);
        Assert.Matches("^[0-9a-f]{64}$", entry.Sha256!);

        Assert.Equal((0, 0), catalog.Refresh(false, cancel: TestContext.Current.CancellationToken) is var r ? (r.Scanned, r.Hashed) : default);

        // Другое содержимое того же размера с целыми CRC и прежним временем изменения.
        File.Delete(path);
        Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 3), Us(Day, 4)]);
        File.SetLastWriteTimeUtc(path, Old);
        Assert.Null(SegmentReader.Scan(path).Problem);
        Assert.Equal(entry.Bytes, new FileInfo(path).Length);

        Assert.Empty(catalog.Refresh(false, cancel: TestContext.Current.CancellationToken).Problems); // обычная проверка не читает неизменные файлы
        var check = catalog.Refresh(true, cancel: TestContext.Current.CancellationToken);
        Assert.Equal(1, check.Hashed);
        Assert.Contains("SHA-256", Assert.Single(check.Problems), StringComparison.Ordinal);
        Assert.Equal(entry.Sha256, catalog.Files().Single().Sha256); // ожидаемый хэш остаётся прежним
        Assert.Equal(1, catalog.Summary.Problems);
        Assert.NotNull(catalog.Summary.FullCheckUtc);
    }

    [Fact]
    public void Незаконченный_хвост_проблема_только_у_закрытого_дня()
    {
        var path = Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 1), Us(Day, 2)]);
        var good = new FileInfo(path).Length;
        File.AppendAllBytes(path, [0x51, 0x53, 0x42, 0x31, 9, 9, 9]); // блок в пути на диск
        var clock = new Clock(DayStart.AddHours(12));
        using var catalog = MarketCatalog.Open(_root, clock);

        var open = catalog.Refresh(false, cancel: TestContext.Current.CancellationToken);
        Assert.Empty(open.Problems);
        Assert.Equal(good, catalog.Files().Single().ValidLength);

        Age(Old);
        clock.Now = DayStart.AddDays(2);
        var closed = catalog.Refresh(false, cancel: TestContext.Current.CancellationToken);
        Assert.StartsWith("повреждённый хвост 7 байт", Assert.Single(closed.Problems).Split(": ", 2)[1], StringComparison.Ordinal);
        Assert.Equal(1, catalog.Summary.Problems);
    }

    [Fact]
    public async Task Пропавшие_файлы_уходят_из_каталога()
    {
        var trades = Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 1)]);
        var journal = await JournalAsync(Day, 3);
        using var catalog = MarketCatalog.Open(_root, new Clock(DayStart.AddHours(12)));
        catalog.Refresh(false, cancel: TestContext.Current.CancellationToken);
        Assert.Equal(2, catalog.Summary.Files);

        File.Delete(journal); // срок журнала
        var refresh = catalog.Refresh(false, cancel: TestContext.Current.CancellationToken);
        Assert.Equal(1, refresh.Removed);
        Assert.Equal(Rel(_root, trades), Assert.Single(catalog.Files()).Path);
    }

    [Fact]
    public void Испорченный_каталог_откладывается_и_собирается_заново()
    {
        Segment(SegmentKind.Trades, "agg", Day, [Us(Day, 1), Us(Day, 2)]);
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(MarketCatalog.PathOf(_root), Encoding.ASCII.GetBytes(new string('x', 8192)));

        using var catalog = MarketCatalog.Open(_root, new Clock(DayStart.AddHours(12)));
        Assert.Contains(".bad", catalog.Recovered, StringComparison.Ordinal);
        Assert.True(File.Exists(MarketCatalog.PathOf(_root) + ".bad"));
        catalog.Refresh(false, cancel: TestContext.Current.CancellationToken);
        Assert.Equal(2L, Assert.Single(catalog.Files()).Records);
        var setAside = Directory.GetFiles(_root, MarketCatalog.FileName + ".bad*").Sum(f => new FileInfo(f).Length);
        Assert.Equal(setAside, catalog.Summary.Usage.Single(u => u.Category == CatalogCategory.SetAside).Bytes);
    }

    [Fact]
    public async Task Каталог_другой_версии_тоже_откладывается()
    {
        using (var catalog = MarketCatalog.Open(_root))
        {
            Assert.Null(catalog.Recovered);
        }

        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={MarketCatalog.PathOf(_root)};Pooling=false"))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version=99;";
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        using var reopened = MarketCatalog.Open(_root);
        Assert.Contains("версия каталога 99", reopened.Recovered, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Пропуск_открытый_в_один_день_и_закрытый_в_другой_один()
    {
        var next = Day.AddDays(1);
        var from = Us(Day, 86_390);
        await using (var store = new MarketStore(_root, Btc))
        {
            store.Publish(Quality(from, StreamState.Gap, from, null, "обрыв связи"));
            store.Publish(Quality(Us(Day, 100), StreamState.Normal, Us(Day, 100), null));
            store.Publish(Quality(Us(next, 30), StreamState.Gap, from, Us(next, 30), "обрыв связи"));
            store.Publish(Quality(Us(next, 40), StreamState.Syncing, Us(next, 31), Us(next, 40), "снимок"));
            store.Publish(Quality(Us(next, 50), StreamState.Gap, Us(next, 45), Us(next, 50)) with { Meta = new EventMeta(Us(next, 50), null, Us(next, 50), 2, EventSource.Derived, EventFlags.ParseError) });
        }

        using var catalog = MarketCatalog.Open(_root, new Clock(DayStart.AddDays(1).AddHours(12)));
        catalog.Refresh(false, cancel: TestContext.Current.CancellationToken);
        var gaps = catalog.Gaps(Btc, Day, next);
        Assert.Equal(2, gaps.Count);
        Assert.Equal((StreamState.Gap, from, (long?)Us(next, 30), "обрыв связи"), (gaps[0].State, gaps[0].FromUs, gaps[0].ToUs, gaps[0].Reason));
        Assert.Equal((StreamState.Syncing, Us(next, 31)), (gaps[1].State, gaps[1].FromUs));
        Assert.Single(catalog.Gaps(Btc, Day, Day)); // в первый день он ещё открыт
        Assert.Null(catalog.Gaps(Btc, Day, Day)[0].ToUs);
        Assert.Equal(1, catalog.Summary.Gaps);
    }

    [Fact]
    public void Все_версии_спецификации_хранятся()
    {
        var v1 = Specs.BinancePerp;
        var v2 = v1.WithTickSize("0.05", Us(Day, 3600));
        using (var catalog = MarketCatalog.Open(_root))
        {
            catalog.RecordSpec(v1);
            catalog.RecordSpec(v2);
            catalog.RecordSpec(v1); // запись видит одну версию при каждом запуске — дубль не нужен
        }

        using var reopened = MarketCatalog.Open(_root);
        Assert.Equal([v1, v2], reopened.Specs(Btc));
        Assert.Empty(reopened.Specs(Specs.BybitPerp.Id));
    }
}
