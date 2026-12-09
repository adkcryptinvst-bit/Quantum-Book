using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using QuantumBook.Exchanges;
using QuantumBook.Exchanges.Binance;
using QuantumBook.MarketData.Determinism;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.OrderBook;
using QuantumBook.MarketData.Pipeline;
using QuantumBook.MarketData.Trades;
using QuantumBook.Storage.RawJournal;

namespace QuantumBook.Bench;

/// <summary>
/// Замер «декодирование + применение» (PERFORMANCE_TARGETS.md §2) на синтетическом потоке Binance perp BTCUSDT:
/// те же декодеры, стакан и сделки, что пойдут в live и повтор (ADR-0004). Пишет отчёт Markdown в папку из аргумента
/// или <c>QB_REPORT_DIR</c>. Код возврата ≠ 0 — только если нарушена правильность (книга не Live, пропуски); скорость
/// в CI шумит и сборку не роняет.
/// </summary>
internal static class Program
{
    private const int Deltas = 100_000;
    private const int Runs = 5;
    private const double TargetEventsPerSecond = 200_000;

    private static int Main(string[] args)
    {
        var reportDir = args.Length > 0 ? args[0] : Environment.GetEnvironmentVariable("QB_REPORT_DIR") is { Length: > 0 } d ? d : "reports";
        var data = SyntheticStream.Generate(Deltas, seed: 20261208);
        // Числа в отчёте по-русски: «3 297 358», «2,81».
        var inv = (NumberFormatInfo)NumberFormatInfo.InvariantInfo.Clone();
        inv.NumberGroupSeparator = "\u00A0";
        inv.NumberDecimalSeparator = ",";
        var units = data.LevelChanges + data.Trades; // «события» цели: изменения уровней стакана + сделки

        // Прогрев: JIT и многоуровневая компиляция.
        for (var i = 0; i < 3; i++)
        {
            DecodeOnly(data);
            new Pipeline(data, hash: false).Run();
        }

        var decode = Median(() => DecodeOnly(data));
        Pipeline? last = null;
        var full = Median(() =>
        {
            last = new Pipeline(data, hash: false);
            last.Run();
        });
        var hashed = Median(() => new Pipeline(data, hash: true).Run());

        var bookEvents = Pipeline.DecodeBook(data);
        var apply = Median(() => Pipeline.ApplyOnly(data, bookEvents));

        // Выделения памяти и сборки мусора на полном пути.
        var gen0 = GC.CollectionCount(0);
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var probe = new Pipeline(data, hash: false);
        probe.Run();
        var bytesPerFrame = (double)(GC.GetAllocatedBytesForCurrentThread() - allocated) / data.Frames.Count;
        var gcCount = GC.CollectionCount(0) - gen0;

        var feed = last!.Book;
        var frame50 = PerCall(20_000, () => feed.CreateFrame(50));
        var frame1000 = PerCall(2_000, () => feed.CreateFrame(1000));

        var journal = Journal(data);

        var correct = journal.Read == data.Frames.Count
            && journal.Lost == 0
            && feed.State == BookState.Live
            && feed.Counters.Resyncs == 0
            && last.Trades.Counters.GapsOpened == 0
            && last.Trades.Counters.Accepted == data.Trades
            && last.QualityGaps == 0;

        var rate = units / full.TotalSeconds;
        var sb = new StringBuilder();
        sb.AppendLine("## Замер ядра данных и сырого журнала (этапы 2А–2Б)");
        sb.AppendLine();
        sb.AppendLine(inv, $"Машина: {RuntimeInformation.OSDescription}, {Cpu()}, потоков: {Environment.ProcessorCount}, .NET {Environment.Version}.");
        sb.AppendLine(inv, $"Поток: синтетический Binance perp BTCUSDT — {data.DeltaFrames:N0} кадров стакана (в среднем {(double)data.LevelChanges / data.DeltaFrames:0.0} изменения уровня), {data.Trades:N0} сделок, стакан ≈ 1000 уровней на сторону; {data.Bytes / 1048576.0:0.0} МБ JSON. Медиана из {Runs} прогонов после прогрева.");
        sb.AppendLine();
        sb.AppendLine("| Замер | Результат | Цель | Итог |");
        sb.AppendLine("|---|---:|---|:---:|");
        sb.AppendLine(inv, $"| Декодирование + стакан + сделки (изменения уровней и сделки в секунду) | {rate:N0} /с | ≥ {TargetEventsPerSecond:N0} /с на поток | {(rate >= TargetEventsPerSecond ? "✅" : "❌")} |");
        sb.AppendLine(inv, $"| То же, кадров биржи в секунду | {data.Frames.Count / full.TotalSeconds:N0} /с | — | |");
        sb.AppendLine(inv, $"| То же, время на кадр | {full.TotalMilliseconds * 1000 / data.Frames.Count:0.00} мкс | — | |");
        sb.AppendLine(inv, $"| Только декодирование (кадров в секунду) | {data.Frames.Count / decode.TotalSeconds:N0} /с | — | |");
        sb.AppendLine(inv, $"| Только применение к стакану (на одно изменение уровня) | {apply.TotalMilliseconds * 1_000_000 / data.LevelChanges:0} нс | — | |");
        sb.AppendLine(inv, $"| С хэшем детерминизма (изменения и сделки в секунду) | {units / hashed.TotalSeconds:N0} /с | — | |");
        sb.AppendLine(inv, $"| Кадр стакана для экрана, верх 50 уровней | {frame50:0.0} мкс | часть бюджета кадра 8 мс | {(frame50 < 1000 ? "✅" : "❌")} |");
        sb.AppendLine(inv, $"| Кадр стакана для экрана, 1000 уровней | {frame1000:0.0} мкс | часть бюджета кадра 8 мс | {(frame1000 < 1000 ? "✅" : "❌")} |");
        sb.AppendLine(inv, $"| Выделение памяти на кадр биржи | {bytesPerFrame:N0} байт; сборок gen0 за прогон: {gcCount} | снижать (TECHNICAL_DEBT TD13) | |");
        sb.AppendLine(inv, $"| Правильность: книга Live, пересинхронизаций {feed.Counters.Resyncs}, разрывов сделок {last.Trades.Counters.GapsOpened}, сделок принято {last.Trades.Counters.Accepted:N0} из {data.Trades:N0} | {(correct ? "верно" : "ОШИБКА")} | без потерь | {(correct ? "✅" : "❌")} |");
        sb.AppendLine(inv, $"| Сырой журнал: запись (кадров в секунду, с zstd и CRC) | {data.Frames.Count / journal.Elapsed.TotalSeconds:N0} /с | быстрее прихода кадров | {(data.Frames.Count / journal.Elapsed.TotalSeconds > 10_000 ? "✅" : "❌")} |");
        sb.AppendLine(inv, $"| Сырой журнал: {data.Bytes / 1048576.0:0.0} МБ JSON → {journal.Bytes / 1048576.0:0.00} МБ на диске | в {(double)data.Bytes / journal.Bytes:0.0} раза меньше | — | |");
        sb.AppendLine(inv, $"| Сырой журнал: прочитано обратно с проверкой CRC | {journal.Read:N0} из {data.Frames.Count:N0}, потерь {journal.Lost} | без потерь | {(journal.Read == data.Frames.Count && journal.Lost == 0 ? "✅" : "❌")} |");
        sb.AppendLine();
        sb.AppendLine("Замер в CI идёт на общей виртуальной машине GitHub и шумит; цель проверяется на ПК ADK в этапе 2Б на живом рынке.");
        sb.AppendLine("Сжатие журнала здесь — на синтетических кадрах; настоящее (для бюджета диска, DATABASE_DESIGN.md §4.2) — по записи на ПК ADK.");

        var report = sb.ToString();
        Console.Write(report);
        Directory.CreateDirectory(reportDir);
        File.WriteAllText(Path.Combine(reportDir, "bench-report.md"), report, new UTF8Encoding(false));
        return correct ? 0 : 1;
    }

