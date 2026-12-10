using System.Diagnostics;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantumBook.App.Services;
using QuantumBook.Core.Profile;
using QuantumBook.Recorder;
using QuantumBook.Storage.Catalog;

namespace QuantumBook.App.ViewModels;

/// <summary>Заголовок столбца календаря: число месяца; у сегодняшнего дня — «идёт».</summary>
internal sealed record DayHeader(string Number, string Caption, bool IsToday);

/// <summary>Клетка календаря: знак и пометки, цвет по состоянию, подсказка, щелчок — день подробно.</summary>
internal sealed class CalendarCellViewModel : ObservableObject
{
    private bool _selected;

    public CalendarCellViewModel(string instrument, CalendarCell cell, string tip, bool future, Action<string, DateOnly> open)
    {
        Instrument = instrument;
        Day = cell.Day;
        Symbol = DataWindowText.Symbol(cell.State);
        Marks = DataWindowText.Marks(cell);
        Tip = tip;
        IsFull = cell.State == DayState.Full;
        IsPartial = cell.State == DayState.Partial;
        IsProblem = cell.State == DayState.Problem;
        IsRemoved = cell.State == DayState.Removed;
        IsLive = cell.Live;
        IsFuture = future;
        OpenCommand = new RelayCommand(() => open(instrument, cell.Day), () => !future);
    }

    public string Instrument { get; }
    public DateOnly Day { get; }
    public string Symbol { get; }
    public string Marks { get; }
    public string Tip { get; }
    public bool IsFull { get; }
    public bool IsPartial { get; }
    public bool IsProblem { get; }
    public bool IsRemoved { get; }
    public bool IsLive { get; }
    public bool IsFuture { get; }
    public RelayCommand OpenCommand { get; }

    public bool IsSelected
    {
        get => _selected;
        set => SetProperty(ref _selected, value);
    }
}

/// <summary>Строка календаря: поток инструмента; у первой строки инструмента — его название над ней.</summary>
internal sealed record CalendarRowViewModel(string Group, string Title, IReadOnlyList<CalendarCellViewModel> Cells)
{
    public bool HasGroup => Group.Length > 0;
}

/// <summary>Поток дня: состояние, полоса суток, отрезки, файлы, итог сверки.</summary>
internal sealed record DayStreamViewModel(
    string Title,
    string State,
    string Text,
    bool IsFull,
    bool IsPartial,
    bool IsProblem,
    bool IsRemoved,
    IReadOnlyList<StripPart> Strip,
    IReadOnlyList<string> Spans,
    IReadOnlyList<string> Files,
    IReadOnlyList<string> Reconciliation)
{
    public bool HasSpans => Spans.Count > 0;
    public bool HasFiles => Files.Count > 0;
    public bool HasReconciliation => Reconciliation.Count > 0;
}

/// <summary>Очередь загрузок архивов одной биржи.</summary>
internal sealed record QueueViewModel(string Title, string Running, string Pass, string Stopped, IReadOnlyList<string> Waiting, IReadOnlyList<string> Checked)
{
    public bool HasStopped => Stopped.Length > 0;
    public bool HasWaiting => Waiting.Count > 0;
}

