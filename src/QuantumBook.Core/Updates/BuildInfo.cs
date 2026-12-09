using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QuantumBook.Core.Updates;

/// <summary>
/// Сведения о сборке из <c>build.json</c> рядом с exe (пишет CI). Нет файла — сборка разработчика:
/// автообновление выключено.
/// </summary>
public sealed record BuildInfo(int Run, string Channel, string Version, string Commit)
{
    public const string FileName = "build.json";

    /// <summary>Сборка разработчика (собрана не в CI).</summary>
    public static readonly BuildInfo Developer = new(0, "dev", "dev", string.Empty);

    public bool IsDeveloper => Run <= 0;

    /// <summary>Номер PR для тестовой сборки или <c>null</c> для рабочей.</summary>
    public int? PullRequest => UpdateChannel.PullRequest(Channel);

    public string ShortCommit => Commit.Length > 7 ? Commit[..7] : Commit;

    /// <summary>Текст для строки состояния: «0.4.57 · PR #8 · a1b2c3d».</summary>
    public string Describe() => IsDeveloper
        ? "сборка разработчика"
        : PullRequest is { } pr
            ? string.Create(CultureInfo.InvariantCulture, $"{Version} · тестовая PR #{pr} · {ShortCommit}")
            : string.Create(CultureInfo.InvariantCulture, $"{Version} · {ShortCommit}");

    /// <summary>Читает <c>build.json</c> из папки; при отсутствии или ошибке формата — <c>null</c>.</summary>
    public static BuildInfo? Read(string directory)
    {
        var path = Path.Combine(directory, FileName);
        if (!File.Exists(path)) return null;
        try
        {
            var bytes = File.ReadAllBytes(path);
            var json = bytes.AsMemory();
            if (json.Span.StartsWith("\uFEFF"u8)) json = json[3..];
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var run = root.GetProperty("run").GetInt32();
            var channel = root.GetProperty("channel").GetString() ?? string.Empty;
            var version = root.GetProperty("version").GetString() ?? string.Empty;
            var commit = root.TryGetProperty("commit", out var c) ? c.GetString() ?? string.Empty : string.Empty;
            return run > 0 && UpdateChannel.IsValid(channel) && version.Length > 0 ? new BuildInfo(run, channel, version, commit) : null;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or IOException)
        {
            return null;
        }
    }
}

/// <summary>Канал обновлений: <c>main</c> — рабочие сборки, <c>prN</c> — тестовые сборки PR номер N.</summary>
public static partial class UpdateChannel
{
    public const string Main = "main";

    public static bool IsValid(string channel) => channel == Main || PullRequest(channel) is not null;

    public static int? PullRequest(string channel)
    {
        var match = PrPattern().Match(channel);
        return match.Success && int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
    }

    public static string ForPullRequest(int number) => string.Create(CultureInfo.InvariantCulture, $"pr{number}");

    public static string Describe(string channel) => PullRequest(channel) is { } pr
        ? string.Create(CultureInfo.InvariantCulture, $"тестовые сборки PR #{pr}")
        : "рабочие сборки (main)";

    [GeneratedRegex("^pr([0-9]{1,6})$", RegexOptions.CultureInvariant)]
    private static partial Regex PrPattern();
}
