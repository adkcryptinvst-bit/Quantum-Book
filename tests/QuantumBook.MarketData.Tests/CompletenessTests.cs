using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using QuantumBook.Exchanges.Archive;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;

namespace QuantumBook.MarketData.Tests;

/// <summary>
/// Отчёт полноты дня (DATA_QUALITY.md, критерий приёмки 2Б): разбор дневных архивов бирж, сверка с нашей записью
/// по номеру сделки, пропуски по часам и отрезками, проверка SHA-256 архива Binance.
/// </summary>
public sealed class CompletenessTests : IDisposable
{
    private static readonly DateOnly Day = new(2026, 12, 2);
    private const long H = 3_600_000_000L;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "qb-complete-" + Guid.NewGuid().ToString("N"));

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

    [Fact]
    public void Архив_Binance_aggTrades_читается_точно()
    {
        var stats = new ArchiveParseStats();
        var trades = TradeArchives.ReadBinanceAggTradesCsv(Specs.BinancePerp, new StringReader(BinanceCsv), stats).ToList();
        Assert.Equal(TradeArchives.BinanceHeader, stats.Header);
        Assert.Equal(3, stats.Rows);
        Assert.Equal(1, stats.Rejected); // цена точнее шага масштаба — строка не читается, но считается
        Assert.StartsWith("3561883547", stats.FirstRejected, StringComparison.Ordinal);
        Assert.Equal(2, trades.Count);
        Assert.Equal(new ArchiveTrade(3561883545, 1796169600004_000, 596681, 10, Aggressor.Buy), trades[0]);
        Assert.Equal(new ArchiveTrade(3561883546, 1796169600040_000, 596680, 127, Aggressor.Sell), trades[1]); // is_buyer_maker=true → агрессор продавец
    }

    [Fact]
    public void Архив_Bybit_читается_точно()
    {
        const string csv = """
            timestamp,symbol,side,size,price,tickDirection,trdMatchID,grossValue,homeNotional,foreignNotional,RPI
            1796169600.0647,BTCUSDT,Sell,0.004,59670.1,MinusTick,0f2c7d0e-5e1a-5b8e-9a44-3f0d4c2b1a77,2.38680400e+10,0.004,238.6804,0
            1796169601,BTCUSDT,Buy,1.25,59670.0,PlusTick,6b1e2d3c-0000-5b8e-9a44-3f0d4c2b1a78,7.45875e+12,1.25,74587.5,1
            1796169602.5,ETHUSDT,Buy,1,3000,PlusTick,6b1e2d3c-0000-5b8e-9a44-3f0d4c2b1a79,0,1,3000,0
            """;
        var stats = new ArchiveParseStats();
        var trades = TradeArchives.ReadBybitTradesCsv(Specs.BybitPerp, new StringReader(csv), stats).ToList();
        Assert.Equal(2, trades.Count);
        Assert.Equal(1, stats.Rejected); // чужой символ
        Assert.Equal(1796169600064700, trades[0].TimeUs);
        Assert.Equal(Aggressor.Sell, trades[0].Side);
        Assert.Equal(596701, trades[0].Price);
        Assert.Equal(4, trades[0].Qty);
        Assert.True(TradeArchives.TryUuidKey("0f2c7d0e-5e1a-5b8e-9a44-3f0d4c2b1a77", out var key));
        Assert.Equal(key, trades[0].Key);
        Assert.Equal(1796169601000000, trades[1].TimeUs);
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

    private static OurTrades Ours(params (ulong Id, long TimeUs, long Price, Aggressor Side, bool Backfill)[] trades)
    {
        var dict = trades.ToDictionary(t => (UInt128)t.Id, t => new OurTrade(t.TimeUs, t.Price, 10, t.Side, t.Backfill));
        return new OurTrades(dict, 0, 0, trades.Min(t => t.TimeUs), trades.Max(t => t.TimeUs));
    }

    [Fact]
    public void Сверка_считает_совпавшие_пропуски_лишние_и_расхождения()
    {
        var start = Completeness.DayStartUs(Day);
        var archive = Enumerable.Range(1, 10).Select(i => new ArchiveTrade((ulong)i, start + (i <= 5 ? 1 * H : 2 * H) + (i * 1000), 600_000 + i, 10, Aggressor.Buy)).ToList();
        var ours = Ours(
            (1, archive[0].TimeUs, 600_001, Aggressor.Buy, false),
            (2, archive[1].TimeUs, 600_002, Aggressor.Buy, true),
            (3, archive[2].TimeUs, 600_003, Aggressor.Buy, false),
            (7, archive[6].TimeUs, 600_007, Aggressor.Buy, false),
            (8, archive[7].TimeUs, 600_999, Aggressor.Buy, false),
            (9, archive[8].TimeUs, 600_009, Aggressor.Buy, false),
            (10, archive[9].TimeUs, 600_010, Aggressor.Buy, false),
            (11, start + (3 * H), 600_011, Aggressor.Sell, false));

        var r = Completeness.Compare(Specs.BinancePerp, Day, archive, ours, new ArchiveParseStats { Rows = 10 });
        Assert.Equal(10, r.ArchiveTrades);
        Assert.Equal(8, r.OurTrades);
        Assert.Equal(7, r.Matched);
        Assert.Equal(3, r.Missing);
        Assert.Equal(1, r.MissingRanges);
        Assert.Equal(new MissingRange(archive[3].TimeUs, archive[5].TimeUs, 3), Assert.Single(r.LargestMissing));
        Assert.Equal(1, r.Extra);
        Assert.Equal(1, r.Mismatched);
        Assert.Equal(1, r.MatchedByBackfill);
        Assert.Equal(70.0, r.DayPercent, 6);
        Assert.Equal(70.0, r.RecordingPercent!.Value, 6);
        Assert.Equal((4, 2), (r.Hours[1].Missing == 2 ? 4 : -1, r.Hours[1].Missing)); // в часе 01 было 5, нет 2 (4 и 5)
        Assert.Equal(1, r.Hours[2].Missing);
        Assert.Equal(1, r.Hours[3].Extra);

        var md = Completeness.ToMarkdown(r);
        Assert.Contains("**Полнота за весь день** | **70,000 %**", md, StringComparison.Ordinal);
        Assert.Contains("| 01:00 | 5 | 3 | 2 | 0 | 0 | 60,000 % |", md, StringComparison.Ordinal);
    }

    [Fact]
    public void Наши_сделки_берутся_из_кадров_журнала_тем_же_декодером_с_отсечкой_повторов()
    {
        var c = DecoderGoldenTests.Cases.Single(x => x.Name == "binance-perp-aggtrade");
        var frames = DecoderGoldenTests.ReadFrames(c);
        var doubled = frames.Concat(frames.Take(1)).ToList(); // повтор после замены соединения
        var ours = Completeness.CollectOurs(Specs.BinancePerp, Day, doubled);
        var expectedTrades = DecoderGoldenTests.DecodeAll(c).OfType<TradeEvent>().ToList();
        Assert.Equal(expectedTrades.Count, ours.Trades.Count);
        Assert.Equal(1, ours.Duplicates);
        Assert.True(ours.Trades.ContainsKey(3561883546));
        Assert.Equal(expectedTrades.Min(t => t.Meta.EventTimeUs), ours.FirstUs);
    }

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

    [Fact]
    public async Task Проверка_полноты_скачивает_сверяет_SHA256_и_пишет_отчёт()
    {
        var csv = BinanceCsv.Replace("3561883547,59668.05", "3561883547,59668.2", StringComparison.Ordinal);
        var zip = Zip("BTCUSDT-aggTrades-2026-12-02.csv", csv);
        var checksum = Convert.ToHexStringLower(SHA256.HashData(zip)) + "  BTCUSDT-aggTrades-2026-12-02.zip";
        using var handler = new ArchiveHandler(new Dictionary<string, HttpResponseMessage>
        {
            ["/data/futures/um/daily/aggTrades/BTCUSDT/BTCUSDT-aggTrades-2026-12-02.zip"] = new(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) },
            ["/data/futures/um/daily/aggTrades/BTCUSDT/BTCUSDT-aggTrades-2026-12-02.zip.CHECKSUM"] = new(HttpStatusCode.OK) { Content = new StringContent(checksum) },
        });
        using var downloader = new ArchiveDownloader(handler);
        var c = DecoderGoldenTests.Cases.Single(x => x.Name == "binance-perp-aggtrade");
        var frames = DecoderGoldenTests.ReadFrames(c);
        (long From, long To)? asked = null;

        var run = await CompletenessRunner.RunAsync(
            Specs.BinancePerp,
            Day,
            (from, to) =>
            {
                asked = (from, to);
                return frames;
            },
            downloader,
            Path.Combine(_root, "tmp"),
            Path.Combine(_root, "reports"),
            cancel: TestContext.Current.CancellationToken);

        Assert.Equal(ArchiveFetchState.Ok, run.Fetch.State);
        Assert.Equal("SHA-256 совпала", run.Result!.Checksum);
        Assert.Equal(3, run.Result.ArchiveTrades);
        Assert.Equal(2, run.Result.Matched); // в эталонной записи есть 3561883546 и 3561883547
        Assert.Equal(1, run.Result.Mismatched); // у 3561883547 в архиве этого теста другая цена — расхождение видно
        Assert.Equal(Completeness.DayStartUs(Day) - CompletenessRunner.JournalMarginUs, asked!.Value.From);
        Assert.True(File.Exists(run.ReportPath));
        Assert.EndsWith("completeness-binance-BTCUSDT-2026-12-02.md", run.ReportPath, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "tmp"))); // временный архив удалён
    }

    [Fact]
    public async Task Архив_не_опубликован_или_повреждён_это_причина_а_не_отчёт()
    {
        using var notFound = new ArchiveHandler([]);
        using var downloader = new ArchiveDownloader(notFound);
        var run = await CompletenessRunner.RunAsync(Specs.BybitPerp, Day, (_, _) => [], downloader, Path.Combine(_root, "tmp"), Path.Combine(_root, "reports"), cancel: TestContext.Current.CancellationToken);
        Assert.Equal(ArchiveFetchState.NotPublished, run.Fetch.State);
        Assert.Null(run.Result);
        Assert.Equal("https://public.bybit.com/trading/BTCUSDT/BTCUSDT2026-12-02.csv.gz", notFound.Asked.Single());

        var zip = Zip("x.csv", BinanceCsv);
        using var badSum = new ArchiveHandler(new Dictionary<string, HttpResponseMessage>
        {
            ["/data/futures/um/daily/aggTrades/BTCUSDT/BTCUSDT-aggTrades-2026-12-02.zip"] = new(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) },
            ["/data/futures/um/daily/aggTrades/BTCUSDT/BTCUSDT-aggTrades-2026-12-02.zip.CHECKSUM"] = new(HttpStatusCode.OK) { Content = new StringContent(new string('0', 64) + "  x.zip") },
        });
        using var downloader2 = new ArchiveDownloader(badSum);
        var bad = await CompletenessRunner.RunAsync(Specs.BinancePerp, Day, (_, _) => [], downloader2, Path.Combine(_root, "tmp"), Path.Combine(_root, "reports"), cancel: TestContext.Current.CancellationToken);
        Assert.Equal(ArchiveFetchState.Failed, bad.Fetch.State);
        Assert.Contains("SHA-256", bad.Fetch.Message, StringComparison.Ordinal);
        Assert.Null(bad.Result);
    }

    private sealed class ArchiveHandler(Dictionary<string, HttpResponseMessage> routes) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(request.RequestUri!.ToString());
            return Task.FromResult(routes.TryGetValue(request.RequestUri.AbsolutePath, out var response) ? response : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
