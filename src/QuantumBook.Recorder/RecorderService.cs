using System.Globalization;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Pipeline;
using QuantumBook.Storage.Catalog;

namespace QuantumBook.Recorder;

/// <summary>Кто пишет: версия программы записи, её exe и процесс, время запуска.</summary>
public sealed record RecorderIdentity(string Version, int Run, string Exe, int ProcessId, long StartedUs);

/// <summary>Обработчик запросов окна (реализация — <see cref="RecorderService"/>; в тестах — заглушка).</summary>
public interface IRecorderHandler
{
    RecorderResponse Handle(RecorderRequest request);
}

/// <summary>
/// Ответы записи окну: снимок состояния, «Сохранить эталон», «Проверить полноту», «Обновить запись», «Остановить».
/// Долгие задачи идут в фоне по одной; их ход и итог видны в снимке (<see cref="RecorderSnapshot.Job"/>).
/// </summary>
public sealed class RecorderService : IRecorderHandler, IDisposable
{
    private readonly MarketHost _host;
    private readonly RecorderIdentity _identity;
    private readonly string _appDirectory;
    private readonly Func<(bool KeepAwake, bool StartWithWindows)> _settings;
    private readonly Action<string> _restart;
    private readonly Action _stop;
    private readonly object _jobLock = new();
    private readonly CancellationTokenSource _cancel = new();
    private string? _job;
    private bool _jobRunning;

    /// <param name="restart">Запускает новую версию в роли записи (она ждёт выхода этой) и завершает эту.</param>
    /// <param name="stop">Останавливает запись и завершает процесс.</param>
    public RecorderService(MarketHost host, RecorderIdentity identity, string appDirectory, Func<(bool KeepAwake, bool StartWithWindows)> settings, Action<string> restart, Action stop)
    {
        _host = host;
        _identity = identity;
        _appDirectory = Path.GetFullPath(appDirectory);
        _settings = settings;
        _restart = restart;
        _stop = stop;
    }

    public RecorderResponse Handle(RecorderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Op switch
        {
            RecorderOp.Snapshot => new RecorderResponse { Ok = true, Snapshot = Snapshot() },
            RecorderOp.SaveFixtures => StartJob("Сохраняю эталоны за последние 30 секунд…", SaveFixturesAsync),
            RecorderOp.CheckCompleteness => CheckCompleteness(request.Day),
            RecorderOp.Restart => Restart(request.Exe),
            RecorderOp.Stop => Stop(),
            RecorderOp.CheckStorage => StartJob("Проверяю хранилище полностью…", CheckStorageAsync),
            RecorderOp.Calendar => Calendar(request.From, request.To),
            RecorderOp.Day => Day(request.Instrument, request.Day),
            RecorderOp.SetBudget => SetBudget(request.BudgetGb, request.ConfirmedCheckedUtc),
            RecorderOp.BudgetPreview => BudgetPreview(request.BudgetGb),
            _ => RecorderResponse.Fail($"неизвестный запрос {request.Op}"),
        };
    }

    private const string CatalogNotReady = "каталог хранилища ещё не проверен (первая проверка — через 2 минуты после запуска записи) или собирается заново";

    /// <summary>Самый длинный календарь за один запрос (окно просит месяц).</summary>
    public const int MaxCalendarDays = 62;

    private RecorderResponse Calendar(string? fromText, string? toText)
    {
        if (!TryDay(fromText, out var from) || !TryDay(toText, out var to) || to < from || to.DayNumber - from.DayNumber >= MaxCalendarDays)
        {
            return RecorderResponse.Fail($"нужны дни from ≤ to в виде yyyy-MM-dd, не больше {MaxCalendarDays} дней");
        }

        try
        {
            return _host.Calendar(from, to) is { } calendar
                ? new RecorderResponse { Ok = true, Calendar = calendar.View, Removals = calendar.Removals }
                : RecorderResponse.Fail(CatalogNotReady);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            return RecorderResponse.Fail("каталог не прочитан: " + exception.Message);
        }
    }

