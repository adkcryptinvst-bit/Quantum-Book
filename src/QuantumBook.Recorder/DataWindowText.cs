using System.Globalization;
using System.Text;
using QuantumBook.MarketData.Instruments;
using QuantumBook.Storage.Catalog;

namespace QuantumBook.Recorder;

/// <summary>Вид отрезка полосы суток в окне «Данные».</summary>
public enum StripKind
{
    /// <summary>Наша запись.</summary>
    Recorded = 1,

    /// <summary>Нет данных, а должны быть (пропуск с причиной).</summary>
    Missing,

    /// <summary>Дозаполнено из архива биржи.</summary>
    Filled,

    /// <summary>Сегодня: время, которое каталог ещё не видел или которое ещё не наступило.</summary>
    Ahead,

    /// <summary>Данные есть, но дыры в них ещё не посчитаны: ни запись, ни пропуск.</summary>
    Unknown,
}

/// <summary>Отрезок полосы суток: доли дня от 0 до 1.</summary>
public sealed record StripPart(double From, double To, StripKind Kind);

/// <summary>
/// Подписи окна «Данные» (план 4А.9, утверждён ADK 2026-12-10): знак и подсказка клетки календаря, полоса суток,
/// отрезки, файлы и итог сверки дня, подтверждение нового бюджета, удаления. Только текст и доли: окно рисует, запись
/// считает (ADR-0010, ADR-0014). Время дней — UTC, время событий программы (удалено, сверено) — местное.
/// </summary>
public static class DataWindowText
{
    private static readonly CultureInfo Ru = RecorderText.Russian;

    private const long DayUs = 86_400_000_000;

    private static readonly string[] Months =
    [
        "январь", "февраль", "март", "апрель", "май", "июнь", "июль", "август", "сентябрь", "октябрь", "ноябрь", "декабрь",
    ];

    /// <summary>Первый и последний день месяца, в котором лежит <paramref name="day"/>.</summary>
    public static (DateOnly From, DateOnly To) Month(DateOnly day)
    {
        var from = new DateOnly(day.Year, day.Month, 1);
        return (from, from.AddMonths(1).AddDays(-1));
    }

    /// <summary>«Декабрь 2026».</summary>
    public static string MonthTitle(DateOnly day)
    {
        var name = Months[day.Month - 1];
        return char.ToUpper(name[0], Ru) + name[1..] + " " + day.Year.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary><c>binance:linear_perp:BTCUSDT</c> → «Binance BTCUSDT».</summary>
    public static string Instrument(string id)
    {
        if (!InstrumentId.TryParse(id, out var parsed)) return id;
        var venue = parsed.Venue switch
        {
            Venue.Binance => "Binance",
            Venue.Bybit => "Bybit",
            _ => parsed.Venue.ToString(),
        };
        return $"{venue} {parsed.Symbol}";
    }

    /// <summary>«сделки agg», «стакан diff», «события», «сырой журнал».</summary>
    public static string Stream(DataKind stream, string variant)
    {
        var name = stream switch
        {
            DataKind.Trades => "сделки",
            DataKind.Book => "стакан",
            DataKind.Events => "события",
            DataKind.Journal => "сырой журнал",
            _ => stream.ToString(),
        };
        return string.IsNullOrEmpty(variant) ? name : name + " " + variant;
    }

    public static string State(DayState state) => state switch
    {
        DayState.Full => "полный",
        DayState.Partial => "с пропусками",
        DayState.Problem => "проблема",
        DayState.Removed => "удалён",
        _ => "нет данных",
    };

    /// <summary>Знак клетки: смысл не держится на одном цвете (✓ полный, ! с пропусками, × проблема, ⌫ удалён, пусто — нет данных).</summary>
    public static string Symbol(DayState state) => state switch
    {
        DayState.Full => "✓",
        DayState.Partial => "!",
        DayState.Problem => "×",
        DayState.Removed => "⌫",
        _ => string.Empty,
    };

    /// <summary>Пометки клетки: «А» — дозаполнено из архива, «?» — сделки ещё не сверены с архивом.</summary>
    public static string Marks(CalendarCell cell)
    {
        ArgumentNullException.ThrowIfNull(cell);
        return (cell.Filled ? "А" : string.Empty) + (cell.Unverified && cell.State != DayState.NoData ? "?" : string.Empty);
    }

    /// <summary>Подсказка клетки: что за поток и день, состояние, сколько времени нет, причины, объём, пометки.</summary>
    public static string Tip(string instrument, DataKind stream, string variant, CalendarCell cell)
    {
        ArgumentNullException.ThrowIfNull(cell);
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"{Instrument(instrument)} · {Stream(stream, variant)} · {cell.Day:dd.MM.yyyy} (UTC)");
        text.Append('\n').Append(Capital(State(cell.State)));
        if (cell.Live) text.Append(" · день идёт");
        if (cell.MissingUs > 0) text.Append(" · нет данных ").Append(DataCalendar.Duration(cell.MissingUs));
        if (cell.Bytes > 0) text.Append(" · ").Append(Size(cell.Bytes));
        if (cell.Text.Length > 0) text.Append('\n').Append(Capital(cell.Text));
        if (cell.Filled) text.Append("\nА — день дозаполнен из архива биржи");
        if (cell.Unverified && cell.State != DayState.NoData) text.Append("\n? — сделки ещё не сверены с архивом биржи");
        return text.ToString();
    }

