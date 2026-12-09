using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Microsoft.Win32;
using QuantumBook.App.ViewModels;
using QuantumBook.App.Views;
using QuantumBook.Core.Common;
using QuantumBook.Core.Profile;
using QuantumBook.Core.Security;

namespace QuantumBook.App.Services;

/// <summary>
/// Порядок окон: первый запуск или вход → подготовка → главное окно; блокировка → вход поверх скрытого главного окна.
/// Запись рынка (этап 4А) идёт с запуска приложения, ещё до входа (Q16), и до явного «Выхода»: закрытие окна
/// сворачивает приложение в значок у часов. Без записи (первый запуск, ошибка профиля) закрытие окна — выход.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA1001", Justification = "Сбор рынка, значок у часов и обновления живут с запуска до выхода из приложения: освобождаются в ExitApplication и в Exit.")]
internal sealed class AppFlow : ITrayActions
{
    private readonly IClassicDesktopStyleApplicationLifetime _desktop;
    private readonly QuantumPaths _paths = QuantumPaths.FromEnvironment();
    private readonly TimeProvider _time = TimeProvider.System;
    private readonly ProfileStore _profiles;
    private readonly SettingsStore _settingsStore;
    private readonly AuthLog _log;
    private AppSettings _settings;
    private OwnerAuthService? _auth;
    private Window? _current;
    private MainWindow? _main;
    private MarketHost? _market;
    private readonly UpdateService _updates;
    private DiagnosticsWindow? _diagnostics;
    private AutoLockTimer? _autoLock;
    private DispatcherTimer? _autoLockCheck;
    private readonly bool _autostarted;
    private TrayController? _tray;
    private bool _locked;
    private bool _closingMainForReset;
    private bool _sessionHooked;
    private bool _exiting;

    public AppFlow(IClassicDesktopStyleApplicationLifetime desktop)
    {
        _desktop = desktop;
        _autostarted = desktop.Args?.Contains(Autostart.Argument) == true;
        _updates = new UpdateService(_paths);
        _updates.Installed += _ => Dispatcher.UIThread.Post(ApplyRecordingSettings);
        _desktop.Exit += (_, _) =>
        {
            _exiting = true;
            if (_market is { } market) StopMarket(market);
            NativeMethods.KeepSystemAwake(false);
            _tray?.Dispose();
            _tray = null;
            _updates.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
        };
        _profiles = new ProfileStore(_paths);
        _settingsStore = new SettingsStore(_paths);
        _log = new AuthLog(_paths, _time);
        _settings = AppSettings.Default(_paths);
    }

    public void Start()
    {
        _updates.Start();
        _settings = _settingsStore.Load().Settings;
        var loaded = _profiles.Load();
        switch (loaded.Status)
        {
            case ProfileLoadStatus.Missing:
                ShowFirstRun();
                break;
            case ProfileLoadStatus.Loaded:
                _auth = new OwnerAuthService(_profiles, loaded.Profile!, _time, _log);

                // Рынок пишется сразу, до входа: данные публичные, вход защищает только окна (Q16).
                StartMarket();
                if (!_autostarted)
                {
                    ShowLogin(unlock: false);
                }

                break;
            default:
                ShowProblem(loaded);
                break;
        }
    }

    /// <summary>Повторный запуск exe и щелчок по значку у часов: показать то окно, которое сейчас уместно.</summary>
    public void BringToFront() => ShowWindow();

    public void ShowWindow()
    {
        if (_exiting)
        {
            return;
        }

        var window = _current;
        if (window is null)
        {
            if (_auth is null)
            {
                return;
            }

            if (_main is null || _locked)
            {
                ShowLogin(unlock: _main is not null);
                return;
            }

            window = _current = _main;
        }

        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Show();
        window.Activate();
    }

    public void ShowDiagnostics()
    {
        ShowWindow();
        if (_main is { IsVisible: true } && !_locked)
        {
            OpenDiagnostics();
        }
    }

    public void Exit() => ExitApplication();

    public void SetStartWithWindows(bool value) => ChangeSettings(_settings with { StartWithWindows = value });

    public void SetKeepAwake(bool value) => ChangeSettings(_settings with { KeepAwakeWhileRecording = value });

    public void SetRunInBackground(bool value) => ChangeSettings(_settings with { RunInBackground = value });

    private bool KeepsRecordingInBackground => _settings.RunInBackground && _market is not null && !_exiting;

    private void ChangeSettings(AppSettings settings)
    {
        _settings = settings;
        try
        {
            _settingsStore.Save(settings);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Настройка действует до выхода; сохранить не удалось — при следующем запуске будет прежняя.
        }

        ApplyRecordingSettings();
    }

    /// <summary>Сон Windows и автозапуск — по настройкам; автозапуск указывает на самую новую установленную версию.</summary>
    private void ApplyRecordingSettings()
    {
        NativeMethods.KeepSystemAwake(_market is not null && _settings.KeepAwakeWhileRecording && !_exiting);
        var exe = _updates.PendingExe ?? Environment.ProcessPath;
        if (OperatingSystem.IsWindows() && exe is not null)
        {
            Autostart.Apply(_settings.StartWithWindows, exe);
        }
    }

