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
using QuantumBook.Recorder;

namespace QuantumBook.App.Services;

/// <summary>
/// Окно Quantum Book (ADR-0014). Порядок окон: первый запуск или вход → подготовка → главное окно; блокировка → вход
/// поверх скрытого главного окна. Рынок пишет отдельный процесс записи: окно запускает его, если он не идёт (ещё до
/// входа, Q16), и получает от него снимки по каналу. Закрытие окна завершает только окно — запись продолжается.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA1001", Justification = "Связь с записью и обновления живут до выхода из окна: освобождаются в Exit.")]
internal sealed class AppFlow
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
    private readonly UpdateService _updates;
    private readonly RecorderLink _recorder;
    private DiagnosticsWindow? _diagnostics;
    private DataWindow? _data;
    private AutoLockTimer? _autoLock;
    private DispatcherTimer? _autoLockCheck;
    private bool _locked;
    private bool _closingMainForReset;
    private bool _sessionHooked;
    private bool _exiting;

    public AppFlow(IClassicDesktopStyleApplicationLifetime desktop)
    {
        _desktop = desktop;
        _updates = new UpdateService(_paths);

        // Перезагрузка Windows сама переводит запись на новую версию: автозапуск указывает на самую новую сборку.
        _updates.Installed += exe =>
        {
            if (OperatingSystem.IsWindows()) Autostart.RetargetIfEnabled(exe);
        };
        _recorder = new RecorderLink(new RecorderClient(RecorderProtocol.PipeName()), TimeSpan.FromMilliseconds(500));
        _desktop.Exit += (_, _) =>
        {
            _exiting = true;
            _recorder.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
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
                StartRecorder();
                ShowLogin(unlock: false);
                break;
            default:
                ShowProblem(loaded);
                break;
        }
    }

    /// <summary>Повторный запуск exe (в том числе щелчок по значку записи у часов): показать текущее окно.</summary>
    public void BringToFront()
    {
        var window = _current;
        if (window is null || _exiting)
        {
            return;
        }

        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Show();
        window.Activate();
    }

    /// <summary>Запускает процесс записи, если он не идёт, и связь с ним.</summary>
    private void StartRecorder()
    {
        var problem = RecorderProcess.EnsureRunning();
        if (problem is not null)
        {
            _log.Write("recorder", "start failed: " + problem);
        }

        _recorder.Start();
    }

    /// <summary>Выход из окна. Запись (отдельный процесс) продолжается.</summary>
    private void ExitApplication()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        _desktop.Shutdown();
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
        StartRecorder();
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

        var mainModel = new MainViewModel(_auth.Profile, () => _settings, _recorder, _updates, () => Lock("manual"), ChangePassword, OpenDiagnostics, OpenData, RestartToNewVersion);
        var main = new MainWindow { DataContext = mainModel };
        _main = main;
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

    private void OpenDiagnostics()
    {
        if (_main is null || _locked)
        {
            return;
        }

        if (_diagnostics is not null)
        {
            _diagnostics.Activate();
            return;
        }

        var model = new DiagnosticsViewModel(_recorder, _updates, RestartToNewVersion);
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

    /// <summary>Окно «Данные» (план 4А.9): одно на программу; закрывается с блокировкой, как «Диагностика».</summary>
    private void OpenData()
    {
        if (_main is null || _locked)
        {
            return;
        }

        if (_data is not null)
        {
            _data.Activate();
            return;
        }

        var budgetGb = _recorder.Latest?.Storage?.Budget is { } budget ? (int)(budget.BudgetBytes >> 30) : _settings.DiskBudgetGb;
        var model = new DataViewModel(_recorder, _updates, budgetGb, SaveBudget, _paths.LogsDirectory);
        var window = new DataWindow { DataContext = model };
        window.Closed += (_, _) =>
        {
            model.Dispose();
            _data = null;
        };
        HookActivity(window);
        _data = window;
        model.Start();
        window.Show(_main);
    }

    /// <summary>
    /// Бюджет диска из окна «Данные» — в настройки: запись берёт его сразу (TD32), а при следующем запуске читает отсюда.
    /// Настройки читаются заново: значок записи мог поменять свои (сон, автозапуск). Файл испорчен — не трогаем, чтобы
    /// не затереть его настройками по умолчанию. <see langword="null"/> — сохранено, иначе почему нет.
    /// </summary>
    private string? SaveBudget(int gb)
    {
        try
        {
            var (current, problem) = _settingsStore.Load();
            if (problem is not null) return problem;
            var next = (File.Exists(_settingsStore.FilePath) ? current : _settings) with { DiskBudgetGb = gb };
            _settingsStore.Save(next);
            _settings = next;
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return exception.Message;
        }
    }

    /// <summary>
    /// Перезапуск окна на установленную новую версию: она стартует и ждёт выхода этой копии. Запись не прерывается —
    /// её обновляет отдельная кнопка «Обновить запись» в «Диагностике».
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

        _main.Hide();
        ShowLogin(unlock: true);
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

    /// <summary>
    /// Показывает окно на переднем плане и закрывает предыдущее (кроме скрытого главного окна). Если владелец закрывает
    /// окно, которое сейчас на переднем плане, окно программы завершается (запись идёт дальше).
    /// </summary>
    private void Present(Window window)
    {
        var previous = _current;
        _current = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_current, window))
            {
                ExitApplication();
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
