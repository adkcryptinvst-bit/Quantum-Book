using System.Text.Json;

namespace QuantumBook.Core.Updates;

/// <summary>Итог одной проверки обновлений.</summary>
public sealed record UpdateCheckResult(UpdateState State, string Message, ReleaseBuild? Installed);

/// <summary>
/// Одна проверка: канал (тестовый PR закрыт → рабочий), список выпусков, установка новой сборки, уборка старых.
/// Публичный репозиторий: запросы без ключей, 2 запроса к API GitHub за проверку (лимит — 60 в час).
/// </summary>
public sealed class UpdateChecker(HttpClient http, string appDirectory, BuildInfo current, string? runningDirectory, TimeProvider time)
{
    public const string Repository = "adkcryptinvst-bit/Quantum-Book";
    public static readonly Uri ReleasesUri = new($"https://api.github.com/repos/{Repository}/releases?per_page=100");

    public static Uri PullUri(int number) => new($"https://api.github.com/repos/{Repository}/pulls/{number}");

    public UpdateInstaller Installer { get; } = new(http, appDirectory);

    public async Task<UpdateCheckResult> CheckAsync(IProgress<string>? progress, CancellationToken cancel)
    {
        var state = UpdateState.Read(appDirectory);
        if (current.IsDeveloper)
        {
            return new UpdateCheckResult(state, "сборка разработчика — автообновление выключено", null);
        }

        try
        {
            var channel = state.Channel;
            if (UpdateChannel.PullRequest(channel) is { } pr && !await IsOpenAsync(pr, cancel).ConfigureAwait(false))
            {
                channel = UpdateChannel.Main;
            }

            var builds = ReleaseCatalog.Parse(await GetBytesAsync(ReleasesUri, cancel).ConfigureAwait(false));

            // Ожидающая сборка действительна, пока она новее работающей и её папка цела.
            var pending = state.PendingTag is { } tag && ReleaseCatalog.TryParseTag(tag) is { } p && p.Run > current.Run
                && UpdateInstaller.IsComplete(Installer.DirectoryOf(tag), p.Run) ? p : ((int Run, string Channel)?)null;
            state = state with { Channel = channel, LastCheck = time.GetUtcNow(), LastError = null };
            if (pending is null) state = state with { PendingTag = null, PendingExe = null };
            var floor = Math.Max(current.Run, pending is { } q && q.Channel == channel ? q.Run : 0);
            var candidate = ReleaseCatalog.Choose(builds, channel, floor);

            string message;
            if (candidate is null)
            {
                message = state.PendingTag is null ? "установлена последняя сборка" : $"сборка {state.PendingTag} готова — запустится при следующем запуске";
            }
            else
            {
                var exe = await Installer.InstallAsync(candidate, progress, cancel).ConfigureAwait(false);
                state = state with { PendingTag = candidate.Tag, PendingExe = exe };
                message = $"сборка {candidate.Run} установлена — запустится при следующем запуске";
            }

            // Папку версии, которая сейчас пишет рынок (процесс записи, ADR-0014), не удаляем.
            var recorder = RecorderInfo.Read(appDirectory) is { } info ? Path.GetDirectoryName(info.Exe) : null;
            Installer.Prune(3, runningDirectory, state.PendingExe is { } pendingExe ? Path.GetDirectoryName(pendingExe) : null, recorder);
            state.Write(appDirectory);
            return new UpdateCheckResult(state, message, candidate);
        }
        catch (Exception e) when (!cancel.IsCancellationRequested && e is UpdateException or HttpRequestException or JsonException or IOException or UnauthorizedAccessException or InvalidDataException or TaskCanceledException)
        {
            var reason = e is TaskCanceledException ? "нет ответа (таймаут)" : e.Message;
            state = state with { LastCheck = time.GetUtcNow(), LastError = reason };
            TryWrite(state);
            return new UpdateCheckResult(state, "не удалось проверить обновления: " + reason, null);
        }
    }

    private async Task<bool> IsOpenAsync(int pr, CancellationToken cancel)
    {
        using var document = JsonDocument.Parse(await GetBytesAsync(PullUri(pr), cancel).ConfigureAwait(false));
        return document.RootElement.TryGetProperty("state", out var s) && s.GetString() == "open";
    }

    private async Task<byte[]> GetBytesAsync(Uri uri, CancellationToken cancel)
    {
        using var response = await http.GetAsync(uri, cancel).ConfigureAwait(false);
        UpdateInstaller.EnsureSuccess(response, uri);
        return await response.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false);
    }

    private void TryWrite(UpdateState state)
    {
        try
        {
            state.Write(appDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