    /// <summary>Запуск записи рынка (один раз за работу приложения) и значка у часов.</summary>
    private void StartMarket()
    {
        if (_market is not null || _exiting)
        {
            return;
        }

        _market = new MarketHost(_settings.DataPath, _paths.LogsDirectory);
        _market.Start();
        _tray ??= new TrayController(this, () => _market, _settings.StartWithWindows, _settings.KeepAwakeWhileRecording, _settings.RunInBackground);
        ApplyRecordingSettings();
    }

    /// <summary>Выход: запись дописывается на диск (не дольше 10 с), значок убирается, сон снова разрешён.</summary>
    private void ExitApplication()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        _tray?.Dispose();
        _tray = null;
        if (_market is { } market)
        {
            StopMarket(market);
        }

        NativeMethods.KeepSystemAwake(false);
        _desktop.Shutdown();
    }

    /// <summary>Закрыто окно переднего плана: при идущей записи остаёмся значком у часов, иначе выходим.</summary>
    private void OnForegroundClosed()
    {
        if (_exiting)
        {
            return;
        }

        if (KeepsRecordingInBackground)
        {
            _current = null;
            return;
        }

        ExitApplication();
    }

    private void ShowFirstRun()
    {
        var window = new FirstRunWindow();
        var model = new FirstRunViewModel(_paths, _settings, _time, window.PickFolderAsync);
        model.Created += OnProfileCreated;
        window.DataContext = model;
        window.Closed += (_, _) => model.Dispose();
        Present(window);
        _ = model.InitializeAsync();
    }

    private void OnProfileCreated(OwnerProfile profile, AppSettings settings)
    {
        // Исключения ввода-вывода показывает окно первого запуска.
        SecureFolder.EnsureOwnerOnly(_paths.ProfileDirectory);
        Directory.CreateDirectory(_paths.WorkspaceDirectory);
        Directory.CreateDirectory(_paths.LogsDirectory);
        Directory.CreateDirectory(settings.DataPath);
        _settingsStore.Save(settings);
        _profiles.Save(profile);
        _settings = settings;
        _auth = new OwnerAuthService(_profiles, profile, _time, _log);
        _log.Write("profile", "created");
        ShowStartup("password");
    }

    private void ShowLogin(bool unlock)
    {
        var window = new LoginWindow();
        var model = new LoginViewModel(_auth!, _settings, unlock, () => window.NativeHandle, ResetProfile);
        model.Succeeded += method => OnLoginSucceeded(method, unlock);
        window.DataContext = model;
        window.Closed += (_, _) => model.Dispose();
        Present(window);
        _ = model.InitializeAsync();
    }

    private void OnLoginSucceeded(string method, bool unlock)
    {
        if (!unlock || _main is null)
        {
            ShowStartup(method);
            return;
        }

        _locked = false;
        _autoLock?.RegisterActivity();
        var login = _current;
        _current = _main;
        _main.Show();
        _main.Activate();
        login?.Close();
    }

    private void ShowStartup(string method)
    {
        var window = new StartupWindow();
        var model = new StartupViewModel(_paths, _settings, _auth!.Profile, method, _time);
        model.Completed += OpenMain;
        window.DataContext = model;
        Present(window);
        _ = model.RunAsync();
    }

    private void OpenMain()
    {
        if (_main is not null || _auth is null)
        {
            return;
        }

        // Запись обычно уже идёт с запуска (до входа); после первого запуска профиля — начинается здесь.
        StartMarket();
        var market = _market!;
        var mainModel = new MainViewModel(_auth.Profile, _settings, market, _updates, () => Lock("manual"), ChangePassword, OpenDiagnostics, RestartToNewVersion);
        var main = new MainWindow { DataContext = mainModel };
        _main = main;
        main.Closing += (_, e) =>
        {
            if (_closingMainForReset || !KeepsRecordingInBackground)
            {
                return;
            }

            // Закрытие окна при идущей записи — в значок у часов; остановка записи — только «Выход».
            e.Cancel = true;
            foreach (var owned in main.OwnedWindows.ToList())
            {
                owned.Close();
            }

            main.Hide();
        };
        main.Closed += (_, _) =>
        {
            mainModel.Dispose();
            if (!_closingMainForReset)
            {
                ExitApplication();
            }
        };
        HookActivity(_main);

        var previous = _current;
        _current = _main;
        _desktop.MainWindow = _main;
        _main.Show();
        _main.Activate();
        previous?.Close();

        mainModel.Start();
        StartAutoLock();
        HookWindowsSessionLock();
    }

    /// <summary>Останавливает сбор: дописывает журнал на диск (не дольше 10 с, чтобы выход не зависал).</summary>
    private void StopMarket(MarketHost market)
    {
        if (ReferenceEquals(_market, market)) _market = null;
        try
        {
            market.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
        }
    }

    private void OpenDiagnostics()
    {
        if (_main is null || _market is null || _locked)
        {
            return;
        }

        if (_diagnostics is not null)
        {
            _diagnostics.Activate();
            return;
        }

        var model = new DiagnosticsViewModel(_market, _updates, RestartToNewVersion);
        var window = new DiagnosticsWindow { DataContext = model };
        window.Closed += (_, _) =>
        {
            model.Dispose();
            _diagnostics = null;
        };
        HookActivity(window);
        _diagnostics = window;
        model.Start();
        window.Show(_main);
    }

    /// <summary>
    /// Перезапуск на установленную новую версию: она стартует и ждёт выхода этой копии; эта закрывается как при
    /// закрытии окна (журнал дописывается на диск). Пропуск записи — несколько секунд, он виден в журнале качества.
    /// </summary>
    private void RestartToNewVersion()
    {
        if (_locked || !_updates.LaunchPending())
        {
            return;
        }

        ExitApplication();
    }

    private void Lock(string reason)
    {
        if (_locked || _main is null || _auth is null)
        {
            return;
        }

        _locked = true;
        _auth.LogLock(reason);
        foreach (var owned in _main.OwnedWindows.ToList())
        {
            owned.Close();
        }

        // Окно было свёрнуто в значок у часов — окно входа не всплывает само, оно покажется по щелчку на значке.
        var visible = _main.IsVisible;
        _main.Hide();
        if (visible)
        {
            ShowLogin(unlock: true);
        }
        else
        {
            _current = null;
        }
    }

    private void ResetProfile()
    {
        _profiles.MoveToBackup(_time.GetUtcNow());
        _log.Write("profile", "reset");
        _auth = null;
        _autoLockCheck?.Stop();
        _autoLockCheck = null;
        _autoLock = null;
        _locked = false;
        if (_main is not null)
        {
            _closingMainForReset = true;
            _main.Close();
            _main = null;
            _closingMainForReset = false;
        }

        ShowFirstRun();
    }

    private void ChangePassword()
    {
        if (_auth is null || _main is null)
        {
            return;
        }

        var model = new ChangePasswordViewModel(_auth);
        var window = new ChangePasswordWindow { DataContext = model };
        model.Saved += window.Close;
        HookActivity(window);
        _ = window.ShowDialog(_main);
    }

    private void ShowProblem(ProfileLoadResult result)
    {
        var title = result.Status == ProfileLoadStatus.UnsupportedVersion ? "Профиль от другой версии приложения" : "Профиль не читается";
        var message = $"Причина: {result.Problem}. Приложение файл не изменяло. Верните исправную копию файла или переименуйте его: "
                      + "при следующем запуске будет создан новый профиль. Рыночные данные и раскладки это не затрагивает.";
        var window = new ProblemWindow();
        window.DataContext = new ProblemViewModel(title, message, _profiles.FilePath, window.Close);
        Present(window);
    }

    /// <summary>Показывает окно на переднем плане и закрывает предыдущее (кроме скрытого главного окна).</summary>
    private void Present(Window window)
    {
        var previous = _current;
        _current = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_current, window))
            {
                OnForegroundClosed();
            }
        };
        window.Show();
        window.Activate();
        if (previous is not null && !ReferenceEquals(previous, _main) && !ReferenceEquals(previous, window))
        {
            previous.Close();
        }
    }

    private void StartAutoLock()
    {
        var minutes = _auth?.Profile.AutoLockMinutes;
        _autoLock = new AutoLockTimer(_time, minutes is { } value ? TimeSpan.FromMinutes(value) : null);
        _autoLockCheck = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _autoLockCheck.Tick += (_, _) =>
        {
            if (!_locked && _autoLock is { IsDue: true })
            {
                Lock("auto");
            }
        };
        _autoLockCheck.Start();
    }

    private void HookActivity(Window window)
    {
        void Touch() => _autoLock?.RegisterActivity();
        window.AddHandler(InputElement.PointerMovedEvent, (_, _) => Touch(), RoutingStrategies.Tunnel, handledEventsToo: true);
        window.AddHandler(InputElement.PointerPressedEvent, (_, _) => Touch(), RoutingStrategies.Tunnel, handledEventsToo: true);
        window.AddHandler(InputElement.PointerWheelChangedEvent, (_, _) => Touch(), RoutingStrategies.Tunnel, handledEventsToo: true);
        window.AddHandler(InputElement.KeyDownEvent, (_, _) => Touch(), RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void HookWindowsSessionLock()
    {
        if (_sessionHooked || !OperatingSystem.IsWindows())
        {
            return;
        }

        _sessionHooked = true;
        SystemEvents.SessionSwitch += (_, e) =>
        {
            if (e.Reason == SessionSwitchReason.SessionLock && _auth?.Profile.LockWithWindows == true)
            {
                Dispatcher.UIThread.Post(() => Lock("windows"));
            }
        };
    }
}
