using System.Net;
using System.Text;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;

namespace QuantumBook.Exchanges.Archive;

public enum ArchiveFetchState
{
    Ok = 1,
    /// <summary>404: архив за этот день ещё не опубликован (Binance — около 09:00 UTC следующего дня).</summary>
    NotPublished,
    /// <summary>403/418/429: биржа ограничила; не обходим, ждём Retry-After.</summary>
    Limited,
    Failed,
}

public sealed record ArchiveFetch(ArchiveFetchState State, string? Message, TimeSpan? RetryAfter = null);

/// <summary>Скачивание дневных архивов: большие файлы (десятки МБ) — на диск, с отдельным длинным тайм-аутом.</summary>
public sealed class ArchiveDownloader : IDisposable
{
    private readonly HttpClient _http;

    public ArchiveDownloader(HttpMessageHandler? handler = null, string userAgent = "QuantumBook/0.1")
    {
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromMinutes(15);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
    }

    public async Task<ArchiveFetch> DownloadAsync(Uri uri, string targetPath, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(uri);
        try
        {
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
            if (Check(response) is { } problem) return problem;
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            var file = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
            await using (file.ConfigureAwait(false))
            {
                await response.Content.CopyToAsync(file, cancel).ConfigureAwait(false);
            }

            return new ArchiveFetch(ArchiveFetchState.Ok, null);
        }
        catch (HttpRequestException exception)
        {
            return new ArchiveFetch(ArchiveFetchState.Failed, exception.Message);
        }
        catch (TaskCanceledException) when (!cancel.IsCancellationRequested)
        {
            return new ArchiveFetch(ArchiveFetchState.Failed, "время ожидания истекло");
        }
    }

    public async Task<(ArchiveFetch Fetch, string? Text)> GetTextAsync(Uri uri, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(uri);
        try
        {
            using var response = await _http.GetAsync(uri, cancel).ConfigureAwait(false);
            if (Check(response) is { } problem) return (problem, null);
            return (new ArchiveFetch(ArchiveFetchState.Ok, null), await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false));
        }
        catch (HttpRequestException exception)
        {
            return (new ArchiveFetch(ArchiveFetchState.Failed, exception.Message), null);
        }
        catch (TaskCanceledException) when (!cancel.IsCancellationRequested)
        {
            return (new ArchiveFetch(ArchiveFetchState.Failed, "время ожидания истекло"), null);
        }
    }

    private static ArchiveFetch? Check(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        if (response.StatusCode == HttpStatusCode.NotFound) return new ArchiveFetch(ArchiveFetchState.NotPublished, "архив за этот день ещё не опубликован");
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden || status == 418)
        {
            var retry = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1);
            return new ArchiveFetch(ArchiveFetchState.Limited, $"HTTP {status}: биржа ограничила запросы, повтор не раньше чем через {retry.TotalSeconds:0} с", retry);
        }

        return response.IsSuccessStatusCode ? null : new ArchiveFetch(ArchiveFetchState.Failed, $"HTTP {status}");
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>Итог запуска «Проверить полноту»: отчёт или причина, почему его нет.</summary>
public sealed record CompletenessRun(ArchiveFetch Fetch, CompletenessResult? Result, string? ReportPath);

/// <summary>
/// «Проверить полноту за вчера»: скачать архив дня (Binance — с проверкой SHA-256), прочитать наши сделки из
/// сырого журнала тем же декодером, что вживую, сверить и записать отчёт Markdown. Временный архив удаляется.
/// </summary>
public static class CompletenessRunner
{
    /// <summary>Запас по времени получения вокруг дня: кадр, полученный после полуночи, может нести сделку прошлого дня.</summary>
    public const long JournalMarginUs = 10L * 60 * 1_000_000;

    public static async Task<CompletenessRun> RunAsync(
        InstrumentSpec spec,
        DateOnly day,
        Func<long, long, IEnumerable<RawFrame>> journal,
        ArchiveDownloader downloader,
        string tempDirectory,
        string reportDirectory,
        IProgress<string>? progress = null,
        CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(downloader);
        var uri = TradeArchives.DailyUri(spec.Id, day);
        var temp = Path.Combine(tempDirectory, Path.GetFileName(uri.AbsolutePath));
        try
        {
            progress?.Report($"Скачиваю {uri}");
            var fetch = await downloader.DownloadAsync(uri, temp, cancel).ConfigureAwait(false);
            if (fetch.State != ArchiveFetchState.Ok) return new CompletenessRun(fetch, null, null);

            using var file = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            string? checksum = null;
            if (TradeArchives.ChecksumUri(spec.Id, day) is { } checksumUri)
            {
                var (checksumFetch, text) = await downloader.GetTextAsync(checksumUri, cancel).ConfigureAwait(false);
                if (checksumFetch.State != ArchiveFetchState.Ok || text is null)
                {
                    checksum = "контрольная сумма недоступна: " + checksumFetch.Message;
                }
                else if (TradeArchives.ChecksumMatches(file, text))
                {
                    checksum = "SHA-256 совпала";
                }
                else
                {
                    return new CompletenessRun(new ArchiveFetch(ArchiveFetchState.Failed, "SHA-256 архива не совпала с CHECKSUM биржи — файл повреждён"), null, null);
                }
            }

            progress?.Report("Читаю нашу запись из журнала");
            var dayStart = Completeness.DayStartUs(day);
            var ours = Completeness.CollectOurs(spec, day, journal(dayStart - JournalMarginUs, dayStart + 86_400_000_000L + JournalMarginUs));

            progress?.Report("Сверяю с архивом");
            var stats = new ArchiveParseStats();
            var result = Completeness.Compare(spec, day, TradeArchives.Read(spec, file, stats), ours, stats, uri.ToString(), checksum);

            Directory.CreateDirectory(reportDirectory);
            var report = Path.Combine(reportDirectory, $"completeness-{CanonicalNames.Of(spec.Id.Venue)}-{spec.Id.Symbol}-{day:yyyy-MM-dd}.md");
            await File.WriteAllTextAsync(report, Completeness.ToMarkdown(result), new UTF8Encoding(false), cancel).ConfigureAwait(false);
            return new CompletenessRun(fetch, result, report);
        }
        finally
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch (IOException)
            {
            }
        }
    }
}
