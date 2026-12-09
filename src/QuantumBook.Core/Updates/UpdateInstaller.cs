using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using QuantumBook.Core.Common;

namespace QuantumBook.Core.Updates;

/// <summary>Состояние обновлений: <c>C:\Quantum Book\app\update.json</c>.</summary>
public sealed record UpdateState
{
    public const string FileName = "update.json";

    public int Version { get; init; } = 1;

    /// <summary><c>main</c> или <c>prN</c>.</summary>
    public string Channel { get; init; } = UpdateChannel.Main;

    /// <summary>Установленная, но ещё не запущенная сборка (тег), её exe.</summary>
    public string? PendingTag { get; init; }

    public string? PendingExe { get; init; }

    public DateTimeOffset? LastCheck { get; init; }

    public string? LastError { get; init; }

    public static string PathIn(string appDirectory) => Path.Combine(appDirectory, FileName);

    public static UpdateState Read(string appDirectory)
    {
        var path = PathIn(appDirectory);
        try
        {
            if (!File.Exists(path)) return new UpdateState();
            var state = System.Text.Json.JsonSerializer.Deserialize<UpdateState>(File.ReadAllBytes(path), JsonFile.Options) ?? new UpdateState();
            return UpdateChannel.IsValid(state.Channel) ? state : state with { Channel = UpdateChannel.Main };
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            return new UpdateState();
        }
    }

    public void Write(string appDirectory) => JsonFile.WriteAtomic(PathIn(appDirectory), this);
}

public sealed class UpdateException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Скачивание и установка сборки в <c>app\versions\{тег}\</c>: проверка SHA-256, распаковка во временную папку и
/// переименование одним шагом. Работающую версию не трогает.
/// </summary>
public sealed class UpdateInstaller(HttpClient http, string appDirectory)
{
    public const string ExeName = "QuantumBook.exe";

    public string VersionsDirectory { get; } = Path.Combine(appDirectory, "versions");

    public string DirectoryOf(string tag) => Path.Combine(VersionsDirectory, tag);

    /// <summary>Папка сборки готова: есть exe и <c>build.json</c> с тем же номером.</summary>
    public static bool IsComplete(string directory, int run) =>
        File.Exists(Path.Combine(directory, ExeName)) && BuildInfo.Read(directory)?.Run == run;

    public async Task<string> InstallAsync(ReleaseBuild build, IProgress<string>? progress, CancellationToken cancel)
    {
        var target = DirectoryOf(build.Tag);
        if (IsComplete(target, build.Run)) return Path.Combine(target, ExeName);

        Directory.CreateDirectory(VersionsDirectory);
        progress?.Report($"Сборка {build.Run}: контрольная сумма…");
        var expected = ReleaseCatalog.ParseChecksum(await GetStringAsync(build.ChecksumUri, cancel).ConfigureAwait(false))
            ?? throw new UpdateException("файл контрольной суммы не распознан");

        var zip = Path.Combine(VersionsDirectory, $".download-{build.Tag}.zip");
        var temporary = Path.Combine(VersionsDirectory, $".tmp-{build.Tag}");
        try
        {
            progress?.Report($"Сборка {build.Run}: скачивание {build.ZipBytes / 1024 / 1024} МБ…");
            var actual = await DownloadAsync(build.ZipUri, zip, cancel).ConfigureAwait(false);
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
            {
                throw new UpdateException("контрольная сумма архива не совпала — файл испорчен при скачивании");
            }

            progress?.Report($"Сборка {build.Run}: распаковка…");
            DeleteDirectory(temporary);
            ZipFile.ExtractToDirectory(zip, temporary);
            if (!IsComplete(temporary, build.Run))
            {
                throw new UpdateException("в архиве нет QuantumBook.exe или build.json не совпадает с выпуском");
            }

            DeleteDirectory(target);
            Directory.Move(temporary, target);
            return Path.Combine(target, ExeName);
        }
        finally
        {
            TryDelete(zip);
            DeleteDirectory(temporary);
        }
    }

    /// <summary>
    /// Самая новая целая сборка в <c>app\versions</c> (по номеру сборки CI) — её запускает значок записи «Открыть
    /// Quantum Book» (ADR-0014). <see langword="null"/>, если установленных сборок нет.
    /// </summary>
    public static string? NewestExe(string appDirectory)
    {
        var versions = Path.Combine(appDirectory, "versions");
        if (!Directory.Exists(versions)) return null;
        return Directory.GetDirectories(versions)
            .Select(d => (Path: d, Tag: ReleaseCatalog.TryParseTag(Path.GetFileName(d))))
            .Where(x => x.Tag is not null && IsComplete(x.Path, x.Tag.Value.Run))
            .OrderByDescending(x => x.Tag!.Value.Run)
            .Select(x => Path.Combine(x.Path, ExeName))
            .FirstOrDefault();
    }

    /// <summary>
    /// Оставляет <paramref name="keep"/> самых новых сборок; папки работающей и ожидающей версии не удаляются никогда.
    /// Занятые файлы пропускаются. Возвращает удалённые теги.
    /// </summary>
    public IReadOnlyList<string> Prune(int keep, params string?[] protectedDirectories)
    {
        if (!Directory.Exists(VersionsDirectory)) return [];
        var protect = protectedDirectories.Where(d => d is not null).Select(d => Path.GetFullPath(d!).TrimEnd(Path.DirectorySeparatorChar)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var builds = Directory.GetDirectories(VersionsDirectory)
            .Select(d => (Path: d, Tag: ReleaseCatalog.TryParseTag(Path.GetFileName(d))))
            .Where(x => x.Tag is not null)
            .OrderByDescending(x => x.Tag!.Value.Run)
            .ToList();
        var removed = new List<string>();
        foreach (var (path, _) in builds.Skip(keep))
        {
            if (protect.Contains(Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar))) continue;
            try
            {
                Directory.Delete(path, recursive: true);
                removed.Add(Path.GetFileName(path));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Файлы заняты (версия запущена) — удалим при следующей проверке.
            }
        }

        return removed;
    }

    private async Task<string> GetStringAsync(Uri uri, CancellationToken cancel)
    {
        using var response = await http.GetAsync(uri, cancel).ConfigureAwait(false);
        EnsureSuccess(response, uri);
        return await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
    }

    private async Task<string> DownloadAsync(Uri uri, string path, CancellationToken cancel)
    {
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
        EnsureSuccess(response, uri);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var source = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
        await using (source.ConfigureAwait(false))
        {
            var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
            await using (file.ConfigureAwait(false))
            {
                var buffer = new byte[1 << 16];
                int read;
                while ((read = await source.ReadAsync(buffer, cancel).ConfigureAwait(false)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
                }
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static void EnsureSuccess(HttpResponseMessage response, Uri uri)
    {
        if (response.IsSuccessStatusCode) return;
        var wait = RetryAfter(response.Headers);
        var code = (int)response.StatusCode;
        throw new UpdateException(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
            ? $"GitHub ограничил запросы ({code}){(wait is { } w ? $", повтор не раньше чем через {Math.Ceiling(w.TotalMinutes)} мин" : string.Empty)}"
            : $"{uri.Host} ответил {code}");
    }

    private static TimeSpan? RetryAfter(HttpResponseHeaders headers) =>
        headers.RetryAfter?.Delta;

    private static void DeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
