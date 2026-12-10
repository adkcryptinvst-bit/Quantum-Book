using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;

namespace QuantumBook.Exchanges.Archive;

/// <summary>
/// Наша сделка для сверки: ключ (как у архива), время биржи, цена, количество, сторона; догружена ли REST во время
/// записи; лежит ли в файле дозаполнения (<paramref name="Archive"/>); номер и время получения — по ним видно, что
/// запись перезапускалась между двумя сделками.
/// </summary>
public readonly record struct OurTrade(UInt128 Key, long TimeUs, long Price, long Qty, Aggressor Side, bool Backfill = false, bool Archive = false, long RecvSeq = 0, long RecvUs = 0)
{
    /// <summary>Сделка хранилища для сверки; <see langword="false"/> — у сделки нет ключа сверки этой биржи.</summary>
    public static bool TryFrom(Venue venue, TradeEvent trade, out OurTrade ours)
    {
        ArgumentNullException.ThrowIfNull(trade);
        ours = default;
        if (!Completeness.TryKey(venue, trade, out var key)) return false;
        var flags = trade.Meta.Flags;
        ours = new OurTrade(
            key,
            trade.Meta.EventTimeUs,
            trade.Price,
            trade.Qty,
            trade.Aggressor,
            (flags & EventFlags.Backfill) != 0,
            (flags & EventFlags.Archive) != 0 || trade.Meta.Source == EventSource.Archive,
            trade.Meta.RecvSeq,
            trade.Meta.RecvTimeUs);
        return true;
    }
}

/// <summary>Почему у нас нет отрезка сделок архива (DATA_QUALITY.md §6).</summary>
public enum MissingReason
{
    /// <summary>Пересекается с отметкой качества потока сделок (разрыв, обрыв, синхронизация, нет обновлений).</summary>
    Marked = 1,

    /// <summary>Между двумя запусками записи: номера получения начались заново.</summary>
    Stopped,

    /// <summary>До первой или после последней нашей сделки дня (или за день нет нашей записи).</summary>
    Outside,

    /// <summary>Внутри непрерывной записи без отметки — ошибка конвейера, её разбираем.</summary>
    Unexplained,
}

/// <summary>Подряд идущие сделки архива, которых нет в нашей записи, и почему.</summary>
public sealed record MissingRange(long FromUs, long ToUs, long Count, MissingReason Reason = MissingReason.Unexplained);

/// <summary>Сколько отрезков и сделок с этой причиной.</summary>
public sealed record MissingTotal(MissingReason Reason, long Ranges, long Trades);

/// <summary>
/// Час дня: сделок в архиве, совпало с нашей записью, наших лишних, расхождений; закрыто дозаполнением
/// (<paramref name="Filled"/>: сверка считает прежнее, а тот, кто записал дозаполнение, добавляет записанное) и нет ни в
/// записи, ни в прежнем дозаполнении (<paramref name="Absent"/>).
/// </summary>
public sealed record HourCompleteness(int Hour, long Archive, long Matched, long Extra, long Mismatched, long Filled = 0, long Absent = 0)
{
    /// <summary>Нет в нашей записи (из них закрыто дозаполнением — <see cref="Filled"/>).</summary>
    public long Missing => Archive - Matched;

    public double Percent => Archive == 0 ? 100 : 100.0 * Matched / Archive;
}

/// <summary>Отметка качества потока сделок: интервал по времени биржи (<see langword="null"/> конец — не закрыта).</summary>
public readonly record struct MarkInterval(long FromUs, long? ToUs);

/// <summary>Порядок сделок по времени нарушен сильнее окна сверки: сверку нужно повторить целым днём в памяти.</summary>
public sealed class ArchiveOrderException(string message) : Exception(message);

/// <summary>Итог сверки дня с архивом биржи (DATA_QUALITY.md §6: отчёт полноты; план 4А.8).</summary>
public sealed record CompletenessResult
{
    public required InstrumentId Instrument { get; init; }
    public required DateOnly Day { get; init; }
    public required long ArchiveTrades { get; init; }

    /// <summary>Наших сделок дня в записи (без файла дозаполнения).</summary>
    public required long OurTrades { get; init; }

    /// <summary>Сделок в файле дозаполнения до этой сверки.</summary>
    public long FillTrades { get; init; }

    /// <summary>Совпало с нашей записью (вживую и догрузкой REST).</summary>
    public required long Matched { get; init; }

    public required long MatchedByBackfill { get; init; }

