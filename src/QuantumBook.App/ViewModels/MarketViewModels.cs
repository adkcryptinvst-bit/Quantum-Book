using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantumBook.App.Services;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Numerics;
using QuantumBook.MarketData.Pipeline;
using QuantumBook.Recorder;
using QuantumBook.Storage.Catalog;

namespace QuantumBook.App.ViewModels;

/// <summary>Общие подписи и числа для окон рынка (русский формат).</summary>
internal static class MarketText
{
    private static readonly CultureInfo Ru = Format.Russian;

    public static string State(StreamState state) => state switch
    {
        StreamState.Normal => "норма",
        StreamState.Syncing => "синхронизация",
        StreamState.Gap => "пропуск",
        StreamState.Stale => "нет обновлений",
        StreamState.Disconnected => "нет связи",
        StreamState.Unverified => "не проверено",
        _ => state.ToString(),
    };

    /// <summary>Класс точки состояния: ok, limited (синхронизация, нет обновлений) или failed.</summary>
    public static string Dot(StreamState state) => state switch
    {
        StreamState.Normal => "ok",
        StreamState.Syncing or StreamState.Stale or StreamState.Unverified => "limited",
        _ => "failed",
    };

    public static string Role(StreamRole role) => role switch
    {
        StreamRole.Book => "стакан",
        StreamRole.Trades => "сделки",
        StreamRole.Ticker => "тикер",
        StreamRole.Liquidations => "ликвидации",
        _ => role.ToString(),
    };

    public static string Units(long units, int decimals, int shown)
    {
        var value = (decimal)units / FixedDecimal.Pow10(decimals);
        return value.ToString("N" + shown.ToString(CultureInfo.InvariantCulture), Ru);
    }

    public static string Number(long value) => value.ToString("N0", Ru);

    public static string Ms(double? value) => value is { } v ? v.ToString(v < 10 ? "0.0" : "0", Ru) : "—";

    public static string Seconds(double value) => value.ToString(value < 10 ? "0.0" : "0", Ru);

    public static string TimeUtc(long timeUs) => DateTime.UnixEpoch.AddTicks(timeUs * 10).ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    public static string Age(long nowUs, long timeUs)
    {
        if (timeUs <= 0) return "—";
        var seconds = Math.Max(0, (nowUs - timeUs) / 1e6);
        return seconds < 60 ? Seconds(seconds) + " с назад" : (seconds / 60).ToString("0", Ru) + " мин назад";
    }
}

/// <summary>Строка ленты сделок.</summary>
internal sealed record TapeRow(string Time, string Price, string Qty, bool IsBuy, bool IsBackfill);

/// <summary>
/// Лента сделок одной биржи: последние сделки из снимка процесса записи (ADR-0014), покупки — #3FB8FF,
/// продажи — #FF9A3C. Нет связи с записью — лента замирает, статус говорит почему.
/// </summary>
internal sealed class TapeViewModel(RecorderLink link, string instrument, string title) : ObservableObject
{
    public const int Rows = 60;

    private long _version = -1;
    private IReadOnlyList<TapeRow> _trades = [];
    private string _status = "жду запись…";
    private string _dot = "limited";

    public string Title { get; } = title;

    public IReadOnlyList<TapeRow> Trades
    {
        get => _trades;
        private set => SetProperty(ref _trades, value);
    }

    public string Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    public string Dot
    {
        get => _dot;
        private set
        {
            if (SetProperty(ref _dot, value))
            {
                OnPropertyChanged(nameof(IsOk));
                OnPropertyChanged(nameof(IsLimited));
                OnPropertyChanged(nameof(IsFailed));
            }
        }
    }

    public bool IsOk => Dot == "ok";
    public bool IsLimited => Dot == "limited";
    public bool IsFailed => Dot == "failed";

