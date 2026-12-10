using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Net;
using System.Security.Cryptography;
using QuantumBook.MarketData.Instruments;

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

/// <summary>
/// Скачивание дневных архивов: большие файлы (десятки МБ) — на диск. Тайм-ауты: ответ — 15 мин, тело — нет данных
/// дольше <c>idleTimeout</c> (2 мин) или всё скачивание дольше часа: соединение, умершее после сна ПК или смены сети,
/// не держит сверку вечно.
/// </summary>
public sealed class ArchiveDownloader : IDisposable
{
    /// <summary>Без Retry-After ограничение биржи ждём столько (не обходим и не торопимся).</summary>
    public static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan TotalTimeout = TimeSpan.FromHours(1);

    private readonly HttpClient _http;
    private readonly TimeSpan _idleTimeout;
    private readonly TimeProvider _time;

    public ArchiveDownloader(HttpMessageHandler? handler = null, string userAgent = "QuantumBook/0.1", TimeSpan? idleTimeout = null, TimeProvider? time = null)
    {
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromMinutes(15);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        _idleTimeout = idleTimeout ?? TimeSpan.FromMinutes(2);
        _time = time ?? TimeProvider.System;
    }

    public async Task<ArchiveFetch> DownloadAsync(Uri uri, string targetPath, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(uri);
        using var total = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        total.CancelAfter(TotalTimeout);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(total.Token);
        try
        {
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
            if (Check(response) is { } problem) return problem;
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            var file = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
            await using (file.ConfigureAwait(false))
            {
                var body = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
                await using (body.ConfigureAwait(false))
                {
                    var buffer = new byte[1 << 16];
                    while (true)
                    {
                        idle.CancelAfter(_idleTimeout); // каждый кусок заново: ждём не дольше паузы, а не всего файла
                        var read = await body.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                        if (read == 0) break;
                        await file.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
                    }
                }
            }

            return new ArchiveFetch(ArchiveFetchState.Ok, null);
        }
        catch (HttpRequestException exception)
        {
            return new ArchiveFetch(ArchiveFetchState.Failed, exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && !cancel.IsCancellationRequested)
        {
            return new ArchiveFetch(ArchiveFetchState.Failed, exception.Message);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            return new ArchiveFetch(ArchiveFetchState.Failed, total.IsCancellationRequested
                ? $"скачивание дольше {TotalTimeout.TotalMinutes:0} мин — прервано"
                : $"нет данных дольше {_idleTimeout.TotalSeconds:0} с — скачивание прервано");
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

    private ArchiveFetch? Check(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        if (response.StatusCode == HttpStatusCode.NotFound) return new ArchiveFetch(ArchiveFetchState.NotPublished, "архив за этот день ещё не опубликован");
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden || status == 418)
        {
            // Retry-After бывает числом секунд или датой; нет его — ждём DefaultRetryAfter.
            var header = response.Headers.RetryAfter;
            var retry = header?.Delta ?? (header?.Date is { } date ? date - _time.GetUtcNow() : DefaultRetryAfter);
            if (retry < TimeSpan.FromSeconds(1)) retry = TimeSpan.FromSeconds(1);
            return new ArchiveFetch(ArchiveFetchState.Limited, $"HTTP {status}: биржа ограничила запросы, повтор не раньше чем через {retry.TotalSeconds:0} с", retry);
        }

        return response.IsSuccessStatusCode ? null : new ArchiveFetch(ArchiveFetchState.Failed, $"HTTP {status}");
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>Скачанный и проверенный дневной архив биржи во временной папке.</summary>
public sealed record DownloadedArchive(Uri Source, string Path, long Bytes, string Sha256, string Check);

/// <summary>
/// Скачивание дневного архива сделок для сверки (план 4А.8): во временную папку, с проверкой целостности — у Binance
/// SHA-256 по <c>.CHECKSUM</c> биржи (без него архив не используется), у Bybit контрольной суммы нет, поэтому GZIP
/// распаковывается целиком (проверка CRC-32 и длины в конце файла). Испорченный файл удаляется.
/// </summary>
public static class ArchiveFetcher
{
    public static async Task<(ArchiveFetch Fetch, DownloadedArchive? Archive)> DownloadAsync(
        InstrumentSpec spec,
        DateOnly day,
        ArchiveDownloader downloader,
        string tempDirectory,
        CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(downloader);
        var uri = TradeArchives.DailyUri(spec.Id, day);
        var temp = Path.Combine(tempDirectory, Path.GetFileName(uri.AbsolutePath));
        var keep = false;
        try
        {
            string? checksumText = null;
            if (TradeArchives.ChecksumUri(spec.Id, day) is { } checksumUri)
            {
                // Сначала контрольная сумма: без неё большой архив качать незачем.
                var (checksumFetch, text) = await downloader.GetTextAsync(checksumUri, cancel).ConfigureAwait(false);
                if (checksumFetch.State != ArchiveFetchState.Ok || text is null)
                {
                    return (checksumFetch with { Message = "контрольная сумма архива: " + checksumFetch.Message }, null);
                }

                checksumText = text;
            }

            var fetch = await downloader.DownloadAsync(uri, temp, cancel).ConfigureAwait(false);
            if (fetch.State != ArchiveFetchState.Ok) return (fetch, null);

            string check;
            string sha;
            long bytes;
            using (var file = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            {
                bytes = file.Length;
                sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancel).ConfigureAwait(false));
                if (checksumText is not null)
                {
                    var expected = checksumText.Trim().Split(' ', 2)[0];
                    if (!string.Equals(expected, sha, StringComparison.OrdinalIgnoreCase))
                    {
                        return (new ArchiveFetch(ArchiveFetchState.Failed, "SHA-256 архива не совпала с CHECKSUM биржи — файл повреждён"), null);
                    }

                    check = "SHA-256 совпала с CHECKSUM биржи";
                }
                else
                {
                    file.Position = 0;
                    if (await GzipProblemAsync(file, cancel).ConfigureAwait(false) is { } gzip)
                    {
                        return (new ArchiveFetch(ArchiveFetchState.Failed, "архив повреждён или обрезан: " + gzip), null);
                    }

                    check = "GZIP цел: CRC-32 и длина совпали с концом файла (контрольной суммы у биржи нет)";
                }
            }

            keep = true;
            return (fetch, new DownloadedArchive(uri, temp, bytes, sha, check));
        }
        finally
        {
            if (!keep) Delete(temp);
        }
    }

    /// <summary>
    /// Целость GZIP из одного куска (так пишет Bybit): распаковка без ошибки, и CRC-32 и длина распакованного совпадают с
    /// последними 8 байтами файла. Одна распаковка до конца этого не ловит: обрезанный файл .NET дочитывает без ошибки.
    /// <see langword="null"/> — цел.
    /// </summary>
    public static async Task<string?> GzipProblemAsync(Stream file, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (file.Length < 18) return "файл короче заголовка GZIP";
        var tail = new byte[8];
        file.Position = file.Length - 8;
        file.ReadExactly(tail);
        var expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(tail);
        var expectedSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(4));
        file.Position = 0;
        var crc = new Crc32();
        long size = 0;
        try
        {
            using var unzip = new GZipStream(file, CompressionMode.Decompress, leaveOpen: true);
            var buffer = new byte[1 << 16];
            int read;
            while ((read = await unzip.ReadAsync(buffer, cancel).ConfigureAwait(false)) > 0)
            {
                crc.Append(buffer.AsSpan(0, read));
                size += read;
            }
        }
        catch (InvalidDataException exception)
        {
            return "GZIP не распаковывается: " + exception.Message;
        }

        if (crc.GetCurrentHashAsUInt32() != expectedCrc || (uint)size != expectedSize)
        {
            return "CRC-32 или длина распакованного не совпали с концом файла (файл обрезан или из нескольких кусков)";
        }

        return null;
    }

    public static void Delete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Останется во временной папке: её чистит следующая сверка и бюджет диска через сутки.
        }
    }
}