    /// <summary>
    /// Полоса суток потока: запись, «не проверено», пропуски поверх записи, дозаполнение из архива поверх пропусков
    /// (время закрыто данными архива), у сегодняшнего дня — время, которого каталог ещё не видел (после
    /// <paramref name="checkedUtc"/> — последней проверки каталога). У сырого журнала — от первой до последней записи.
    /// </summary>
    public static IReadOnlyList<StripPart> Strip(DayLine line, DateTime utcNow, DateTime? checkedUtc = null)
    {
        ArgumentNullException.ThrowIfNull(line);
        var start = DataCalendar.DayStartUs(line.Cell.Day);
        double Fraction(long us) => Math.Clamp((us - start) / (double)DayUs, 0, 1);
        var parts = new List<StripPart>();
        // Порядок — порядок рисования: пропуск поверх записи (отметка посреди данных видна), дозаполнение — поверх пропуска.
        foreach (var kind in new[] { SpanKind.Recorded, SpanKind.Unknown, SpanKind.Missing, SpanKind.Filled })
        {
            foreach (var span in line.Spans.Where(s => s.Kind == kind).OrderBy(s => s.FromUs))
            {
                parts.Add(new StripPart(Fraction(span.FromUs), Fraction(span.ToUs), Kind(kind)));
            }
        }

        if (line.Cell.Live)
        {
            // Правее последнего отрезка и последней проверки каталога каталог ещё ничего не видел (или время не наступило).
            var seen = Math.Max(parts.Count == 0 ? 0 : parts.Max(p => p.To), checkedUtc is { } at ? Fraction((at - DateTime.UnixEpoch).Ticks / 10) : 0);
            if (seen < 1) parts.Insert(0, new StripPart(seen, 1, StripKind.Ahead));
        }

        return parts;
    }

    private static StripKind Kind(SpanKind kind) => kind switch
    {
        SpanKind.Recorded => StripKind.Recorded,
        SpanKind.Filled => StripKind.Filled,
        SpanKind.Unknown => StripKind.Unknown,
        _ => StripKind.Missing,
    };