    public void Refresh()
    {
        if (!link.Connected)
        {
            Status = "нет связи с записью: " + (link.Error ?? "запись не отвечает");
            Dot = link.Latest is null ? "limited" : "failed";
            return;
        }

        var venue = link.Latest?.Venues.FirstOrDefault(v => v.Instrument == instrument);
        if (venue?.Session is not { Frame: { } frame } session)
        {
            Status = venue?.Startup ?? "запуск…";
            Dot = "limited";
            return;
        }

        var trades = frame.Streams.FirstOrDefault(s => s.Role == StreamRole.Trades);
        if (trades is not null)
        {
            Dot = MarketText.Dot(trades.State);
            Status = $"{MarketText.State(trades.State)} · задержка p50 {MarketText.Ms(trades.LatencyP50Ms)} мс · {trades.FramesPerSecond.ToString("0.0", Format.Russian)} кадр/с";
        }

        if (frame.Version == _version) return;
        _version = frame.Version;
        var priceShown = Math.Max(0, session.PriceDecimals);
        Trades = [.. frame.Tape.Take(Rows).Select(t => new TapeRow(
            MarketText.TimeUtc(t.TimeUs),
            MarketText.Units(t.Price, session.PriceDecimals, priceShown),
            MarketText.Units(t.Qty, session.QtyDecimals, session.QtyDecimals),
            t.Aggressor == Aggressor.Buy,
            t.Backfill))];
    }
}

/// <summary>Строка потока в «Диагностике».</summary>
internal sealed record StreamRow(
    string Name,
    string State,
    string Dot,
    string Rate,
    string Latency,
    string Gaps,
    string Resyncs,
    string Duplicates,
    string Late,
    string ParseErrors,
    string Backfilled,
    string LastEvent,
    string Reason)
{
    public bool IsOk => Dot == "ok";
    public bool IsLimited => Dot == "limited";
    public bool IsFailed => Dot == "failed";
}

/// <summary>Блок биржи в «Диагностике».</summary>
internal sealed record VenueRow(string Title, string Connection, string Clock, string Pipeline, string Journal, IReadOnlyList<StreamRow> Streams);

/// <summary>
/// Окно «Диагностика» (DATA_QUALITY.md §5): процесс записи (версия, «Обновить запись»), состояние каждого потока,
/// задержка, пропуски, пересинхронизации, повторы, опоздавшие, ошибки разбора, догрузка; связь, часы, очередь, журнал.
/// Всё — из снимка процесса записи (ADR-0014). Кнопки «Сохранить эталон» и «Проверить полноту за вчера» выполняет запись.
/// </summary>
internal sealed class DiagnosticsViewModel : ObservableObject, IDisposable
{
    private readonly RecorderLink _link;
    private readonly UpdateService _updates;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private IReadOnlyList<VenueRow> _venues = [];
    private string _action = string.Empty;
    private string? _localAction;
    private string _quality = string.Empty;
    private string _updateLine = string.Empty;
    private string _recorderLine = string.Empty;
    private string _recorderDetails = string.Empty;
    private string _storage = string.Empty;
    private bool _storageAvailable;
    private bool _recorderOk;
    private bool _recorderOutdated;
    private bool _hasPending;
    private bool _busy;

    public DiagnosticsViewModel(RecorderLink link, UpdateService updates, Action restart)
    {
        _link = link;
        _updates = updates;
        _timer.Tick += (_, _) => Refresh();
        SaveFixturesCommand = new AsyncRelayCommand(() => CommandAsync(new RecorderRequest { Op = RecorderOp.SaveFixtures }), () => !IsBusy);
        CheckCompletenessCommand = new AsyncRelayCommand(
            () => CommandAsync(new RecorderRequest { Op = RecorderOp.CheckCompleteness, Day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }),
            () => !IsBusy);
        CheckStorageCommand = new AsyncRelayCommand(() => CommandAsync(new RecorderRequest { Op = RecorderOp.CheckStorage }), () => !IsBusy && RecorderOk && _storageAvailable);
        CheckUpdatesCommand = new AsyncRelayCommand(_updates.CheckNowAsync, () => !_updates.Current.IsDeveloper);
        RestartCommand = new RelayCommand(restart);
        StartRecorderCommand = new RelayCommand(StartRecorder);
        UpdateRecorderCommand = new AsyncRelayCommand(UpdateRecorderAsync);
        VersionLine = $"Окно: версия {_updates.Current.Describe()} · папка: {AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)}";
    }

    public string VersionLine { get; }

    /// <summary>Канал, последняя проверка и её итог.</summary>
    public string UpdateLine
    {
        get => _updateLine;
        private set => SetProperty(ref _updateLine, value);
    }

    public bool HasPending
    {
        get => _hasPending;
        private set => SetProperty(ref _hasPending, value);
    }

