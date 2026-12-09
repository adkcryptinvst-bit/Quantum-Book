using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using QuantumBook.Exchanges.Live;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;

namespace QuantumBook.Exchanges.Archive;

/// <summary>Наша сделка для сверки.</summary>
public readonly record struct OurTrade(long TimeUs, long Price, long Qty, Aggressor Side, bool Backfill);

/// <summary>Подряд идущие сделки архива, которых у нас нет.</summary>
public sealed record MissingRange(long FromUs, long ToUs, long Count);

public sealed record HourCompleteness(int Hour, long Archive, long Matched, long Extra, long Mismatched)
{
    public long Missing => Archive - Matched;

    public double Percent => Archive == 0 ? 100 : 100.0 * Matched / Archive;
}

/// <summary>Наши сделки дня из сырого журнала.</summary>
public sealed record OurTrades(Dictionary<UInt128, OurTrade> Trades, long Duplicates, long Unkeyed, long? FirstUs, long? LastUs);

/// <summary>Итог сверки дня с архивом биржи (DATA_QUALITY.md: отчёт полноты).</summary>
public sealed record CompletenessResult
{
    public required InstrumentId Instrument { get; init; }
    public required DateOnly Day { get; init; }
    public required long ArchiveTrades { get; init; }
    public required long OurTrades { get; init; }
    public required long Matched { get; init; }
    public required long MatchedByBackfill { get; init; }
    public required long Extra { get; init; }
    public required long Mismatched { get; init; }
    public required long Duplicates { get; init; }

    /// <summary>Первая и последняя наша сделка дня: между ними шла запись.</summary>
    public long? RecordFromUs { get; init; }
    public long? RecordToUs { get; init; }

    public required long ArchiveInRecording { get; init; }
    public required long MatchedInRecording { get; init; }
    public required ImmutableArray<HourCompleteness> Hours { get; init; }
    public required ImmutableArray<MissingRange> LargestMissing { get; init; }
    public required long MissingRanges { get; init; }
    public required long ArchiveRows { get; init; }
    public required long ArchiveRejected { get; init; }
    public string? ArchiveFirstRejected { get; init; }
    public string? Source { get; init; }
    public string? Checksum { get; init; }

    public long Missing => ArchiveTrades - Matched;

    public double DayPercent => ArchiveTrades == 0 ? 0 : 100.0 * Matched / ArchiveTrades;

    public double? RecordingPercent => ArchiveInRecording == 0 ? null : 100.0 * MatchedInRecording / ArchiveInRecording;
}

/// <summary>
/// Отчёт полноты дня: наши сделки (живой поток + догрузка REST, из сырого журнала через те же декодеры) против
/// дневного архива биржи. Сверка по номеру сделки; совпавшие проверяются по цене, количеству и стороне.
/// </summary>
public static class Completeness
{
    public const int LargestMissingShown = 20;

