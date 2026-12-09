using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuantumBook.App.Services;
using QuantumBook.Core.Profile;
using QuantumBook.Exchanges.Transport;

namespace QuantumBook.App.ViewModels;

/// <summary>Окно входа: пароль, Windows Hello, пауза после ошибок, сброс профиля.</summary>
public sealed class LoginViewModel : ObservableObject, IDisposable
{
    public const string ResetWord = "СБРОС";

    private readonly OwnerAuthService _auth;
    private readonly Func<nint> _windowHandle;
    private readonly Action _resetProfile;
    private readonly DispatcherTimer _pauseTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private string _password = string.Empty;
    private string? _error;
    private bool _busy;
    private bool _capsLock;
    private bool _helloAvailable;
    private string? _helloReason;
    private bool _resetOpen;
    private string _resetText = string.Empty;
    private string _dataLine = string.Empty;
    private TimeSpan _pause;
    private readonly string _version = Format.Version;

    public LoginViewModel(OwnerAuthService auth, AppSettings settings, bool unlockMode, Func<nint> windowHandle, Action resetProfile)
    {
        _auth = auth;
        _windowHandle = windowHandle;
        _resetProfile = resetProfile;
        IsUnlockMode = unlockMode;
        DataPath = settings.DataPath;
        _dataLine = DataPath + " · подсчёт…";
        DiskBudgetGb = settings.DiskBudgetGb;
        Bybit = new ExchangeStatusViewModel("Bybit", ExchangePing.BybitTimeUrl);
        Binance = new ExchangeStatusViewModel("Binance", ExchangePing.BinanceTimeUrl);
        LoginCommand = new AsyncRelayCommand(LoginAsync, () => CanSubmit);
        HelloCommand = new AsyncRelayCommand(HelloAsync, () => !IsBusy && HelloAvailable);
        ToggleResetCommand = new RelayCommand(() => ResetOpen = !ResetOpen);
        ResetCommand = new RelayCommand(Reset, () => ResetText.Trim() == ResetWord);
        _pauseTimer.Tick += (_, _) => UpdatePause();
        UpdatePause();
    }

    /// <summary>Вход выполнен; аргумент — способ: «password» или «windows-hello».</summary>
    public event Action<string>? Succeeded;

    public bool IsUnlockMode { get; }
    public string Title => IsUnlockMode ? "Приложение заблокировано" : "Quantum Book";
    public string Subtitle => IsUnlockMode ? "Сбор данных продолжается. Войдите, чтобы вернуться." : "ADK Quantum · order flow для криптовалют";
    public string ProfileName => _auth.Profile.Name;
    public string ProfileInitial => _auth.Profile.Name[..1].ToUpper(Format.Russian);
    public string DataPath { get; }
    public int DiskBudgetGb { get; }
    public string VersionLine => _version + " · этап 1А";
    public string AutoLockLine => "Автоблокировка: " + Format.AutoLock(_auth.Profile.AutoLockMinutes);
    public ExchangeStatusViewModel Bybit { get; }
    public ExchangeStatusViewModel Binance { get; }
    public AsyncRelayCommand LoginCommand { get; }
    public AsyncRelayCommand HelloCommand { get; }
    public RelayCommand ToggleResetCommand { get; }
    public RelayCommand ResetCommand { get; }

    public string Password
    {
        get => _password;
        set
        {
            if (SetProperty(ref _password, value))
            {
                if (!IsPaused)
                {
                    Error = null;
                }

                LoginCommand.NotifyCanExecuteChanged();
            }
        }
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
                OnPropertyChanged(nameof(LoginButtonText));
                LoginCommand.NotifyCanExecuteChanged();
                HelloCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool CapsLockOn
    {
        get => _capsLock;
        set => SetProperty(ref _capsLock, value);
    }

    public bool HelloAvailable
    {
        get => _helloAvailable;
        private set
        {
            if (SetProperty(ref _helloAvailable, value))
            {
                HelloCommand.NotifyCanExecuteChanged();
            }
        }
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

    public bool ResetOpen
    {
        get => _resetOpen;
        set => SetProperty(ref _resetOpen, value);
    }

    public string ResetText
    {
        get => _resetText;
        set
        {
            if (SetProperty(ref _resetText, value))
            {
                ResetCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string DataLine
    {
        get => _dataLine;
        private set => SetProperty(ref _dataLine, value);
    }

    public bool IsPaused => _pause > TimeSpan.Zero;
    public string PauseText => IsPaused ? "Пауза " + Format.Countdown(_pause) + "." : string.Empty;
    public bool CanSubmit => !IsBusy && !IsPaused && Password.Length > 0;
    public string LoginButtonText => IsBusy ? "Проверка…" : IsPaused ? "Войти · через " + Format.Countdown(_pause) : "Войти";
    public string PasswordWatermark => IsPaused ? "Ввод пароля откроется через " + Format.Countdown(_pause) : "Введите пароль";

    public async Task InitializeAsync()
    {
        Bybit.Start();
        Binance.Start();
        if (_auth.Profile.WindowsHello)
        {
            var hello = await WindowsHello.CheckAsync();
            HelloAvailable = hello.Available;
            HelloReason = hello.Available ? null : hello.Reason;
        }

        var disk = await DiskUsage.MeasureAsync(DataPath);
        DataLine = $"{DataPath} · {Format.Gigabytes(disk.UsedBytes)} из {DiskBudgetGb} ГБ";
    }

    private async Task LoginAsync()
    {
        IsBusy = true;
        var password = Password;
        LoginResult result;
        try
        {
            result = await Task.Run(() => _auth.TryPassword(password));
        }
        finally
        {
            IsBusy = false;
        }

        Password = string.Empty;
        switch (result.Outcome)
        {
            case LoginOutcome.Success:
                Succeeded?.Invoke("password");
                break;
            case LoginOutcome.WrongPassword:
                Error = result.AttemptsLeft == 1
                    ? "Неверный пароль. До паузы осталась 1 попытка."
                    : $"Неверный пароль. Попыток до паузы: {result.AttemptsLeft}.";
                break;
            case LoginOutcome.Paused:
                Error = "Неверный пароль. Пять ошибок подряд: вход паролем на паузе.";
                UpdatePause();
                break;
        }
    }

    private async Task HelloAsync()
    {
        IsBusy = true;
        try
        {
            var (verified, reason) = await WindowsHello.VerifyAsync(_windowHandle(), "Вход в Quantum Book");
            if (verified)
            {
                _auth.RegisterHelloSuccess();
                Succeeded?.Invoke("windows-hello");
                return;
            }

            _auth.RegisterHelloFailure(reason);
            if (reason != "canceled")
            {
                Error = "Windows Hello не подтвердил вход. Войдите паролем.";
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Reset()
    {
        _auth.LogLock("profile-reset");
        _resetProfile();
    }

    private void UpdatePause()
    {
        _pause = _auth.RemainingPause();
        if (IsPaused)
        {
            _pauseTimer.Start();
        }
        else
        {
            _pauseTimer.Stop();
        }

        OnPropertyChanged(nameof(IsPaused));
        OnPropertyChanged(nameof(PauseText));
        OnPropertyChanged(nameof(LoginButtonText));
        OnPropertyChanged(nameof(PasswordWatermark));
        LoginCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        _pauseTimer.Stop();
        Bybit.Dispose();
        Binance.Dispose();
    }
}
