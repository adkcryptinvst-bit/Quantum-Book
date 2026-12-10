using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using QuantumBook.Exchanges.Archive;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.Recorder;
using QuantumBook.Storage.Catalog;
using QuantumBook.Storage.Segments;

namespace QuantumBook.MarketData.Tests;

/// <summary>
/// Полнота дня и дозаполнение из архивов бирж (DATA_QUALITY.md §6, план 4А.8): разбор архивов, сверка потоком по
/// номеру сделки с причинами пропусков, файл дозаполнения рядом с записью, отметки completeness.jsonl, проход записи
/// (готовность дня, 404/429, CHECKSUM, бюджет диска).
/// </summary>
public sealed class CompletenessTests : IDisposable
{
    private static readonly DateOnly Day = new(2026, 12, 2);
    private const long H = 3_600_000_000L;
    private const long S = 1_000_000L;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "qb-complete-" + Guid.NewGuid().ToString("N"));

    private string Reports => Path.Combine(_root, "logs", "reports");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    // Первые строки настоящего файла BTCUSDT-aggTrades-2026-12-02.zip (data.binance.vision, скачан 2026-12-09).
    private const string BinanceCsv = """
        agg_trade_id,price,quantity,first_trade_id,last_trade_id,transact_time,is_buyer_maker
        3561883545,59668.1,0.01,8369258127,8369258127,1796169600004,false
        3561883546,59668.0,0.127,8369258128,8369258139,1796169600040,true
        3561883547,59668.05,0.001,8369258140,8369258140,1796169600050,false
        """;

    // ---------- Разбор архивов ----------

    [Fact]
    public void Архив_Binance_читается_с_номерами_а_цена_мельче_шага_считается_отдельно()
    {
        var stats = new ArchiveParseStats();
        var trades = TradeArchives.ReadBinanceAggTradesCsv(Specs.BinancePerp, new StringReader(BinanceCsv), stats).ToList();
        Assert.Equal(TradeArchives.BinanceHeader, stats.Header);
        Assert.Equal(3, stats.Rows);
        Assert.Equal(1, stats.Rejected);
        Assert.Equal(1, stats.FinerPrice); // 59668.05 — мельче шага 0.1 (сделки с RPI не агрегируются; ADR нужен для масштаба)
        Assert.Equal(0, stats.FormatRejected);
        Assert.False(stats.FormatBroken);
        Assert.StartsWith("3561883547", stats.FirstFinerPrice, StringComparison.Ordinal);
        Assert.Equal(2, trades.Count);
        Assert.Equal(new ArchiveTrade(3561883545, 1796169600004_000, 596681, 10, Aggressor.Buy, "3561883545", 8369258127, 8369258127), trades[0]);
        Assert.Equal(new ArchiveTrade(3561883546, 1796169600040_000, 596680, 127, Aggressor.Sell, "3561883546", 8369258128, 8369258139), trades[1]); // is_buyer_maker=true → агрессор продавец
    }

    [Fact]
    public void Архив_Bybit_читается_с_RPI_и_номером_в_одном_написании()
    {
        const string csv = """
            timestamp,symbol,side,size,price,tickDirection,trdMatchID,grossValue,homeNotional,foreignNotional,RPI
            1796169600.0647,BTCUSDT,Sell,0.004,59670.1,MinusTick,0F2C7D0E-5E1A-5B8E-9A44-3F0D4C2B1A77,2.38680400e+10,0.004,238.6804,0
            1796169601,BTCUSDT,Buy,1.25,59670.0,PlusTick,6b1e2d3c-0000-5b8e-9a44-3f0d4c2b1a78,7.45875e+12,1.25,74587.5,1
            1796169602.5,ETHUSDT,Buy,1,3000,PlusTick,6b1e2d3c-0000-5b8e-9a44-3f0d4c2b1a79,0,1,3000,0
            1796169603,BTCUSDT,Buy,1,59670.0,PlusTick,6b1e2d3c-0000-5b8e-9a44-3f0d4c2b1a7a,0,1,3000,maybe
            """;
        var stats = new ArchiveParseStats();
        var trades = TradeArchives.ReadBybitTradesCsv(Specs.BybitPerp, new StringReader(csv), stats).ToList();
        Assert.Equal(2, trades.Count);
        Assert.Equal(2, stats.Rejected); // чужой символ и непонятный RPI
        Assert.Equal(1796169600064700, trades[0].TimeUs);
        Assert.Equal(Aggressor.Sell, trades[0].Side);
        Assert.Equal(596701, trades[0].Price);
        Assert.Equal(4, trades[0].Qty);
        Assert.Equal("0f2c7d0e-5e1a-5b8e-9a44-3f0d4c2b1a77", trades[0].TradeId);
        Assert.True(TradeArchives.TryUuidKey("0f2c7d0e-5e1a-5b8e-9a44-3f0d4c2b1a77", out var key));
        Assert.Equal(key, trades[0].Key);
        Assert.False(trades[0].Rpi);
        Assert.True(trades[1].Rpi);

        var e = TradeArchives.ToEvent(Specs.BybitPerp, trades[1]);
        Assert.Equal(EventFlags.Archive | EventFlags.Rpi, e.Meta.Flags);
        Assert.Equal(EventSource.Archive, e.Meta.Source);
        Assert.False(e.IsAggregate);
        Assert.Null(e.VenueSeq);
    }

    [Fact]
    public void Сделка_архива_Binance_как_событие_живого_потока()
    {
        var trade = new ArchiveTrade(3561883546, 1796169600040_000, 596680, 127, Aggressor.Sell, "3561883546", 8369258128, 8369258139);
        var e = TradeArchives.ToEvent(Specs.BinancePerp, trade);
        Assert.Equal(new EventMeta(1796169600040_000, null, 1796169600040_000, 0, EventSource.Archive, EventFlags.Archive), e.Meta);
        Assert.Equal(3561883546, e.VenueSeq);
        Assert.True(e.IsAggregate);
        Assert.Equal((8369258128L, 8369258139L), (e.FirstTradeId!.Value, e.LastTradeId!.Value));
        Assert.True(Completeness.TryKey(Venue.Binance, e, out var key));
        Assert.Equal(trade.Key, key);
    }

    [Fact]
    public void Архив_с_неверным_форматом_больше_0_1_процента_не_годится()
    {
        var good = string.Join("\n", Enumerable.Range(1, 999).Select(i => $"{i},60000.0,0.001,{i},{i},{1796169600000 + i},false"));
        var stats = new ArchiveParseStats();
        _ = TradeArchives.ReadBinanceAggTradesCsv(Specs.BinancePerp, new StringReader(good + "\n1000,x,0.001,1,1,1796169601000,false"), stats).Count();
        Assert.Equal((1000L, 1L), (stats.Rows, stats.FormatRejected));
        Assert.False(stats.FormatBroken); // ровно 0,1 % — ещё можно

        stats = new ArchiveParseStats();
        _ = TradeArchives.ReadBinanceAggTradesCsv(Specs.BinancePerp, new StringReader(good + "\n1000,x,0.001,1,1,1796169601000,false\n1001,60000.0,0.001,1,1,1796169601000,maybe"), stats).Count();
        Assert.True(stats.FormatBroken);
    }

    [Theory]
    [InlineData("1796169600", 1796169600000000)]
    [InlineData("1796169600.1", 1796169600100000)]
    [InlineData("1796169600.123456789", 1796169600123456)]
    public void Секунды_с_дробью_в_микросекунды_без_float(string text, long expected)
    {
        Assert.True(TradeArchives.TryParseSecondsToUs(text, out var us));
        Assert.Equal(expected, us);
    }

    // ---------- Сверка ----------

    private static OurTrade Our(ulong id, long timeUs, long price, bool backfill = false, bool archive = false, long seq = 0, long recvUs = 0)
        => new(id, timeUs, price, 10, Aggressor.Buy, backfill, archive, seq == 0 ? (long)id : seq, recvUs == 0 ? timeUs + 1000 : recvUs);

    [Fact]
    public void Сверка_считает_совпавшие_пропуски_лишние_и_расхождения()
    {
        var start = Completeness.DayStartUs(Day);
        var archive = Enumerable.Range(1, 10).Select(i => new ArchiveTrade((ulong)i, start + (i <= 5 ? 1 * H : 2 * H) + (i * 1000), 600_000 + i, 10, Aggressor.Buy)).ToList();
        OurTrade[] ours =
        [
            Our(1, archive[0].TimeUs, 600_001),
            Our(2, archive[1].TimeUs, 600_002, backfill: true),
            Our(3, archive[2].TimeUs, 600_003),
            Our(7, archive[6].TimeUs, 600_007),
            Our(8, archive[7].TimeUs, 600_999),
            Our(9, archive[8].TimeUs, 600_009),
            Our(10, archive[9].TimeUs, 600_010),
            Our(11, start + (3 * H), 600_011),
        ];

        var missing = new List<ArchiveTrade>();
        var r = Completeness.Reconcile(Specs.BinancePerp, Day, archive, new ArchiveParseStats { Rows = 10 }, ours, missing: missing.Add);
        Assert.Equal(10, r.ArchiveTrades);
        Assert.Equal(8, r.OurTrades);
        Assert.Equal(7, r.Matched);
        Assert.Equal(3, r.Missing);
        Assert.Equal([4UL, 5UL, 6UL], missing.Select(t => (ulong)t.Key));
        Assert.Equal(1, r.MissingRanges);
        Assert.Equal(new MissingRange(archive[3].TimeUs, archive[5].TimeUs, 3, MissingReason.Unexplained), Assert.Single(r.LargestMissing));
        Assert.Equal(1, r.Extra);
        Assert.Equal(1, r.Mismatched);
        Assert.Equal(1, r.MatchedByBackfill);
        Assert.Equal(70.0, r.DayPercent, 6);
        Assert.Equal(70.0, r.RecordingPercent!.Value, 6);
        Assert.Equal(2, r.Hours[1].Missing); // в часе 01 было 5, нет 4 и 5
        Assert.Equal(1, r.Hours[2].Missing);
        Assert.Equal(1, r.Hours[3].Extra);
        Assert.True(r.Streamed);

        var md = Completeness.ToMarkdown(r);
        Assert.Contains("70,000 %", md, StringComparison.Ordinal);
        Assert.Contains("| 01:00 | 5 |", md, StringComparison.Ordinal);
    }

    [Fact]
    public void Причины_пропусков_отметка_качества_перезапуск_края_и_необъяснённые()
    {
        var start = Completeness.DayStartUs(Day);
        // Архив: сделка каждые 10 с с 01:00 до 01:30 (номера 1…181).
        var archive = Enumerable.Range(1, 181).Select(i => new ArchiveTrade((ulong)i, start + H + ((i - 1) * 10 * S), 600_000, 10, Aggressor.Buy)).ToList();
        var ours = new List<OurTrade>();
        foreach (var t in archive)
        {
            var id = (ulong)t.Key;
            var skip = id is <= 5 // до первой нашей — край дня
                || (id is >= 30 and <= 35) // под отметкой качества
                || (id is >= 60 and <= 62) // перезапуск записи: номера получения начались заново
                || (id is >= 100 and <= 101) // внутри непрерывной записи
                || id >= 179; // после последней — край
            if (skip) continue;
            var restarted = id > 62;
            ours.Add(Our(id, t.TimeUs, 600_000, seq: restarted ? (long)id - 50 : (long)id + 1000, recvUs: t.TimeUs + 1000));
        }

        MarkInterval[] marks = [new(archive[29].TimeUs - S, archive[34].TimeUs + S)];
        var r = Completeness.Reconcile(Specs.BinancePerp, Day, archive, new ArchiveParseStats { Rows = 181 }, ours, marks);
        Assert.Equal(5 + 6 + 3 + 2 + 3, r.Missing);
        Assert.Equal(8, r.TradesFor(MissingReason.Outside));
        Assert.Equal(6, r.TradesFor(MissingReason.Marked));
        Assert.Equal(3, r.TradesFor(MissingReason.Stopped));
        Assert.Equal(2, r.Unexplained);
        Assert.Equal(1, r.RangesFor(MissingReason.Unexplained));
        Assert.Equal(100.0 * r.Matched / (r.Matched + 2 + 6), r.RecordingPercent!.Value, 6); // край и перезапуск — не «пока шла запись»
    }

    [Fact]
    public void Потоковая_сверка_совпадает_со_сверкой_целого_дня()
    {
        var random = new Random(42);
        var start = Completeness.DayStartUs(Day);
        var archive = new List<ArchiveTrade>();
        var t = start - (2 * 60 * S); // немного прошлого дня тоже есть: он не считается
        for (var i = 1; i <= 20_000; i++)
        {
            t += random.Next(1, 9_000_000);
            archive.Add(new ArchiveTrade((ulong)i, t, 600_000 + (i % 7), 10, Aggressor.Buy));
        }

        // Наша запись: без каждой 37-й сделки, догрузка REST приходит до 5 минут позже (порядок в файле нарушен), повторы.
        var ours = archive.Where(a => a.Key % 37 != 0).Select(a => Our((ulong)a.Key, a.TimeUs, a.Key % 101 == 0 ? 1 : a.Price, backfill: a.Key % 53 == 0)).ToList();
        var late = ours.Where(o => o.Backfill).ToList();
        ours.RemoveAll(o => o.Backfill);
        foreach (var o in late) ours.Insert(Math.Max(0, ours.FindIndex(x => x.TimeUs > o.TimeUs + (5 * 60 * S)) is var at and >= 0 ? at : ours.Count), o);
        ours.Insert(500, ours[480]);

        var streamed = Completeness.Reconcile(Specs.BinancePerp, Day, archive, new ArchiveParseStats(), ours);
        var whole = Completeness.Reconcile(Specs.BinancePerp, Day, archive, new ArchiveParseStats(), ours, windowUs: Completeness.WholeDay);
        Assert.True(streamed.Streamed);
        Assert.False(whole.Streamed);
        Assert.Equal(whole with { Streamed = true }, streamed with { Hours = whole.Hours, LargestMissing = whole.LargestMissing, ByReason = whole.ByReason });
        Assert.Equal(whole.Hours, streamed.Hours);
        Assert.Equal(whole.LargestMissing, streamed.LargestMissing);
        Assert.Equal(whole.ByReason, streamed.ByReason);
        Assert.Equal(1, streamed.Duplicates);
        Assert.True(streamed.Mismatched > 0);
    }

    [Fact]
    public void Порядок_нарушен_сильнее_окна_это_исключение_для_повтора_целым_днём()
    {
        var start = Completeness.DayStartUs(Day);
        ArchiveTrade[] archive = [new(1, start + H, 1, 1, Aggressor.Buy), new(2, start + (2 * H), 1, 1, Aggressor.Buy), new(3, start + H + S, 1, 1, Aggressor.Buy)];
        Assert.Throws<ArchiveOrderException>(() => Completeness.Reconcile(Specs.BinancePerp, Day, archive, new ArchiveParseStats(), []));
        OurTrade[] ours = [Our(2, start + (2 * H), 1), Our(1, start + H, 1)];
        Assert.Throws<ArchiveOrderException>(() => Completeness.Reconcile(Specs.BinancePerp, Day, archive.Take(2), new ArchiveParseStats(), ours));
        var whole = Completeness.Reconcile(Specs.BinancePerp, Day, archive, new ArchiveParseStats(), ours, windowUs: Completeness.WholeDay);
        Assert.Equal((3L, 2L), (whole.ArchiveTrades, whole.Matched));
    }

    [Fact]
    public void Прежнее_дозаполнение_не_пропуск_а_совпадение_в_записи_и_дозаполнении_это_повтор()
    {
        var start = Completeness.DayStartUs(Day);
        var archive = Enumerable.Range(1, 5).Select(i => new ArchiveTrade((ulong)i, start + H + (i * S), 600_000, 10, Aggressor.Buy)).ToList();
        OurTrade[] ours =
        [
            Our(1, archive[0].TimeUs, 600_000),
            Our(2, archive[1].TimeUs, 600_000, archive: true),
            Our(3, archive[2].TimeUs, 600_000),
            Our(3, archive[2].TimeUs, 600_000, archive: true), // пересборка позже добавила то, что уже было дозаполнено
            Our(5, archive[4].TimeUs, 600_000),
        ];
        var missing = new List<ArchiveTrade>();
        var r = Completeness.Reconcile(Specs.BinancePerp, Day, archive, new ArchiveParseStats(), ours, missing: missing.Add);
        Assert.Equal((3L, 1L, 1L, 1L), (r.Matched, r.FilledBefore, r.Absent, r.Duplicates));
        Assert.Equal(4UL, (ulong)Assert.Single(missing).Key);
        Assert.Equal(3, r.OurTrades);
        Assert.Equal(2, r.FillTrades);
        Assert.Equal(80.0, r.FilledPercent, 6); // дозаполнение этой сверки ещё не учтено
    }

    // ---------- Файл дозаполнения ----------

    private static TradeEvent Trade(InstrumentSpec spec, string id, long timeUs, long price = 600_000, long recvSeq = 1, EventFlags flags = EventFlags.None)
        => new()
        {
            Instrument = spec.Id,
            SpecVersion = spec.SpecVersion,
            Meta = new EventMeta(timeUs, null, timeUs + 20_000, recvSeq, EventSource.Ws, flags),
            TradeId = id,
            VenueSeq = spec.Id.Venue == Venue.Binance ? long.Parse(id, System.Globalization.CultureInfo.InvariantCulture) : recvSeq,
            Price = price,
            Qty = 10,
            Aggressor = Aggressor.Buy,
            IsAggregate = spec.Id.Venue == Venue.Binance,
        };

    private async Task Record(InstrumentSpec spec, IEnumerable<TradeEvent> trades)
    {
        await using var store = new MarketStore(_root, spec.Id);
        foreach (var t in trades) store.Publish(t);
    }

    [Fact]
    public void Дозаполнение_появляется_целым_дописывается_и_не_оставляет_временных_файлов()
    {
        var id = Specs.BinancePerp.Id;
        var start = Completeness.DayStartUs(Day);
        var path = TradeDay.ArchivePath(_root, id, Day, "agg");
        Assert.EndsWith("trade-agg.archive.qbt", path, StringComparison.Ordinal);

        using (var empty = TradeFillWriter.Begin(_root, id, Day, "agg"))
        {
            Assert.Equal(new TradeFillCommit(path, 0, false), empty.Commit());
        }

        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + TradeFillWriter.TempSuffix));

        using (var dropped = TradeFillWriter.Begin(_root, id, Day, "agg"))
        {
            dropped.Add(Trade(Specs.BinancePerp, "1", start + H));
            Assert.True(File.Exists(path + TradeFillWriter.TempSuffix));
        } // без Commit — отброшено

        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + TradeFillWriter.TempSuffix));

        File.WriteAllText(path + TradeFillWriter.TempSuffix, "остаток прерванной записи");
        using (var first = TradeFillWriter.Begin(_root, id, Day, "agg", blockRecords: 2))
        {
            for (var i = 1; i <= 3; i++) first.Add(Trade(Specs.BinancePerp, i.ToString(System.Globalization.CultureInfo.InvariantCulture), start + (i * S)));
            Assert.Equal(new TradeFillCommit(path, 3, true), first.Commit());
        }

        using (var second = TradeFillWriter.Begin(_root, id, Day, "agg"))
        {
            second.Add(Trade(Specs.BinancePerp, "9", start + (9 * S)));
            Assert.Equal(new TradeFillCommit(path, 1, false), second.Commit());
        }

        Assert.Equal(["1", "2", "3", "9"], SegmentReader.ReadTrades(path).Select(t => t.TradeId));
        var scan = SegmentReader.Scan(path);
        Assert.Null(scan.Problem);
        Assert.Equal("agg.archive", scan.Header.Variant);
        Assert.False(File.Exists(path + TradeFillWriter.TempSuffix));
    }

    [Fact]
    public async Task День_для_графика_это_запись_и_дозаполнение_без_повторов()
    {
        var spec = Specs.BybitPerp;
        var start = Completeness.DayStartUs(Day);
        const string A = "0f2c7d0e-5e1a-5b8e-9a44-3f0d4c2b1a77";
        const string B = "0f2c7d0e-5e1a-5b8e-9a44-3f0d4c2b1a78";
        const string C = "0f2c7d0e-5e1a-5b8e-9a44-3f0d4c2b1a79";
        await Record(spec, [Trade(spec, A, start + H), Trade(spec, C, start + H + (3 * S))]);
        using (var fill = TradeFillWriter.Begin(_root, spec.Id, Day, "raw"))
        {
            fill.Add(TradeArchives.ToEvent(spec, new ArchiveTrade(1, start + H + S, 600_000, 10, Aggressor.Buy, B)));
            fill.Add(TradeArchives.ToEvent(spec, new ArchiveTrade(2, start + H + (3 * S), 600_000, 10, Aggressor.Buy, C.ToUpperInvariant()))); // тот же номер в другом написании
            fill.Commit();
        }

        var day = TradeDay.Read(_root, spec.Id, Day, "raw").ToList();
        Assert.Equal([A, B, C], day.Select(t => t.TradeId));
        Assert.Equal(EventSource.Archive, day[1].Meta.Source);
        Assert.Equal(4, TradeDay.Interleave(SegmentReader.ReadTrades(TradeDay.RecordedPath(_root, spec.Id, Day, "raw")), SegmentReader.ReadTrades(TradeDay.ArchivePath(_root, spec.Id, Day, "raw"))).Count());
        Assert.Equal([B], TradeDay.Read(_root, spec.Id, Day, "raw", start + H + S, start + H + S).Select(t => t.TradeId));
    }

    // ---------- Отметки ----------

    [Fact]
    public void Отметки_дописываются_оборванная_строка_не_читается_последняя_отметка_дня_главная()
    {
        var id = Specs.BinancePerp.Id;
        var mark = new CompletenessMark { AtUtc = new DateTime(2026, 12, 3, 8, 0, 0, DateTimeKind.Utc), Day = Day, Variant = "agg", Archive = "https://x/a.zip", RecordedModifiedTicks = 639000000000000001, ArchiveTrades = 10, Matched = 7, Filled = 3 };
        CompletenessLog.Append(_root, id, mark with { Problem = "сбой" });
        File.AppendAllText(CompletenessLog.PathOf(_root, id), "{\"at\":\"2026-12-03T09");
        CompletenessLog.Append(_root, id, mark);
        var (marks, bad) = CompletenessLog.Read(_root, id);
        Assert.Equal(1, bad);
        Assert.Equal([mark with { Problem = "сбой" }, mark], marks);
        Assert.Equal(mark, CompletenessLog.Latest(_root, id)[Day]);
        Assert.Equal(100.0, mark.FilledPercent, 6);
        Assert.Equal(70.0, mark.RecordedPercent, 6);
    }

    // ---------- Сверка дня со скачанным архивом ----------

    private static byte[] Zip(string name, string csv)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
            writer.Write(csv);
        }

        return buffer.ToArray();
    }

    private static byte[] Gz(string csv)
    {
        using var buffer = new MemoryStream();
        using (var gz = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        {
            gz.Write(Encoding.UTF8.GetBytes(csv));
        }

        return buffer.ToArray();
    }

    /// <summary>Архив Binance: сделки с номерами <paramref name="ids"/>, каждая в 01:00 + номер секунд.</summary>
    private static string BinanceDay(IEnumerable<int> ids, Func<int, string>? price = null)
        => TradeArchives.BinanceHeader + "\n" + string.Join("\n", ids.Select(i => $"{i},{price?.Invoke(i) ?? "60000.0"},0.001,{i},{i},{(Completeness.DayStartUs(Day) + H + (i * S)) / 1000},false")) + "\n";

    private DownloadedArchive Saved(byte[] bytes, string name)
    {
        var path = Path.Combine(_root, "tmp", "archive", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return new DownloadedArchive(new Uri("https://data.binance.vision/" + name), path, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)), "проверено");
    }

    private Task RecordBinance(IEnumerable<int> ids)
        => Record(Specs.BinancePerp, ids.Select(i => Trade(Specs.BinancePerp, i.ToString(System.Globalization.CultureInfo.InvariantCulture), Completeness.DayStartUs(Day) + H + (i * S), recvSeq: i)));

    [Fact]
    public async Task Сверка_дня_дописывает_недостающее_рядом_и_второй_раз_ничего_не_задваивает()
    {
        var spec = Specs.BinancePerp;
        await RecordBinance(Enumerable.Range(1, 100).Where(i => i is < 40 or > 45));
        var recorded = TradeDay.RecordedPath(_root, spec.Id, Day, "agg");
        var before = File.ReadAllBytes(recorded);
        var archive = Saved(Zip("a.csv", BinanceDay(Enumerable.Range(1, 100))), "a.zip");
        var now = new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);

        var mark = ArchiveBackfill.CheckDay(_root, Reports, spec, Day, archive, now, TestContext.Current.CancellationToken);
        Assert.Null(mark.Problem);
        Assert.Equal((100L, 94L, 6L, 0L), (mark.ArchiveTrades, mark.Matched, mark.Filled, mark.FilledBefore));
        Assert.Equal(1, mark.UnexplainedRanges);
        Assert.Equal(100.0, mark.FilledPercent, 6);
        Assert.Equal(before, File.ReadAllBytes(recorded)); // наша запись не менялась
        var fill = TradeDay.ArchivePath(_root, spec.Id, Day, "agg");
        Assert.Equal(Enumerable.Range(40, 6).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)), SegmentReader.ReadTrades(fill).Select(t => t.TradeId));
        Assert.All(SegmentReader.ReadTrades(fill), t => Assert.Equal(EventFlags.Archive, t.Meta.Flags));
        Assert.Equal($"binance/linear_perp/BTCUSDT/2026/12/02/trade-agg.archive.qbt", mark.Fill);
        Assert.Equal(new FileInfo(fill).Length, mark.FillBytes);
        Assert.Equal(100, TradeDay.Read(_root, spec.Id, Day, "agg").Count());
        var report = File.ReadAllText(ArchiveBackfill.ReportPath(Reports, spec.Id, Day));
        Assert.Contains("Дописано из архива сейчас: 6", report, StringComparison.Ordinal);

        // Сверен — второй раз не нужен; повтор по кнопке ничего не дописывает.
        var marks = CompletenessLog.Read(_root, spec.Id).Marks;
        Assert.Equal(mark, ArchiveBackfill.Done(_root, spec.Id, "agg", Day, marks));
        var again = ArchiveBackfill.CheckDay(_root, Reports, spec, Day, archive, now, TestContext.Current.CancellationToken);
        Assert.Equal((94L, 0L, 6L, 0L), (again.Matched, again.Filled, again.FilledBefore, again.Duplicates));
        Assert.Equal(6, SegmentReader.ReadTrades(fill).Count());

        // Пересборка дописала день — день сверяется заново.
        await RecordBinance([200]);
        Assert.Null(ArchiveBackfill.Done(_root, spec.Id, "agg", Day, CompletenessLog.Read(_root, spec.Id).Marks));
    }

    [Fact]
    public void Пустой_день_заполняется_из_архива_целиком()
    {
        var spec = Specs.BinancePerp;
        var archive = Saved(Zip("a.csv", BinanceDay(Enumerable.Range(1, 50))), "a.zip");
        var mark = ArchiveBackfill.CheckDay(_root, Reports, spec, Day, archive, DateTime.UtcNow, TestContext.Current.CancellationToken);
        Assert.Null(mark.Problem);
        Assert.Null(mark.Recorded);
        Assert.Equal((0L, 50L, 0L), (mark.Matched, mark.Filled, mark.Unexplained));
        Assert.Equal(50, TradeDay.Read(_root, spec.Id, Day, "agg").Count());
        Assert.Equal(mark, ArchiveBackfill.Done(_root, spec.Id, "agg", Day, CompletenessLog.Read(_root, spec.Id).Marks));
    }

    [Fact]
    public async Task Неразобранный_архив_или_испорченный_файл_это_проблема_без_дозаполнения()
    {
        var spec = Specs.BinancePerp;
        await RecordBinance(Enumerable.Range(1, 10));
        var broken = Saved(Zip("a.csv", BinanceDay(Enumerable.Range(1, 20), i => i is 15 or 16 ? "abc" : "60000.0")), "a.zip");
        var mark = ArchiveBackfill.CheckDay(_root, Reports, spec, Day, broken, DateTime.UtcNow, TestContext.Current.CancellationToken);
        Assert.Contains("архив не разобран", mark.Problem, StringComparison.Ordinal);
        Assert.Equal(0, mark.Filled);
        var fill = TradeDay.ArchivePath(_root, spec.Id, Day, "agg");
        Assert.False(File.Exists(fill));
        Assert.False(File.Exists(fill + TradeFillWriter.TempSuffix));

        // Мельче шага — не неверный формат: дозаполнение идёт, такие строки только считаются.
        var finer = Saved(Zip("b.csv", BinanceDay(Enumerable.Range(1, 20), i => i == 15 ? "60000.05" : "60000.0")), "b.zip");
        mark = ArchiveBackfill.CheckDay(_root, Reports, spec, Day, finer, DateTime.UtcNow, TestContext.Current.CancellationToken);
        Assert.Null(mark.Problem);
        Assert.Equal((1L, 9L), (mark.FinerPrice, mark.Filled));

        // Испорченный блок посреди нашего файла — сверка откладывается, файл не трогается.
        var recorded = TradeDay.RecordedPath(_root, spec.Id, Day, "agg");
        await RecordBinance([300]); // второй блок
        var bytes = File.ReadAllBytes(recorded);
        var header = SegmentFormat.FileHeader(SegmentKind.Trades, spec.Id, Day, "agg").Length;
        bytes[header + SegmentFormat.BlockHeaderSize + 1] ^= 0xFF; // данные первого блока: CRC не сойдётся
        File.WriteAllBytes(recorded, bytes);
        var fillBefore = File.ReadAllBytes(fill);
        var damaged = ArchiveBackfill.CheckDay(_root, Reports, spec, Day, finer, DateTime.UtcNow, TestContext.Current.CancellationToken);
        Assert.Contains("наш файл сделок дня повреждён", damaged.Problem, StringComparison.Ordinal);
        Assert.Equal(bytes, File.ReadAllBytes(recorded));
        Assert.Equal(fillBefore, File.ReadAllBytes(fill));
    }

    // ---------- Проход записи ----------

    private sealed class ArchiveHandler(Dictionary<string, Func<HttpResponseMessage>> routes) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(routes.TryGetValue(request.RequestUri.AbsolutePath, out var response) ? response() : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private const string BinanceZipPath = "/data/futures/um/daily/aggTrades/BTCUSDT/BTCUSDT-aggTrades-2026-12-02.zip";
    private const string BybitPath = "/trading/BTCUSDT/BTCUSDT2026-12-02.csv.gz";

    private static Dictionary<string, Func<HttpResponseMessage>> BinanceRoutes(byte[] zip, string? checksum = null) => new()
    {
        [BinanceZipPath] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) },
        [BinanceZipPath + ".CHECKSUM"] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent((checksum ?? Convert.ToHexStringLower(SHA256.HashData(zip))) + "  BTCUSDT-aggTrades-2026-12-02.zip") },
    };

    private DateTime _now = new(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);

    private ArchiveBackfill Backfill(ArchiveHandler handler, Func<string?>? disk = null)
        => new(_root, Reports, new SemaphoreSlim(1, 1), disk ?? (() => null), new ArchiveDownloader(handler), utcNow: () => _now, pause: TimeSpan.Zero);

    private async Task RecordOldBinance(IEnumerable<int> ids)
    {
        await RecordBinance(ids);
        File.SetLastWriteTimeUtc(TradeDay.RecordedPath(_root, Specs.BinancePerp.Id, Day, "agg"), new DateTime(2026, 12, 3, 0, 5, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task Проход_качает_проверяет_CHECKSUM_дописывает_и_пишет_сводку_дня()
    {
        var spec = Specs.BinancePerp;
        await RecordOldBinance(Enumerable.Range(1, 30).Where(i => i != 7));
        using var handler = new ArchiveHandler(BinanceRoutes(Zip("a.csv", BinanceDay(Enumerable.Range(1, 30)))));
        using var backfill = Backfill(handler);

        Assert.Equal([Day], ArchiveBackfill.Candidates(_root, spec.Id, "agg", DateOnly.FromDateTime(_now)));
        var pass = await backfill.RunAsync(spec, null, force: false, null, TestContext.Current.CancellationToken);
        Assert.Null(pass.Stopped);
        var day = Assert.Single(pass.Days);
        Assert.Equal(1, day.Mark!.Filled);
        Assert.Equal([BinanceZipPath + ".CHECKSUM", BinanceZipPath], handler.Asked);
        Assert.Empty(Directory.GetFiles(ArchiveBackfill.TempPath(_root)));
        var summary = File.ReadAllText(ArchiveBackfill.SummaryPath(Reports, Day));
        Assert.Contains("| Binance BTCUSDT | 30 | 96,667 % | 100,000 % | 1 | 1 (отрезков: 1) |", summary, StringComparison.Ordinal);
        Assert.Contains("| Bybit BTCUSDT | — | — | — | — | — | ещё не сверено |", summary, StringComparison.Ordinal);
        Assert.Contains("с дозаполнением 100,000 %", backfill.Status(pass), StringComparison.Ordinal);

        // Сверенный день второй раз не качается.
        pass = await backfill.RunAsync(spec, null, force: false, null, TestContext.Current.CancellationToken);
        Assert.Empty(pass.Days);
        Assert.Equal(2, handler.Asked.Count);

        // «Проверить полноту» — заново.
        pass = await backfill.RunAsync(spec, Day, force: true, null, TestContext.Current.CancellationToken);
        Assert.Equal(1, Assert.Single(pass.Days).Mark!.FilledBefore);
        Assert.Equal(4, handler.Asked.Count);
    }

    [Fact]
    public async Task Не_опубликован_повтор_через_час_испорченный_архив_не_используется()
    {
        var spec = Specs.BinancePerp;
        await RecordOldBinance(Enumerable.Range(1, 5));
        using var notYet = new ArchiveHandler([]);
        using var backfill = Backfill(notYet);
        var pass = await backfill.RunAsync(spec, null, force: false, null, TestContext.Current.CancellationToken);
        Assert.Contains("ещё не опубликован", Assert.Single(pass.Days).Text, StringComparison.Ordinal);
        Assert.Single(notYet.Asked); // без CHECKSUM большой архив не качается
        _now = _now.AddMinutes(30);
        pass = await backfill.RunAsync(spec, null, force: false, null, TestContext.Current.CancellationToken);
        Assert.Contains("повтор около", Assert.Single(pass.Days).Text, StringComparison.Ordinal);
        Assert.Single(notYet.Asked);
        Assert.Empty(CompletenessLog.Read(_root, spec.Id).Marks);

        using var badSum = new ArchiveHandler(BinanceRoutes(Zip("a.csv", BinanceDay(Enumerable.Range(1, 5))), new string('0', 64)));
        using var second = Backfill(badSum);
        pass = await second.RunAsync(spec, null, force: false, null, TestContext.Current.CancellationToken);
        Assert.Contains("SHA-256", Assert.Single(pass.Days).Text, StringComparison.Ordinal);
        Assert.Empty(CompletenessLog.Read(_root, spec.Id).Marks);
        Assert.Empty(Directory.GetFiles(ArchiveBackfill.TempPath(_root)));
        Assert.False(File.Exists(TradeDay.ArchivePath(_root, spec.Id, Day, "agg")));
    }

    [Fact]
    public async Task Ограничение_биржи_останавливает_проход_до_Retry_After_и_кнопка_его_не_обходит()
    {
        var spec = Specs.BybitPerp;
        await Record(spec, [Trade(spec, "0f2c7d0e-5e1a-5b8e-9a44-3f0d4c2b1a77", Completeness.DayStartUs(Day) + H)]);
        File.SetLastWriteTimeUtc(TradeDay.RecordedPath(_root, spec.Id, Day, "raw"), new DateTime(2026, 12, 3, 0, 5, 0, DateTimeKind.Utc));
        using var limited = new ArchiveHandler(new Dictionary<string, Func<HttpResponseMessage>>
        {
            [BybitPath] = () =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(20));
                return r;
            },
        });
        using var backfill = Backfill(limited);
        var pass = await backfill.RunAsync(spec, null, force: false, null, TestContext.Current.CancellationToken);
        Assert.Contains("429", pass.Stopped, StringComparison.Ordinal);
        _now = _now.AddMinutes(10);
        pass = await backfill.RunAsync(spec, Day, force: true, null, TestContext.Current.CancellationToken);
        Assert.NotNull(pass.Stopped);
        Assert.Single(limited.Asked);
        _now = _now.AddMinutes(11);
        _ = await backfill.RunAsync(spec, Day, force: true, null, TestContext.Current.CancellationToken);
        Assert.Equal(2, limited.Asked.Count);
    }

    [Fact]
    public async Task Бюджет_диска_и_неготовый_день_не_качаются()
    {
        var spec = Specs.BinancePerp;
        await RecordBinance(Enumerable.Range(1, 5)); // файл только что менялся
        using var handler = new ArchiveHandler(BinanceRoutes(Zip("a.csv", BinanceDay(Enumerable.Range(1, 5)))));
        _now = DateTime.UtcNow;
        using var fresh = Backfill(handler);
        var pass = await fresh.RunAsync(spec, Day, force: true, null, TestContext.Current.CancellationToken);
        Assert.Contains("дописывается", Assert.Single(pass.Days).Text, StringComparison.Ordinal);

        _now = DateTime.UtcNow.AddHours(1);
        using var full = Backfill(handler, () => "бюджет диска занят на 96 %");
        pass = await full.RunAsync(spec, Day, force: true, null, TestContext.Current.CancellationToken);
        Assert.Contains("бюджет диска", pass.Stopped, StringComparison.Ordinal);
        Assert.Empty(handler.Asked);

        // День с сырым журналом, который пересборка ещё не перенесла целиком, ждёт её.
        var journal = Storage.RawJournal.RawJournalFormat.FilePath(_root, spec.Id, Day);
        Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
        File.WriteAllBytes(journal, Storage.RawJournal.RawJournalFormat.FileHeader(spec.Id, Day));
        using var waiting = Backfill(handler);
        pass = await waiting.RunAsync(spec, Day, force: true, null, TestContext.Current.CancellationToken);
        Assert.Contains("пересборки", Assert.Single(pass.Days).Text, StringComparison.Ordinal);
        Assert.Empty(handler.Asked);
    }

    [Fact]
    public async Task Три_неудачи_подряд_останавливают_сверку_дня_до_кнопки()
    {
        var spec = Specs.BinancePerp;
        await RecordOldBinance(Enumerable.Range(1, 20));
        using var handler = new ArchiveHandler(BinanceRoutes(Zip("a.csv", BinanceDay(Enumerable.Range(1, 20), i => i is 3 or 4 ? "x" : "60000.0"))));
        using var backfill = Backfill(handler);
        for (var i = 0; i < ArchiveBackfill.MaxProblems; i++)
        {
            var day = Assert.Single((await backfill.RunAsync(spec, null, force: false, null, TestContext.Current.CancellationToken)).Days);
            Assert.StartsWith("ПРОБЛЕМА", day.Text, StringComparison.Ordinal);

            if (i == ArchiveBackfill.MaxProblems - 1)
                break;

            // Следующая попытка — не сразу: через час, потом через два… (временная помеха не набирает три неудачи за час).
            var asked1 = handler.Asked.Count;
            var waiting = Assert.Single((await backfill.RunAsync(spec, null, force: false, null, TestContext.Current.CancellationToken)).Days);
            Assert.Contains("повтор около", waiting.Text, StringComparison.Ordinal);
            Assert.Equal(asked1, handler.Asked.Count);
            _now = _now.AddHours(1 << i).AddMinutes(1);
        }

        var asked = handler.Asked.Count;
        var stopped = Assert.Single((await backfill.RunAsync(spec, null, force: false, null, TestContext.Current.CancellationToken)).Days);
        Assert.Contains("остановлена после 3 неудач", stopped.Text, StringComparison.Ordinal);
        Assert.Equal(asked, handler.Asked.Count);
        _ = await backfill.RunAsync(spec, Day, force: true, null, TestContext.Current.CancellationToken);
        Assert.Equal(asked + 2, handler.Asked.Count);
    }

    [Fact]
    public async Task Отметки_качества_потока_сделок_берутся_из_событий_дня_и_соседних()
    {
        var spec = Specs.BinancePerp;
        var start = Completeness.DayStartUs(Day);
        var trades = new StreamKey(spec.Id, "trade", "agg");
        QualityEvent Q(StreamKey stream, StreamState state, long from, long? to, long at) => new()
        {
            Instrument = spec.Id,
            SpecVersion = spec.SpecVersion,
            Meta = new EventMeta(at, null, at, 1, EventSource.Derived),
            Stream = stream,
            State = state,
            FromUs = from,
            ToUs = to,
            Reason = "test",
        };

        await using (var store = new MarketStore(_root, spec.Id))
        {
            store.Publish(Q(trades, StreamState.Disconnected, start + H, null, start + H)); // открыта…
            store.Publish(Q(trades, StreamState.Disconnected, start + H, start + H + (5 * S), start + H + (5 * S))); // …и закрыта
            store.Publish(Q(new StreamKey(spec.Id, "book", "diff"), StreamState.Gap, start + (2 * H), start + (3 * H), start + (3 * H))); // чужой поток
            store.Publish(Q(trades, StreamState.Stale, start - 60 * S, null, start - 60 * S)); // прошлый день, без закрытия
            store.Publish(Q(trades, StreamState.Syncing, start + (2 * H), null, start + (2 * H))); // «connected»: её никто не закрывает, это не пропуск
            store.Publish(Q(trades, StreamState.Gap, start + (24 * H) - S, start + (24 * H) + S, start + (24 * H) + S)); // закрыта уже завтра
        }

        var marks = ArchiveBackfill.QualityMarks(_root, spec, Day).OrderBy(m => m.FromUs).ToList();
        Assert.Equal([new MarkInterval(start - (60 * S), null), new MarkInterval(start + H, start + H + (5 * S)), new MarkInterval(start + (24 * H) - S, start + (24 * H) + S)], marks);
    }

    [Fact]
    public void Каталог_видит_дозаполнение_как_источник_архив()
    {
        var id = Specs.BinancePerp.Id;
        using (var fill = TradeFillWriter.Begin(_root, id, Day, "agg"))
        {
            fill.Add(Trade(Specs.BinancePerp, "1", Completeness.DayStartUs(Day) + H));
            fill.Commit();
        }

        using var catalog = MarketCatalog.Open(_root);
        catalog.Refresh(full: true, cancel: TestContext.Current.CancellationToken);
        var file = Assert.Single(catalog.Files(), f => f.Kind == CatalogKind.Trades);
        Assert.Equal((CatalogSource.Archive, "agg"), (file.Source, file.Variant));
        Assert.Null(file.Problem);
    }

    [Fact]
    public void Отметка_без_конца_длится_до_первой_нашей_сделки_после_её_начала()
    {
        var start = Completeness.DayStartUs(Day);
        var archive = Enumerable.Range(1, 30).Select(i => new ArchiveTrade((ulong)i, start + H + (i * 10 * S), 600_000, 10, Aggressor.Buy)).ToList();
        // У нас нет 10–12 и 20–22; отметка без конца началась перед 20-й — после нашей 19-й.
        var ours = archive.Where(a => (ulong)a.Key is not (>= 10 and <= 12) and not (>= 20 and <= 22)).Select(a => Our((ulong)a.Key, a.TimeUs, 600_000)).ToList();
        MarkInterval[] open = [new(archive[19].TimeUs - S, null)];
        var r = Completeness.Reconcile(Specs.BinancePerp, Day, archive, new ArchiveParseStats(), ours, open);
        Assert.Equal(3, r.TradesFor(MissingReason.Marked)); // 20–22
        Assert.Equal(3, r.Unexplained); // 10–12: отметка начнётся позже — к ним она не относится

        MarkInterval[] early = [new(archive[0].TimeUs - S, null)]; // открыта утром, после неё наши сделки шли — закончилась
        r = Completeness.Reconcile(Specs.BinancePerp, Day, archive, new ArchiveParseStats(), ours, early);
        Assert.Equal(6, r.Unexplained);

        MarkInterval[] closed = [new(archive[9].TimeUs - S, archive[11].TimeUs + S)];
        r = Completeness.Reconcile(Specs.BinancePerp, Day, archive, new ArchiveParseStats(), ours, closed);
        Assert.Equal((3L, 3L), (r.TradesFor(MissingReason.Marked), r.Unexplained));
    }

    [Fact]
    public void Повтор_строки_архива_не_идёт_в_дозаполнение_второй_раз()
    {
        var start = Completeness.DayStartUs(Day);
        ArchiveTrade A(ulong id) => new(id, start + H + ((long)id * S), 600_000, 10, Aggressor.Buy);
        ArchiveTrade[] archive = [A(1), A(2), A(2), A(3), A(1)];
        var missing = new List<ArchiveTrade>();
        var r = Completeness.Reconcile(Specs.BinancePerp, Day, archive, new ArchiveParseStats(), [Our(1, A(1).TimeUs, 600_000)], missing: missing.Add);
        Assert.Equal([2UL, 3UL], missing.Select(t => (ulong)t.Key));
        Assert.Equal((3L, 1L, 2L, 2L), (r.ArchiveTrades, r.Matched, r.Absent, r.Duplicates));
    }

    [Fact]
    public void Строка_с_невозможным_временем_это_отказ_а_не_исключение()
    {
        var stats = new ArchiveParseStats();
        var trades = TradeArchives.ReadBybitTradesCsv(Specs.BybitPerp, new StringReader("99999999999999,BTCUSDT,Buy,1,60000.0,PlusTick,6b1e2d3c-0000-5b8e-9a44-3f0d4c2b1a78,0,1,1,0"), stats).ToList();
        Assert.Empty(trades);
        Assert.Equal((1L, 1L), (stats.Rows, stats.Rejected));
    }

    [Fact]
    public async Task Обрезанный_GZIP_Bybit_не_принимается()
    {
        var csv = "timestamp,symbol,side,size,price,tickDirection,trdMatchID,grossValue,homeNotional,foreignNotional,RPI\n"
                  + string.Join("\n", Enumerable.Range(0, 20_000).Select(i => $"{1796169600 + i}.5,BTCUSDT,Buy,0.001,60000.0,PlusTick,{new Guid(i, 0, 0, new byte[8]):D},0,1,1,0"));
        var whole = Gz(csv);
        using (var ok = new MemoryStream(whole))
        {
            Assert.Null(await ArchiveFetcher.GzipProblemAsync(ok, TestContext.Current.CancellationToken));
        }

        using (var cut = new MemoryStream(whole[..(whole.Length / 2)]))
        {
            Assert.Contains("обрезан", await ArchiveFetcher.GzipProblemAsync(cut, TestContext.Current.CancellationToken), StringComparison.Ordinal);
        }

        using var handler = new ArchiveHandler(new Dictionary<string, Func<HttpResponseMessage>>
        {
            [BybitPath] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(whole[..(whole.Length / 2)]) },
        });
        using var downloader = new ArchiveDownloader(handler);
        var (fetch, archive) = await ArchiveFetcher.DownloadAsync(Specs.BybitPerp, Day, downloader, Path.Combine(_root, "tmp"), TestContext.Current.CancellationToken);
        Assert.Equal(ArchiveFetchState.Failed, fetch.State);
        Assert.Null(archive);
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "tmp")));
    }

    [Fact]
    public void Архив_большого_дня_без_вечера_без_контрольной_суммы_считается_обрезанным()
    {
        var start = Completeness.DayStartUs(Day);
        var bybit = Specs.BybitPerp;
        var rows = Enumerable.Range(1, 12_000).Select(i => $"{(start + (i * S)) / 1_000_000}.5,BTCUSDT,Buy,0.001,60000.0,PlusTick,{new Guid(i, 0, 0, new byte[8]):D},0,1,1,0"); // 00:00 … 03:20
        var gz = Gz("timestamp,symbol,side,size,price,tickDirection,trdMatchID,grossValue,homeNotional,foreignNotional,RPI\n" + string.Join("\n", rows) + "\n");
        var mark = ArchiveBackfill.CheckDay(_root, Reports, bybit, Day, Saved(gz, "a.csv.gz"), DateTime.UtcNow, TestContext.Current.CancellationToken);
        Assert.Contains("обрезан", mark.Problem, StringComparison.Ordinal);
        Assert.Equal(0, mark.Filled);
        Assert.False(File.Exists(TradeDay.ArchivePath(_root, bybit.Id, Day, "raw")));

        // У Binance архив проверен по CHECKSUM целиком: пустой вечер — это сбой биржи, а не обрезка; дозаполнение идёт.
        var binance = Specs.BinancePerp;
        var agg = Enumerable.Range(1, 12_000).Select(i => $"{i},60000.0,0.001,{i},{i},{(start + (i * S)) / 1000},false");
        var ok = ArchiveBackfill.CheckDay(_root, Reports, binance, Day, Saved(Zip("a.csv", TradeArchives.BinanceHeader + "\n" + string.Join("\n", agg) + "\n"), "a.zip"), DateTime.UtcNow, TestContext.Current.CancellationToken);
        Assert.Null(ok.Problem);
        Assert.Equal(12_000, ok.Filled);
    }

    private sealed class StalledContent : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) => await Task.Delay(Timeout.Infinite).ConfigureAwait(false);

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new StalledStream());

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }

        private sealed class StalledStream : Stream
        {
            private bool _first = true;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_first)
                {
                    _first = false;
                    buffer.Span[0] = 1;
                    return 1;
                }

                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false); // соединение умерло: данных больше нет
                return 0;
            }
        }
    }

    [Fact]
    public async Task Зависшее_скачивание_прерывается_по_тишине()
    {
        using var handler = new ArchiveHandler(new Dictionary<string, Func<HttpResponseMessage>>
        {
            [BybitPath] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StalledContent() },
        });
        using var downloader = new ArchiveDownloader(handler, idleTimeout: TimeSpan.FromMilliseconds(300));
        var fetch = await downloader.DownloadAsync(TradeArchives.DailyUri(Specs.BybitPerp.Id, Day), Path.Combine(_root, "x.gz"), TestContext.Current.CancellationToken);
        Assert.Equal(ArchiveFetchState.Failed, fetch.State);
        Assert.Contains("нет данных", fetch.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Retry_After_датой_и_без_него_соблюдается()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero));
        using var dated = new ArchiveHandler(new Dictionary<string, Func<HttpResponseMessage>>
        {
            [BybitPath] = () =>
            {
                var r = new HttpResponseMessage((HttpStatusCode)418);
                r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(clock.Now.AddMinutes(40));
                return r;
            },
        });
        using var downloader = new ArchiveDownloader(dated, time: clock);
        var fetch = await downloader.DownloadAsync(TradeArchives.DailyUri(Specs.BybitPerp.Id, Day), Path.Combine(_root, "x.gz"), TestContext.Current.CancellationToken);
        Assert.Equal((ArchiveFetchState.Limited, TimeSpan.FromMinutes(40)), (fetch.State, fetch.RetryAfter!.Value));

        using var bare = new ArchiveHandler(new Dictionary<string, Func<HttpResponseMessage>> { [BybitPath] = () => new HttpResponseMessage(HttpStatusCode.Forbidden) });
        using var downloader2 = new ArchiveDownloader(bare);
        fetch = await downloader2.DownloadAsync(TradeArchives.DailyUri(Specs.BybitPerp.Id, Day), Path.Combine(_root, "x.gz"), TestContext.Current.CancellationToken);
        Assert.Equal(ArchiveDownloader.DefaultRetryAfter, fetch.RetryAfter);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void Повтор_реже_со_временем_но_не_реже_раза_в_сутки()
    {
        var today = Day.AddDays(1);
        Assert.Equal(TimeSpan.FromHours(1), ArchiveBackfill.RetryDelay(Day, today, 5, notPublished: true));
        Assert.Equal(TimeSpan.FromDays(1), ArchiveBackfill.RetryDelay(Day.AddDays(-10), today, 1, notPublished: true));
        Assert.Equal(TimeSpan.FromHours(1), ArchiveBackfill.RetryDelay(Day, today, 1, notPublished: false));
        Assert.Equal(TimeSpan.FromHours(4), ArchiveBackfill.RetryDelay(Day, today, 3, notPublished: false));
        Assert.Equal(TimeSpan.FromDays(1), ArchiveBackfill.RetryDelay(Day, today, 50, notPublished: false));
    }

    [Fact]
    public async Task Три_неудачи_сбрасываются_когда_файл_дня_изменился()
    {
        var spec = Specs.BinancePerp;
        await RecordOldBinance(Enumerable.Range(1, 20));
        using var handler = new ArchiveHandler(BinanceRoutes(Zip("a.csv", BinanceDay(Enumerable.Range(1, 20), i => i is 3 or 4 ? "x" : "60000.0"))));
        using var backfill = Backfill(handler);
        for (var i = 0; i < ArchiveBackfill.MaxProblems; i++)
        {
            _ = await backfill.RunAsync(spec, null, force: false, null, TestContext.Current.CancellationToken);
            _now = _now.AddHours(1 << i).AddMinutes(1);
        }

        Assert.Equal(ArchiveBackfill.MaxProblems * 2, handler.Asked.Count);
        var asked = handler.Asked.Count;
        await RecordOldBinance([300]); // пересборка дописала день
        _ = await backfill.RunAsync(spec, null, force: false, null, TestContext.Current.CancellationToken);
        Assert.Equal(asked + 2, handler.Asked.Count);
    }

    [Fact]
    public async Task Оборванный_хвост_дозаполнения_отрезается_а_испорченное_откладывается_и_собирается_заново()
    {
        var spec = Specs.BinancePerp;
        await RecordBinance(Enumerable.Range(1, 30).Where(i => i is < 10 or > 12));
        var fill = TradeDay.ArchivePath(_root, spec.Id, Day, "agg");
        var archive = Saved(Zip("a.csv", BinanceDay(Enumerable.Range(1, 30))), "a.zip");
        Assert.Equal(3, ArchiveBackfill.CheckDay(_root, Reports, spec, Day, archive, DateTime.UtcNow, TestContext.Current.CancellationToken).Filled);

        // Сбой посреди дописывания: недописанный блок в конце — как после выключения питания.
        File.AppendAllText(fill, "QSB1-оборванный-блок");
        var tail = ArchiveBackfill.CheckDay(_root, Reports, spec, Day, archive, DateTime.UtcNow, TestContext.Current.CancellationToken);
        Assert.Null(tail.Problem);
        Assert.Equal((3L, 0L), (tail.FilledBefore, tail.Filled));

        // Испорченный блок посреди дозаполнения: оно наше — собирается из архива заново, старое откладывается как .bad,
        // каталог его забывает (иначе новый файл выглядел бы подменой закрытого дня).
        var bytes = File.ReadAllBytes(fill);
        var header = SegmentFormat.FileHeader(SegmentKind.Trades, spec.Id, Day, "agg.archive").Length;
        bytes[header + SegmentFormat.BlockHeaderSize + 1] ^= 0xFF;
        File.WriteAllBytes(fill, bytes);

        // Архив не годится — испорченное остаётся на месте, причина в отметке.
        var bad = Saved(Zip("bad.csv", BinanceDay(Enumerable.Range(1, 30), i => i is 5 or 6 ? "x" : "60000.0")), "bad.zip");
        var kept = ArchiveBackfill.CheckDay(_root, Reports, spec, Day, bad, DateTime.UtcNow, TestContext.Current.CancellationToken);
        Assert.Contains("файл дозаполнения повреждён", kept.Problem, StringComparison.Ordinal);
        Assert.Equal(bytes, File.ReadAllBytes(fill));
        Assert.False(File.Exists(fill + ".bad"));

        var forgotten = new List<string>();
        var repaired = ArchiveBackfill.CheckDay(_root, Reports, spec, Day, archive, DateTime.UtcNow, forgotten.Add, TestContext.Current.CancellationToken);
        Assert.Null(repaired.Problem);
        Assert.Equal((0L, 3L), (repaired.FilledBefore, repaired.Filled));
        Assert.Equal(bytes, File.ReadAllBytes(fill + ".bad"));
        Assert.Null(SegmentReader.Scan(fill).Problem);
        Assert.Equal(["binance/linear_perp/BTCUSDT/2026/12/02/trade-agg.archive.qbt"], forgotten);
        Assert.Contains("отложен как trade-agg.archive.qbt.bad", File.ReadAllText(ArchiveBackfill.ReportPath(Reports, spec.Id, Day)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Каталог_после_замены_испорченного_дозаполнения_не_видит_подмены()
    {
        var spec = Specs.BinancePerp;
        await RecordBinance(Enumerable.Range(1, 30).Where(i => i is < 10 or > 12));
        var fill = TradeDay.ArchivePath(_root, spec.Id, Day, "agg");
        var archive = Saved(Zip("a.csv", BinanceDay(Enumerable.Range(1, 30))), "a.zip");
        _ = ArchiveBackfill.CheckDay(_root, Reports, spec, Day, archive, DateTime.UtcNow, TestContext.Current.CancellationToken);
        await RecordBinance([100]); // наш файл изменился — следующая сверка допишет ещё
        _ = ArchiveBackfill.CheckDay(_root, Reports, spec, Day, Saved(Zip("b.csv", BinanceDay(Enumerable.Range(1, 30).Append(50).Append(51))), "b.zip"), DateTime.UtcNow, TestContext.Current.CancellationToken);
        var clock = new FixedClock(DateTimeOffset.UtcNow.AddDays(30));
        using var catalog = MarketCatalog.Open(_root, clock);
        catalog.Refresh(full: true, cancel: TestContext.Current.CancellationToken); // образец SHA-256 закрытого дня снят
        Assert.Null(catalog.Files().Single(f => f.Path.EndsWith(".archive.qbt", StringComparison.Ordinal)).Problem);

        var bytes = File.ReadAllBytes(fill);
        bytes[SegmentFormat.FileHeader(SegmentKind.Trades, spec.Id, Day, "agg.archive").Length + SegmentFormat.BlockHeaderSize + 1] ^= 0xFF;
        File.WriteAllBytes(fill, bytes);
        var mark = ArchiveBackfill.CheckDay(_root, Reports, spec, Day, Saved(Zip("c.csv", BinanceDay(Enumerable.Range(1, 30).Append(50).Append(51))), "c.zip"), DateTime.UtcNow, catalog.Forget, TestContext.Current.CancellationToken);
        Assert.Null(mark.Problem);
        // Собран заново: цел, те же 5 сделок одной пачкой (блоки — по скачкам времени, как у живой записи).
        Assert.NotEqual(bytes, File.ReadAllBytes(fill));
        Assert.Equal((null, 5L), (SegmentReader.Scan(fill).Problem, SegmentReader.Scan(fill).Records));

        catalog.Refresh(full: true, cancel: TestContext.Current.CancellationToken);
        Assert.Null(catalog.Files().Single(f => f.Path.EndsWith(".archive.qbt", StringComparison.Ordinal)).Problem);
    }

    [Fact]
    public void Отметка_без_конца_не_кончается_догруженной_сделкой()
    {
        var start = Completeness.DayStartUs(Day);
        var archive = Enumerable.Range(1, 30).Select(i => new ArchiveTrade((ulong)i, start + H + (i * 10 * S), 600_000, 10, Aggressor.Buy)).ToList();
        // Разрыв открыт после 10-й; REST догрузил 11–13, остальное (14–20) так и не пришло, отметка не закрыта.
        var ours = archive.Where(a => (ulong)a.Key is <= 13 or > 20).Select(a => Our((ulong)a.Key, a.TimeUs, 600_000, backfill: (ulong)a.Key is >= 11 and <= 13, seq: (long)(ulong)a.Key + ((ulong)a.Key is >= 11 and <= 13 ? 1000 : 0), recvUs: a.TimeUs + ((ulong)a.Key is >= 11 and <= 13 ? 60 * S : 1000))).ToList();
        MarkInterval[] open = [new(archive[9].TimeUs, null)];
        var r = Completeness.Reconcile(Specs.BinancePerp, Day, archive, new ArchiveParseStats(), ours, open);
        Assert.Equal((7L, 0L), (r.TradesFor(MissingReason.Marked), r.Unexplained));
    }

    [Fact]
    public void Сбой_сверки_любого_рода_это_отметка_с_проблемой()
    {
        var spec = Specs.BinancePerp;
        var fill = TradeDay.ArchivePath(_root, spec.Id, Day, "agg");
        Directory.CreateDirectory(fill + TradeFillWriter.TempSuffix); // временный файл дозаполнения не создать
        var archive = Saved(Zip("a.csv", BinanceDay(Enumerable.Range(1, 5))), "a.zip");
        var mark = ArchiveBackfill.CheckDay(_root, Reports, spec, Day, archive, DateTime.UtcNow, TestContext.Current.CancellationToken);
        Assert.StartsWith("сверка не удалась", mark.Problem, StringComparison.Ordinal);
        Assert.Equal(mark, CompletenessLog.Latest(_root, spec.Id)[Day]);
    }

    [Fact]
    public async Task Сбой_скачивания_одного_дня_не_останавливает_остальные_и_404_не_копит_задержку()
    {
        var spec = Specs.BinancePerp;
        await RecordOldBinance(Enumerable.Range(1, 5));
        _now = new DateTime(2026, 12, 4, 9, 0, 0, DateTimeKind.Utc); // вчера — 03.12 (пустой день внутри записи? нет: запись с 02.12)
        var newest = "/data/futures/um/daily/aggTrades/BTCUSDT/BTCUSDT-aggTrades-2026-12-03.zip";
        var calls = 0;
        var routes = BinanceRoutes(Zip("a.csv", BinanceDay(Enumerable.Range(1, 5))));
        routes[newest + ".CHECKSUM"] = () => ++calls <= 3 ? new HttpResponseMessage(HttpStatusCode.NotFound) : throw new InvalidOperationException("сбой обработчика");
        using var handler = new ArchiveHandler(routes);
        using var backfill = Backfill(handler);

        for (var i = 0; i < 3; i++)
        {
            var pass = await backfill.RunAsync(spec, null, force: false, null, TestContext.Current.CancellationToken);
            Assert.Contains("не опубликован", pass.Days.Single(d => d.Day == Day.AddDays(1)).Text, StringComparison.Ordinal);
            _now = _now.AddHours(1).AddMinutes(1);
        }

        var failed = await backfill.RunAsync(spec, null, force: false, null, TestContext.Current.CancellationToken);
        Assert.Contains("сбой обработчика", failed.Days.Single(d => d.Day == Day.AddDays(1)).Text, StringComparison.Ordinal);
        Assert.NotNull(CompletenessLog.Latest(_root, spec.Id)[Day]); // старший день сверен, хотя новый упал

        // После трёх 404 сбой ждёт час, а не сутки.
        var asked = handler.Asked.Count(a => a.StartsWith(newest, StringComparison.Ordinal));
        _now = _now.AddHours(1).AddMinutes(1);
        _ = await backfill.RunAsync(spec, null, force: false, null, TestContext.Current.CancellationToken);
        Assert.Equal(asked + 1, handler.Asked.Count(a => a.StartsWith(newest, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Кнопка_за_день_раньше_записи_ничего_не_качает()
    {
        var spec = Specs.BinancePerp;
        await RecordOldBinance(Enumerable.Range(1, 5));
        using var handler = new ArchiveHandler([]);
        using var backfill = Backfill(handler);
        var pass = await backfill.RunAsync(spec, Day.AddDays(-1), force: true, null, TestContext.Current.CancellationToken);
        Assert.Contains("сверять не с чем", Assert.Single(pass.Days).Text, StringComparison.Ordinal);
        Assert.Empty(handler.Asked);
    }
}
