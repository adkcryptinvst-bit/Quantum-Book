using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using QuantumBook.Core.Common;
using QuantumBook.Core.Profile;
using QuantumBook.Core.Updates;
using QuantumBook.Recorder;

namespace QuantumBook.App.Services;

/// <summary>
/// Процесс записи (ADR-0014): «QuantumBook.exe --recorder». Без окон, только значок у часов. Держит соединения с
/// биржами, пишет журналы, отвечает окну по каналу, не даёт Windows уснуть, следит за автозапуском. Обновляется
/// только по кнопке «Обновить запись» в окне (или перезагрузкой Windows: автозапуск указывает на новую сборку).
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA1001", Justification = "Сбор, канал и значок живут до выхода процесса записи: освобождаются в Shutdown.")]
internal sealed class RecorderFlow : IRecorderTrayActions
{
    public const string Argument = "--recorder";

    /// <summary>Аргумент автозапуска сборок PR #9 (до разделения): запускает запись, окно не открывается.</summary>
    public const string LegacyAutostartArgument = "--autostart";

    private readonly IClassicDesktopStyleApplicationLifetime _desktop;
    private readonly QuantumPaths _paths = QuantumPaths.FromEnvironment();
    private readonly SettingsStore _settingsStore;
    private AppSettings _settings;
    private MarketHost? _market;
    private RecorderService? _service;
    private RecorderServer? _server;
    private RecorderTray? _tray;
    private bool _exiting;

    public RecorderFlow(IClassicDesktopStyleApplicationLifetime desktop)
    {
        _desktop = desktop;
        _settingsStore = new SettingsStore(_paths);
        _settings = AppSettings.Default(_paths);
        _desktop.Exit += (_, _) => Shutdown();
    }

    public void Start()
    {
        _settings = _settingsStore.Load().Settings;
        var build = BuildInfo.Read(AppContext.BaseDirectory) ?? BuildInfo.Developer;
        var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, UpdateInstaller.ExeName);
        var started = DateTimeOffset.UtcNow;
        var identity = new RecorderIdentity(build.Describe(), build.Run, exe, Environment.ProcessId, started.ToUnixTimeMilliseconds() * 1000);

        Directory.CreateDirectory(_paths.LogsDirectory);
        _market = new MarketHost(_settings.DataPath, _paths.LogsDirectory, build.IsDeveloper ? "dev" : build.Version, _settings.DiskBudgetGb);
        _market.Start();
        _service = new RecorderService(
            _market,
            identity,
            _paths.AppDirectory,
            () => (_settings.KeepAwakeWhileRecording, _settings.StartWithWindows),
            newExe => AfterReply(() => RestartTo(newExe)),
            () => AfterReply(Exit));
        _server = new RecorderServer(RecorderProtocol.PipeName(), _service);
        _server.Start();
        try
        {
            new RecorderInfo(Environment.ProcessId, exe, build.Describe(), build.Run, started).Write(_paths.AppDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Без файла обновления могут удалить папку этой версии только после следующей перезагрузки — запись это не останавливает.
        }

        _tray = new RecorderTray(this, () => _market, _settings.StartWithWindows, _settings.KeepAwakeWhileRecording);
        ApplySettings();
    }

    /// <summary>
    /// Перезапуск и остановка по команде окна — через полсекунды: канал успевает отправить окну ответ «принято»,
    /// иначе окно увидит обрыв связи вместо подтверждения.
    /// </summary>
    private static void AfterReply(Action action) =>
        _ = Task.Delay(TimeSpan.FromMilliseconds(500)).ContinueWith(_ => Dispatcher.UIThread.Post(action), TaskScheduler.Default);

    /// <summary>«Открыть Quantum Book»: самая новая установленная версия окна (или эта же, если других нет).</summary>
    public void OpenWindow()
    {
        var exe = UpdateInstaller.NewestExe(_paths.AppDirectory) ?? Environment.ProcessPath;
        if (exe is null) return;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! });
        }
        catch (Win32Exception)
        {
        }
    }

    public void SetStartWithWindows(bool value) => ChangeSettings(s => s with { StartWithWindows = value });

    public void SetKeepAwake(bool value) => ChangeSettings(s => s with { KeepAwakeWhileRecording = value });

    public void Exit()
    {
        if (_exiting) return;
        _desktop.Shutdown();
    }

    /// <summary>
    /// Настройки читаются заново перед изменением: окно могло их поменять (путь к данным, бюджет диска). Файл не
    /// прочитан или испорчен — настройка действует до выхода, а файл не затирается настройками по умолчанию.
    /// </summary>
    private void ChangeSettings(Func<AppSettings, AppSettings> change)
    {
        var (current, problem) = _settingsStore.Load();
        _settings = change(problem is null && File.Exists(_settingsStore.FilePath) ? current : _settings);
        try
        {
            if (problem is null) _settingsStore.Save(_settings);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Настройка действует до выхода; сохранить не удалось — при следующем запуске будет прежняя.
        }

        ApplySettings();
    }

    /// <summary>Сон Windows и автозапуск по настройкам; автозапуск — на самую новую установленную сборку.</summary>
    private void ApplySettings()
    {
        NativeMethods.KeepSystemAwake(_settings.KeepAwakeWhileRecording && !_exiting);
        var exe = UpdateInstaller.NewestExe(_paths.AppDirectory) ?? Environment.ProcessPath;
        if (OperatingSystem.IsWindows() && exe is not null)
        {
            Autostart.Apply(_settings.StartWithWindows, exe);
        }
    }

    /// <summary>
    /// «Обновить запись»: новая версия стартует в роли записи и ждёт выхода этой (журнал дописывается на диск).
    /// Перерыв записи — 10–20 секунд, он виден в журнале качества.
    /// </summary>
    private void RestartTo(string exe)
    {
        if (_exiting) return;
        try
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
            start.ArgumentList.Add(Argument);
            start.ArgumentList.Add(UpdateCommands.WaitPid);
            start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            using var process = Process.Start(start);
            if (process is null) return;
        }
        catch (Win32Exception)
        {
            return;
        }

        _desktop.Shutdown();
    }

    /// <summary>Остановка: канал закрывается, журналы дописываются на диск (не дольше 10 с), сон снова разрешён.</summary>
    private void Shutdown()
    {
        if (_exiting) return;
        _exiting = true;
        _tray?.Dispose();
        _tray = null;
        _server?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
        _service?.Dispose();
        if (_market is { } market)
        {
            try
            {
                market.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(10));
            }
            catch (AggregateException)
            {
            }
        }

        RecorderInfo.Delete(_paths.AppDirectory, Environment.ProcessId);
        NativeMethods.KeepSystemAwake(false);
    }
}

/// <summary>Запуск процесса записи из окна (если он ещё не идёт).</summary>
internal static class RecorderProcess
{
    /// <summary>Возвращает описание проблемы или <see langword="null"/>, если запись идёт или запущена.</summary>
    public static string? EnsureRunning()
    {
        if (!OperatingSystem.IsWindows()) return "запись работает только в Windows";
        if (SingleInstance.RecorderRunning()) return null;
        var exe = Environment.ProcessPath;
        if (exe is null) return "не найден файл программы";
        try
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
            start.ArgumentList.Add(RecorderFlow.Argument);
            using var process = Process.Start(start);
            return process is null ? "процесс записи не запустился" : null;
        }
        catch (Win32Exception e)
        {
            return e.Message;
        }
    }
}
