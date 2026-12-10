using System.Globalization;
using System.Text;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.Storage.Segments;

namespace QuantumBook.Storage.Catalog;

/// <summary>Состояние потока за день в окне «Данные» (план 4А.9, утверждён ADK 2026-12-10: «полный» — без допусков).</summary>
public enum DayState
{
    /// <summary>Файла потока за день нет.</summary>
    NoData = 0,

    /// <summary>Ничего не пропало (у сырого журнала — файл есть).</summary>
    Full = 1,

    /// <summary>Есть пропуски: время без данных или сделки архива, которых нет у нас.</summary>
    Partial = 2,

    /// <summary>Файл испорчен или пропал с диска, сверка не удалась, сделки расходятся с архивом.</summary>
    Problem = 3,

    /// <summary>Удалён по бюджету диска или сроку хранения (<c>removed.jsonl</c>).</summary>
    Removed = 4,
}

/// <summary>Строка календаря: поток инструмента.</summary>
public enum DataKind
{
    Trades = 1,
    Book = 2,
    Events = 3,
    Journal = 4,
}

/// <summary>
/// Клетка календаря: состояние потока за день, сколько времени нет данных (<paramref name="MissingUs"/>), объём файлов,
/// дозаполнено ли из архива (<paramref name="Filled"/>), не сверены ли сделки с архивом (<paramref name="Unverified"/>),
/// идёт ли день (<paramref name="Live"/>) и подпись с причинами (<paramref name="Text"/>).
/// </summary>
public sealed record CalendarCell(DateOnly Day, DayState State, long MissingUs, long Bytes, bool Filled, bool Unverified, bool Live, string Text);

/// <summary>Строка календаря: инструмент (<c>binance:linear_perp:BTCUSDT</c>), поток, вариант файла.</summary>
public sealed record CalendarRow(string Instrument, DataKind Stream, string Variant, IReadOnlyList<CalendarCell> Cells);

/// <summary>Календарь за дни <paramref name="From"/>…<paramref name="To"/> по каталогу, проверенному в <paramref name="CheckedUtc"/>.</summary>
public sealed record CalendarView(DateOnly From, DateOnly To, DateTime? CheckedUtc, IReadOnlyList<CalendarRow> Rows);

/// <summary>Отрезок полосы суток.</summary>
public enum SpanKind
{
    /// <summary>Наша запись.</summary>
    Recorded = 1,

    /// <summary>Нет данных (с причиной).</summary>
    Missing = 2,

    /// <summary>Дозаполнено из архива биржи.</summary>
    Filled = 3,

    /// <summary>Данные есть, но дыры в них ещё не посчитаны (каталог не дошёл до файла): ни запись, ни пропуск.</summary>
    Unknown = 4,
}

public sealed record DaySpan(long FromUs, long ToUs, SpanKind Kind, string? Reason);

public sealed record DayFile(string Path, long Bytes, long Records, CatalogSource Source, string? Problem, bool Missing);

/// <summary>Поток за день подробно: клетка, полоса суток, файлы, итог сверки с архивом (у сделок).</summary>
public sealed record DayLine(DataKind Stream, string Variant, CalendarCell Cell, IReadOnlyList<DaySpan> Spans, IReadOnlyList<DayFile> Files, CompletenessMark? Completeness);

public sealed record DayView(string Instrument, DateOnly Day, DateTime? CheckedUtc, IReadOnlyList<DayLine> Streams);

