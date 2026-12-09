using System.Text.Json;
using QuantumBook.Core.Common;

namespace QuantumBook.Core.Updates;

/// <summary>
/// <c>app\recorder.json</c>: какая версия сейчас пишет рынок (ADR-0014). Пишет процесс записи при запуске и удаляет
/// при выходе. Обновления не удаляют папку этой версии, пока она работает.
/// </summary>
public sealed record RecorderInfo(int ProcessId, string Exe, string Version, int Run, DateTimeOffset Started)
{
    public const string FileName = "recorder.json";

    public static string PathIn(string appDirectory) => Path.Combine(appDirectory, FileName);

    public static RecorderInfo? Read(string appDirectory)
    {
        var path = PathIn(appDirectory);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<RecorderInfo>(File.ReadAllBytes(path), JsonFile.Options);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Write(string appDirectory) => JsonFile.WriteAtomic(PathIn(appDirectory), this);

    /// <summary>Удаляет файл, только если он от этого процесса (новая версия могла уже записать свой).</summary>
    public static void Delete(string appDirectory, int processId)
    {
        if (Read(appDirectory) is { } info && info.ProcessId != processId) return;
        try
        {
            File.Delete(PathIn(appDirectory));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