    private RecorderResponse Day(string? instrumentText, string? dayText)
    {
        if (!TryDay(dayText, out var day)) return RecorderResponse.Fail("нужен день в виде yyyy-MM-dd");
        if (!MarketData.Instruments.InstrumentId.TryParse(instrumentText, out var instrument) || !MarketHost.Instruments.Contains(instrument))
        {
            return RecorderResponse.Fail("неизвестный инструмент: " + instrumentText);
        }

        try
        {
            return _host.Day(instrument, day) is { } view
                ? new RecorderResponse { Ok = true, DayView = view.View, Report = view.Report }
                : RecorderResponse.Fail(CatalogNotReady);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            return RecorderResponse.Fail("каталог не прочитан: " + exception.Message);
        }
    }

    /// <summary>Пределы бюджета — как при первом запуске.</summary>
    public const int MinBudgetGb = Core.Profile.AppSettings.MinDiskBudgetGb;
    public const int MaxBudgetGb = Core.Profile.AppSettings.MaxDiskBudgetGb;

    /// <summary>
    /// Новый бюджет диска сразу (TD32). Настройку сохраняет окно. Удаляется только то, что окно показало и ADK
    /// подтвердил (<paramref name="confirmedCheckedUtc"/>, <see cref="MarketHost.SetBudget"/>). Если можно — сразу
    /// проверка каталога: она и применит бюджет; идёт другая задача — бюджет применится обычной проверкой (не позже
    /// чем через 10 минут).
    /// </summary>
    private RecorderResponse SetBudget(int? gb, DateTime? confirmedCheckedUtc)
    {
        if (gb is not { } value || value < MinBudgetGb || value > MaxBudgetGb) return RecorderResponse.Fail($"бюджет диска — целое число от {MinBudgetGb} до {MaxBudgetGb} ГБ");
        if (_host.SetBudget(value, confirmedCheckedUtc) is { } refused) return RecorderResponse.Fail(refused);
        var started = StartJob($"Бюджет диска {value} ГБ: проверяю каталог…", async (progress, cancel) =>
        {
            var result = await _host.RefreshCatalogAsync(full: false, new Progress<string>(m => progress.Report($"Бюджет диска {value} ГБ: {m}")), cancel).ConfigureAwait(false);
            return $"Бюджет диска {value} ГБ применён. " + StorageText.Result(result);
        });
        return new RecorderResponse
        {
            Ok = true,
            JobStarted = started.Ok,
            Message = started.Ok ? $"бюджет диска {value} ГБ" : $"бюджет диска {value} ГБ; идёт другая задача — применится при следующей проверке каталога (обычно в пределах 10 минут), удалится только показанное",
        };
    }

    /// <summary>Что удалится с новым бюджетом: окно показывает это и спрашивает подтверждение до <see cref="RecorderOp.SetBudget"/>.</summary>
    private RecorderResponse BudgetPreview(int? gb)
    {
        if (gb is not { } value || value < MinBudgetGb || value > MaxBudgetGb) return RecorderResponse.Fail($"бюджет диска — целое число от {MinBudgetGb} до {MaxBudgetGb} ГБ");
        return _host.PreviewBudget(value) is { } preview
            ? new RecorderResponse { Ok = true, Preview = preview }
            : RecorderResponse.Fail("бюджет ещё не проверялся (первая проверка каталога — через 2 минуты после запуска записи)");
    }

    private static bool TryDay(string? text, out DateOnly day)
        => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    public RecorderSnapshot Snapshot()
    {
        var (keepAwake, startWithWindows) = _settings();
        string? job;
        bool running;
        lock (_jobLock)
        {
            job = _job;
            running = _jobRunning;
        }

        return SnapshotBuilder.Build(_host, _identity, keepAwake, startWithWindows, job, running);
    }

    /// <summary>Можно ли запустить этот файл как новую версию записи: только <c>QuantumBook.exe</c> внутри папки <c>app</c>.</summary>
    public static string? ValidateExe(string? exe, string appDirectory)
    {
        if (string.IsNullOrWhiteSpace(exe) || !Path.IsPathFullyQualified(exe)) return "нужен полный путь к QuantumBook.exe";
        var full = Path.GetFullPath(exe);
        var app = Path.GetFullPath(appDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(app, StringComparison.OrdinalIgnoreCase)) return "новая версия должна лежать в папке программы " + app;
        if (!string.Equals(Path.GetFileName(full), "QuantumBook.exe", StringComparison.OrdinalIgnoreCase)) return "запустить можно только QuantumBook.exe";
        if (!File.Exists(full)) return "файл не найден: " + full;
        return null;
    }

