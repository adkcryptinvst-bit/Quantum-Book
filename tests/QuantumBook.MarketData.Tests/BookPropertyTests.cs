using QuantumBook.Exchanges;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.OrderBook;

namespace QuantumBook.MarketData.Tests;

/// <summary>
/// Свойства стакана (ORDERBOOK_ENGINE.md §9, TEST_STRATEGY.md §2): на 1 000 случайных записях с фиксированным зерном
/// книга в состоянии <see cref="BookState.Live"/> всегда совпадает с эталоном биржи. Удалённое событие всегда даёт
/// пересинхронизацию, повтор не меняет книгу, перестановка соседних — пересинхронизация или отброс.
/// </summary>
public sealed class BookPropertyTests
{
    private const int Runs = 1000;
    private const int Events = 120;

    public static TheoryData<string> ContinuousRules() => ["binance-futures", "binance-spot", "bybit-full"];

    private static (Numbering Numbering, InstrumentSpec Spec, BookKind Kind, IBookSyncRule Rule) Setup(string rule) => rule switch
    {
        "binance-futures" => (Numbering.BinanceFutures, Specs.BinancePerp, BookKind.Diff, new BinanceFuturesDiffRule()),
        "binance-spot" => (Numbering.BinanceSpot, Specs.BinanceSpot, BookKind.Diff, new BinanceSpotDiffRule()),
        "bybit-full" => (Numbering.Bybit, Specs.BybitPerp, BookKind.Full, new BybitFullRule()),
        _ => throw new ArgumentOutOfRangeException(nameof(rule)),
    };

    private enum Damage
    {
        Remove,
        Duplicate,
        SwapAdjacent,
    }

    /// <summary>
    /// Прогон: часть изменений приходит до снимка (буфер), затем снимок, затем остальное с повреждением.
    /// После пересинхронизации выдаётся новый снимок. Возвращает число пересинхронизаций.
    /// </summary>
    private static long Run(string ruleName, int run, Damage damage)
    {
        var (numbering, spec, kind, rule) = Setup(ruleName);
        var rng = Seeds.For(run);
        var sim = new BookSimulator(rng, numbering, spec, kind);
        var quality = new EventCollector();
        var feed = new BookFeed(Specs.Key(spec, "book", kind.ToString()), 1, rule, quality);

        long seq = 0;
        var deltas = new List<BookEvent>();
        for (var i = 0; i < Events; i++) deltas.Add(sim.NextDelta(++seq));

        // Снимок «снят» после события snapAt; до него в буфер успели прийти события 0..bufferedTo.
        var snapAt = rng.Next(2, 20);
        var bufferedTo = snapAt + rng.Next(0, 5);
        var snapshot = SnapshotAt(sim, deltas, snapAt, seq);

        var stream = new List<BookEvent>(deltas);
        var target = rng.Next(snapAt + 1, Events - 2); // повреждение после снимка
        switch (damage)
        {
            case Damage.Remove:
                stream.RemoveAt(target);
                break;
            case Damage.Duplicate:
                for (var i = stream.Count - 1; i >= 0; i--) stream.Insert(i + 1, stream[i]);
                break;
            case Damage.SwapAdjacent:
                (stream[target], stream[target + 1]) = (stream[target + 1], stream[target]);
                break;
        }

        var resnapshotDone = false;
        var handled = 0;
        foreach (var e in stream)
        {
            if (handled == bufferedTo + 1) Handle(feed, snapshot, sim);
            Handle(feed, e, sim);
            handled++;

            // После пересинхронизации биржа отдаёт новый снимок через несколько событий.
            if (feed.State == BookState.Resyncing && feed.SnapshotRequested && !resnapshotDone && handled < stream.Count - 3)
            {
                var at = Array.IndexOf(deltas.ToArray(), e);
                if (at >= 0)
                {
                    Handle(feed, SnapshotAt(sim, deltas, at, ++seq), sim);
                    resnapshotDone = true;
                }
            }
        }

        return feed.Counters.Resyncs;
    }

    private static BookEvent SnapshotAt(BookSimulator sim, List<BookEvent> deltas, int index, long recvSeq)
    {
        var u = deltas[index].LastUpdateId;
        var (bids, asks) = sim.States[u];
        return new BookEvent
        {
            Instrument = deltas[index].Instrument,
            Meta = new EventMeta(u * 10, u * 10, u * 10 + 7, recvSeq, EventSource.Rest),
            IsSnapshot = true,
            BookKind = deltas[index].BookKind,
            FirstUpdateId = u,
            LastUpdateId = u,
            Bids = [.. bids],
            Asks = [.. asks],
        };
    }

    private static void Handle(BookFeed feed, BookEvent e, BookSimulator sim)
    {
        feed.Handle(e);
        if (feed.State == BookState.Live && !sim.Matches(feed, out var diff))
        {
            Assert.Fail($"книга Live, но не совпадает с эталоном: {diff}");
        }
    }

    [Theory]
    [MemberData(nameof(ContinuousRules))]
    public void Удалённое_событие_всегда_даёт_пересинхронизацию(string rule)
    {
        for (var run = 0; run < Runs; run++)
        {
            var resyncs = Run(rule, run, Damage.Remove);
            Assert.True(resyncs >= 1, $"{rule}, прогон {run}: потеря события не замечена");
        }
    }

    [Theory]
    [MemberData(nameof(ContinuousRules))]
    public void Повтор_событий_не_меняет_книгу(string rule)
    {
        for (var run = 0; run < Runs; run++)
        {
            Assert.Equal(0, Run(rule, run, Damage.Duplicate));
        }
    }

    [Theory]
    [MemberData(nameof(ContinuousRules))]
    public void Перестановка_соседних_никогда_не_даёт_тихой_ошибки(string rule)
    {
        for (var run = 0; run < Runs; run++)
        {
            Run(rule, run, Damage.SwapAdjacent); // проверка внутри: Live ⇒ совпадает с эталоном
        }
    }

    [Fact]
    public void Bybit_depth_потеря_события_ловится_сверкой_со_снимком()
    {
        var caught = 0;
        var silentAndHarmless = 0;
        for (var run = 0; run < Runs; run++)
        {
            var rng = Seeds.For(run);
            var sim = new BookSimulator(rng, Numbering.Bybit, Specs.BybitPerp, BookKind.DepthOf(50));
            var feed = new BookFeed(Specs.Key(Specs.BybitPerp, "book", "depth_50"), 1, new BybitDepthRule(), new EventCollector());
            feed.Handle(sim.Snapshot(1, 50));
            var lost = rng.Next(0, 39); // не последнее: иначе номера книги и снимка разойдутся
            for (var i = 0; i < 40; i++)
            {
                var d = sim.NextDelta(i + 2);
                if (i != lost) feed.Handle(d);
            }

            Assert.Equal(BookState.Live, feed.State); // непрерывность u не обещана — по номерам потерю не видно
            var result = feed.Verify(sim.Snapshot(100, 50));
            if (result == SnapshotCheckResult.Mismatch)
            {
                caught++;
                Assert.Equal(BookState.Resyncing, feed.State);
            }
            else
            {
                // Потерянное изменение перекрыто более поздними — книга верна.
                Assert.Equal(SnapshotCheckResult.Match, result);
                Assert.True(sim.Matches(feed, out var diff), diff);
                silentAndHarmless++;
            }
        }

        Assert.True(caught > Runs / 2, $"поймано {caught}, безвредно {silentAndHarmless}");
    }
}
