using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantumBook.App.Services;
using QuantumBook.Core.Profile;

namespace QuantumBook.App.ViewModels;

/// <summary>Главное окно-заготовка этапа 1А: статус-строка, блокировка, смена пароля.</summary>
public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly AppSettings _settings;
    private string _memory = string.Empty;
    private string _disk = string.Empty;
    private readonly string _version = Format.Version;

    public MainViewModel(OwnerProfile profile, AppSettings settings, Action lockNow, Action changePassword)
    {
        _settings = settings;
        ProfileName = profile.Name;
        AutoLockText = "Автоблокировка: " + Format.AutoLock(profile.AutoLockMinutes);
        LockCommand = new RelayCommand(lockNow);
        ChangePasswordCommand = new RelayCommand(changePassword);
        _timer.Tick += async (_, _) => await RefreshAsync();
    }

    public string ProfileName { get; }
    public string VersionText => "Quantum Book " + _version;
    public string DataPath => _settings.DataPath;
    public string AutoLockText { get; }
    public RelayCommand LockCommand { get; }
    public RelayCommand ChangePasswordCommand { get; }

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
        _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        using var process = Process.GetCurrentProcess();
        MemoryText = $"Память: {process.WorkingSet64 / 1024 / 1024} МБ";
        var disk = await DiskUsage.MeasureAsync(_settings.DataPath);
        DiskText = $"Данные: {Format.Gigabytes(disk.UsedBytes)} из {_settings.DiskBudgetGb} ГБ";
    }

    public void Dispose() => _timer.Stop();
}
