using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QuantumBook.Core.Updates;

/// <summary>Сборка, опубликованная CI как выпуск GitHub с тегом <c>build-{номер}-{канал}</c>.</summary>
public sealed record ReleaseBuild(int Run, string Channel, string Tag, Uri ZipUri, Uri ChecksumUri, long ZipBytes);

/// <summary>Разбор списка выпусков GitHub (<c>GET /repos/{o}/{r}/releases</c>) и выбор новой сборки.</summary>
public static partial class ReleaseCatalog
{
    public const string ZipName = "QuantumBook-win-x64.zip";
    public const string ChecksumName = ZipName + ".sha256";

    public static IReadOnlyList<ReleaseBuild> Parse(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json);
        using var document = JsonDocument.ParseValue(ref reader);
        var result = new List<ReleaseBuild>();
        if (document.RootElement.ValueKind != JsonValueKind.Array) return result;
        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) continue;
            if (!release.TryGetProperty("tag_name", out var tagElement) || tagElement.GetString() is not { } tag) continue;
            if (TryParseTag(tag) is not { } parsed) continue;
            if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) continue;
            Uri? zip = null, checksum = null;
            long size = 0;
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) continue;
                if (name == ZipName)
                {
                    zip = uri;
                    size = asset.TryGetProperty("size", out var s) && s.TryGetInt64(out var bytes) ? bytes : 0;
                }
                else if (name == ChecksumName)
                {
                    checksum = uri;
                }
            }

            if (zip is not null && checksum is not null) result.Add(new ReleaseBuild(parsed.Run, parsed.Channel, tag, zip, checksum, size));
        }

        return result;
    }

    /// <summary>
    /// Самая новая сборка канала, которая новее <paramref name="newerThanRun"/> (номер запуска CI растёт монотонно).
    /// Сборки других каналов не рассматриваются: тестовая сборка одного PR не ставится поверх другого.
    /// </summary>
    public static ReleaseBuild? Choose(IEnumerable<ReleaseBuild> builds, string channel, int newerThanRun) =>
        builds.Where(b => b.Channel == channel && b.Run > newerThanRun).MaxBy(b => b.Run);

    public static (int Run, string Channel)? TryParseTag(string tag)
    {
        var match = TagPattern().Match(tag);
        if (!match.Success) return null;
        if (!int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var run) || run <= 0) return null;
        var channel = match.Groups[2].Value;
        return UpdateChannel.IsValid(channel) ? (run, channel) : null;
    }

    public static string Tag(int run, string channel) => string.Create(CultureInfo.InvariantCulture, $"build-{run}-{channel}");

    /// <summary>Первое слово файла <c>.sha256</c> («хэш  имя»), 64 шестнадцатеричных символа.</summary>
    public static string? ParseChecksum(string text)
    {
        var first = text.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return first is { Length: 64 } && first.All(char.IsAsciiHexDigit) ? first.ToLowerInvariant() : null;
    }

    [GeneratedRegex("^build-([0-9]{1,9})-(main|pr[0-9]{1,6})$", RegexOptions.CultureInvariant)]
    private static partial Regex TagPattern();
}
