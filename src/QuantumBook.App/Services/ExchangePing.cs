using System.Diagnostics;
using System.Net;

namespace QuantumBook.App.Services;

public enum PingState
{
    Checking,
    Ok,
    Limited,
    Failed,
}

public sealed record PingResult(PingState State, int? LatencyMs, string Text, TimeSpan? RetryAfter = null);

/// <summary>
/// Проверка доступности биржи публичным запросом времени сервера. Без ключей и без рыночных данных.
/// Ответы 403/418/429 не обходим: ждём Retry-After.
/// </summary>
internal static class ExchangePing
{
    public const string BybitTimeUrl = "https://api.bybit.com/v5/market/time";
    public const string BinanceTimeUrl = "https://fapi.binance.com/fapi/v1/time";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("QuantumBook/" + Format.Version.TrimStart('v'));
        return client;
    }

    public static async Task<PingResult> PingAsync(string url, CancellationToken cancellation)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            using var response = await Http.GetAsync(new Uri(url), HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
            watch.Stop();
            var latency = (int)Math.Round(watch.Elapsed.TotalMilliseconds);
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden || (int)response.StatusCode == 418)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(60);
                return new(PingState.Limited, null, "ограничение биржи, ждём " + Format.Countdown(wait), wait);
            }

            return response.IsSuccessStatusCode
                ? new(PingState.Ok, latency, $"доступна · {latency} мс")
                : new(PingState.Failed, null, "ответ " + (int)response.StatusCode);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            return cancellation.IsCancellationRequested
                ? new(PingState.Checking, null, "проверка…")
                : new(PingState.Failed, null, "нет связи");
        }
    }
}
