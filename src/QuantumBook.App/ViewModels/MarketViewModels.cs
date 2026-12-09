using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantumBook.App.Services;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Numerics;
using QuantumBook.MarketData.Pipeline;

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

/// <summary>Лента сделок одной биржи (этап 2Б): последние сделки, покупки — #3FB8FF, продажи — #FF9A3C.</summary>
internal sealed class TapeViewModel(MarketVenue venue) : ObservableObject
{
    public const int Rows = 60;

    private long _version = -1;
    private IReadOnlyList<TapeRow> _trades = [];
    private string _status = "запуск…";
    private string _dot = "limited";

    public string Title { get; } = $"{venue.Name} · {venue.Id.Symbol} perp";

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
        if (venue.Session?.Latest is not { } frame)
        {
            Status = venue.Startup ?? "запуск…";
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
        var spec = frame.Spec;
        var priceShown = Math.Max(0, spec.PriceDecimals);
        Trades = [.. frame.Tape.Take(Rows).Select(t => new TapeRow(
            MarketText.TimeUtc(t.Meta.EventTimeUs),
            MarketText.Units(t.Price, spec.PriceDecimals, priceShown),
            MarketText.Units(t.Qty, spec.QtyDecimals, spec.QtyDecimals),
            t.Aggressor == Aggressor.Buy,
            (t.Meta.Flags & EventFlags.Backfill) != 0))];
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
/// Окно «Диагностика» (DATA_QUALITY.md §5): состояние каждого потока, задержка, пропуски, пересинхронизации,
/// повторы, опоздавшие, ошибки разбора, догрузка; связь, часы, очередь, журнал. Кнопки «Сохранить эталон» и
/// «Проверить полноту за вчера».
/// </summary>
internal sealed class DiagnosticsViewModel : ObservableObject, IDisposable
{
    private readonly MarketHost _host;
    private readonly UpdateService _updates;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private IReadOnlyList<VenueRow> _venues = [];
    private string _action = string.Empty;
    private string _quality = string.Empty;
    private string _updateLine = string.Empty;
    private bool _hasPending;
    private bool _busy;

    public DiagnosticsViewModel(MarketHost host, UpdateService updates, Action restart)
    {
        _host = host;
        _updates = updates;
        _timer.Tick += (_, _) => Refresh();
        SaveFixturesCommand = new AsyncRelayCommand(SaveFixturesAsync, () => !IsBusy);
        CheckCompletenessCommand = new AsyncRelayCommand(CheckCompletenessAsync, () => !IsBusy);
        CheckUpdatesCommand = new AsyncRelayCommand(_updates.CheckNowAsync, () => !_updates.Current.IsDeveloper);
        RestartCommand = new RelayCommand(restart);
        VersionLine = $"Версия: {_updates.Current.Describe()} · папка: {AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)}";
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

    public AsyncRelayCommand CheckUpdatesCommand { get; }

    public RelayCommand RestartCommand { get; }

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
            }
        }
    }

    public AsyncRelayCommand SaveFixturesCommand { get; }

    public AsyncRelayCommand CheckCompletenessCommand { get; }

    public void Start()
    {
        Refresh();
        _timer.Start();
    }

    private void Refresh()
    {
        var now = _host.NowUs;
        Venues = [.. _host.Venues.Select(v => Build(v, now))];
        var state = _updates.State;
        UpdateLine = $"Обновления: {QuantumBook.Core.Updates.UpdateChannel.Describe(state.Channel)}"
                     + (state.LastCheck is { } checkedAt ? $" · проверено {checkedAt.ToLocalTime():dd.MM HH:mm}" : string.Empty)
                     + $" · {_updates.Status}";
        HasPending = _updates.PendingVersion is not null;
        QualityText = $"Журнал качества: {_host.LogsDirectory}{Path.DirectorySeparatorChar}quality-*.jsonl · записано {MarketText.Number(_host.Quality.Written)}"
                      + (_host.Quality.Lost > 0 ? $" · потеряно {MarketText.Number(_host.Quality.Lost)}" : string.Empty);
    }

