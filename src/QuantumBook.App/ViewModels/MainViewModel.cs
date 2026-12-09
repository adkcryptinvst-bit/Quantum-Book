using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantumBook.App.Services;
using QuantumBook.Core.Profile;
using QuantumBook.MarketData.Instruments;
using QuantumBook.Recorder;

namespace QuantumBook.App.ViewModels;

/// <summary>Главное окно: ленты сделок (из процесса записи, ADR-0014), «Диагностика», статус-строка, блокировка, смена пароля.</summary>
internal sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _tapeTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly AppSettings _settings;
    private string _memory = string.Empty;
    private string _disk = string.Empty;
    private readonly string _version = Format.Version;
    private readonly UpdateService _updates;
    private readonly RecorderLink _recorder;
    private string _update = string.Empty;
    private DateTime _measuredAt = DateTime.MinValue;

    public MainViewModel(OwnerProfile profile, AppSettings settings, RecorderLink recorder, UpdateService updates, Action lockNow, Action changePassword, Action openDiagnostics, Action restart)
    {
        _settings = settings;
        _updates = updates;
        _recorder = recorder;
        RestartCommand = new RelayCommand(restart);
        Tapes = [.. MarketHost.Instruments.Select(id => new TapeViewModel(recorder, id.ToString(), $"{VenueName(id.Venue)} · {id.Symbol} perp"))];
        DiagnosticsCommand = new RelayCommand(openDiagnostics);
        _tapeTimer.Tick += (_, _) =>
        {
            foreach (var tape in Tapes) tape.Refresh();
        };
        ProfileName = profile.Name;
        AutoLockText = "Автоблокировка: " + Format.AutoLock(profile.AutoLockMinutes);
        LockCommand = new RelayCommand(lockNow);
        ChangePasswordCommand = new RelayCommand(changePassword);
        _timer.Tick += async (_, _) => await RefreshAsync();
    }

    private static string VenueName(Venue venue) => venue switch
    {
        Venue.Binance => "Binance",
        Venue.Bybit => "Bybit",
        _ => venue.ToString(),
    };

    public string ProfileName { get; }
    public string VersionText => "Quantum Book " + _version;
    public string DataPath => _settings.DataPath;
    public string AutoLockText { get; }
    public RelayCommand LockCommand { get; }
    public RelayCommand ChangePasswordCommand { get; }
    public RelayCommand DiagnosticsCommand { get; }
    public RelayCommand RestartCommand { get; }

    /// <summary>«Новая версия 0.4.61 готова — перезапустить» или пусто.</summary>
    public string UpdateText
    {
        get => _update;
        private set
        {
            if (SetProperty(ref _update, value)) OnPropertyChanged(nameof(HasUpdate));
        }
    }

    public bool HasUpdate => UpdateText.Length > 0;
    public IReadOnlyList<TapeViewModel> Tapes { get; }

    public string MemoryText
    {
        get => _memory;
        private set => SetProperty(ref _memory, value);
    }

    public string DiskText
    {
        get => _disk;
        private set => SetProperty(ref _disk, value);
    }

    public void Start()
    {
        _timer.Start();
        _tapeTimer.Start();
        _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        UpdateText = _updates.PendingVersion is { } version ? $"Новая версия {version} готова — перезапустить" : string.Empty;
        using var process = Process.GetCurrentProcess();
        MemoryText = $"Память: {process.WorkingSet64 / 1024 / 1024} МБ";
        // Объём данных — из каталога хранилища процесса записи (TD2: без обхода 300 ГБ каждые 2 с). Пока каталога нет
        // (запись старой версии или первая проверка ещё не прошла), — обход папки, но не чаще раза в минуту.
        if (_recorder.Latest?.Storage?.Summary is { } summary)
        {
            DiskText = $"Данные: {Format.Gigabytes(summary.TotalBytes)} из {_settings.DiskBudgetGb} ГБ"
                       + (summary.Problems > 0 ? $" · проблем в хранилище: {summary.Problems}" : string.Empty);
        }
        else if (DateTime.UtcNow - _measuredAt >= TimeSpan.FromMinutes(1))
        {
            _measuredAt = DateTime.UtcNow;
            var disk = await DiskUsage.MeasureAsync(_settings.DataPath);
            DiskText = $"Данные: {Format.Gigabytes(disk.UsedBytes)} из {_settings.DiskBudgetGb} ГБ";
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        _tapeTimer.Stop();
    }
}