    /// <summary>Нет в записи, но уже есть в файле дозаполнения (прошлые сверки).</summary>
    public long FilledBefore { get; init; }

    /// <summary>Дописано в файл дозаполнения этой сверкой.</summary>
    public long Filled { get; init; }

    /// <summary>Нет ни в записи, ни в дозаполнении (до записи этой сверки).</summary>
    public long Absent { get; init; }

    /// <summary>Наши сделки, которых нет в архиве.</summary>
    public required long Extra { get; init; }

    /// <summary>Сделки дозаполнения, которых нет в архиве (архив переопубликован).</summary>
    public long FillExtra { get; init; }

    public required long Mismatched { get; init; }
    public required long Duplicates { get; init; }

    /// <summary>Первая и последняя наша сделка дня: между ними шла запись.</summary>
    public long? RecordFromUs { get; init; }
    public long? RecordToUs { get; init; }

    public required ImmutableArray<HourCompleteness> Hours { get; init; }

    /// <summary>До 20 крупнейших отрезков, которых нет в записи, по времени.</summary>
    public required ImmutableArray<MissingRange> LargestMissing { get; init; }

    public required long MissingRanges { get; init; }

    /// <summary>Отрезки и сделки, которых нет в записи, по причинам.</summary>
    public ImmutableArray<MissingTotal> ByReason { get; init; } = [];

    public required long ArchiveRows { get; init; }
    public required long ArchiveRejected { get; init; }
    public string? ArchiveFirstRejected { get; init; }
    public long ArchiveFinerPrice { get; init; }
    public string? ArchiveFirstFinerPrice { get; init; }
    public string? Source { get; init; }
    public string? Checksum { get; init; }

    /// <summary>Сверка шла потоком (окно ±10 мин); <see langword="false"/> — целым днём в памяти: порядок был нарушен.</summary>
    public bool Streamed { get; init; } = true;

    /// <summary>Нет в нашей записи (закрыто дозаполнением или нет).</summary>
    public long Missing => ArchiveTrades - Matched;

    public double DayPercent => ArchiveTrades == 0 ? 0 : 100.0 * Matched / ArchiveTrades;

    /// <summary>Полнота после дозаполнения: запись + прежнее дозаполнение + дописанное сейчас.</summary>
    public double FilledPercent => ArchiveTrades == 0 ? 0 : 100.0 * (Matched + FilledBefore + Filled) / ArchiveTrades;

    public long TradesFor(MissingReason reason) => ByReason.FirstOrDefault(t => t.Reason == reason)?.Trades ?? 0;

    public long RangesFor(MissingReason reason) => ByReason.FirstOrDefault(t => t.Reason == reason)?.Ranges ?? 0;

    /// <summary>Сделки отрезков без объяснения (ошибка конвейера).</summary>
    public long Unexplained => TradesFor(MissingReason.Unexplained);

    /// <summary>Полнота, пока шла запись: без отрезков вне записи и между её запусками.</summary>
    public double? RecordingPercent
    {
        get
        {
            var during = ArchiveTrades - TradesFor(MissingReason.Outside) - TradesFor(MissingReason.Stopped);
            return during <= 0 ? null : 100.0 * Matched / during;
        }
    }
}

/// <summary>
/// Сверка дня с архивом биржи: наши сделки (файлы хранилища: запись и дозаполнение) против дневного архива. Сверка по
/// ключу сделки; совпавшие проверяются по цене, количеству и стороне. Идёт потоком: обе стороны упорядочены по времени
/// биржи, в памяти только окно ±10 мин (TD17). Каждый отрезок, которого нет в записи, получает причину.
/// </summary>
public static class Completeness
{
    public const int LargestMissingShown = 20;

    /// <summary>Окно сверки: сделка архива и та же сделка у нас расходятся по времени меньше чем на 10 мин.</summary>
    public const long WindowUs = 10L * 60 * 1_000_000;

    /// <summary>Окно «целый день в памяти» — для повторной сверки, когда порядок нарушен.</summary>
    public const long WholeDay = long.MaxValue / 4;

    /// <summary>Запас при сопоставлении отрезка с отметкой качества: отметки ставятся по соседним событиям.</summary>
    public const long MarkSlackUs = 5_000_000;