    private static VenueRow Build(MarketVenue venue, long nowUs)
    {
        var journal = venue.Journal.Status;
        var journalText = $"Журнал: {MarketText.Number(journal.Records)} записей, {Format.Megabytes(journal.BytesWritten)} МБ, очередь {MarketText.Number(journal.QueueLength)}"
                          + (journal.Lost > 0 ? $", ПОТЕРЯНО {MarketText.Number(journal.Lost)}" : ", потерь нет")
                          + (journal.LastError is { } error ? $" · ошибка: {error}" : string.Empty)
                          + (journal.Recovered is { } recovered ? $" · восстановлен: {recovered}" : string.Empty)
                          + (journal.DeletedFiles > 0 ? $" · удалено старых дней: {journal.DeletedFiles}" : string.Empty);
        if (venue.Session is not { } session)
        {
            return new VenueRow($"{venue.Name} · {venue.Id}", venue.Startup ?? "запуск…", string.Empty, string.Empty, journalText, []);
        }

        var status = session.Status;
        var connection = "Соединения: " + string.Join(", ", status.Connections.Select(c => $"{c.Name} — {c.Status}" + (c.Reconnects > 0 ? $" (переподключений {c.Reconnects})" : string.Empty)))
                         + $" · REST-запросов {MarketText.Number(status.RestRequests)}"
                         + (status.LimitedUntilUs is { } until && until > nowUs ? $" · ОГРАНИЧЕНИЕ биржи ещё {MarketText.Seconds((until - nowUs) / 1e6)} с" : string.Empty)
                         + (status.RestIssue is { } issue ? $" · последняя ошибка REST: {issue}" : string.Empty);
        var clock = status.ClockOffsetMs is { } offset
            ? $"Часы ПК относительно биржи: {(offset >= 0 ? "отстают на " : "спешат на ")}{MarketText.Ms(Math.Abs(offset))} мс (путь туда-обратно {MarketText.Ms(status.RoundTripMs)} мс) · спецификация: {session.SpecSource}, версия {session.Spec.SpecVersion}"
            : $"Часы: ещё нет замера · спецификация: {session.SpecSource}";
        var frame = session.Latest;
        var pipeline = frame is null
            ? "Актор: ещё нет кадра"
            : $"Очередь актора: {MarketText.Number(session.Runner.QueueLength)}, задержка обработки {MarketText.Ms(frame.QueueLagMs)} мс, переполнений {MarketText.Number(session.Runner.Overflows)}"
              + (frame.ProcessingErrors > 0 ? $" · ОШИБОК ОБРАБОТКИ {frame.ProcessingErrors}: {frame.LastProcessingError}" : " · ошибок обработки нет");
        IReadOnlyList<StreamRow> streams = frame is null
            ? []
            : [.. frame.Streams.Select(s => new StreamRow(
                $"{MarketText.Role(s.Role)} · {s.Stream.Kind}/{s.Stream.Variant}",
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
        return new VenueRow($"{venue.Name} · {venue.Id}", connection, clock, pipeline, journalText, streams);
    }

    private async Task SaveFixturesAsync()
    {
        IsBusy = true;
        ActionText = "Сохраняю эталоны за последние 30 секунд…";
        try
        {
            var (directory, files) = await _host.SaveFixturesAsync();
            var saved = files.Where(f => f.Frames > 0).ToList();
            var lines = files.Select(f => f.Frames > 0
                ? $"{f.Name}: {MarketText.Number(f.Frames)} кадров, {MarketText.Number(f.InputBytes / 1024)} КБ" + (f.Truncated ? " (обрезано до 1 МБ)" : string.Empty)
                : $"{f.Name}: {f.Problem}");
            ActionText = saved.Count == 0
                ? "Эталоны не сохранены: " + string.Join("; ", lines)
                : $"Эталоны сохранены в {directory}\n" + string.Join("\n", lines);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ActionText = "Не удалось сохранить эталоны: " + exception.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task CheckCompletenessAsync()
    {
        IsBusy = true;
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
        ActionText = $"Проверяю полноту за {day:yyyy-MM-dd} (UTC)…";
        var progress = new Progress<string>(message => ActionText = $"Полнота за {day:yyyy-MM-dd}: {message}");
        try
        {
            var results = await _host.CheckCompletenessAsync(day, progress);
            var lines = results.Select(r => r.Run switch
            {
                null => $"{r.Venue.Name}: {r.Problem}",
                { Result: { } result, ReportPath: { } path } =>
                    $"{r.Venue.Name}: за день {result.DayPercent.ToString("0.000", Format.Russian)} %"
                    + (result.RecordingPercent is { } p ? $", пока шла запись {p.ToString("0.000", Format.Russian)} %" : string.Empty)
                    + $" · нет у нас {MarketText.Number(result.Missing)} из {MarketText.Number(result.ArchiveTrades)} · отчёт: {path}",
                { Fetch: var fetch } => $"{r.Venue.Name}: {fetch.Message}",
            });
            ActionText = string.Join("\n", lines);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ActionText = "Проверка полноты не удалась: " + exception.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void Dispose() => _timer.Stop();
}
