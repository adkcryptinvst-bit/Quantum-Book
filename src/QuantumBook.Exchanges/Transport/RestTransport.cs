using System.Collections.Concurrent;
using System.Globalization;
using System.Net;

namespace QuantumBook.Exchanges.Transport;

/// <summary>Ответ REST с временем отправки и получения (для задержки и смещения часов).</summary>
public sealed record RestResponse(int Status, ReadOnlyMemory<byte> Body, long SendTimeUs, long RecvTimeUs, string? Error, TimeSpan? RetryAfter = null)
{
    public bool Ok => Error is null && Status is >= 200 and < 300;
}

/// <summary>Запросы REST к бирже. Абстракция — чтобы тесты подменяли биржу без сети.</summary>
public interface IRestTransport
{
    Task<RestResponse> GetAsync(Uri uri, CancellationToken cancel);

    /// <summary>До какого времени (мкс) хост закрыт ограничением биржи; <c>null</c> — открыт.</summary>
    long? BlockedUntilUs(string host);
}

/// <summary>
/// REST через <see cref="HttpClient"/>. Ограничения бирж не обходим (CLAUDE.md): на 429, 418 и 403 хост закрывается до
/// <c>Retry-After</c> (если заголовка нет — на 60 с), запросы в это время не уходят. Для Binance учитывается вес
/// <c>X-MBX-USED-WEIGHT-1M</c>: при 2 000 из 2 400 — пауза до следующей минуты.
/// </summary>
public sealed class HttpRestTransport : IRestTransport, IDisposable
{
    public const int BinanceWeightSoftLimit = 2_000;

    private readonly HttpClient _http;
    private readonly RecvClock _clock;
    private readonly ConcurrentDictionary<string, long> _blockedUntil = new(StringComparer.OrdinalIgnoreCase);

    public HttpRestTransport(RecvClock clock, string userAgent, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(15);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
    }

    public long? BlockedUntilUs(string host)
        => _blockedUntil.TryGetValue(host, out var until) && until > _clock.NowUs() ? until : null;

    public async Task<RestResponse> GetAsync(Uri uri, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var send = _clock.NowUs();
        if (BlockedUntilUs(uri.Host) is { } blocked)
        {
            var wait = TimeSpan.FromTicks((blocked - send) * 10);
            return new RestResponse(0, ReadOnlyMemory<byte>.Empty, send, send, $"limited by exchange, retry in {wait.TotalSeconds:0} s", wait);
        }

        try
        {
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseContentRead, cancel).ConfigureAwait(false);
            var body = await response.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false);
            var recv = _clock.NowUs();
            var status = (int)response.StatusCode;
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden || status == 418)
            {
                var retry = response.Headers.RetryAfter?.Delta
                    ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.FromUnixTimeMilliseconds(recv / 1000) : (TimeSpan?)null)
                    ?? TimeSpan.FromSeconds(60);
                if (retry < TimeSpan.FromSeconds(1)) retry = TimeSpan.FromSeconds(1);
                Block(uri.Host, recv + (retry.Ticks / 10));
                return new RestResponse(status, body, send, recv, $"HTTP {status}: limited by exchange, retry in {retry.TotalSeconds:0} s", retry);
            }

            if (response.Headers.TryGetValues("X-MBX-USED-WEIGHT-1M", out var weights)
                && int.TryParse(weights.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var weight)
                && weight >= BinanceWeightSoftLimit)
            {
                // Вес считается по минутам: ждём начала следующей минуты.
                var minuteUs = 60_000_000L;
                Block(uri.Host, ((recv / minuteUs) + 1) * minuteUs);
            }

            return response.IsSuccessStatusCode
                ? new RestResponse(status, body, send, recv, null)
                : new RestResponse(status, body, send, recv, $"HTTP {status}");
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException)
        {
            cancel.ThrowIfCancellationRequested();
            var now = _clock.NowUs();
            return new RestResponse(0, ReadOnlyMemory<byte>.Empty, send, now, exception is TaskCanceledException ? "timeout" : exception.Message);
        }
    }

    private void Block(string host, long untilUs) => _blockedUntil.AddOrUpdate(host, untilUs, (_, old) => Math.Max(old, untilUs));

    public void Dispose() => _http.Dispose();
}