    public static long DayStartUs(DateOnly day) => (day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) - DateTime.UnixEpoch).Ticks / 10;

    /// <summary>Сделки дня из сырых кадров потока сделок (кадры WS и ответы REST — каждые своим декодером).</summary>
    public static OurTrades CollectOurs(InstrumentSpec spec, DateOnly day, IEnumerable<RawFrame> frames)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(frames);
        var binding = LiveFeeds.For(spec).Single(f => f.Binding.Role == StreamRole.Trades).Binding;
        var from = DayStartUs(day);
        var to = from + 86_400_000_000L;
        var trades = new Dictionary<UInt128, OurTrade>();
        long duplicates = 0, unkeyed = 0;
        long? first = null, last = null;
        var sink = new EventCollector();
        foreach (var frame in frames)
        {
            if (frame.Stream != binding.Key) continue;
            sink.Clear();
            var decoder = frame.Source == EventSource.Rest && binding.RestDecoder is not null ? binding.RestDecoder : binding.Decoder;
            decoder.Decode(frame, sink);
            foreach (var trade in sink.OfKind<TradeEvent>())
            {
                var time = trade.Meta.EventTimeUs;
                if (time < from || time >= to) continue;
                if (!TryKey(spec.Id.Venue, trade, out var key))
                {
                    unkeyed++;
                    continue;
                }

                if (!trades.TryAdd(key, new OurTrade(time, trade.Price, trade.Qty, trade.Aggressor, (trade.Meta.Flags & EventFlags.Backfill) != 0)))
                {
                    duplicates++;
                    continue;
                }

                first = first is null ? time : Math.Min(first.Value, time);
                last = last is null ? time : Math.Max(last.Value, time);
            }
        }

        return new OurTrades(trades, duplicates, unkeyed, first, last);
    }

    public static bool TryKey(Venue venue, TradeEvent trade, out UInt128 key)
    {
        ArgumentNullException.ThrowIfNull(trade);
        key = default;
        switch (venue)
        {
            case Venue.Binance:
                if (trade.VenueSeq is { } seq && seq >= 0)
                {
                    key = (ulong)seq;
                    return true;
                }

                return false;
            case Venue.Bybit:
                return TradeArchives.TryUuidKey(trade.TradeId, out key);
            default:
                return false;
        }
    }

    /// <summary>Сверка. Забирает совпавшие сделки из <c>ours.Trades</c>: после вызова там остаются только лишние.</summary>
    public static CompletenessResult Compare(InstrumentSpec spec, DateOnly day, IEnumerable<ArchiveTrade> archive, OurTrades ours, ArchiveParseStats stats, string? source = null, string? checksum = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(ours);
        ArgumentNullException.ThrowIfNull(stats);
        var dayStart = DayStartUs(day);
        var ourCount = ours.Trades.Count;
        var hourArchive = new long[24];
        var hourMatched = new long[24];
        var hourExtra = new long[24];
        var hourMismatched = new long[24];
        var remaining = ours.Trades; // совпавшие забираются: остаток — лишние (без второй копии на миллионы сделок)
        long total = 0, matched = 0, byBackfill = 0, mismatched = 0, inRecording = 0, matchedInRecording = 0, rangesCount = 0;
        var largest = new List<MissingRange>();
        MissingRange? open = null;

        foreach (var trade in archive)
        {
            var hour = HourOf(trade.TimeUs, dayStart);
            if (hour < 0) continue;
            total++;
            hourArchive[hour]++;
            var recorded = ours.FirstUs is { } f && ours.LastUs is { } l && trade.TimeUs >= f && trade.TimeUs <= l;
            if (recorded) inRecording++;
            if (remaining.Remove(trade.Key, out var mine))
            {
                matched++;
                hourMatched[hour]++;
                if (recorded) matchedInRecording++;
                if (mine.Backfill) byBackfill++;
                if (mine.Price != trade.Price || mine.Qty != trade.Qty || mine.Side != trade.Side)
                {
                    mismatched++;
                    hourMismatched[hour]++;
                }

                if (open is not null)
                {
                    rangesCount++;
                    Keep(largest, open);
                    open = null;
                }
            }
            else
            {
                open = open is null ? new MissingRange(trade.TimeUs, trade.TimeUs, 1) : open with { ToUs = trade.TimeUs, Count = open.Count + 1 };
            }
        }

        if (open is not null)
        {
            rangesCount++;
            Keep(largest, open);
        }

        foreach (var extra in remaining.Values)
        {
            var hour = HourOf(extra.TimeUs, dayStart);
            if (hour >= 0) hourExtra[hour]++;
        }

        return new CompletenessResult
        {
            Instrument = spec.Id,
            Day = day,
            ArchiveTrades = total,
            OurTrades = ourCount,
            Matched = matched,
            MatchedByBackfill = byBackfill,
            Extra = remaining.Count,
            Mismatched = mismatched,
            Duplicates = ours.Duplicates,
            RecordFromUs = ours.FirstUs,
            RecordToUs = ours.LastUs,
            ArchiveInRecording = inRecording,
            MatchedInRecording = matchedInRecording,
            Hours = [.. Enumerable.Range(0, 24).Select(h => new HourCompleteness(h, hourArchive[h], hourMatched[h], hourExtra[h], hourMismatched[h]))],
            LargestMissing = [.. largest.OrderBy(r => r.FromUs)],
            MissingRanges = rangesCount,
            ArchiveRows = stats.Rows,
            ArchiveRejected = stats.Rejected,
            ArchiveFirstRejected = stats.FirstRejected,
            Source = source,
            Checksum = checksum,
        };
    }

    private static int HourOf(long timeUs, long dayStartUs)
    {
        var offset = timeUs - dayStartUs;
        return offset < 0 || offset >= 86_400_000_000L ? -1 : (int)(offset / 3_600_000_000L);
    }

    private static void Keep(List<MissingRange> largest, MissingRange range)
    {
        largest.Add(range);
        if (largest.Count <= LargestMissingShown) return;
        var smallest = largest.MinBy(r => r.Count)!;
        largest.Remove(smallest);
    }

    // ---------- Отчёт ----------

    private static readonly NumberFormatInfo Ru = new()
    {
        NumberGroupSeparator = " ",
        NumberDecimalSeparator = ",",
        NumberGroupSizes = [3],
    };

    private static string N(long value) => value.ToString("#,0", Ru);

    private static string P(double value) => value.ToString("0.000", Ru) + " %";

    private static string T(long timeUs) => DateTime.UnixEpoch.AddTicks(timeUs * 10).ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    public static string ToMarkdown(CompletenessResult r)
    {
        ArgumentNullException.ThrowIfNull(r);
        var day = r.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"# Полнота сделок {r.Instrument} за {day} (UTC)\n\n");
        if (r.Source is not null) sb.Append(CultureInfo.InvariantCulture, $"Архив биржи: {r.Source}");
        if (r.Checksum is not null) sb.Append(CultureInfo.InvariantCulture, $" ({r.Checksum})");
        sb.Append("\n\n");
        sb.Append("| Показатель | Значение |\n|---|---|\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Сделок в архиве | {N(r.ArchiveTrades)} |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Наших сделок | {N(r.OurTrades)} (из них догружено REST и совпало: {N(r.MatchedByBackfill)}) |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Совпало | {N(r.Matched)} |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| **Полнота за весь день** | **{P(r.DayPercent)}** |\n");
        if (r.RecordFromUs is { } from && r.RecordToUs is { } to)
        {
            sb.Append(CultureInfo.InvariantCulture, $"| Запись шла | {T(from)} … {T(to)} |\n");
            sb.Append(CultureInfo.InvariantCulture, $"| **Полнота, пока шла запись** | **{(r.RecordingPercent is { } p ? P(p) : "—")}** |\n");
        }
        else
        {
            sb.Append("| Запись шла | наших сделок за этот день нет |\n");
        }

        sb.Append(CultureInfo.InvariantCulture, $"| Нет у нас | {N(r.Missing)} в {N(r.MissingRanges)} отрезках |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Есть у нас, нет в архиве | {N(r.Extra)} |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Совпал номер, но не цена, количество или сторона | {N(r.Mismatched)} |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Повторы в нашей записи (отброшены) | {N(r.Duplicates)} |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Строк архива не прочитано | {N(r.ArchiveRejected)} из {N(r.ArchiveRows)} |\n");
        if (r.ArchiveFirstRejected is not null) sb.Append(CultureInfo.InvariantCulture, $"\nПервая непрочитанная строка архива: `{r.ArchiveFirstRejected}`\n");

        sb.Append("\n## По часам\n\n| Час UTC | В архиве | Совпало | Нет у нас | Лишние | Расхождения | Полнота |\n|---|---|---|---|---|---|---|\n");
        foreach (var h in r.Hours)
        {
            sb.Append(CultureInfo.InvariantCulture, $"| {h.Hour:00}:00 | {N(h.Archive)} | {N(h.Matched)} | {N(h.Missing)} | {N(h.Extra)} | {N(h.Mismatched)} | {P(h.Percent)} |\n");
        }

        sb.Append("\n## Крупнейшие пропуски\n\n");
        if (r.LargestMissing.IsEmpty)
        {
            sb.Append("Пропусков нет.\n");
        }
        else
        {
            sb.Append(CultureInfo.InvariantCulture, $"Показаны до {LargestMissingShown} самых больших по числу сделок, по времени.\n\n| С | По | Сделок |\n|---|---|---|\n");
            foreach (var m in r.LargestMissing) sb.Append(CultureInfo.InvariantCulture, $"| {T(m.FromUs)} | {T(m.ToUs)} | {N(m.Count)} |\n");
        }

        return sb.ToString();
    }
}
