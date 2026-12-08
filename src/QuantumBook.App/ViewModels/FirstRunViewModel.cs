using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantumBook.App.Services;
using QuantumBook.Core.Common;
using QuantumBook.Core.Profile;

namespace QuantumBook.App.ViewModels;

public sealed record AutoLockOption(int? Minutes, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Первый запуск: создание профиля владельца и выбор папки данных.</summary>
public sealed class FirstRunViewModel : PasswordFormViewModel, IDisposable
{
    private readonly TimeProvider _time;
    private readonly Func<Task<string?>> _pickFolder;
    private string _name;
    private string _dataPath;
    private string _budgetText;
    private string _freeSpace = string.Empty;
    private string? _error;
    private bool _busy;
    private bool _useHello;
    private bool _helloAvailable;
    private string? _helloReason;
    private bool _lockWithWindows = true;
    private AutoLockOption _autoLock;
    private CancellationTokenSource? _measure;

    public FirstRunViewModel(QuantumPaths paths, AppSettings defaults, TimeProvider time, Func<Task<string?>> pickFolder)
    {
        _time = time;
        _pickFolder = pickFolder;
        _name = "ADK";
        _dataPath = defaults.DataPath;
        _budgetText = defaults.DiskBudgetGb.ToString(CultureInfo.InvariantCulture);
        Paths = paths;
        AutoLockOptions = [new(5, "Через 5 минут"), new(15, "Через 15 минут"), new(60, "Через 1 час"), new(null, "Не блокировать")];
        _autoLock = AutoLockOptions[1];
        CreateCommand = new AsyncRelayCommand(CreateAsync, () => !IsBusy);
        BrowseCommand = new AsyncRelayCommand(BrowseAsync);
        _ = UpdateFreeSpaceAsync();
    }

    /// <summary>Профиль и настройки готовы к сохранению.</summary>
    public event Action<OwnerProfile, AppSettings>? Created;

    public QuantumPaths Paths { get; }
    public IReadOnlyList<AutoLockOption> AutoLockOptions { get; }
    public AsyncRelayCommand CreateCommand { get; }
    public AsyncRelayCommand BrowseCommand { get; }

    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    public string DataPath
    {
        get => _dataPath;
        set
        {
            if (SetProperty(ref _dataPath, value))
            {
                _ = UpdateFreeSpaceAsync();
            }
        }
    }

    public string BudgetText
    {
        get => _budgetText;
        set => SetProperty(ref _budgetText, value);
    }

    public string FreeSpace
    {
        get => _freeSpace;
        private set => SetProperty(ref _freeSpace, value);
    }

    public AutoLockOption AutoLock
    {
        get => _autoLock;
        set => SetProperty(ref _autoLock, value);
    }

    public bool UseHello
    {
        get => _useHello;
        set => SetProperty(ref _useHello, value);
    }

    public bool HelloAvailable
    {
        get => _helloAvailable;
        private set => SetProperty(ref _helloAvailable, value);
    }

    public string? HelloReason
    {
        get => _helloReason;
        private set
        {
            if (SetProperty(ref _helloReason, value))
            {
                OnPropertyChanged(nameof(HasHelloReason));
            }
        }
    }

    public bool HasHelloReason => !string.IsNullOrEmpty(HelloReason);

    public bool LockWithWindows
    {
        get => _lockWithWindows;
        set => SetProperty(ref _lockWithWindows, value);
    }

    public string? Error
    {
        get => _error;
        private set
        {
            if (SetProperty(ref _error, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrEmpty(Error);

    public bool IsBusy
    {
        get => _busy;
        private set
        {
            if (SetProperty(ref _busy, value))
            {
                OnPropertyChanged(nameof(CreateButtonText));
                CreateCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string CreateButtonText => IsBusy ? "Создаём профиль…" : "Создать профиль и войти";

    public async Task InitializeAsync()
    {
        var hello = await WindowsHello.CheckAsync();
        HelloAvailable = hello.Available;
        HelloReason = hello.Available ? null : hello.Reason;
        UseHello = hello.Available;
    }

    protected override void OnPasswordChanged()
    {
        base.OnPasswordChanged();
        Error = null;
    }

    private async Task BrowseAsync()
    {
        var folder = await _pickFolder();
        if (!string.IsNullOrEmpty(folder))
        {
            DataPath = folder;
        }
    }

    private async Task UpdateFreeSpaceAsync()
    {
        if (_measure is not null)
        {
            await _measure.CancelAsync();
            _measure.Dispose();
        }

        _measure = new CancellationTokenSource();
        var token = _measure.Token;
        var path = DataPath;
        if (!Path.IsPathFullyQualified(path))
        {
            FreeSpace = "Нужен полный путь";
            return;
        }

        var report = await Task.Run(() => DiskUsage.Measure(path), token);
        if (!token.IsCancellationRequested)
        {
            var root = Path.GetPathRoot(path)?.TrimEnd('\\', '/');
            FreeSpace = report.FreeBytes is not { } free
                ? "Свободное место неизвестно"
                : string.IsNullOrEmpty(root)
                    ? $"Свободно: {Format.Gigabytes(free)} ГБ"
                    : $"Свободно на {root}: {Format.Gigabytes(free)} ГБ";
        }
    }

    private async Task CreateAsync()
    {
        var problem = Validate(out var budget);
        if (problem is not null)
        {
            Error = problem;
            return;
        }

        IsBusy = true;
        try
        {
            var name = Name;
            var password = Password;
            var useHello = UseHello && HelloAvailable;
            var minutes = AutoLock.Minutes;
            var lockWithWindows = LockWithWindows;
            var profile = await Task.Run(() => OwnerAuthService.CreateProfile(name, password, useHello, minutes, lockWithWindows, _time));
            var settings = AppSettings.Default(Paths) with { DataPath = Path.GetFullPath(DataPath), DiskBudgetGb = budget };
            Created?.Invoke(profile, settings);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Error = exception.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private string? Validate(out int budget)
    {
        budget = 0;
        var name = Name.Trim();
        if (name.Length == 0 || name.Length > OwnerProfile.MaxNameLength)
        {
            return $"Имя профиля: от 1 до {OwnerProfile.MaxNameLength} символов.";
        }

        var passwordProblem = Problem();
        if (passwordProblem is not null)
        {
            return passwordProblem;
        }

        if (!Path.IsPathFullyQualified(DataPath))
        {
            return "Папка данных: укажите полный путь, например C:\\Quantum Book\\data.";
        }

        if (!int.TryParse(BudgetText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out budget)
            || budget < AppSettings.MinDiskBudgetGb || budget > AppSettings.MaxDiskBudgetGb)
        {
            return $"Бюджет диска: целое число от {AppSettings.MinDiskBudgetGb} до {AppSettings.MaxDiskBudgetGb} ГБ.";
        }

        return null;
    }

    public void Dispose()
    {
        _measure?.Cancel();
        _measure?.Dispose();
        _measure = null;
    }
}