    /// <summary>
    /// Отрезки дня по времени UTC: пропуски с причиной и дозаполнение из архива (между ними — наша запись). Не больше
    /// <paramref name="max"/> строк, дальше — сколько ещё.
    /// </summary>
    public static IReadOnlyList<string> Spans(DayLine line, int max = 100)
    {
        ArgumentNullException.ThrowIfNull(line);
        var journal = line.Stream == DataKind.Journal;
        var lines = new List<string>();
        if (journal && line.Spans.Where(s => s.Kind == SpanKind.Recorded).ToList() is { Count: > 0 } records)
        {
            lines.Add($"записи журнала {DataCalendar.Time(records.Min(s => s.FromUs))}–{DataCalendar.EndTime(records.Max(s => s.ToUs))} (дыры внутри сырого журнала не считаются)");
        }

        var shown = line.Spans.Where(s => s.Kind != SpanKind.Recorded).OrderBy(s => s.FromUs).ThenBy(s => s.ToUs).ToList();
        lines.AddRange(shown.Take(max).Select(s =>
            $"{DataCalendar.Time(s.FromUs)}–{DataCalendar.EndTime(s.ToUs)} · {DataCalendar.Duration(s.ToUs - s.FromUs)} · "
            + s.Kind switch
            {
                SpanKind.Filled => "дозаполнено из архива биржи",
                SpanKind.Unknown => "данные есть, дыры в них ещё не посчитаны (идёт проверка каталога)",
                _ => "пропуск: " + (s.Reason ?? "нет данных"),
            }));
        if (shown.Count > max) lines.Add($"… и ещё отрезков: {N(shown.Count - max)}");
        if (!journal && shown.Count == 0 && line.Spans.Count > 0)
        {
            // «Пропусков нет» — только у полного дня: у неполного причина не во времени (сверка, отметка без длины).
            lines.Add(line.Cell.State != DayState.Full
                ? "отрезков без данных по времени нет — причина неполноты в строке состояния выше"
                : line.Cell.Live
                    ? "пропусков нет до последней проверки каталога"
                    : "пропусков нет: весь день — наша запись");
        }

        return lines;
    }

    /// <summary>Файлы дня: путь, размер, записей, откуда, проблема.</summary>
    public static IReadOnlyList<string> Files(DayLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return [.. line.Files.Select(f =>
            $"{f.Path} · {Size(f.Bytes)}"
            + (f.Records > 0 ? $" · записей {N(f.Records)}" : string.Empty)
            + (f.Source == CatalogSource.Archive ? " · из архива биржи" : string.Empty)
            + (f.Missing ? " · ПРОПАЛ С ДИСКА" : string.Empty)
            + (f.Problem is { } problem ? " · ПРОБЛЕМА: " + problem : string.Empty))];
    }

    /// <summary>
    /// Итог сверки сделок дня с архивом биржи; сверки не было — пусто. Файл нашей записи с тех пор изменился
    /// (<paramref name="recordedBytes"/> не равен размеру при сверке) — итог помечен «УСТАРЕЛО».
    /// </summary>
    public static IReadOnlyList<string> Reconciliation(CompletenessMark? mark, long? recordedBytes = null)
    {
        if (mark is null) return [];
        var stale = recordedBytes is { } bytes && bytes != mark.RecordedBytes;
        var lines = new List<string>
        {
            (stale ? "УСТАРЕЛО: файл записи дописан после сверки, сверка повторится · " : string.Empty)
            + $"Архив биржи {mark.Archive}: сделок {N(mark.ArchiveTrades)} · сверено {Local(mark.AtUtc)}",
        };
        if (mark.Problem is { } problem)
        {
            lines.Add("ПРОБЛЕМА: " + problem);
            return lines;
        }

        var filled = mark.FilledBefore + mark.Filled;
        lines.Add($"Совпало с нашей записью: {N(mark.Matched)} ({Percent(mark.RecordedPercent)})"
                  + (mark.MatchedBackfill > 0 ? $", из них догружено при обрыве {N(mark.MatchedBackfill)}" : string.Empty));
        lines.Add($"Дозаполнено из архива: {N(filled)} · после дозаполнения {Percent(mark.FilledPercent)}");
        lines.Add(mark.Unexplained == 0
            ? "Необъяснённых пропусков нет"
            : $"НЕОБЪЯСНЁННЫХ пропусков: {N(mark.Unexplained)} (отрезков {N(mark.UnexplainedRanges)})");
        if (mark.Mismatched > 0) lines.Add($"РАСХОДЯТСЯ с архивом (цена, количество или сторона): {N(mark.Mismatched)}");
        if (mark.FinerPrice + mark.Rejected > 0)
        {
            lines.Add($"Не хранятся: {N(mark.FinerPrice + mark.Rejected)}"
                      + (mark.FinerPrice > 0 ? $" (цена мельче шага цены — {N(mark.FinerPrice)}, TD35)" : string.Empty)
                      + (mark.Rejected > 0 ? $" (отклонено при разборе — {N(mark.Rejected)})" : string.Empty));
        }

        if (mark.Extra > 0) lines.Add($"Есть у нас, нет в архиве: {N(mark.Extra)}");
        if (mark.Duplicates > 0) lines.Add($"Повторов в архиве: {N(mark.Duplicates)}");
        return lines;
    }