    /// <summary>«Запись идёт: версия …, с …» или «Запись не отвечает: …».</summary>
    public string RecorderLine
    {
        get => _recorderLine;
        private set => SetProperty(ref _recorderLine, value);
    }

    public string RecorderDetails
    {
        get => _recorderDetails;
        private set => SetProperty(ref _recorderDetails, value);
    }

    public bool RecorderOk
    {
        get => _recorderOk;
        private set
        {
            if (SetProperty(ref _recorderOk, value)) CheckStorageCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>Окно новее записи: «Обновить запись» перезапустит её на версии окна.</summary>
    public bool RecorderOutdated
    {
        get => _recorderOutdated;
        private set => SetProperty(ref _recorderOutdated, value);
    }

    public AsyncRelayCommand CheckUpdatesCommand { get; }

    public RelayCommand RestartCommand { get; }

    public RelayCommand StartRecorderCommand { get; }

    public AsyncRelayCommand UpdateRecorderCommand { get; }

    public IReadOnlyList<VenueRow> Venues
    {
        get => _venues;
        private set => SetProperty(ref _venues, value);
    }

    public string ActionText
    {
        get => _action;
        private set
        {
            if (SetProperty(ref _action, value)) OnPropertyChanged(nameof(HasAction));
        }
    }

    public bool HasAction => ActionText.Length > 0;

    public string QualityText
    {
        get => _quality;
        private set => SetProperty(ref _quality, value);
    }

    public bool IsBusy
    {
        get => _busy;
        private set
        {
            if (SetProperty(ref _busy, value))
            {
                SaveFixturesCommand.NotifyCanExecuteChanged();
                CheckCompletenessCommand.NotifyCanExecuteChanged();
                CheckStorageCommand.NotifyCanExecuteChanged();
            }
        }
    }

    /// <summary>Каталог хранилища: объём, дни, проблемы, когда проверено (из <c>market.db</c> процесса записи).</summary>
    public string StorageText
    {
        get => _storage;
        private set => SetProperty(ref _storage, value);
    }

    public AsyncRelayCommand CheckStorageCommand { get; }

    public AsyncRelayCommand SaveFixturesCommand { get; }

    public AsyncRelayCommand CheckCompletenessCommand { get; }

    public void Start()
    {
        Refresh();
        _timer.Start();
    }

    private void Refresh()
    {
        var state = _updates.State;
        UpdateLine = $"Обновления: {QuantumBook.Core.Updates.UpdateChannel.Describe(state.Channel)}"
                     + (state.LastCheck is { } checkedAt ? $" · проверено {checkedAt.ToLocalTime():dd.MM HH:mm}" : string.Empty)
                     + $" · {_updates.Status}";
        HasPending = _updates.PendingVersion is not null;

        var snapshot = _link.Latest;
        RecorderOk = _link.Connected && snapshot is not null;
        if (!RecorderOk || snapshot is null)
        {
            RecorderLine = "Запись не отвечает" + (_link.Error is { } error ? ": " + error : string.Empty);
            RecorderDetails = _link.LastContact is { } last
                ? $"последний ответ {last.ToLocalTime():dd.MM HH:mm:ss}; ниже — данные на тот момент"
                : "процесс записи не найден: нажмите «Запустить запись» или откройте программу заново";
            RecorderOutdated = false;
            IsBusy = false;
            if (snapshot is null)
            {
                Venues = [];
                return;
            }
        }
        else
        {
            var started = DateTimeOffset.FromUnixTimeMilliseconds(snapshot.StartedUs / 1000).ToLocalTime();
            RecorderLine = $"Запись идёт: версия {snapshot.Version}, с {started:dd.MM HH:mm}, процесс {snapshot.ProcessId}";
            var current = _updates.Current;
            RecorderOutdated = !current.IsDeveloper && snapshot.Run > 0 && snapshot.Run < current.Run;
            RecorderDetails = (snapshot.KeepAwake ? "сон Windows во время записи запрещён" : "сон Windows разрешён")
                              + (snapshot.StartWithWindows ? " · запускается вместе с Windows" : " · автозапуск выключен")
                              + (RecorderOutdated ? $" · окно новее записи (сборка {current.Run} против {snapshot.Run}): «Обновить запись» даст перерыв 10–20 с" : string.Empty)
                              + $" · {snapshot.Exe}";
            IsBusy = snapshot.JobRunning;
        }

        ActionText = string.Join("\n", new[] { snapshot.Job, _localAction }.Where(t => !string.IsNullOrEmpty(t)));
        StorageText = StorageLine(snapshot.Storage);
        if (_storageAvailable != snapshot.Storage is not null)
        {
            _storageAvailable = snapshot.Storage is not null; // у записи старше каталога команды нет
            CheckStorageCommand.NotifyCanExecuteChanged();
        }
        Venues = [.. snapshot.Venues.Select(v => Build(v, snapshot.NowUs))];
        QualityText = $"Журнал качества: {snapshot.LogsDirectory}{Path.DirectorySeparatorChar}quality-*.jsonl · записано {MarketText.Number(snapshot.QualityWritten)}"
                      + (snapshot.QualityLost > 0 ? $" · потеряно {MarketText.Number(snapshot.QualityLost)}" : string.Empty);
    }

    private static string StorageLine(StorageSnapshot? storage)
    {
        if (storage is null) return "Каталог хранилища: запись старой версии, его нет — «Обновить запись»";
        if (storage.Summary is not { } s) return "Каталог хранилища: " + (string.IsNullOrEmpty(storage.Status) ? "ещё не проверен" : storage.Status);
        var days = s.FirstDay is { } first && s.LastDay is { } last ? $"дней {MarketText.Number(s.Days)} ({first:dd.MM}–{last:dd.MM})" : "дней с данными пока нет";
        var categories = string.Join(" · ", (s.Usage ?? []).Where(u => u.Bytes > 0).OrderByDescending(u => u.Bytes).Select(u => $"{CatalogCategory.Describe(u.Category)} {Format.Gigabytes(u.Bytes)} ГБ"));
        return $"Хранилище: {Format.Gigabytes(s.TotalBytes)} ГБ · файлов рынка {MarketText.Number(s.Files)}, {days}"
               + (s.Problems > 0 ? $" · ПРОБЛЕМ {MarketText.Number(s.Problems)}" : " · проблем нет")
               + $" · пропусков {MarketText.Number(s.Gaps)}"
               + (s.RefreshedUtc is { } refreshed ? $" · проверено {refreshed.ToLocalTime():dd.MM HH:mm}" : string.Empty)
               + (s.FullCheckUtc is { } fullCheck ? $", полностью {fullCheck.ToLocalTime():dd.MM HH:mm}" : ", полной проверки ещё не было")
               + (categories.Length > 0 ? "\n" + categories : string.Empty)
               + (storage.Status is { Length: > 0 } status ? "\n" + char.ToUpper(status[0], Format.Russian) + status[1..] : string.Empty)
               + (storage.Recovered is { } recovered ? "\nКаталог: " + recovered : string.Empty)
               + (storage.Budget is { } budget ? "\n" + Recorder.StorageText.Budget(budget) : string.Empty);
    }

    private static VenueRow Build(VenueSnapshot venue, long nowUs)
    {
        var journal = venue.Journal;
        var journalText = $"Журнал: {MarketText.Number(journal.Records)} записей, {Format.Megabytes(journal.BytesWritten)} МБ, очередь {MarketText.Number(journal.QueueLength)}"
                          + (journal.Lost > 0 ? $", ПОТЕРЯНО {MarketText.Number(journal.Lost)}" : ", потерь нет")
                          + (journal.LastError is { } error ? $" · ошибка: {error}" : string.Empty)
                          + (journal.Recovered is { } recovered ? $" · восстановлен: {recovered}" : string.Empty)
                          + (journal.DeletedFiles > 0 ? $" · удалено старых дней: {journal.DeletedFiles}" : string.Empty);
        if (venue.Store is { } store)
        {
            journalText += $"\nХранилище: {MarketText.Number(store.Records)} записей, {Format.Megabytes(store.BytesWritten)} МБ, очередь {MarketText.Number(store.QueueLength)}, открыто файлов {store.OpenFiles}"
                           + (store.Lost > 0 ? $", ПОТЕРЯНО {MarketText.Number(store.Lost)}" : ", потерь нет")
                           + (store.LastError is { } storeError ? $" · ошибка: {storeError}" : string.Empty)
                           + (store.Recovered is { } storeRecovered ? $" · восстановлен: {storeRecovered}" : string.Empty);
        }

        if (venue.Rebuild is { Length: > 0 } rebuild) journalText += "\n" + char.ToUpper(rebuild[0], Format.Russian) + rebuild[1..];
        if (venue.Completeness is { Length: > 0 } completeness) journalText += "\n" + char.ToUpper(completeness[0], Format.Russian) + completeness[1..];
        if (venue.Session is not { } session)
        {
            return new VenueRow($"{venue.Name} · {venue.Instrument}", venue.Startup ?? "запуск…", string.Empty, string.Empty, journalText, []);
        }

        var connection = "Соединения: " + string.Join(", ", session.Connections.Select(c => $"{c.Name} — {c.Status}" + (c.Reconnects > 0 ? $" (переподключений {c.Reconnects})" : string.Empty)))
                         + $" · REST-запросов {MarketText.Number(session.RestRequests)}"
                         + (session.LimitedUntilUs is { } until && until > nowUs ? $" · ОГРАНИЧЕНИЕ биржи ещё {MarketText.Seconds((until - nowUs) / 1e6)} с" : string.Empty)
                         + (session.RestIssue is { } issue ? $" · последняя ошибка REST: {issue}" : string.Empty);
        var clock = session.ClockOffsetMs is { } offset
            ? $"Часы ПК относительно биржи: {(offset >= 0 ? "отстают на " : "спешат на ")}{MarketText.Ms(Math.Abs(offset))} мс (путь туда-обратно {MarketText.Ms(session.RoundTripMs)} мс) · спецификация: {session.SpecSource}, версия {session.SpecVersion}"
            : $"Часы: ещё нет замера · спецификация: {session.SpecSource}";
        var frame = session.Frame;
        var pipeline = frame is null
            ? "Актор: ещё нет кадра"
            : $"Очередь актора: {MarketText.Number(session.QueueLength)}, задержка обработки {MarketText.Ms(frame.QueueLagMs)} мс, переполнений {MarketText.Number(session.Overflows)}"
              + (frame.ProcessingErrors > 0 ? $" · ОШИБОК ОБРАБОТКИ {frame.ProcessingErrors}: {frame.LastProcessingError}" : " · ошибок обработки нет");
        IReadOnlyList<StreamRow> streams = frame is null
            ? []
            : [.. frame.Streams.Select(s => new StreamRow(
                $"{MarketText.Role(s.Role)} · {s.Kind}/{s.Variant}",
                MarketText.State(s.State) + (s.Connected ? string.Empty : " (нет соединения)"),
                MarketText.Dot(s.State),
                s.FramesPerSecond.ToString("0.0", Format.Russian),
                $"{MarketText.Ms(s.LatencyP50Ms)} / {MarketText.Ms(s.LatencyP99Ms)}",
                $"{MarketText.Number(s.Gaps)} ({MarketText.Seconds(s.GapSeconds)} с)",
                MarketText.Number(s.Resyncs),
                MarketText.Number(s.Duplicates),
                MarketText.Number(s.Late),
                MarketText.Number(s.ParseErrors),
                MarketText.Number(s.Backfilled),
                MarketText.Age(frame.NowUs, s.LastEventTimeUs),
                s.Reason ?? string.Empty))];
        return new VenueRow($"{venue.Name} · {venue.Instrument}", connection, clock, pipeline, journalText, streams);
    }

    private async Task CommandAsync(RecorderRequest request)
    {
        var response = await _link.CommandAsync(request);
        _localAction = response.Ok ? null : "Запись не выполнила команду: " + response.Error;
        Refresh();
    }

    private void StartRecorder()
    {
        var problem = RecorderProcess.EnsureRunning();
        _localAction = problem is null ? "Запись запускается…" : "Запись не запустилась: " + problem;
        Refresh();
    }

    private async Task UpdateRecorderAsync()
    {
        var exe = Environment.ProcessPath;
        if (exe is null) return;
        var response = await _link.CommandAsync(new RecorderRequest { Op = RecorderOp.Restart, Exe = exe });
        _localAction = response.Ok
            ? "Запись перезапускается на версии окна: перерыв 10–20 секунд виден в журнале качества."
            : "Запись не обновлена: " + response.Error;
        Refresh();
    }

    public void Dispose() => _timer.Stop();
}