/// <summary>
/// Что записано за каждый день (план 4А.9): по файлам каталога, дырам в данных, отметкам качества, итогам сверки с
/// архивом и удалениям. Только читает каталог. Правила (DATA_QUALITY.md §7):
/// <list type="bullet">
/// <item>Сделки: сверенный день полный, если после дозаполнения есть каждая сделка архива и ни одна не отброшена;
/// расхождение цены, объёма или стороны — проблема; не сверенный — по нашим данным с пометкой «не сверено».</item>
/// <item>Стакан: книга известна весь день — данные от начала до конца дня, нет отметок пропуска, обрыва,
/// пересинхронизации, простоя записи и дыр длиннее <see cref="DataHoles.BookToleranceUs"/>.</item>
/// <item>События: нет отметок пропуска или обрыва потоков funding, открытого интереса и ликвидаций и простоя записи;
/// тишина ликвидаций — не пропуск.</item>
/// <item>Сырой журнал: есть, нет или удалён.</item>
/// </list>
/// Допусков нет: любое пропавшее время — «с пропусками».
/// </summary>
public static class DataCalendar
{
    /// <summary>У файла событий край дня — данные позже начала или раньше конца больше чем на минуту.</summary>
    public const long EventsEdgeToleranceUs = 60_000_000;

    private const long DayUs = 86_400_000_000;