    /// <summary>Строка удаления из <c>removed.jsonl</c>: когда (местное время), что, сколько, почему.</summary>
    public static string Removed(RemovedFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return $"{Local(file.AtUtc)} · {CatalogCategory.Describe(file.Category)}"
               + (file.Day is { } day ? $" за {day:dd.MM.yyyy}" : string.Empty)
               + $" · {Size(file.Bytes)} · {(file.Reason == RemovalHistory.Age ? "по сроку хранения" : "по бюджету")} · {file.Path}";
    }

    /// <summary>
    /// Подтверждение нового бюджета: что и сколько удалится, останется ли превышен, почему отложится. Удалять нечего —
    /// <see langword="null"/> (подтверждение не нужно).
    /// </summary>
    public static string? Confirm(BudgetPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (preview.RemoveFiles == 0) return null;
        var gb = preview.BudgetBytes >> 30;
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"С бюджетом {gb}\u00A0ГБ занято будет {DiskBudget.Percent(preview.UsedBytes, preview.BudgetBytes)}\u00A0% (≥\u00A0{DiskBudget.ActPercent}\u00A0%): ");
        text.Append(CultureInfo.InvariantCulture, $"запись удалит самое старое из разрешённого, пока не станет ≤\u00A0{DiskBudget.TargetPercent}\u00A0% — файлов {N(preview.RemoveFiles)}, {Size(preview.RemoveBytes)}.");
        if (preview.Exceeded)
        {
            text.Append(CultureInfo.InvariantCulture, $" Даже после этого бюджет останется превышен: до {DiskBudget.TargetPercent}\u00A0% по правилам не освободить, строка «Данные» станет красной, а дозаполнение из архивов не качается, пока занято ≥\u00A0{DiskBudget.ActPercent}\u00A0%.");
        }