/// <summary>
/// Окно «Данные» (план 4А.9, утверждён ADK 2026-12-10): диск и бюджет, календарь месяца по потокам, день подробно,
/// очередь загрузок архивов. Всё — от процесса записи (ADR-0014): снимок раз в секунду, календарь и день — запросами,
/// заново после каждой проверки каталога. Окно само файлы рынка и <c>market.db</c> не открывает.
/// </summary>
internal sealed class DataViewModel : ObservableObject, IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly RecorderLink _link;
    private readonly UpdateService _updates;
    private readonly Func<int, string?> _saveBudget;
    private readonly string _logs;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateOnly _month;
    private DateOnly _today;
    private DateTime? _catalogChecked;
    private bool _calendarLoading;
    private bool _calendarAgain;
    private bool _jobWasRunning;
    private (string Instrument, DateOnly Day)? _selected;
    private long _dayVersion;
    private (int Gb, DateTime? CheckedUtc)? _pendingBudget; // показанное «что удалится»: бюджет и проверка каталога, по которой считали
    private string? _reportPath;
    private string? _recorderNote;
    private DateTime? _calendarFailedAt;
    private bool _protocolOld; // запись не разобрала команду окна «Данные» (старая версия)
    private bool _ownJob; // задачу записи запустило это окно: её итог виден и после конца
    private DateTime? _ownJobAt; // когда окно запустило задачу: начавшаяся позже чужая задача — не своя

    /// <param name="logsDirectory">Папка журналов окна: открыть можно только отчёт полноты из её <c>reports</c>.</param>
    public DataViewModel(RecorderLink link, UpdateService updates, int budgetGb, Func<int, string?> saveBudget, string logsDirectory)
    {
        _link = link;
        _updates = updates;
        _saveBudget = saveBudget;
        _logs = logsDirectory;
        _month = Today;
        _today = Today;
        _budgetInput = budgetGb.ToString(Inv);
        _timer.Tick += (_, _) => Refresh();
        PreviousMonthCommand = new AsyncRelayCommand(() => MoveAsync(-1));
        NextMonthCommand = new AsyncRelayCommand(() => MoveAsync(1), () => DataWindowText.Month(_month).From < DataWindowText.Month(Today).From);
        ReloadCommand = new AsyncRelayCommand(ReloadAsync);
        ApplyBudgetCommand = new AsyncRelayCommand(ApplyBudgetAsync, () => !_budgetBusy);
        ConfirmBudgetCommand = new AsyncRelayCommand(ConfirmBudgetAsync, () => !_budgetBusy);
        CancelBudgetCommand = new RelayCommand(CancelBudget);
        OpenReportCommand = new RelayCommand(OpenReport);
        RecheckDayCommand = new AsyncRelayCommand(RecheckDayAsync, CanRecheck);
        UpdateRecorderCommand = new AsyncRelayCommand(UpdateRecorderAsync);
        UpdateMonthTitle();
    }

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    // ---------- Запись ----------

    private string _recorderLine = string.Empty;
    private bool _recorderOk;
    private bool _recorderOld;

    /// <summary>Пусто — всё хорошо; иначе почему окно не может показать данные (запись не отвечает, старая версия).</summary>
    public string RecorderLine
    {
        get => _recorderLine;
        private set
        {
            if (SetProperty(ref _recorderLine, value)) OnPropertyChanged(nameof(HasRecorderLine));
        }
    }

    public bool HasRecorderLine => RecorderLine.Length > 0;

    /// <summary>Запись старше окна (или не знает команд окна «Данные»): «Обновить запись» перезапустит её на версии окна.</summary>
    public bool RecorderOld
    {
        get => _recorderOld;
        private set => SetProperty(ref _recorderOld, value);
    }

    public AsyncRelayCommand UpdateRecorderCommand { get; }

    // ---------- Диск и бюджет ----------

    private string _usedLine = "Бюджет диска: жду проверки каталога…";
    private double _fraction;
    private BudgetLevel _level;
    private string _categories = string.Empty;
    private IReadOnlyList<string> _warnings = [];
    private IReadOnlyList<string> _next = [];
    private IReadOnlyList<string> _removed = [];
    private string _budgetInput;
    private string _budgetMessage = string.Empty;
    private bool _budgetBusy;
    private bool _confirmVisible;
    private string _confirmText = string.Empty;
    private IReadOnlyList<string> _confirmLines = [];

    public string UsedLine
    {
        get => _usedLine;
        private set => SetProperty(ref _usedLine, value);
    }

    public double UsedFraction
    {
        get => _fraction;
        private set => SetProperty(ref _fraction, value);
    }

    public BudgetLevel Level
    {
        get => _level;
        private set => SetProperty(ref _level, value);
    }

    /// <summary>Объём по видам: сделки, стакан, события, сырой журнал, история свечей, прочее.</summary>
    public string Categories
    {
        get => _categories;
        private set => SetProperty(ref _categories, value);
    }

    public IReadOnlyList<string> Warnings
    {
        get => _warnings;
        private set
        {
            if (SetProperty(ref _warnings, value)) OnPropertyChanged(nameof(HasWarnings));
        }
    }

    public bool HasWarnings => Warnings.Count > 0;

    /// <summary>Что удалится первым, если место кончится.</summary>
    public IReadOnlyList<string> Next
    {
        get => _next;
        private set => SetProperty(ref _next, value);
    }

    /// <summary>Последние удаления из <c>removed.jsonl</c> (видны и после перезапуска записи, TD33).</summary>
    public IReadOnlyList<string> Removed
    {
        get => _removed;
        private set => SetProperty(ref _removed, value);
    }

    public string BudgetInput
    {
        get => _budgetInput;
        set
        {
            if (SetProperty(ref _budgetInput, value) && ConfirmVisible) CancelBudget(); // подтверждали другое число
        }
    }

    public string BudgetMessage
    {
        get => _budgetMessage;
        private set
        {
            if (SetProperty(ref _budgetMessage, value)) OnPropertyChanged(nameof(HasBudgetMessage));
        }
    }

    public bool HasBudgetMessage => BudgetMessage.Length > 0;

    public bool ConfirmVisible
    {
        get => _confirmVisible;
        private set => SetProperty(ref _confirmVisible, value);
    }

    public string ConfirmText
    {
        get => _confirmText;
        private set => SetProperty(ref _confirmText, value);
    }

    public IReadOnlyList<string> ConfirmLines
    {
        get => _confirmLines;
        private set => SetProperty(ref _confirmLines, value);
    }

    /// <summary>Бюджет не считается и не применяется: число можно менять.</summary>
    public bool BudgetIdle => !_budgetBusy;

    public AsyncRelayCommand ApplyBudgetCommand { get; }
    public AsyncRelayCommand ConfirmBudgetCommand { get; }
    public RelayCommand CancelBudgetCommand { get; }

    // ---------- Календарь ----------

    private string _monthTitle = string.Empty;
    private IReadOnlyList<DayHeader> _headers = [];
    private IReadOnlyList<CalendarRowViewModel> _rows = [];
    private string _calendarStatus = "Загружаю календарь…";

    public string MonthTitle
    {
        get => _monthTitle;
        private set => SetProperty(ref _monthTitle, value);
    }

    public IReadOnlyList<DayHeader> Headers
    {
        get => _headers;
        private set => SetProperty(ref _headers, value);
    }

    public IReadOnlyList<CalendarRowViewModel> Rows
    {
        get => _rows;
        private set => SetProperty(ref _rows, value);
    }

    public string CalendarStatus
    {
        get => _calendarStatus;
        private set => SetProperty(ref _calendarStatus, value);
    }

    public AsyncRelayCommand PreviousMonthCommand { get; }
    public AsyncRelayCommand NextMonthCommand { get; }
    public AsyncRelayCommand ReloadCommand { get; }

    // ---------- День ----------

    private string _dayTitle = "День: щёлкните клетку календаря";
    private string _dayStatus = string.Empty;
    private IReadOnlyList<DayStreamViewModel> _streams = [];
    private bool _hasReport;
    private string _job = string.Empty;
    private bool _jobRunning;

    public string DayTitle
    {
        get => _dayTitle;
        private set => SetProperty(ref _dayTitle, value);
    }

    public string DayStatus
    {
        get => _dayStatus;
        private set => SetProperty(ref _dayStatus, value);
    }

    public IReadOnlyList<DayStreamViewModel> Streams
    {
        get => _streams;
        private set => SetProperty(ref _streams, value);
    }

    public bool HasDay => _selected is not null;

    public bool HasReport
    {
        get => _hasReport;
        private set => SetProperty(ref _hasReport, value);
    }

    /// <summary>Задача записи: ход любой; итог — задачи, запущенной из этого окна (сверка дня заново, бюджет).</summary>
    public string Job
    {
        get => _job;
        private set
        {
            if (SetProperty(ref _job, value)) OnPropertyChanged(nameof(HasJob));
        }
    }

    public bool HasJob => Job.Length > 0;

    public RelayCommand OpenReportCommand { get; }
    public AsyncRelayCommand RecheckDayCommand { get; }

    // ---------- Очередь загрузок ----------

    private IReadOnlyList<QueueViewModel> _queue = [];

    public IReadOnlyList<QueueViewModel> Queue
    {
        get => _queue;
        private set => SetProperty(ref _queue, value);
    }

    // ---------- Работа ----------

    public void Start()
    {
        Refresh();
        _timer.Start();
        if (_catalogChecked is null) _ = LoadCalendarAsync(); // иначе календарь уже запросил Refresh
    }

    public void Dispose() => _timer.Stop();

    private void Refresh()
    {
        var snapshot = _link.Latest;
        _recorderOk = _link.Connected && snapshot is not null;
        var current = _updates.Current;
        var outdated = snapshot is not null && !current.IsDeveloper && snapshot.Run > 0 && snapshot.Run < current.Run;
        RecorderOld = (_protocolOld && _recorderOk) || outdated || (_recorderOk && snapshot!.Storage is null);
        if (_recorderOk && !RecorderOld) _recorderNote = null;
        var line = !_recorderOk
            ? "Запись не отвечает" + (_link.Error is { } error ? ": " + error : string.Empty) + (snapshot is null ? string.Empty : " — ниже данные последнего ответа")
            : RecorderOld
                ? $"Запись старой версии ({snapshot!.Version}): окну «Данные» нужна запись той же версии — «Обновить запись» (перерыв 10–20 с, виден в журнале качества)"
                : string.Empty;
        RecorderLine = string.Join("\n", new[] { line, _recorderNote }.Where(t => !string.IsNullOrEmpty(t)));
        if (snapshot is null) return;

        RefreshBudget(snapshot.Storage);
        RefreshQueue(snapshot);

        // Задача записи (сверка дня заново, бюджет): ход — любой, итог — только своей; закончилась — календарь и день
        // заново. Началась задача, которую окно не запускало (кнопка в «Диагностике»), — её итог уже не «свой».
        if (snapshot.JobRunning && !_jobWasRunning && (_ownJobAt is not { } own || DateTime.UtcNow - own > TimeSpan.FromSeconds(5))) _ownJob = false;
        Job = snapshot.JobRunning || _ownJob ? snapshot.Job ?? string.Empty : string.Empty;
        if (_jobRunning != snapshot.JobRunning)
        {
            _jobRunning = snapshot.JobRunning;
            RecheckDayCommand.NotifyCanExecuteChanged();
        }

        if (_jobWasRunning && !snapshot.JobRunning) _ = ReloadAsync();
        _jobWasRunning = snapshot.JobRunning;

        // Новая проверка каталога или новый день UTC — календарь и день заново (статусы считаются по каталогу и дате).
        var checkedUtc = snapshot.Storage?.Summary?.RefreshedUtc;
        if ((checkedUtc != _catalogChecked || Today != _today) && _recorderOk)
        {
            if (checkedUtc != _catalogChecked && ConfirmVisible)
            {
                // Показанное «что удалится» посчитано по прежней проверке: запись его уже не примет.
                CancelBudget();
                BudgetMessage = "Каталог проверен заново — что удалится, могло измениться: нажмите «Применить» ещё раз";
            }

            _catalogChecked = checkedUtc;
            _today = Today;
            _ = ReloadAsync();
        }
        else if (_recorderOk && _calendarFailedAt is { } failed && DateTime.UtcNow - failed > TimeSpan.FromSeconds(10))
        {
            _calendarFailedAt = null; // каталог ещё не был готов или запись не отвечала — ещё раз
            _ = ReloadAsync();
        }
    }

    private void RefreshBudget(StorageSnapshot? storage)
    {
        if (storage is null)
        {
            UsedLine = "Запись старой версии: каталога хранилища у неё нет — «Обновить запись»";
            ResetBudget();
            return;
        }

        if (storage.Summary is { } summary)
        {
            Categories = string.Join(" · ", (summary.Usage ?? [])
                .Where(u => u.Bytes > 0)
                .OrderByDescending(u => u.Bytes)
                .Select(u => $"{CatalogCategory.Describe(u.Category)} {DataWindowText.Size(u.Bytes)}"));
        }

        if (storage.Budget is not { } budget)
        {
            UsedLine = "Бюджет диска: " + (string.IsNullOrEmpty(storage.Status) ? "жду первой проверки каталога" : storage.Status);
            ResetBudget();
            return;
        }

        UsedLine = DataWindowText.Used(budget);
        UsedFraction = budget.BudgetBytes > 0 ? (double)budget.UsedBytes / budget.BudgetBytes : 0;
        Level = budget.Level;
        Warnings = Same(Warnings, DataWindowText.Warnings(budget));
        Next = Same(Next, budget.Next.Count > 0
            ? [.. budget.Next.Select(n => $"{n.What} · {DataWindowText.Size(n.Bytes)}")]
            : ["удалять пока нечего: всё под защитой правил"]);
    }

    /// <summary>Бюджета в снимке нет (запись перезапущена, ещё не проверяла каталог): прежние полоса и списки не показываются.</summary>
    private void ResetBudget()
    {
        UsedFraction = 0;
        Level = BudgetLevel.Normal;
        Warnings = [];
        Next = [];
    }

    /// <summary>Тот же список — прежний объект: окно не перестраивает строки каждую секунду.</summary>
    private static IReadOnlyList<string> Same(IReadOnlyList<string> current, IReadOnlyList<string> next)
        => current.SequenceEqual(next, StringComparer.Ordinal) ? current : next;

    private static bool Same(QueueViewModel a, QueueViewModel b)
        => a.Title == b.Title && a.Running == b.Running && a.Pass == b.Pass && a.Stopped == b.Stopped
           && a.Waiting.SequenceEqual(b.Waiting, StringComparer.Ordinal) && a.Checked.SequenceEqual(b.Checked, StringComparer.Ordinal);

    private void RefreshQueue(RecorderSnapshot snapshot)
    {
        var nowUs = snapshot.NowUs;
        IReadOnlyList<QueueViewModel> queue = [.. snapshot.Venues.Select(v =>
        {
            var title = DataWindowText.Instrument(v.Instrument);
            var limit = v.Session is { LimitedUntilUs: { } until } && until > nowUs
                ? $"Ограничение биржи для запросов: ещё {MarketText.Seconds((until - nowUs) / 1e6)} с"
                : string.Empty;
            if (v.Queue is not { } q)
            {
                return new QueueViewModel(title, "Первая сверка с архивом — через 5 минут после запуска записи", string.Empty, limit, [], []);
            }

            var stopped = string.Join(" · ", new[] { q.Stopped is { } s ? "Проход остановлен: " + s : null, limit.Length > 0 ? limit : null }.OfType<string>());
            return new QueueViewModel(
                title,
                q.Running is { } running ? "Сейчас: " + running : "Сейчас ничего не скачивается",
                q.PassUtc is { } pass ? $"Последний проход {pass.ToLocalTime():dd.MM HH:mm} (часы ПК); следующий — через час после него" : string.Empty,
                stopped,
                [.. q.Waiting.Select(w => $"{w.Day:dd.MM} — {w.Text}")],
                q.Checked is { } done
                    ? done.Count > 0 ? [.. done.Select(c => $"{c.Day:dd.MM} — {c.Text}")] : ["сверенных дней пока нет"]
                    : ["запись старой версии не сообщает последние сверки"]);
        })];
        if (queue.Count != Queue.Count || queue.Where((q, i) => !Same(q, Queue[i])).Any()) Queue = queue;
    }

    private async Task MoveAsync(int months)
    {
        var next = _month.AddMonths(months);
        if (DataWindowText.Month(next).From > DataWindowText.Month(Today).From) return;
        _month = next;
        UpdateMonthTitle();
        NextMonthCommand.NotifyCanExecuteChanged();
        Rows = [];
        CalendarStatus = "Загружаю календарь…";
        await LoadCalendarAsync();
    }

    private void UpdateMonthTitle()
    {
        var (from, to) = DataWindowText.Month(_month);
        MonthTitle = DataWindowText.MonthTitle(from);
        var today = Today;
        var headers = new List<DayHeader>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            headers.Add(new DayHeader(day.Day.ToString(Inv), day == today ? "идёт" : string.Empty, day == today));
        }

        Headers = headers;
    }

    private async Task ReloadAsync()
    {
        await LoadCalendarAsync();
        if (_selected is { } selected) await LoadDayAsync(selected.Instrument, selected.Day);
    }

    private async Task LoadCalendarAsync()
    {
        if (_calendarLoading)
        {
            _calendarAgain = true;
            return;
        }

        _calendarLoading = true;
        try
        {
            do
            {
                _calendarAgain = false;
                var (from, to) = DataWindowText.Month(_month);
                var response = await _link.CommandAsync(new RecorderRequest { Op = RecorderOp.Calendar, From = from.ToString("yyyy-MM-dd", Inv), To = to.ToString("yyyy-MM-dd", Inv) });
                if (DataWindowText.Month(_month).From != from) continue; // месяц уже другой — запросить заново
                if (!response.Ok || response.Calendar is not { } calendar)
                {
                    _calendarFailedAt = DateTime.UtcNow;
                    _protocolOld = DataWindowText.IsOldRecorder(response.Error);
                    CalendarStatus = (_protocolOld
                                         ? "Запись старой версии не знает окна «Данные»: нажмите «Обновить запись»"
                                         : "Календарь не обновлён: " + (response.Error ?? "запись не ответила"))
                                     + (Rows.Count > 0 ? " · ниже — прежний календарь" : string.Empty);
                    continue;
                }

                _protocolOld = false;
                _calendarFailedAt = null;
                Show(calendar);
                Removed = response.Removals is { Count: > 0 } removals
                    ? [.. removals.Select(DataWindowText.Removed)]
                    : ["удалений по бюджету и сроку не было"];
            }
            while (_calendarAgain);
        }
        finally
        {
            _calendarLoading = false;
        }
    }

    private void Show(CalendarView calendar)
    {
        UpdateMonthTitle(); // «идёт» над сегодняшним столбцом — и после полуночи UTC
        NextMonthCommand.NotifyCanExecuteChanged();
        var today = Today;
        var rows = new List<CalendarRowViewModel>();
        string? group = null;
        foreach (var row in calendar.Rows)
        {
            var title = DataWindowText.Instrument(row.Instrument);
            var cells = row.Cells.Select(c => new CalendarCellViewModel(
                row.Instrument,
                c,
                DataWindowText.Tip(row.Instrument, row.Stream, row.Variant, c),
                c.Day > today,
                (instrument, day) => _ = OpenDayAsync(instrument, day))
            {
                IsSelected = _selected is { } s && s.Instrument == row.Instrument && s.Day == c.Day,
            }).ToList();
            rows.Add(new CalendarRowViewModel(title == group ? string.Empty : title, DataWindowText.Stream(row.Stream, row.Variant), cells));
            group = title;
        }

        Rows = rows;
        CalendarStatus = (calendar.CheckedUtc is { } at ? $"По проверке каталога {at.ToLocalTime():dd.MM HH:mm} (часы ПК)" : "Каталог ещё не проверялся")
                         + " · дни UTC · щелчок по клетке — день подробно";
    }

    private async Task OpenDayAsync(string instrument, DateOnly day)
    {
        _selected = (instrument, day);
        OnPropertyChanged(nameof(HasDay));
        foreach (var cell in Rows.SelectMany(r => r.Cells)) cell.IsSelected = cell.Instrument == instrument && cell.Day == day;
        RecheckDayCommand.NotifyCanExecuteChanged();
        DayTitle = $"{DataWindowText.Instrument(instrument)} · {day:dd.MM.yyyy} (UTC)";
        DayStatus = "Загружаю день…";
        Streams = [];
        HasReport = false;
        await LoadDayAsync(instrument, day);
    }

    private async Task LoadDayAsync(string instrument, DateOnly day)
    {
        var version = ++_dayVersion;
        var response = await _link.CommandAsync(new RecorderRequest { Op = RecorderOp.Day, Instrument = instrument, Day = day.ToString("yyyy-MM-dd", Inv) });
        if (version != _dayVersion) return; // уже открыт другой день
        if (!response.Ok || response.DayView is not { } view)
        {
            DayStatus = (DataWindowText.IsOldRecorder(response.Error)
                            ? "Запись старой версии не знает окна «Данные»: нажмите «Обновить запись»"
                            : "День не обновлён: " + (response.Error ?? "запись не ответила"))
                        + (Streams.Count > 0 ? " · ниже — прежние данные дня" : string.Empty);
            return;
        }

        var now = DateTime.UtcNow;
        Streams = [.. view.Streams.Select(line => new DayStreamViewModel(
            DataWindowText.Stream(line.Stream, line.Variant),
            DataWindowText.Symbol(line.Cell.State) + " " + DataWindowText.State(line.Cell.State)
                + (line.Cell.MissingUs > 0 ? " · нет данных " + DataCalendar.Duration(line.Cell.MissingUs) : string.Empty)
                + (line.Cell.Bytes > 0 ? " · " + DataWindowText.Size(line.Cell.Bytes) : string.Empty)
                + (DataWindowText.Marks(line.Cell) is { Length: > 0 } marks ? " · " + marks : string.Empty)
                + (line.Cell.Live ? " · день идёт" : string.Empty),
            line.Cell.Text,
            line.Cell.State == DayState.Full,
            line.Cell.State == DayState.Partial,
            line.Cell.State == DayState.Problem,
            line.Cell.State == DayState.Removed,
            DataWindowText.Strip(line, now, view.CheckedUtc),
            DataWindowText.Spans(line),
            DataWindowText.Files(line),
            DataWindowText.Reconciliation(line.Completeness, line.Files.FirstOrDefault(f => f.Source == CatalogSource.Recorded && !f.Missing)?.Bytes)))];
        _reportPath = response.Report;
        HasReport = response.Report is not null;
        DayStatus = (view.CheckedUtc is { } at ? $"По проверке каталога {at.ToLocalTime():dd.MM HH:mm} (часы ПК)" : "Каталог ещё не проверялся")
                    + " · время отрезков — UTC";
    }

    private bool CanRecheck() => _selected is { } s && s.Day < Today && !_jobRunning;

    /// <summary>«Сверить день заново»: сверка обеих бирж за день с архивом, даже если день уже сверен (как «Проверить полноту»).</summary>
    private async Task RecheckDayAsync()
    {
        if (_selected is not { } selected) return;
        var response = await _link.CommandAsync(new RecorderRequest { Op = RecorderOp.CheckCompleteness, Day = selected.Day.ToString("yyyy-MM-dd", Inv) });
        OwnJob(response.Ok);
        Job = response.Ok ? response.Message ?? "Сверка запущена" : "Сверка не запущена: " + response.Error;
    }

    private void OpenReport()
    {
        if (_reportPath is not { } path) return;
        // Путь пришёл от записи: открыть можно только отчёт полноты из logs\reports самого окна.
        if (DataWindowText.ReportFile(path, _logs) is not { } full || !File.Exists(full))
        {
            DayStatus = "Отчёт не открыт: его нет в " + Path.Combine(_logs, "reports");
            return;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            DayStatus = "Отчёт не открыт: " + exception.Message + " · файл: " + full;
        }
    }

    // ---------- Бюджет ----------

    private bool BudgetBusy
    {
        set
        {
            _budgetBusy = value;
            OnPropertyChanged(nameof(BudgetIdle));
            ApplyBudgetCommand.NotifyCanExecuteChanged();
            ConfirmBudgetCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>
    /// «Применить»: сначала запись считает, что удалится с новым бюджетом. Удалять нечего — бюджет применяется сразу;
    /// есть что — окно показывает что и сколько и ждёт подтверждения (план 4А.9).
    /// </summary>
    private async Task ApplyBudgetAsync()
    {
        CancelBudget();
        if (!int.TryParse(BudgetInput.Trim(), NumberStyles.Integer, Inv, out var gb) || gb < AppSettings.MinDiskBudgetGb || gb > AppSettings.MaxDiskBudgetGb)
        {
            BudgetMessage = $"Бюджет — целое число ГБ от {AppSettings.MinDiskBudgetGb} до {AppSettings.MaxDiskBudgetGb}";
            return;
        }

        if (!_recorderOk)
        {
            BudgetMessage = "Запись не отвечает: бюджет меняется, когда запись работает (она же и удаляет по бюджету)";
            return;
        }

        BudgetBusy = true;
        try
        {
            BudgetMessage = "Считаю, что удалится с новым бюджетом…";
            var response = await _link.CommandAsync(new RecorderRequest { Op = RecorderOp.BudgetPreview, BudgetGb = gb });
            if (!response.Ok || response.Preview is not { } preview)
            {
                if (DataWindowText.IsOldRecorder(response.Error))
                {
                    _protocolOld = true;
                    BudgetMessage = "Запись старой версии не умеет показать, что удалится: нажмите «Обновить запись», потом «Применить» ещё раз";
                }
                else
                {
                    BudgetMessage = "Бюджет не изменён: " + (response.Error ?? "запись не ответила");
                }

                return;
            }

            if (DataWindowText.Confirm(preview) is { } confirm)
            {
                _pendingBudget = (gb, preview.CheckedUtc);
                ConfirmText = confirm;
                ConfirmLines = DataWindowText.ConfirmLines(preview);
                ConfirmVisible = true;
                BudgetMessage = string.Empty;
                return;
            }

            // Удалять нечего — тоже с подтверждением «по этой проверке»: запись не удалит то, чего окно не показало.
            await SetBudgetAsync(gb, preview.CheckedUtc, DataWindowText.Applied(preview));
        }
        finally
        {
            BudgetBusy = false;
        }
    }

    private async Task ConfirmBudgetAsync()
    {
        if (_pendingBudget is not { } pending) return;
        ConfirmVisible = false;
        _pendingBudget = null;
        BudgetBusy = true;
        try
        {
            await SetBudgetAsync(pending.Gb, pending.CheckedUtc, $"Бюджет {pending.Gb} ГБ применён: запись удаляет показанное — ход виден выше и в «Диагностике».");
        }
        finally
        {
            BudgetBusy = false;
        }
    }

    private void CancelBudget()
    {
        if (!ConfirmVisible) return;
        ConfirmVisible = false;
        _pendingBudget = null;
        BudgetMessage = "Бюджет не изменён";
    }

    /// <summary>
    /// Бюджет — записи, с временем проверки каталога, по которой окно показало «что удалится» (<paramref name="checkedUtc"/>):
    /// запись удаляет только показанное; каталог с тех пор проверен заново — бюджет не меняется, причина — в ответе.
    /// </summary>
    private async Task SetBudgetAsync(int gb, DateTime? checkedUtc, string done)
    {
        var response = await _link.CommandAsync(new RecorderRequest { Op = RecorderOp.SetBudget, BudgetGb = gb, ConfirmedCheckedUtc = checkedUtc });
        if (!response.Ok)
        {
            BudgetMessage = "Бюджет не изменён: " + response.Error;
            return;
        }

        // Запись взяла бюджет сразу; настройка — чтобы он остался и после перезапуска записи.
        OwnJob(response.JobStarted == true); // проверка каталога с новым бюджетом
        var problem = _saveBudget(gb);
        BudgetInput = gb.ToString(Inv);
        BudgetMessage = done
                        + (response.JobStarted == false && response.Message is { Length: > 0 } message ? " " + char.ToUpper(message[0], Format.Russian) + message[1..] + "." : string.Empty)
                        + (problem is null ? string.Empty : $" НЕ СОХРАНЁН В НАСТРОЙКАХ ({problem}): после перезапуска записи вернётся прежний.");
    }

    /// <summary>Окно запустило задачу записи: её итог виден и после конца, пока не начнётся чужая.</summary>
    private void OwnJob(bool started)
    {
        _ownJob = started;
        _ownJobAt = started ? DateTime.UtcNow : null;
    }

    private async Task UpdateRecorderAsync()
    {
        var exe = Environment.ProcessPath;
        if (exe is null) return;
        var response = await _link.CommandAsync(new RecorderRequest { Op = RecorderOp.Restart, Exe = exe });
        _recorderNote = response.Ok
            ? "Запись перезапускается на версии окна: перерыв 10–20 секунд виден в журнале качества."
            : "Запись не обновлена: " + response.Error;
        if (response.Ok) _protocolOld = false;
        Refresh();
    }
}