    /// <summary>Причина отметки простоя записи (<see cref="Segments.MarketStore.BeginLiveSession"/>).</summary>
    private const string DowntimePrefix = "запись не работала";
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    public static long DayStartUs(DateOnly day) => (day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) - DateTime.UnixEpoch).Ticks / 10;

    /// <summary>Календарь инструментов за дни по каталогу.</summary>
    public static CalendarView Build(MarketCatalog catalog, IReadOnlyList<InstrumentId> instruments, DateOnly from, DateOnly to, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(instruments);
        var checkedUtc = catalog.Summary.RefreshedUtc;
        var rows = new List<CalendarRow>();
        foreach (var id in instruments)
        {
            var facts = Facts.Load(catalog, id, from, to);
            foreach (var (stream, variant) in facts.Rows())
            {
                var cells = new List<CalendarCell>();
                for (var day = from; day <= to; day = day.AddDays(1)) cells.Add(Evaluate(facts, stream, variant, day, utcNow, checkedUtc).Cell);
                rows.Add(new CalendarRow(id.ToString(), stream, variant, cells));
            }
        }

        return new CalendarView(from, to, checkedUtc, rows);
    }

    /// <summary>День инструмента подробно.</summary>
    public static DayView Day(MarketCatalog catalog, InstrumentId instrument, DateOnly day, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var checkedUtc = catalog.Summary.RefreshedUtc;
        var facts = Facts.Load(catalog, instrument, day, day);
        var streams = facts.Rows().Select(r => Evaluate(facts, r.Stream, r.Variant, day, utcNow, checkedUtc)).ToList();
        return new DayView(instrument.ToString(), day, checkedUtc, streams);
    }

    /// <summary>Всё о днях инструмента из каталога (отметки — с прошлого дня: интервал мог начаться до полуночи).</summary>
    internal sealed class Facts
    {
        public required InstrumentId Instrument { get; init; }
        public required IReadOnlyList<CatalogFile> Files { get; init; }
        public required IReadOnlyDictionary<string, IReadOnlyList<DataHole>> Holes { get; init; }
        public required IReadOnlyList<CatalogGap> Marks { get; init; }
        public required IReadOnlyList<CompletenessMark> Completeness { get; init; }
        public required IReadOnlyList<RemovedFile> Removed { get; init; }

        public static Facts Load(MarketCatalog catalog, InstrumentId id, DateOnly from, DateOnly to)
        {
            var days = catalog.Days(id, from, to, from.AddDays(-1));
            return new Facts
            {
                Instrument = id,
                Files = days.Files,
                Holes = days.Holes,
                Marks = days.Marks,
                Completeness = days.Completeness,
                Removed = days.Removed,
            };
        }

        /// <summary>
        /// Строки: сделки и стакан по вариантам (из файлов, удалений и итогов сверки за дни; ничего нет — одна строка без
        /// варианта), события, журнал.
        /// </summary>
        public IEnumerable<(DataKind Stream, string Variant)> Rows()
        {
            var trades = Files.Where(f => f.Kind == CatalogKind.Trades).Select(f => f.Variant)
                .Concat(Removed.Select(r => Variant(r.Path, "trade-", ".qbt")).OfType<string>())
                .Concat(Completeness.Select(m => m.Variant))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var books = Files.Where(f => f.Kind == CatalogKind.Book).Select(f => f.Variant)
                .Concat(Removed.Select(r => Variant(r.Path, "book-", ".qbb")).OfType<string>())
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            foreach (var v in trades.DefaultIfEmpty(string.Empty)) yield return (DataKind.Trades, v);
            foreach (var v in books.DefaultIfEmpty(string.Empty)) yield return (DataKind.Book, v);
            yield return (DataKind.Events, string.Empty);
            yield return (DataKind.Journal, string.Empty);
        }

        /// <summary>Вариант потока из имени файла (<c>book-diff.qbb</c> → <c>diff</c>); у дозаполнения — вариант записи.</summary>
        private static string? Variant(string path, string prefix, string suffix)
        {
            var name = path[(path.LastIndexOf('/') + 1)..];
            if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(suffix, StringComparison.Ordinal) || name.Length <= prefix.Length + suffix.Length) return null;
            var variant = name[prefix.Length..^suffix.Length];
            return SegmentFormat.IsArchiveVariant(variant, out var recorded) ? recorded : variant;
        }

        public IReadOnlyList<DataHole> HolesOf(CatalogFile file) => Holes.TryGetValue(file.Path, out var holes) ? holes : [];
    }

    internal static DayLine Evaluate(Facts facts, DataKind stream, string variant, DateOnly day, DateTime utcNow, DateTime? checkedUtc)
    {
        var start = DayStartUs(day);
        var today = DateOnly.FromDateTime(utcNow);
        if (day > today) return new DayLine(stream, variant, new CalendarCell(day, DayState.NoData, 0, 0, false, false, false, "день ещё не наступил"), [], [], null);
        var live = day == today;
        // День идёт (или каталог ещё не проверял файлы после конца дня — первые минуты после полуночи): статус — на
        // последнюю проверку каталога, данные позже неё каталог ещё не видел.
        var end = start + DayUs;
        var seen = checkedUtc is { } c ? (c - DateTime.UnixEpoch).Ticks / 10 : start;
        var dayEnd = end;
        var open = live || seen < end;
        if (open) end = Math.Clamp(Math.Min(seen, (utcNow - DateTime.UnixEpoch).Ticks / 10), start, end);
        // Прошлый день, конец которого каталог ещё не проверял (первые минуты после полуночи, долгая полная проверка),
        // и сегодняшний, данных которого каталог ещё не видел, — не «полные»: непроверенное время — пропуск с причиной.
        var notChecked = (!live && end < dayEnd) || (live && end == start)
            ? new DaySpan(end, live ? Math.Max(end + 1, Math.Min(dayEnd, (utcNow - DateTime.UnixEpoch).Ticks / 10)) : dayEnd, SpanKind.Missing,
                checkedUtc is { } at ? $"каталог ещё не проверял это время (последняя проверка {Local(at)} UTC)" : "каталог ещё не проверялся")
            : null;

        var files = facts.Files.Where(f => f.Day == day && Matches(f, stream, variant)).ToList();
        var dayFiles = files.Select(f => new DayFile(f.Path, f.Bytes, f.Records, f.Source, f.Problem, f.MissingSinceUtc is not null)).ToList();
        var bytes = files.Where(f => f.MissingSinceUtc is null).Sum(f => f.Bytes);
        CompletenessMark? mark = stream == DataKind.Trades
            ? facts.Completeness.LastOrDefault(m => m.Day == day && m.Variant == variant)
            : null;

        DayLine Result(DayState state, string text, long missingUs = 0, bool filled = false, bool unverified = false, IReadOnlyList<DaySpan>? spans = null)
            => new(stream, variant, new CalendarCell(day, state, missingUs, bytes, filled, unverified, live, text), spans ?? [], dayFiles, mark);

        if (files.FirstOrDefault(f => f.MissingSinceUtc is not null) is { } gone)
        {
            return Result(DayState.Problem, $"файл пропал с диска без отметки удаления ({Name(gone.Path)}, с {Local(gone.MissingSinceUtc!.Value)} UTC)");
        }

        if (files.FirstOrDefault(f => f.Problem is not null) is { } bad)
        {
            return Result(DayState.Problem, $"{Name(bad.Path)}: {bad.Problem}");
        }

        var recorded = files.FirstOrDefault(f => f.Source == CatalogSource.Recorded);
        var fill = files.FirstOrDefault(f => f.Source == CatalogSource.Archive);
        if (recorded is null && fill is null)
        {
            var removed = facts.Removed.Where(r => r.Day == day && Matches(r.Path, stream, variant)).ToList();
            if (removed.Count > 0)
            {
                var last = removed[^1];
                var why = last.Reason == RemovalHistory.Age ? "по сроку хранения" : "по бюджету диска";
                return Result(DayState.Removed, $"удалён {why} {Local(last.AtUtc)} UTC ({Gigabytes(removed.Sum(r => r.Bytes))} ГБ)");
            }

            if (stream == DataKind.Trades && mark is { Problem: { } p }) return Result(DayState.Problem, "сверка с архивом не удалась: " + p);
            return Result(DayState.NoData, live ? "день идёт, данных пока нет" : "нет данных");
        }

        if (stream == DataKind.Journal)
        {
            // Полоса — от первой до последней записи журнала. «Полный» — журнал от начала до конца дня (края — до
            // минуты); дыры внутри журнала каталог не считает: полнота данных — в строках сделок, стакана и событий.
            var journal = files.Where(f => f.FirstTimeUs is not null && f.LastTimeUs is not null)
                .Select(f => Clip(new DaySpan(f.FirstTimeUs!.Value, f.LastTimeUs!.Value, SpanKind.Recorded, null), start, end))
                .OfType<DaySpan>()
                .ToList();
            var edges = new List<DaySpan>();
            if (journal.Count == 0)
            {
                edges.Add(new DaySpan(start, end, SpanKind.Missing, "в журнале нет ни одной целой записи"));
            }
            else
            {
                var from = journal.Min(j => j.FromUs);
                var to = journal.Max(j => j.ToUs);
                if (from - start > EventsEdgeToleranceUs) edges.Add(new DaySpan(start, from, SpanKind.Missing, $"журнал начался в {Time(from)}"));
                if (end - to > EventsEdgeToleranceUs) edges.Add(new DaySpan(to, end, SpanKind.Missing, open ? $"журнала после {Time(to)} ещё нет в каталоге" : $"журнал кончился в {Time(to)}"));
            }

            var gaps = Merge(edges, start, end);
            if (notChecked is not null) gaps.Add(notChecked);
            var gapUs = gaps.Sum(g => g.ToUs - g.FromUs);
            var size = $"сырой журнал {Gigabytes(bytes)} ГБ";
            return gapUs == 0
                ? Result(DayState.Full, size + (live ? ", день идёт" : ", весь день"), spans: journal)
                : Result(DayState.Partial, $"{size}; {Reasons(gaps, gapUs)}", gapUs, spans: [.. journal, .. gaps]);
        }

        // Дыры файла ещё не посчитаны (каталог прошлой версии, первая проверка не дошла до файла): «полным» быть не может,
        // а время с данными — не «наша запись без пропусков», а «не проверено». Сделки, сверенные с архивом по тому же
        // размеру файла и без расхождений (есть каждая сделка архива), проверены сверкой: их время — запись.
        var holesUnknown = recorded is { HolesKnown: false };
        var reconciled = stream == DataKind.Trades
                         && mark is { Problem: null, Mismatched: 0, FinerPrice: 0, Rejected: 0, ArchiveTrades: > 0 }
                         && mark.Matched + mark.FilledBefore + mark.Filled >= mark.ArchiveTrades
                         && (recorded is null || mark.RecordedBytes == recorded.Bytes);

        // Время без данных: края дня, дыры, отметки качества потока, непроверенное каталогом время.
        var missing = new List<DaySpan>();
        var covered = new List<DaySpan>();
        var filledSpans = new List<DaySpan>();
        if (recorded is { FirstTimeUs: { } first, LastTimeUs: { } lastUs })
        {
            var tolerance = stream switch
            {
                DataKind.Book => DataHoles.BookToleranceUs,
                DataKind.Trades => DataHoles.TradeToleranceUs,
                _ => EventsEdgeToleranceUs,
            };
            var holes = facts.HolesOf(recorded);
            // Отметки первыми: при одинаковых краях причина отрезка — отметка («запись не работала»), а не просто дыра.
            missing.AddRange(MarksOf(facts, stream, variant, start, end, recorded, holes));
            if (first - start > tolerance) missing.Add(new DaySpan(start, first, SpanKind.Missing, $"запись началась в {Time(first)}"));
            if (end - lastUs > tolerance) missing.Add(new DaySpan(lastUs, end, SpanKind.Missing, open ? $"данных после {Time(lastUs)} ещё нет в каталоге" : $"запись кончилась в {Time(lastUs)}"));
            foreach (var hole in holes) missing.Add(new DaySpan(hole.FromUs, hole.ToUs, SpanKind.Missing, $"нет данных {Duration(hole.LengthUs)}"));
            covered.AddRange(Cover(first, lastUs, holes, holesUnknown && !reconciled ? SpanKind.Unknown : SpanKind.Recorded));
        }
        else if (recorded is not null)
        {
            missing.Add(new DaySpan(start, end, SpanKind.Missing, "в файле нет ни одного целого блока"));
        }
        else if (stream != DataKind.Trades)
        {
            missing.Add(new DaySpan(start, end, SpanKind.Missing, "нет данных"));
        }

        if (fill is { FirstTimeUs: { } ff, LastTimeUs: { } fl }) filledSpans.AddRange(Cover(ff, fl, facts.HolesOf(fill), SpanKind.Filled));

        var merged = Merge(missing, start, end);
        if (notChecked is not null) merged.Add(notChecked);
        var missingUs = merged.Sum(s => s.ToUs - s.FromUs);
        var spans = covered.Select(s => Clip(s, start, end)).OfType<DaySpan>().Concat(filledSpans.Select(s => Clip(s, start, end)).OfType<DaySpan>()).Concat(merged).ToList();

        if (stream == DataKind.Trades)
        {
            var stale = mark is not null && recorded is not null && mark.RecordedBytes != recorded.Bytes;
            if (mark is not null && !stale)
            {
                var hasFill = fill is not null || mark.FilledBefore + mark.Filled > 0;
                if (mark.Problem is { } problem) return Result(DayState.Problem, "сверка с архивом не удалась: " + problem, missingUs, hasFill, spans: spans);
                if (mark.Mismatched > 0)
                {
                    return Result(DayState.Problem, $"у {N(mark.Mismatched)} сделок цена, количество или сторона не совпали с архивом", missingUs, hasFill, spans: spans);
                }

                var present = mark.Matched + mark.FilledBefore + mark.Filled;
                var absent = Math.Max(0, mark.ArchiveTrades - present);
                var dropped = mark.FinerPrice + mark.Rejected;
                var filledCount = mark.FilledBefore + mark.Filled;
                var text = new StringBuilder();
                if (absent == 0 && dropped == 0 && mark.ArchiveTrades > 0)
                {
                    text.Append(CultureInfo.InvariantCulture, $"сверено с архивом: все {N(mark.ArchiveTrades)} сделок есть");
                    if (filledCount > 0) text.Append(CultureInfo.InvariantCulture, $", из них дозаполнено из архива {N(filledCount)}");
                    return Result(DayState.Full, text.ToString(), 0, filledCount > 0, spans: spans);
                }

                text.Append("сверено с архивом: ");
                if (mark.ArchiveTrades == 0) text.Append("в архиве нет сделок");
                if (absent > 0) text.Append(CultureInfo.InvariantCulture, $"нет {N(absent)} из {N(mark.ArchiveTrades)} сделок");
                if (mark.Unexplained > 0) text.Append(CultureInfo.InvariantCulture, $" (необъяснено {N(mark.Unexplained)}, отрезков {N(mark.UnexplainedRanges)})");
                if (dropped > 0)
                {
                    if (absent > 0 || mark.ArchiveTrades == 0) text.Append("; ");
                    text.Append(CultureInfo.InvariantCulture, $"{N(dropped)} сделок архива не хранятся");
                    if (mark.FinerPrice > 0) text.Append(CultureInfo.InvariantCulture, $" ({N(mark.FinerPrice)} — цена мельче шага цены, TD35)");
                }

                if (filledCount > 0) text.Append(CultureInfo.InvariantCulture, $"; дозаполнено {N(filledCount)}");
                return Result(DayState.Partial, text.ToString(), missingUs, filledCount > 0, spans: spans);
            }

            var why = stale ? "файл дописан после сверки, сверка повторится" : live ? "день идёт" : "ещё не сверено с архивом";
            if (recorded is null) return Result(DayState.Partial, $"нашей записи нет; {why}", missingUs, fill is not null, true, spans);
            if (holesUnknown) return Result(DayState.Partial, $"{why}; дыры в данных ещё не посчитаны (идёт проверка каталога)", missingUs, fill is not null, true, spans);
            return missingUs == 0
                ? Result(DayState.Full, $"{why}; по нашим данным пропусков нет", 0, fill is not null, true, spans)
                : Result(DayState.Partial, $"{why}; {Reasons(merged, missingUs)}", missingUs, fill is not null, true, spans);
        }

        if (holesUnknown) return Result(DayState.Partial, "дыры в данных ещё не посчитаны (идёт проверка каталога)", missingUs, unverified: true, spans: spans);
        if (missingUs == 0) return Result(DayState.Full, live ? "день идёт; пропусков нет до последней проверки каталога" : "пропусков нет", 0, spans: spans);
        var subject = stream == DataKind.Book ? "книга неизвестна" : "нет данных";
        return Result(DayState.Partial, $"{subject} {Reasons(merged, missingUs)}", missingUs, spans: spans);
    }

    /// <summary>
    /// Отметки качества потока за день, обрезанные по дню. Закрытая отметка — её интервал. Отметка без конца длится до
    /// следующей отметки того же потока или до следующих данных (по дырам файла), иначе до конца дня; если данные идут
    /// сразу, она всё равно делает день неполным (пропуск неизвестной длины — минимальный отрезок). «Синхронизация» —
    /// пропуск только у стакана и только закрытая (подключение потока — не пропуск). Отметка «восстановлено» (сделки
    /// догружены, поток снова идёт без потерь) — не пропуск, кроме пропуска и обрыва стакана: книга между ними и новым
    /// снимком была неизвестна. Обрыв ликвидаций начинается, когда его заметили: тишина до него — не пропуск.
    /// </summary>
    private static IEnumerable<DaySpan> MarksOf(Facts facts, DataKind stream, string variant, long start, long end, CatalogFile recorded, IReadOnlyList<DataHole> holes)
    {
        var marks = facts.Marks.Where(m => StreamKey.TryParse(m.Stream, out var key) && Matches(key, stream, variant)).OrderBy(m => m.FromUs).ToList();
        var starts = marks.GroupBy(m => m.Stream, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Select(m => m.FromUs).Distinct().Order().ToArray(), StringComparer.Ordinal);
        var tolerance = stream == DataKind.Book ? DataHoles.BookToleranceUs : DataHoles.TradeToleranceUs;
        foreach (var m in marks)
        {
            if (m.FromUs >= end || (m.ToUs is { } t && t <= start)) continue;
            if (m.State is StreamState.Normal) continue;
            if (m.State is StreamState.Syncing && (stream != DataKind.Book || m.ToUs is null)) continue;
            if (m.Recovered == true && !(stream == DataKind.Book && m.State is StreamState.Gap or StreamState.Disconnected)) continue;
            var from = m.FromUs;
            // Обрыв ликвидаций (открытый, не простой записи — у того начало точное) — с момента, когда его заметили.
            if (stream == DataKind.Events && m.State == StreamState.Disconnected && m.ToUs is null && m.AtUs is { } at && at > from
                && m.Stream.Contains("/liquidation/", StringComparison.Ordinal) && !m.Reason.StartsWith(DowntimePrefix, StringComparison.Ordinal)) from = at;
            long to;
            if (m.ToUs is { } closed)
            {
                to = closed;
            }
            else
            {
                var later = starts[m.Stream];
                var index = Array.BinarySearch(later, m.FromUs);
                index = index < 0 ? ~index : index + 1;
                long? next = index < later.Length ? later[index] : null;
                var data = stream == DataKind.Events ? null : NextData(m.FromUs, recorded, holes, tolerance);
                to = Math.Min(next ?? long.MaxValue, data ?? long.MaxValue);
                if (to == long.MaxValue) to = end;
                if (to <= from && from >= start) to = from + 1; // пропуск неизвестной длины: день всё равно не полный
            }

            if (Clip(new DaySpan(from, to, SpanKind.Missing, Reason(m)), start, end) is { } span) yield return span;
        }
    }

    /// <summary>
    /// Первые данные файла после отметки в <paramref name="timeUs"/>: до начала файла — его начало; в дыре или чуть раньше
    /// неё (до <paramref name="toleranceUs"/>: время отметки — часы ПК, время данных — биржи) — конец дыры; у конца
    /// данных — нет (до конца дня); посреди данных — сразу (поток восстановился быстрее допуска).
    /// </summary>
    private static long? NextData(long timeUs, CatalogFile file, IReadOnlyList<DataHole> holes, long toleranceUs)
    {
        if (file.FirstTimeUs is not { } first || file.LastTimeUs is not { } last) return null;
        if (timeUs < first) return first;
        foreach (var hole in holes)
        {
            if (hole.FromUs - toleranceUs <= timeUs && timeUs < hole.ToUs) return hole.ToUs;
        }

        return timeUs >= last - toleranceUs ? null : timeUs;
    }

    private static string Reason(CatalogGap mark)
    {
        var what = mark.State switch
        {
            StreamState.Gap => "пропуск",
            StreamState.Disconnected => "обрыв",
            StreamState.Stale => "поток молчал",
            StreamState.Unverified => "не проверено",
            StreamState.Syncing => "пересинхронизация",
            _ => mark.State.ToString(),
        };
        return mark.Reason.StartsWith(DowntimePrefix, StringComparison.Ordinal) ? mark.Reason : $"{what}: {mark.Reason}";
    }

    /// <summary>Отрезки без дыр между <paramref name="first"/> и <paramref name="last"/>.</summary>
    private static IEnumerable<DaySpan> Cover(long first, long last, IReadOnlyList<DataHole> holes, SpanKind kind)
    {
        var from = first;
        foreach (var hole in holes.OrderBy(h => h.FromUs))
        {
            if (hole.FromUs > from) yield return new DaySpan(from, hole.FromUs, kind, null);
            from = Math.Max(from, hole.ToUs);
        }

        if (last >= from) yield return new DaySpan(from, last, kind, null);
    }

    private static DaySpan? Clip(DaySpan span, long start, long end)
    {
        var from = Math.Max(span.FromUs, start);
        var to = Math.Min(span.ToUs, end);
        return to > from || (span.Kind != SpanKind.Missing && to == from && from >= start && from <= end) ? span with { FromUs = from, ToUs = to } : null;
    }

    /// <summary>Причин у одного отрезка — не больше стольких, дальше «…».</summary>
    private const int MaxReasons = 3;

    /// <summary>
    /// Объединение пропусков: пересекающиеся склеиваются, причина — первая по времени (при одинаковом начале — первая в
    /// списке), другие причины дописываются (до <see cref="MaxReasons"/>).
    /// </summary>
    internal static List<DaySpan> Merge(IEnumerable<DaySpan> spans, long start, long end)
    {
        var result = new List<DaySpan>();
        var counts = new List<int>();
        foreach (var span in spans.Select(s => Clip(s, start, end)).OfType<DaySpan>().Where(s => s.ToUs > s.FromUs).OrderBy(s => s.FromUs).ThenByDescending(s => s.ToUs))
        {
            if (result.Count > 0 && span.FromUs <= result[^1].ToUs)
            {
                var last = result[^1];
                var reason = last.Reason;
                if (span.Reason is { } r && reason is not null && !reason.Contains(r, StringComparison.Ordinal))
                {
                    if (counts[^1] < MaxReasons) reason += "; " + r;
                    else if (!reason.EndsWith('…')) reason += "; …";
                    counts[^1]++;
                }

                result[^1] = last with { ToUs = Math.Max(last.ToUs, span.ToUs), Reason = reason ?? span.Reason };
            }
            else
            {
                result.Add(span);
                counts.Add(1);
            }
        }

        return result;
    }

    /// <summary>«3 мин 20 с: запись не работала (2 мин), обрыв: … (1 мин 20 с)» — три самых длинных причины.</summary>
    private static string Reasons(List<DaySpan> merged, long totalUs)
    {
        var parts = merged.OrderByDescending(s => s.ToUs - s.FromUs).Take(3).Select(s => $"{Time(s.FromUs)}–{EndTime(s.ToUs)} {s.Reason}").ToList();
        var more = merged.Count > 3 ? $" и ещё отрезков: {merged.Count - 3}" : string.Empty;
        return $"{Duration(totalUs)} за день: {string.Join("; ", parts)}{more}";
    }

    private static bool Matches(CatalogFile file, DataKind stream, string variant) => stream switch
    {
        DataKind.Trades => file.Kind == CatalogKind.Trades && file.Variant == variant,
        DataKind.Book => file.Kind == CatalogKind.Book && file.Variant == variant,
        DataKind.Events => file.Kind == CatalogKind.Events,
        _ => file.Kind == CatalogKind.Journal,
    };

    private static bool Matches(string path, DataKind stream, string variant)
    {
        if (!MarketCatalog.TryClassify(path, out var kind, out _, out _)) return false;
        var name = path[(path.LastIndexOf('/') + 1)..];
        return stream switch
        {
            DataKind.Book => kind == CatalogKind.Book && name == $"book-{variant}.qbb",
            DataKind.Trades => kind == CatalogKind.Trades && name == $"trade-{variant}.qbt",
            DataKind.Events => kind == CatalogKind.Events,
            _ => kind == CatalogKind.Journal,
        };
    }

    /// <summary>Поток отметки → строка: <c>trade</c> — сделки (все варианты), <c>book</c> — стакан своего варианта, прочее — события.</summary>
    private static bool Matches(StreamKey key, DataKind stream, string variant) => stream switch
    {
        DataKind.Trades => key.Kind == "trade",
        DataKind.Book => key.Kind == "book" && key.Variant == variant,
        DataKind.Events => key.Kind is not ("trade" or "book"),
        _ => false,
    };

    private static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static string N(long value) => value.ToString("N0", Russian);

    private static string Gigabytes(long bytes) => (bytes / 1024d / 1024d / 1024d).ToString(bytes < 10L << 30 ? "0.00" : "0.0", Russian);

    private static string Local(DateTime utc) => utc.ToString("dd.MM HH:mm", CultureInfo.InvariantCulture);

    /// <summary>Время UTC «ЧЧ:мм:сс».</summary>
    public static string Time(long us) => DateTime.UnixEpoch.AddTicks(us * 10).ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>Конец отрезка: полночь — «24:00:00».</summary>
    public static string EndTime(long us) => us % DayUs == 0 ? "24:00:00" : Time(us);

    public static string Duration(long us)
    {
        if (us < 1_000_000) return "меньше 1 с";
        var t = TimeSpan.FromTicks(us * 10);
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours} ч {t.Minutes} мин";
        if (t.TotalMinutes >= 1) return $"{t.Minutes} мин {t.Seconds} с";
        return $"{t.Seconds} с";
    }
}