        text.Append(" Удалится только показанное ниже; дальше — обычные правила бюджета (с 95\u00A0% — самое старое).");
        text.Append(" Сделки, события, спецификации, каталог и история свечей не удаляются никогда.");
        if (preview.Note is { } note) text.Append(' ').Append(Capital(note)).Append('.');
        text.Append(preview.CheckedUtc is { } at ? $" Расчёт по проверке каталога {Local(at)}; запись перед удалением проверит всё ещё раз." : string.Empty);
        return text.ToString();
    }

    /// <summary>Файлы, которые удалит новый бюджет (поимённо — первые; дальше — сколько ещё).</summary>
    public static IReadOnlyList<string> ConfirmLines(BudgetPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var lines = preview.Remove.Select(r => $"{r.What} · {Size(r.Bytes)}").ToList();
        var rest = preview.RemoveFiles - preview.Remove.Count;
        if (rest > 0) lines.Add($"… и ещё файлов: {N(rest)} ({Size(preview.RemoveBytes - preview.Remove.Sum(r => r.Bytes))})");
        return lines;
    }

    /// <summary>Итог применения бюджета без удаления: занято и уровень.</summary>
    public static string Applied(BudgetPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var gb = preview.BudgetBytes >> 30;
        var percent = DiskBudget.Percent(preview.UsedBytes, preview.BudgetBytes);
        return $"Бюджет {gb} ГБ применён: занято {percent} %" + preview.Level switch
        {
            BudgetLevel.Warning => $" — жёлтое предупреждение, с {DiskBudget.ActPercent} % начнётся удаление самого старого",
            BudgetLevel.Critical when preview.Exceeded => $" — БЮДЖЕТ ПРЕВЫШЕН: удалять по правилам нечего, строка «Данные» красная, дозаполнение из архивов не качается, пока занято ≥ {DiskBudget.ActPercent} %",
            _ => string.Empty,
        } + ".";
    }

    /// <summary>«Занято 123 ГБ из 300 ГБ (41 %) · на диске свободно 512 ГБ».</summary>
    public static string Used(BudgetSnapshot budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        return $"Занято {StorageText.Gigabytes(budget.UsedBytes)} ГБ из {StorageText.Gigabytes(budget.BudgetBytes)} ГБ ({DiskBudget.Percent(budget.UsedBytes, budget.BudgetBytes)} %)"
               + (budget.FreeBytes is { } free ? $" · на диске свободно {StorageText.Gigabytes(free)} ГБ" : " · свободное место на диске неизвестно");
    }

    /// <summary>Что значит занятое сейчас: предупреждение, удаление, превышение, мало места на диске, ошибка или отложенное удаление.</summary>
    public static IReadOnlyList<string> Warnings(BudgetSnapshot budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        var lines = new List<string>();
        if (budget.Exceeded)
        {
            lines.Add($"БЮДЖЕТ ПРЕВЫШЕН: по правилам место до {DiskBudget.TargetPercent} % не освободить (сделки, свечи и последние дни под защитой) — увеличьте бюджет или освободите место; дозаполнение из архивов не качается");
        }
        else if (budget.Level == BudgetLevel.Critical)
        {
            lines.Add($"Занято ≥ {DiskBudget.ActPercent} %: удаляется самое старое из разрешённого до {DiskBudget.TargetPercent} %; пока так — дозаполнение из архивов не качается");
        }
        else if (budget.Level == BudgetLevel.Warning)
        {
            lines.Add($"Занято ≥ {DiskBudget.WarnPercent} %: при {DiskBudget.ActPercent} % начнётся удаление самого старого (временные → сырой журнал → стакан)");
        }

        if (budget.LowDisk) lines.Add($"МАЛО МЕСТА НА ДИСКЕ: свободно меньше {StorageText.Gigabytes(DiskBudget.LowDiskBytes)} ГБ — сверх правил бюджета ничего не удаляется");
        if (budget.Error is { } error) lines.Add(Capital(error));
        foreach (var kept in budget.Recent.Where(r => r.Error is not null)) lines.Add($"Не удалён: {kept.What} — {kept.Error}");
        return lines;
    }

    /// <summary>
    /// Путь отчёта полноты от записи — полный путь, если это отчёт <c>completeness-….md</c> прямо в
    /// <c>reports</c> папки журналов окна (<paramref name="logsDirectory"/>); иначе <see langword="null"/>: окно
    /// открывает файлы оболочкой Windows и чужой путь не откроет.
    /// </summary>
    public static string? ReportFile(string? path, string logsDirectory)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(logsDirectory)) return null;
        string full;
        string reports;
        try
        {
            full = Path.GetFullPath(path);
            reports = Path.GetFullPath(Path.Combine(logsDirectory, "reports")).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        var name = Path.GetFileName(full);
        return string.Equals(Path.GetDirectoryName(full), reports, StringComparison.OrdinalIgnoreCase)
               && name.StartsWith("completeness-", StringComparison.OrdinalIgnoreCase)
               && name.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
               && !name.Contains(':', StringComparison.Ordinal)
               && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            ? full
            : null;
    }

    /// <summary>Запись старой версии не знает команды окна «Данные» — нужна «Обновить запись».</summary>
    public static bool IsOldRecorder(string? error)
        => error is not null && (error.StartsWith("запрос не разобран", StringComparison.Ordinal) || error.StartsWith("неизвестный запрос", StringComparison.Ordinal));

    /// <summary>«812 КБ», «12,4 МБ», «1,23 ГБ».</summary>
    public static string Size(long bytes)
    {
        if (bytes < 1L << 20) return (bytes / 1024d).ToString("0", Ru) + " КБ";
        if (bytes < 1L << 30) return (bytes / 1024d / 1024d).ToString("0.0", Ru) + " МБ";
        return (bytes / 1024d / 1024d / 1024d).ToString(bytes < 100L << 30 ? "0.00" : "0.0", Ru) + " ГБ";
    }

    private static string Percent(double value) => value.ToString("0.000", Ru) + " %";

    private static string N(long value) => value.ToString("N0", Ru);

    private static string Local(DateTime utc) => utc.ToLocalTime().ToString("dd.MM HH:mm", CultureInfo.InvariantCulture);

    private static string Capital(string text) => text.Length == 0 ? text : char.ToUpper(text[0], Ru) + text[1..];
}