    /// <summary>Сырой журнал: все кадры потока → файл *.qraw, затем чтение обратно с проверкой CRC.</summary>
    private static (TimeSpan Elapsed, long Bytes, long Read, long Lost) Journal(SyntheticStream data)
    {
        var root = Path.Combine(Path.GetTempPath(), "qb-bench-journal-" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        try
        {
            var options = new RawJournalOptions { QueueCapacity = data.Frames.Count + 16, KeepDays = 100_000 };
            var watch = Stopwatch.StartNew();
            var writer = new RawJournalWriter(root, data.Spec.Id, options: options);
            foreach (var frame in data.Frames) writer.Write(frame);
            writer.DisposeAsync().AsTask().GetAwaiter().GetResult();
            watch.Stop();
            var files = RawJournalReader.Files(root, data.Spec.Id);
            var bytes = files.Sum(f => new FileInfo(f.Path).Length);
            var read = files.Sum(f => (long)RawJournalReader.Read(f.Path).Count());
            return (watch.Elapsed, bytes, read, writer.Status.Lost);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static string Cpu()
        => Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") is { Length: > 0 } id ? id : RuntimeInformation.ProcessArchitecture.ToString();

    private static void DecodeOnly(SyntheticStream data)
    {
        var sink = new CountingSink();
        var depth = new BinanceDepthDecoder(data.Spec);
        var snapshot = new BinanceDepthSnapshotDecoder(data.Spec, 1000);
        var trades = new BinanceAggTradeDecoder(data.Spec);
        foreach (var f in data.Frames)
        {
            if (f.Stream == data.TradeKey) trades.Decode(f, sink);
            else if (f.Source == EventSource.Rest) snapshot.Decode(f, sink);
            else depth.Decode(f, sink);
        }
    }

    private static TimeSpan Median(Action run)
    {
        var times = new List<TimeSpan>(Runs);
        for (var i = 0; i < Runs; i++)
        {
            var start = Stopwatch.GetTimestamp();
            run();
            times.Add(Stopwatch.GetElapsedTime(start));
        }

        times.Sort();
        return times[Runs / 2];
    }

    /// <summary>Микросекунды на вызов.</summary>
    private static double PerCall(int calls, Func<BookFrame> make)
    {
        for (var i = 0; i < 100; i++) make();
        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < calls; i++) make();
        return Stopwatch.GetElapsedTime(start).TotalMilliseconds * 1000 / calls;
    }
}

internal sealed class CountingSink : ICanonicalSink
{
    public long Count { get; private set; }

    public long Gaps { get; private set; }

    public void Publish(MarketEvent marketEvent)
    {
        Count++;
        if (marketEvent is QualityEvent { State: StreamState.Gap }) Gaps++;
    }
}

/// <summary>Актор инструмента в миниатюре: декодеры по ключу потока → стакан и сделки (+ хэш).</summary>
internal sealed class Pipeline : ICanonicalSink
{
    private readonly SyntheticStream _data;
    private readonly BinanceDepthDecoder _depth;
    private readonly BinanceDepthSnapshotDecoder _snapshot;
    private readonly BinanceAggTradeDecoder _trades;
    private readonly RunHasher? _hash;
    private readonly CountingSink _quality = new();

    public Pipeline(SyntheticStream data, bool hash)
    {
        _data = data;
        _depth = new BinanceDepthDecoder(data.Spec);
        _snapshot = new BinanceDepthSnapshotDecoder(data.Spec, 1000);
        _trades = new BinanceAggTradeDecoder(data.Spec);
        _hash = hash ? new RunHasher() : null;
        Book = new BookFeed(data.BookKey, 1, ExchangeStreams.BookRule(Venue.Binance, MarketType.LinearPerp, BookKind.Diff), _quality);
        Trades = new TradeFeed(data.TradeKey, 1, ExchangeStreams.TradeMode(Venue.Binance), _quality);
    }

    public BookFeed Book { get; }

    public TradeFeed Trades { get; }

    public long QualityGaps => _quality.Gaps;

    public void Run()
    {
        foreach (var f in _data.Frames)
        {
            if (f.Stream == _data.TradeKey) _trades.Decode(f, this);
            else if (f.Source == EventSource.Rest) _snapshot.Decode(f, this);
            else _depth.Decode(f, this);
        }
    }

    public void Publish(MarketEvent marketEvent)
    {
        _hash?.Publish(marketEvent);
        switch (marketEvent)
        {
            case BookEvent b:
                Book.Handle(b);
                break;
            case TradeEvent t:
                Trades.Handle(t);
                break;
            default:
                _quality.Publish(marketEvent);
                break;
        }
    }

    public static List<BookEvent> DecodeBook(SyntheticStream data)
    {
        var sink = new EventCollector();
        var depth = new BinanceDepthDecoder(data.Spec);
        var snapshot = new BinanceDepthSnapshotDecoder(data.Spec, 1000);
        foreach (var f in data.Frames)
        {
            if (f.Stream == data.TradeKey) continue;
            if (f.Source == EventSource.Rest) snapshot.Decode(f, sink);
            else depth.Decode(f, sink);
        }

        return [.. sink.OfKind<BookEvent>()];
    }

    public static void ApplyOnly(SyntheticStream data, List<BookEvent> events)
    {
        var feed = new BookFeed(data.BookKey, 1, ExchangeStreams.BookRule(Venue.Binance, MarketType.LinearPerp, BookKind.Diff), new CountingSink());
        foreach (var e in events) feed.Handle(e);
        if (feed.State != BookState.Live) throw new InvalidOperationException("книга не дошла до Live");
    }
}

/// <summary>
/// Синтетический поток Binance USDⓈ-M: <c>depthUpdate</c> в обёртке комбинированного потока с правильной нумерацией
/// U/u/pu, снимок REST после первого изменения (как в инструкции Binance), <c>aggTrade</c> с непрерывными «a».
/// Изменения уровней сосредоточены у лучших цен, 20 % — удаления.
/// </summary>
internal sealed class SyntheticStream
{
    public required InstrumentSpec Spec { get; init; }
    public required StreamKey BookKey { get; init; }
    public required StreamKey TradeKey { get; init; }
    public required List<RawFrame> Frames { get; init; }
    public long DeltaFrames { get; private set; }
    public long LevelChanges { get; private set; }
    public long Trades { get; private set; }
    public long Bytes { get; private set; }

    public static SyntheticStream Generate(int deltas, int seed)
    {
        const long day = 1796169600000000;
        const long mid = 600_000; // 60 000.0 при шаге цены 0.1
        const int depth = 1000;
        var spec = InstrumentSpec.FromExchangeSteps(new InstrumentId(Venue.Binance, MarketType.LinearPerp, "BTCUSDT"), "0.10", "0.001", "BTC", "USDT", QuantityUnit.Base, day);
        var s = new SyntheticStream
        {
            Spec = spec,
            BookKey = new StreamKey(spec.Id, "book", "diff"),
            TradeKey = new StreamKey(spec.Id, "trade", "agg"),
            Frames = new List<RawFrame>(deltas * 2),
        };

        var rng = new Random(seed);
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(1024);
        long recvSeq = 0;
        long u = 990;
        long aggId = 3_561_000_000;

        for (var i = 0; i < deltas; i++)
        {
            var ms = (day / 1000) + (i * 5L);
            var pu = u;
            var first = i == 0 ? 995 : u + 1;
            u = i == 0 ? 1005 : first + rng.Next(0, 8);
            sb.Clear();
            sb.Append(inv, $"{{\"stream\":\"btcusdt@depth@100ms\",\"data\":{{\"e\":\"depthUpdate\",\"E\":{ms + 2},\"T\":{ms},\"s\":\"BTCUSDT\",\"U\":{first},\"u\":{u},\"pu\":{pu},\"b\":[");
            var bids = 1 + rng.Next(11);
            var asks = 1 + rng.Next(11);
            AppendLevels(sb, spec, rng, bids, p => mid - 1 - p);
            sb.Append("],\"a\":[");
            AppendLevels(sb, spec, rng, asks, p => mid + p);
            sb.Append("]}}");
            s.Add(new RawFrame(1, (ms * 1000) + 3_000, ++recvSeq, s.BookKey, EventSource.Ws, Encoding.UTF8.GetBytes(sb.ToString())));
            s.DeltaFrames++;
            s.LevelChanges += bids + asks;

            if (i == 0)
            {
                sb.Clear();
                sb.Append(inv, $"{{\"lastUpdateId\":1000,\"E\":{ms + 3},\"T\":{ms + 1},\"bids\":[");
                for (var k = 0; k < depth; k++) Level(sb.Append(k == 0 ? "" : ","), spec, mid - 1 - k, 1 + rng.Next(5000));
                sb.Append("],\"asks\":[");
                for (var k = 0; k < depth; k++) Level(sb.Append(k == 0 ? "" : ","), spec, mid + k, 1 + rng.Next(5000));
                sb.Append("]}");
                s.Add(new RawFrame(2, (ms * 1000) + 4_000, ++recvSeq, s.BookKey, EventSource.Rest, Encoding.UTF8.GetBytes(sb.ToString())));
            }

            if (rng.Next(3) == 0)
            {
                aggId++;
                var price = spec.FormatPrice(mid - 5 + rng.Next(10)) + "0";
                var json = string.Create(inv, $"{{\"stream\":\"btcusdt@aggTrade\",\"data\":{{\"e\":\"aggTrade\",\"E\":{ms + 1},\"a\":{aggId},\"s\":\"BTCUSDT\",\"p\":\"{price}\",\"q\":\"{spec.FormatQty(1 + rng.Next(5000))}\",\"f\":{aggId * 3},\"l\":{(aggId * 3) + 2},\"T\":{ms},\"m\":{(rng.Next(2) == 0 ? "true" : "false")}}}}}");
                s.Add(new RawFrame(1, (ms * 1000) + 3_500, ++recvSeq, s.TradeKey, EventSource.Ws, Encoding.UTF8.GetBytes(json)));
                s.Trades++;
            }
        }

        return s;
    }

    private void Add(RawFrame frame)
    {
        Frames.Add(frame);
        Bytes += frame.Bytes.Length;
    }

    private static void AppendLevels(StringBuilder sb, InstrumentSpec spec, Random rng, int count, Func<long, long> price)
    {
        for (var k = 0; k < count; k++)
        {
            // Ближе к лучшей цене — чаще (полунормальное распределение, σ ≈ 60 шагов), не дальше 999 шагов.
            var offset = (long)Math.Min(999, Math.Abs(Gaussian(rng) * 60));
            var qty = rng.Next(5) == 0 ? 0 : 1 + rng.Next(5000);
            Level(sb.Append(k == 0 ? "" : ","), spec, price(offset), qty);
        }
    }

    private static void Level(StringBuilder sb, InstrumentSpec spec, long price, long qty)
        => sb.Append("[\"").Append(spec.FormatPrice(price)).Append("0\",\"").Append(spec.FormatQty(qty)).Append("\"]");

    private static double Gaussian(Random rng)
        => Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());
}