    private RecorderResponse Restart(string? exe)
    {
        var problem = ValidateExe(exe, _appDirectory);
        if (problem is not null) return RecorderResponse.Fail(problem);
        _restart(Path.GetFullPath(exe!));
        return new RecorderResponse { Ok = true, Message = "запись перезапускается на новой версии" };
    }

    private RecorderResponse Stop()
    {
        _stop();
        return new RecorderResponse { Ok = true, Message = "запись останавливается" };
    }

    private RecorderResponse CheckCompleteness(string? dayText)
    {
        if (!DateOnly.TryParseExact(dayText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            return RecorderResponse.Fail("нужен день в виде yyyy-MM-dd");
        }

        return StartJob($"Проверяю полноту за {day:yyyy-MM-dd} (UTC)…", (progress, cancel) => CheckCompletenessAsync(day, progress, cancel));
    }

    private RecorderResponse StartJob(string title, Func<IProgress<string>, CancellationToken, Task<string>> work)
    {
        lock (_jobLock)
        {
            if (_jobRunning) return RecorderResponse.Fail("уже идёт другая задача: " + _job);
            _jobRunning = true;
            _job = title;
        }

        var progress = new Progress<string>(message =>
        {
            lock (_jobLock)
            {
                if (_jobRunning) _job = message;
            }
        });
        _ = Task.Run(async () =>
        {
            string result;
            try
            {
                result = await work(progress, _cancel.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                result = "задача прервана: запись останавливается";
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Любой сбой — итог задачи в окне; иначе задача навсегда осталась бы «идёт» и кнопки не ожили бы.
                result = "задача не удалась: " + exception.Message;
            }

            lock (_jobLock)
            {
                _job = result;
                _jobRunning = false;
            }
        });
        return new RecorderResponse { Ok = true, Message = title };
    }

    private async Task<string> SaveFixturesAsync(IProgress<string> progress, CancellationToken cancel)
    {
        var (directory, files) = await _host.SaveFixturesAsync().ConfigureAwait(false);
        var saved = files.Where(f => f.Frames > 0).ToList();
        var lines = files.Select(f => f.Frames > 0
            ? $"{f.Name}: {RecorderText.Number(f.Frames)} кадров, {RecorderText.Number(f.InputBytes / 1024)} КБ" + (f.Truncated ? " (обрезано до 1 МБ)" : string.Empty)
            : $"{f.Name}: {f.Problem}");
        return saved.Count == 0
            ? "Эталоны не сохранены: " + string.Join("; ", lines)
            : $"Эталоны сохранены в {directory}\n" + string.Join("\n", lines);
    }

    private async Task<string> CheckCompletenessAsync(DateOnly day, IProgress<string> progress, CancellationToken cancel)
    {
        var dayProgress = new Progress<string>(message => progress.Report($"Полнота за {day:yyyy-MM-dd}: {message}"));
        var results = await _host.CheckCompletenessAsync(day, dayProgress).ConfigureAwait(false);
        var lines = results.Select(r => r.Pass?.Days.FirstOrDefault(d => d.Day == day) switch
        {
            _ when r.Pass is null => $"{r.Venue.Name}: {r.Problem}",
            { Mark: { } mark } => $"{r.Venue.Name}: {ArchiveBackfill.Describe(mark)}",
            { } waiting => $"{r.Venue.Name}: {waiting.Text}",
            null => $"{r.Venue.Name}: " + (r.Pass.Stopped ?? "нечего сверять (нет записи за этот день)"),
        });
        var summary = ArchiveBackfill.SummaryPath(Path.Combine(_host.LogsDirectory, "reports"), day);
        var text = string.Join("\n", lines) + (File.Exists(summary) ? "\nОтчёт: " + summary : string.Empty);

        // Итог сверки попадает в календарь окна «Данные» через каталог: проверить его сразу, а не через 10 минут.
        try
        {
            progress.Report($"Полнота за {day:yyyy-MM-dd}: обновляю каталог для окна «Данные»…");
            await _host.RefreshCatalogAsync(full: false, progress: null, cancel).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            text += "\nКаталог не обновлён (окно «Данные» покажет итог после следующей проверки): " + exception.Message;
        }

        return text;
    }

    private async Task<string> CheckStorageAsync(IProgress<string> progress, CancellationToken cancel)
    {
        var result = await _host.RefreshCatalogAsync(full: true, new Progress<string>(m => progress.Report("Проверка хранилища: " + m)), cancel).ConfigureAwait(false);
        return StorageText.Report(result, _host.Storage.Recovered);
    }

    public void Dispose()
    {
        _cancel.Cancel();
        _cancel.Dispose();
    }
}

/// <summary>Числа в русском формате для итогов задач.</summary>
public static class RecorderText
{
    public static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    public static string Number(long value) => value.ToString("N0", Russian);

    public static string Percent(double value) => value.ToString("0.000", Russian);
}

/// <summary>Итоги проверок каталога хранилища.</summary>
public static class StorageText
{
    private const int ShownProblems = 10;

    public static string Gigabytes(long bytes) => (bytes / 1024d / 1024d / 1024d).ToString(bytes < 10L * 1024 * 1024 * 1024 ? "0.0" : "0", RecorderText.Russian);

    public static string Took(TimeSpan took) => took.TotalMinutes >= 1
        ? $"{(int)took.TotalMinutes} мин {took.Seconds} с"
        : $"{Math.Max(1, (int)Math.Round(took.TotalSeconds))} с";

    /// <summary>Строка для «Диагностики»: чем кончилась последняя проверка.</summary>
    public static string Result(CatalogRefresh result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return (result.Full ? "полная проверка" : "проверка")
               + $": файлов рынка {RecorderText.Number(result.Files)}, прочитано {RecorderText.Number(result.Scanned)}, SHA-256 {RecorderText.Number(result.Hashed)}"
               + (result.Removed > 0 ? $", ушло из каталога {RecorderText.Number(result.Removed)}" : string.Empty)
               + $", за {Took(result.Took)}"
               + (result.Problems.Count > 0 ? $" · ПРОБЛЕМ {result.Problems.Count}: {result.Problems[0]}" + (result.Problems.Count > 1 ? " …" : string.Empty) : " · проблем нет");
    }

    /// <summary>Строки бюджета диска для «Диагностики» (план 4А.7).</summary>
    public static string Budget(BudgetSnapshot budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        var percent = DiskBudget.Percent(budget.UsedBytes, budget.BudgetBytes);
        var lines = new List<string>
        {
            $"Бюджет: {Gigabytes(budget.UsedBytes)} из {Gigabytes(budget.BudgetBytes)} ГБ ({percent} %)"
            + (budget.FreeBytes is { } free ? $" · свободно на диске {Gigabytes(free)} ГБ" : " · свободное место на диске неизвестно"),
        };
        if (budget.Exceeded)
        {
            lines.Add($"БЮДЖЕТ ПРЕВЫШЕН: по правилам место до {DiskBudget.TargetPercent} % не освободить (сделки, свечи и последние дни под защитой) — увеличьте бюджет или освободите место");
        }
        else if (budget.Level == BudgetLevel.Critical)
        {
            lines.Add($"Занято ≥ {DiskBudget.ActPercent} %: удаляется самое старое из разрешённого до {DiskBudget.TargetPercent} %");
        }
        else if (budget.Level == BudgetLevel.Warning)
        {
            lines.Add($"Занято ≥ {DiskBudget.WarnPercent} %: при {DiskBudget.ActPercent} % начнётся удаление самого старого (временные → сырой журнал → стакан)");
        }

        if (budget.LowDisk) lines.Add($"МАЛО МЕСТА НА ДИСКЕ: свободно меньше {Gigabytes(DiskBudget.LowDiskBytes)} ГБ — сверх правил бюджета ничего не удаляется");
        lines.Add(budget.Next.Count > 0
            ? "Первым при нехватке места уйдёт: " + string.Join(", ", budget.Next.Select(n => $"{n.What} ({Gigabytes(n.Bytes)} ГБ)"))
            : "При нехватке места удалять пока нечего: всё под защитой правил");
        if (budget.Recent.Count > 0)
        {
            lines.Add("Удалено по бюджету: " + string.Join(", ", budget.Recent.Select(r =>
                r.What + (r.AtUtc is { } at ? $" {at.ToLocalTime():dd.MM HH:mm}" : string.Empty) + (r.Error is { } error ? $" — НЕ УДАЛЁН: {error}" : string.Empty))));
        }

        if (budget.Error is { } note) lines.Add("Бюджет: " + note);
        return string.Join("\n", lines);
    }

    /// <summary>Итог «Проверить хранилище» для окна задач.</summary>
    public static string Report(CatalogRefresh result, string? recovered)
    {
        ArgumentNullException.ThrowIfNull(result);
        var s = result.Summary;
        var days = s.FirstDay is { } first && s.LastDay is { } last
            ? $", дней {RecorderText.Number(s.Days)} ({first:dd.MM.yyyy}–{last:dd.MM.yyyy})"
            : ", дней с данными пока нет";
        var lines = new List<string>
        {
            $"Хранилище проверено полностью за {Took(result.Took)}: файлов рынка {RecorderText.Number(result.Files)}{days}, папка данных {Gigabytes(s.TotalBytes)} ГБ; SHA-256 посчитан у {RecorderText.Number(result.Hashed)} файлов закрытых дней.",
            $"Пропусков в отметках качества: {RecorderText.Number(s.Gaps)}.",
        };
        if (recovered is not null) lines.Add("Каталог: " + recovered + ".");
        if (result.Problems.Count == 0)
        {
            lines.Add("Проблем нет.");
        }
        else
        {
            lines.Add($"ПРОБЛЕМЫ ({result.Problems.Count}):");
            lines.AddRange(result.Problems.Take(ShownProblems));
            if (result.Problems.Count > ShownProblems) lines.Add($"… и ещё {result.Problems.Count - ShownProblems}");
        }

        return string.Join("\n", lines);
    }
}

/// <summary>Снимок состояния записи из <see cref="MarketHost"/> (только чтение готовых кадров актора).</summary>
public static class SnapshotBuilder
{
    public const int TapeRows = 60;

    public static RecorderSnapshot Build(MarketHost host, RecorderIdentity identity, bool keepAwake, bool startWithWindows, string? job, bool jobRunning)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(identity);
        return new RecorderSnapshot
        {
            Version = identity.Version,
            Run = identity.Run,
            Exe = identity.Exe,
            ProcessId = identity.ProcessId,
            StartedUs = identity.StartedUs,
            NowUs = host.NowUs,
            KeepAwake = keepAwake,
            StartWithWindows = startWithWindows,
            DataRoot = host.DataRoot,
            LogsDirectory = host.LogsDirectory,
            QualityWritten = host.Quality.Written,
            QualityLost = host.Quality.Lost,
            Job = job,
            JobRunning = jobRunning,
            Venues = [.. host.Venues.Select(Venue)],
            Storage = host.Storage,
        };
    }

    private static VenueSnapshot Venue(MarketVenue venue)
    {
        SessionSnapshot? session = null;
        if (venue.Session is { } s)
        {
            var status = s.Status;
            var spec = s.Spec;
            session = new SessionSnapshot(
                s.SpecSource,
                spec.SpecVersion,
                spec.PriceDecimals,
                spec.QtyDecimals,
                [.. status.Connections],
                status.RestRequests,
                status.LimitedUntilUs,
                status.RestIssue,
                status.ClockOffsetMs,
                status.RoundTripMs,
                s.Runner.QueueLength,
                s.Runner.Overflows,
                s.Latest is { } frame ? Frame(frame) : null);
        }

        return new VenueSnapshot(venue.Name, venue.Id.ToString(), venue.Id.Symbol, venue.Startup, venue.Journal.Status, session, venue.Store.Status, venue.Rebuild, venue.Completeness, venue.Queue);
    }

    private static FrameSnapshot Frame(InstrumentFrame frame) => new(
        frame.Version,
        frame.NowUs,
        frame.QueueLagMs,
        frame.ProcessingErrors,
        frame.LastProcessingError,
        [.. frame.Streams.Select(Stream)],
        [.. frame.Tape.Take(TapeRows).Select(t => new TapeTrade(t.Meta.EventTimeUs, t.Price, t.Qty, t.Aggressor, (t.Meta.Flags & EventFlags.Backfill) != 0))]);

    private static StreamSnapshot Stream(StreamHealth s) => new(
        s.Stream.Kind,
        s.Stream.Variant,
        s.Role,
        s.State,
        s.Connected,
        s.Reason,
        s.Frames,
        s.Events,
        s.FramesPerSecond,
        s.LatencyP50Ms,
        s.LatencyP99Ms,
        s.Gaps,
        s.GapSeconds,
        s.Resyncs,
        s.Duplicates,
        s.Late,
        s.ParseErrors,
        s.Backfilled,
        s.LastEventTimeUs);
}
