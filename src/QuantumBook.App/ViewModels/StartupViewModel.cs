using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantumBook.App.Services;
using QuantumBook.Core.Common;
using QuantumBook.Core.Profile;
using QuantumBook.Exchanges.Transport;

namespace QuantumBook.App.ViewModels;

public enum StepState
{
    Pending,
    Running,
    Done,
    Warning,
    Failed,
}

public sealed class StartupStepViewModel(string title) : ObservableObject
{
    private StepState _state = StepState.Pending;
    private string _detail = string.Empty;

    public string Title { get; } = title;

    public StepState State
    {
        get => _state;
        set
        {
            if (SetProperty(ref _state, value))
            {
                OnPropertyChanged(nameof(IsPending));
                OnPropertyChanged(nameof(IsRunning));
                OnPropertyChanged(nameof(IsDone));
                OnPropertyChanged(nameof(IsWarning));
                OnPropertyChanged(nameof(IsFailed));
            }
        }
    }

    public string Detail
    {
        get => _detail;
        set => SetProperty(ref _detail, value);
    }

    public bool IsPending => State == StepState.Pending;
    public bool IsRunning => State == StepState.Running;
    public bool IsDone => State == StepState.Done;
    public bool IsWarning => State == StepState.Warning;
    public bool IsFailed => State == StepState.Failed;
}

/// <summary>Подготовка рабочего места после входа. Шаги показывают только то, что уже существует в этом этапе.</summary>
public sealed class StartupViewModel : ObservableObject
{
    private readonly QuantumPaths _paths;
    private readonly AppSettings _settings;
    private readonly TimeProvider _time;
    private readonly string _method;
    private int _completed;
    private bool _finished;

    public StartupViewModel(QuantumPaths paths, AppSettings settings, OwnerProfile profile, string method, TimeProvider time)
    {
        _paths = paths;
        _settings = settings;
        _time = time;
        _method = method;
        var hour = time.GetLocalNow().Hour;
        var greeting = hour switch
        {
            >= 5 and < 12 => "Доброе утро",
            >= 12 and < 17 => "Добрый день",
            >= 17 and < 23 => "Добрый вечер",
            _ => "Доброй ночи",
        };
        Greeting = $"{greeting}, {profile.Name}";
        Steps =
        [
            new("Профиль открыт"),
            new("Папка данных"),
            new("Рабочие папки"),
            new("Bybit"),
            new("Binance"),
            new("Рабочее место"),
        ];
        ContinueCommand = new RelayCommand(Finish);
    }

    public event Action? Completed;

    public string Greeting { get; }
    public ObservableCollection<StartupStepViewModel> Steps { get; }
    public RelayCommand ContinueCommand { get; }
    public double Progress => Steps.Count == 0 ? 0 : 100.0 * _completed / Steps.Count;
    public string ProgressText => $"{_completed} из {Steps.Count}";

    public async Task RunAsync()
    {
        var now = _time.GetLocalNow();
        Complete(Steps[0], StepState.Done, (_method == "windows-hello" ? "Windows Hello" : "Пароль") + $" · {now:HH:mm}");

        var data = Steps[1];
        data.State = StepState.Running;
        try
        {
            Directory.CreateDirectory(_settings.DataPath);
            var disk = await DiskUsage.MeasureAsync(_settings.DataPath);
            var budgetBytes = _settings.DiskBudgetGb * 1024L * 1024 * 1024;
            var line = $"{_settings.DataPath} · {Format.Gigabytes(disk.UsedBytes)} из {_settings.DiskBudgetGb} ГБ";
            Complete(data, disk.UsedBytes > budgetBytes * 9 / 10 ? StepState.Warning : StepState.Done, line);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Complete(data, StepState.Failed, "Папка недоступна: " + exception.Message);
        }

        var folders = Steps[2];
        try
        {
            Directory.CreateDirectory(_paths.WorkspaceDirectory);
            Directory.CreateDirectory(_paths.LogsDirectory);
            Complete(folders, StepState.Done, "workspace и logs в " + _paths.Root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Complete(folders, StepState.Failed, exception.Message);
        }

        Steps[3].State = StepState.Running;
        Steps[4].State = StepState.Running;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var bybit = ExchangePing.PingAsync(ExchangePing.BybitTimeUrl, timeout.Token);
        var binance = ExchangePing.PingAsync(ExchangePing.BinanceTimeUrl, timeout.Token);
        CompletePing(Steps[3], await bybit);
        CompletePing(Steps[4], await binance);

        Complete(Steps[5], StepState.Done, "Главное окно этапа 1А. График появится в этапе 1Б.");
        await Task.Delay(TimeSpan.FromMilliseconds(700));
        Finish();
    }

    private void CompletePing(StartupStepViewModel step, PingResult result) =>
        Complete(step, result.State == PingState.Ok ? StepState.Done : StepState.Warning,
            result.State == PingState.Ok ? result.Text + " (подключение к потокам — этап 2Б)" : result.Text + " — проверим позже");

    private void Complete(StartupStepViewModel step, StepState state, string detail)
    {
        step.Detail = detail;
        step.State = state;
        _completed++;
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(ProgressText));
    }

    private void Finish()
    {
        if (_finished)
        {
            return;
        }

        _finished = true;
        Completed?.Invoke();
    }
}