    public static long DayStartUs(DateOnly day) => (day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) - DateTime.UnixEpoch).Ticks / 10;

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

    /// <summary>
    /// Сверка. <paramref name="ours"/> — наши сделки дня (запись и файл дозаполнения, с флагом <see cref="OurTrade.Archive"/>),
    /// по времени биржи; <paramref name="archive"/> — архив по времени. <paramref name="missing"/> получает по порядку
    /// каждую сделку архива, которой нет ни в записи, ни в дозаполнении. Если порядок одной из сторон нарушен больше чем на
    /// <paramref name="windowUs"/> — <see cref="ArchiveOrderException"/>: тогда сверку повторяют с
    /// <see cref="WholeDay"/>, а записанное через <paramref name="missing"/> отбрасывают.
    /// </summary>
    public static CompletenessResult Reconcile(
        InstrumentSpec spec,
        DateOnly day,
        IEnumerable<ArchiveTrade> archive,
        ArchiveParseStats stats,
        IEnumerable<OurTrade> ours,
        IReadOnlyList<MarkInterval>? marks = null,
        Action<ArchiveTrade>? missing = null,
        long windowUs = WindowUs,
        string? source = null,
        string? checksum = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(stats);
        ArgumentNullException.ThrowIfNull(ours);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(windowUs);
        var r = new Reconciler(day, ours.GetEnumerator(), marks ?? [], windowUs);
        try
        {
            foreach (var trade in archive) r.Archive(trade, missing);
            r.Finish();
        }
        finally
        {
            r.Dispose();
        }

        return r.Result(spec.Id, stats, source, checksum, windowUs < WholeDay);
    }

    /// <summary>Состояние потоковой сверки: окно наших сделок по ключу и вытеснение по времени.</summary>
    private sealed class Reconciler(DateOnly day, IEnumerator<OurTrade> ours, IReadOnlyList<MarkInterval> marks, long windowUs) : IDisposable
    {
        private readonly long _dayStart = DayStartUs(day);
        private readonly Dictionary<UInt128, OurTrade> _recorded = [];
        private readonly Dictionary<UInt128, OurTrade> _fill = [];
        private readonly Queue<(long TimeUs, UInt128 Key, bool Fill)> _order = new();
        private readonly HashSet<UInt128> _done = []; // совпавшие ключи в окне: повтор после совпадения — тоже повтор
        private readonly Queue<(long TimeUs, UInt128 Key)> _doneOrder = new();
        private readonly long[] _hourArchive = new long[24];
        private readonly long[] _hourMatched = new long[24];
        private readonly long[] _hourExtra = new long[24];
        private readonly long[] _hourMismatched = new long[24];
        private readonly long[] _hourFilled = new long[24];
        private readonly long[] _hourAbsent = new long[24];
        private readonly List<MissingRange> _largest = [];
        private readonly Dictionary<MissingReason, (long Ranges, long Trades)> _reasons = [];
        private bool _oursLeft = true;
        private long _oursMaxUs = long.MinValue;
        private long _archiveMaxUs = long.MinValue;
        private long _total, _matched, _byBackfill, _filledBefore, _absent, _extra, _fillExtra, _mismatched, _duplicates, _ourCount, _fillCount, _ranges;
        private long? _firstUs, _lastUs;
        private OurTrade? _lastMatched;
        private OurTrade? _lastLive; // последняя совпавшая сделка, полученная вживую (не догрузкой REST)
        private OurTrade? _pending;
        private (long FromUs, long ToUs, long Count, OurTrade? Before, OurTrade? BeforeLive)? _open;

        private static long Saturating(long value, long add)
            => add > 0 ? (value > long.MaxValue - add ? long.MaxValue : value + add) : (value < long.MinValue - add ? long.MinValue : value + add);

        public void Archive(ArchiveTrade trade, Action<ArchiveTrade>? missing)
        {
            if (trade.TimeUs < Saturating(_archiveMaxUs, -windowUs)) throw new ArchiveOrderException($"архив не по порядку времени: сделка {trade.TimeUs} после {_archiveMaxUs}");
            _archiveMaxUs = Math.Max(_archiveMaxUs, trade.TimeUs);

            // Наши сделки читаются вперёд на два окна и держатся два окна назад: порядок каждой стороны может гулять в
            // пределах окна, и совпадение у краёв окна не теряется.
            Read(Saturating(trade.TimeUs, 2 * windowUs));
            Evict(Saturating(trade.TimeUs, -2 * windowUs));

            var hour = HourOf(trade.TimeUs);
            if (hour < 0) return;

            // Повтор строки архива (тот же номер уже совпал, был дозаполнен или ушёл в дозаполнение в этой сверке): не
            // считается второй сделкой и второй раз в дозаполнение не идёт.
            if (_done.Contains(trade.Key) && !_recorded.ContainsKey(trade.Key) && !_fill.ContainsKey(trade.Key))
            {
                _duplicates++;
                return;
            }

            _total++;
            _hourArchive[hour]++;
            if (_recorded.Remove(trade.Key, out var mine))
            {
                _matched++;
                _hourMatched[hour]++;
                if (mine.Backfill) _byBackfill++;
                if (mine.Price != trade.Price || mine.Qty != trade.Qty || mine.Side != trade.Side)
                {
                    _mismatched++;
                    _hourMismatched[hour]++;
                }

                if (_fill.Remove(trade.Key)) _duplicates++; // та же сделка и в записи, и в дозаполнении
                Done(trade.Key, mine.TimeUs);
                Close(mine);
                _lastMatched = mine;
                if (!mine.Backfill) _lastLive = mine;
                return;
            }

            if (_fill.Remove(trade.Key, out var filled))
            {
                _filledBefore++;
                _hourFilled[hour]++;
                Done(trade.Key, filled.TimeUs);
            }
            else
            {
                _absent++;
                _hourAbsent[hour]++;
                Done(trade.Key, trade.TimeUs);
                missing?.Invoke(trade);
            }

            _open = _open is { } o ? (o.FromUs, trade.TimeUs, o.Count + 1, o.Before, o.BeforeLive) : (trade.TimeUs, trade.TimeUs, 1, _lastMatched, _lastLive);
        }

        public void Finish()
        {
            Read(long.MaxValue);
            Evict(long.MaxValue);
            Close(null);
        }

        /// <summary>Читает наши сделки до времени <paramref name="untilUs"/> включительно.</summary>
        private void Read(long untilUs)
        {
            while (_oursLeft)
            {
                if (_pending is null)
                {
                    if (!ours.MoveNext())
                    {
                        _oursLeft = false;
                        return;
                    }

                    _pending = ours.Current;
                }

                var t = _pending.Value;
                if (t.TimeUs > untilUs) return;
                _pending = null;
                if (t.TimeUs < Saturating(_oursMaxUs, -windowUs)) throw new ArchiveOrderException($"наши сделки не по порядку времени: сделка {t.TimeUs} после {_oursMaxUs}");
                _oursMaxUs = Math.Max(_oursMaxUs, t.TimeUs);
                if (HourOf(t.TimeUs) < 0) continue;
                var target = t.Archive ? _fill : _recorded;
                if (t.Archive) _fillCount++;
                else
                {
                    _ourCount++;
                    _firstUs = _firstUs is null ? t.TimeUs : Math.Min(_firstUs.Value, t.TimeUs);
                    _lastUs = _lastUs is null ? t.TimeUs : Math.Max(_lastUs.Value, t.TimeUs);
                }

                if (_done.Contains(t.Key) || !target.TryAdd(t.Key, t))
                {
                    _duplicates++;
                    continue;
                }

                _order.Enqueue((t.TimeUs, t.Key, t.Archive));
            }
        }

        /// <summary>Наши сделки старше <paramref name="beforeUs"/> уже не совпадут ни с одной сделкой архива — лишние.</summary>
        private void Evict(long beforeUs)
        {
            while (_order.Count > 0 && _order.Peek().TimeUs < beforeUs)
            {
                var (_, key, fill) = _order.Dequeue();
                var target = fill ? _fill : _recorded;
                if (!target.Remove(key, out var t)) continue;
                if (fill)
                {
                    _fillExtra++;
                    continue;
                }

                _extra++;
                var hour = HourOf(t.TimeUs);
                if (hour >= 0) _hourExtra[hour]++;
            }

            while (_doneOrder.Count > 0 && _doneOrder.Peek().TimeUs < beforeUs) _done.Remove(_doneOrder.Dequeue().Key);
        }

        private void Done(UInt128 key, long timeUs)
        {
            if (_done.Add(key)) _doneOrder.Enqueue((timeUs, key));
        }

        /// <summary>Закрывает отрезок пропущенных сделок: <paramref name="after"/> — наша сделка сразу после него.</summary>
        private void Close(OurTrade? after)
        {
            if (_open is not { } o) return;
            _open = null;
            _ranges++;
            var reason = Explain(o.FromUs, o.ToUs, o.Before, o.BeforeLive, after);
            var (ranges, trades) = _reasons.GetValueOrDefault(reason);
            _reasons[reason] = (ranges + 1, trades + o.Count);
            _largest.Add(new MissingRange(o.FromUs, o.ToUs, o.Count, reason));
            if (_largest.Count > LargestMissingShown) _largest.Remove(_largest.MinBy(r => r.Count)!);
        }

        private MissingReason Explain(long fromUs, long toUs, OurTrade? before, OurTrade? beforeLive, OurTrade? after)
        {
            var from = before?.TimeUs ?? fromUs;
            var to = after?.TimeUs ?? toUs;
            foreach (var mark in marks)
            {
                if (mark.FromUs > to + MarkSlackUs) continue;
                if (mark.ToUs is { } markTo)
                {
                    if (markTo >= from - MarkSlackUs) return MissingReason.Marked;
                    continue;
                }

                // Отметка без конца (запись остановилась, не закрыв её) длится до первой нашей сделки, полученной вживую
                // после её начала (догрузка REST поток не восстанавливает): если перед пропуском была такая сделка позже
                // начала отметки, отметка к пропуску уже не относится.
                if (beforeLive is not { } prior || mark.FromUs >= prior.TimeUs - MarkSlackUs) return MissingReason.Marked;
            }

            if (before is not { } b || after is not { } a) return MissingReason.Outside;

            // Новый запуск записи: номера получения начались заново, а время получения шло вперёд. Внутри одного запуска
            // номер и время получения растут вместе (догрузка REST получена позже — у неё больше и то и другое).
            if (a.RecvSeq < b.RecvSeq && a.RecvUs >= b.RecvUs) return MissingReason.Stopped;
            return MissingReason.Unexplained;
        }

        private int HourOf(long timeUs)
        {
            var offset = timeUs - _dayStart;
            return offset < 0 || offset >= 86_400_000_000L ? -1 : (int)(offset / 3_600_000_000L);
        }

        public CompletenessResult Result(InstrumentId instrument, ArchiveParseStats stats, string? source, string? checksum, bool streamed) => new()
        {
            Instrument = instrument,
            Day = day,
            ArchiveTrades = _total,
            OurTrades = _ourCount,
            FillTrades = _fillCount,
            Matched = _matched,
            MatchedByBackfill = _byBackfill,
            FilledBefore = _filledBefore,
            Absent = _absent,
            Extra = _extra,
            FillExtra = _fillExtra,
            Mismatched = _mismatched,
            Duplicates = _duplicates,
            RecordFromUs = _firstUs,
            RecordToUs = _lastUs,
            Hours = [.. Enumerable.Range(0, 24).Select(h => new HourCompleteness(h, _hourArchive[h], _hourMatched[h], _hourExtra[h], _hourMismatched[h], _hourFilled[h], _hourAbsent[h]))],
            LargestMissing = [.. _largest.OrderBy(r => r.FromUs)],
            MissingRanges = _ranges,
            ByReason = [.. _reasons.OrderBy(p => p.Key).Select(p => new MissingTotal(p.Key, p.Value.Ranges, p.Value.Trades))],
            ArchiveRows = stats.Rows,
            ArchiveRejected = stats.Rejected,
            ArchiveFirstRejected = stats.FirstRejected,
            ArchiveFinerPrice = stats.FinerPrice,
            ArchiveFirstFinerPrice = stats.FirstFinerPrice,
            Source = source,
            Checksum = checksum,
            Streamed = streamed,
        };

        public void Dispose() => ours.Dispose();
    }

    // ---------- Отчёт ----------

    private static readonly NumberFormatInfo Ru = new()
    {
        NumberGroupSeparator = " ",
        NumberDecimalSeparator = ",",
        NumberGroupSizes = [3],
    };

    public static string N(long value) => value.ToString("#,0", Ru);

    public static string P(double value) => value.ToString("0.000", Ru) + " %";

    private static string T(long timeUs) => DateTime.UnixEpoch.AddTicks(timeUs * 10).ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    public static string Describe(MissingReason reason) => reason switch
    {
        MissingReason.Marked => "отмеченный разрыв",
        MissingReason.Stopped => "запись остановлена",
        MissingReason.Outside => "вне записи",
        _ => "НЕ ОБЪЯСНЁН",
    };

    /// <summary>Подробный отчёт одного инструмента за день (Markdown).</summary>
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
        sb.Append(CultureInfo.InvariantCulture, $"| Наших сделок в записи | {N(r.OurTrades)} |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Совпало с записью | {N(r.Matched)} (из них догружено REST во время записи: {N(r.MatchedByBackfill)}) |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| **Записано вживую за день** | **{P(r.DayPercent)}** |\n");
        if (r.RecordFromUs is { } from && r.RecordToUs is { } to)
        {
            sb.Append(CultureInfo.InvariantCulture, $"| Запись шла | {T(from)} … {T(to)} |\n");
            sb.Append(CultureInfo.InvariantCulture, $"| **Полнота, пока шла запись** | **{(r.RecordingPercent is { } p ? P(p) : "—")}** |\n");
        }
        else
        {
            sb.Append("| Запись шла | наших сделок за этот день нет |\n");
        }

        sb.Append(CultureInfo.InvariantCulture, $"| Нет в записи | {N(r.Missing)} в {N(r.MissingRanges)} отрезках |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Уже было дозаполнено | {N(r.FilledBefore)} |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Дозаполнено сейчас из архива | {N(r.Filled)} |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| **После дозаполнения** | **{P(r.FilledPercent)}** |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Есть у нас, нет в архиве | {N(r.Extra)} |\n");
        if (r.FillExtra > 0) sb.Append(CultureInfo.InvariantCulture, $"| В дозаполнении, но уже нет в архиве | {N(r.FillExtra)} |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Совпал номер, но не цена, количество или сторона | {N(r.Mismatched)} |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Повторы (отброшены) | {N(r.Duplicates)} |\n");
        sb.Append(CultureInfo.InvariantCulture, $"| Строк архива не прочитано | {N(r.ArchiveRejected)} из {N(r.ArchiveRows)} (из них цена мельче шага инструмента: {N(r.ArchiveFinerPrice)}) |\n");
        if (!r.Streamed) sb.Append("| Сверка | целым днём в памяти: порядок сделок по времени был нарушен больше чем на 10 мин |\n");
        if (r.ArchiveFirstRejected is not null) sb.Append(CultureInfo.InvariantCulture, $"\nПервая непрочитанная строка архива: `{r.ArchiveFirstRejected}`\n");
        if (r.ArchiveFinerPrice > 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $"\n**Сделок с ценой мельче шага инструмента: {N(r.ArchiveFinerPrice)}.** Их нельзя записать без округления; живой поток их тоже не читает, поэтому в процентах выше их нет. Пример: `{r.ArchiveFirstFinerPrice}`\n");
        }

        sb.Append("\n## Почему нет в записи\n\n");
        if (r.ByReason.IsEmpty)
        {
            sb.Append("Пропусков нет.\n");
        }
        else
        {
            sb.Append("| Причина | Отрезков | Сделок |\n|---|---|---|\n");
            foreach (var t in r.ByReason) sb.Append(CultureInfo.InvariantCulture, $"| {Describe(t.Reason)} | {N(t.Ranges)} | {N(t.Trades)} |\n");
            if (r.Unexplained > 0) sb.Append("\n**Есть необъяснённые пропуски: внутри непрерывной записи без отметки качества. Это ошибка конвейера, её разбираем (DATA_QUALITY.md §6).**\n");
        }

        sb.Append("\n## По часам\n\n| Час UTC | В архиве | Совпало | Нет в записи | Дозаполнено | Лишние | Расхождения | Записано |\n|---|---|---|---|---|---|---|---|\n");
        foreach (var h in r.Hours)
        {
            sb.Append(CultureInfo.InvariantCulture, $"| {h.Hour:00}:00 | {N(h.Archive)} | {N(h.Matched)} | {N(h.Missing)} | {N(h.Filled)} | {N(h.Extra)} | {N(h.Mismatched)} | {P(h.Percent)} |\n");
        }

        sb.Append("\n## Крупнейшие пропуски записи\n\n");
        if (r.LargestMissing.IsEmpty)
        {
            sb.Append("Пропусков нет.\n");
        }
        else
        {
            sb.Append(CultureInfo.InvariantCulture, $"Показаны до {LargestMissingShown} самых больших по числу сделок, по времени.\n\n| С | По | Сделок | Причина |\n|---|---|---|---|\n");
            foreach (var m in r.LargestMissing) sb.Append(CultureInfo.InvariantCulture, $"| {T(m.FromUs)} | {T(m.ToUs)} | {N(m.Count)} | {Describe(m.Reason)} |\n");
        }

        return sb.ToString();
    }
}
