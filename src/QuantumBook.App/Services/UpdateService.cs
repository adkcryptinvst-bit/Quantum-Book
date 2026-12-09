using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using QuantumBook.Core.Common;
using QuantumBook.Core.Updates;

namespace QuantumBook.App.Services;

/// <summary>
/// Автообновление (этап 4.0): раз в 30 минут проверяет выпуски GitHub, скачивает новую сборку своего канала в
/// <c>app\versions\</c> и переключает ярлык. Работающую версию не трогает: новая запускается при следующем запуске
/// или по кнопке «Перезапустить на новую версию».
/// </summary>
internal sealed class UpdateService : IAsyncDisposable
{
    private static readonly TimeSpan FirstCheck = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(30);

    private readonly HttpClient _http;
    private readonly UpdateChecker _checker;
    private readonly string _appDirectory;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Task? _loop;
    private string _status;
    private UpdateState _state;

    public UpdateService(QuantumPaths paths)
    {
        _appDirectory = paths.AppDirectory;
        var running = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        Current = BuildInfo.Read(running) ?? BuildInfo.Developer;
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("QuantumBook-Updater", Current.IsDeveloper ? "dev" : Current.Version));
        _checker = new UpdateChecker(_http, _appDirectory, Current, running, TimeProvider.System);
        _state = UpdateState.Read(_appDirectory);
        _status = Current.IsDeveloper ? "сборка разработчика — автообновление выключено" : "первая проверка — через минуту после запуска";
    }

    public BuildInfo Current { get; }

    /// <summary>Новая сборка установлена (путь к exe); вызывается из фонового потока.</summary>
    public event Action<string>? Installed;

    public string Status => Volatile.Read(ref _status);

    public UpdateState State => Volatile.Read(ref _state);

    /// <summary>Готовая к запуску новая сборка (exe существует и новее работающей).</summary>
    public string? PendingExe => State is { PendingExe: { } exe, PendingTag: { } tag } && File.Exists(exe)
        && ReleaseCatalog.TryParseTag(tag) is { } parsed && parsed.Run > Current.Run ? exe : null;

    public string? PendingVersion => PendingExe is { } exe ? BuildInfo.Read(Path.GetDirectoryName(exe)!)?.Version : null;

    public void Start()
    {
        if (Current.IsDeveloper || _loop is not null) return;
        _loop = LoopAsync(_stop.Token);
    }

    public async Task CheckNowAsync()
    {
        if (Current.IsDeveloper) return;
        await CheckAsync(_stop.Token).ConfigureAwait(false);
    }

    /// <summary>Запускает новую версию; она дождётся выхода этой копии (журнал успевает дописаться).</summary>
    public bool LaunchPending()
    {
        if (PendingExe is not { } exe) return false;
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
        start.ArgumentList.Add(UpdateCommands.WaitPid);
        start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        using var process = Process.Start(start);
        return process is not null;
    }

    private async Task LoopAsync(CancellationToken cancel)
    {
        try
        {
            await Task.Delay(FirstCheck, cancel).ConfigureAwait(false);
            while (!cancel.IsCancellationRequested)
            {
                await CheckAsync(cancel).ConfigureAwait(false);
                await Task.Delay(Every, cancel).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task CheckAsync(CancellationToken cancel)
    {
        if (!await _gate.WaitAsync(0, cancel).ConfigureAwait(false)) return;
        try
        {
            Volatile.Write(ref _status, "проверяю…");
            var progress = new Progress<string>(message => Volatile.Write(ref _status, message));
            var result = await _checker.CheckAsync(progress, cancel).ConfigureAwait(false);
            var message = result.Message;
            if (result.Installed is not null && result.State.PendingExe is { } exe && OperatingSystem.IsWindows())
            {
                var failed = Shortcuts.PointTo(exe, _appDirectory);
                if (failed.Count > 0) message += " · ярлык не обновлён: " + string.Join("; ", failed);
            }

            Volatile.Write(ref _state, result.State);
            if (result.Installed is not null && result.State.PendingExe is { } installed) Installed?.Invoke(installed);
            Volatile.Write(ref _status, message);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is { } loop)
        {
            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }

        _http.Dispose();
        _stop.Dispose();
        _gate.Dispose();
    }
}

/// <summary>
/// Команды exe для установки: <c>--activate [--channel main|prN]</c> (ярлыки на эту сборку и канал обновлений;
/// вызывает <c>scripts\update.ps1</c>) и <c>--wait-pid N</c> (дождаться выхода старой копии при перезапуске).
/// </summary>
internal static class UpdateCommands
{
    public const string Activate = "--activate";
    public const string Channel = "--channel";
    public const string WaitPid = "--wait-pid";

    public static string? Value(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    /// <summary>Ярлыки и <c>update.json</c> указывают на эту сборку. Код выхода 0 — успех.</summary>
    public static int RunActivate(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return 2;
        var directory = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var build = BuildInfo.Read(directory);
        if (build is null) return 3;
        var paths = QuantumPaths.FromEnvironment();
        var state = UpdateState.Read(paths.AppDirectory);
        var channel = Value(args, Channel) is { } requested && UpdateChannel.IsValid(requested) ? requested : state.Channel;
        var exe = Path.Combine(directory, UpdateInstaller.ExeName);
        state = state with { Channel = channel, PendingTag = Path.GetFileName(directory), PendingExe = exe, LastError = null };
        try
        {
            state.Write(paths.AppDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 4;
        }

        Autostart.RetargetIfEnabled(exe);
        return Shortcuts.PointTo(exe, paths.AppDirectory).Count == 0 ? 0 : 5;
    }

    /// <summary>Ждёт выхода старой копии (не дольше минуты), чтобы она успела дописать журнал и отпустить запуск.</summary>
    public static void WaitForExit(string[] args)
    {
        if (!int.TryParse(Value(args, WaitPid), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) return;
        try
        {
            using var process = Process.GetProcessById(pid);
            process.WaitForExit(TimeSpan.FromMinutes(1));
        }
        catch (ArgumentException)
        {
            // Уже завершилась.
        }
        catch (InvalidOperationException)
        {
        }
    }
}
