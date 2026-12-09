using System.Buffers;
using System.Net.WebSockets;
using System.Text;

namespace QuantumBook.Exchanges.Transport;

/// <summary>
/// Время получения кадра (DATA_FLOW.md §6): системные часы, привязанные к монотонному счётчику при запуске —
/// время не прыгает назад при подстройке часов Windows. Смещение относительно биржи меряет <c>ClockOffsetEstimator</c>.
/// </summary>
public sealed class RecvClock
{
    private readonly TimeProvider _time;
    private readonly long _startUtcUs;
    private readonly long _startTimestamp;

    public RecvClock(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _startUtcUs = (_time.GetUtcNow().UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10;
        _startTimestamp = _time.GetTimestamp();
    }

    public TimeProvider Time => _time;

    public long NowUs() => _startUtcUs + (_time.GetElapsedTime(_startTimestamp).Ticks / 10);
}

/// <summary>Сквозной номер получения кадров в сессии (полный порядок захвата, <c>RecvSeq</c>).</summary>
public sealed class RecvSequence
{
    private long _last;

    public long Next() => Interlocked.Increment(ref _last);
}

public enum WsMessageType
{
    Text = 1,
    Binary,
    Close,
}

/// <summary>Одно соединение WebSocket. Абстракция нужна, чтобы тесты подменяли биржу без сети.</summary>
public interface IWebSocketChannel : IAsyncDisposable
{
    Task ConnectAsync(Uri uri, CancellationToken cancel);

    Task SendTextAsync(string text, CancellationToken cancel);

    /// <summary>Читает одно сообщение целиком в <paramref name="buffer"/>. Для закрытия — тип <see cref="WsMessageType.Close"/> и причина.</summary>
    ValueTask<(WsMessageType Type, string? CloseReason)> ReceiveAsync(ArrayBufferWriter<byte> buffer, CancellationToken cancel);

    Task CloseAsync(string reason, CancellationToken cancel);
}

public interface IWebSocketFactory
{
    IWebSocketChannel Create();
}

/// <summary>Настоящее соединение на <see cref="ClientWebSocket"/>. На ping-кадры сервера (Binance) отвечает сам .NET.</summary>
public sealed class ClientWebSocketFactory : IWebSocketFactory
{
    public IWebSocketChannel Create() => new ClientWebSocketChannel();

    private sealed class ClientWebSocketChannel : IWebSocketChannel
    {
        private const int MaxMessageBytes = 64 * 1024 * 1024;
        private readonly ClientWebSocket _socket = new();

        public ClientWebSocketChannel()
        {
            _socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        }

        public Task ConnectAsync(Uri uri, CancellationToken cancel) => _socket.ConnectAsync(uri, cancel);

        public Task SendTextAsync(string text, CancellationToken cancel)
            => _socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, cancel);

        public async ValueTask<(WsMessageType Type, string? CloseReason)> ReceiveAsync(ArrayBufferWriter<byte> buffer, CancellationToken cancel)
        {
            while (true)
            {
                var memory = buffer.GetMemory(16 * 1024);
                var result = await _socket.ReceiveAsync(memory, cancel).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return (WsMessageType.Close, $"{_socket.CloseStatus} {_socket.CloseStatusDescription}".Trim());
                }

                buffer.Advance(result.Count);
                if (buffer.WrittenCount > MaxMessageBytes) throw new WebSocketException("сообщение больше 64 МБ");
                if (result.EndOfMessage) return (result.MessageType == WebSocketMessageType.Text ? WsMessageType.Text : WsMessageType.Binary, null);
            }
        }

        public async Task CloseAsync(string reason, CancellationToken cancel)
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, reason, cancel).ConfigureAwait(false);
            }
        }

        public ValueTask DisposeAsync()
        {
            _socket.Abort();
            _socket.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Куда подключаться и как держать соединение (EXCHANGE_ADAPTER_CONTRACT.md §2).</summary>
public sealed record WsEndpoint
{
    public required string Name { get; init; }
    public required Uri Uri { get; init; }

    /// <summary>Сообщения подписки после соединения (Bybit — по одному на тему; Binance — подписка в адресе).</summary>
    public IReadOnlyList<string> SubscribeMessages { get; init; } = [];

    /// <summary>Пинг уровня приложения (Bybit <c>{"op":"ping"}</c> раз в 20 с); <c>null</c> — не нужен.</summary>
    public string? PingMessage { get; init; }

    public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Плановая замена соединения с перекрытием (Binance рвёт соединение через 24 ч).</summary>
    public TimeSpan? RotateAfter { get; init; }

    /// <summary>Нет ни одного сообщения дольше — соединение считается мёртвым.</summary>
    public TimeSpan SilenceTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);
}

/// <summary>Слушатель соединения. Вызовы идут из задачи соединения; байты сообщения действительны только во время вызова.</summary>
public interface IWsListener
{
    void OnOpen(WsEndpoint endpoint, int connId, long timeUs);

    void OnMessage(WsEndpoint endpoint, int connId, ReadOnlySpan<byte> bytes, long recvTimeUs, long recvSeq);

    void OnClosed(WsEndpoint endpoint, int connId, long timeUs, string reason, bool planned);
}

/// <summary>
/// Соединение, которое держит себя само: подключение и подписка, пинги, контроль тишины, переподключение с паузой
/// 1 → 60 с (FAILURE_RECOVERY.md №1), плановая замена с перекрытием (№2): новое соединение поднимается раньше
/// закрытия старого, повторы отсекает актор.
/// </summary>
public sealed class WsConnection
{
    private static int s_connIds;
    private readonly WsEndpoint _endpoint;
    private readonly IWebSocketFactory _factory;
    private readonly RecvClock _clock;
    private readonly RecvSequence _sequence;
    private readonly IWsListener _listener;
    private string _status = "не подключено";
    private int _reconnects;

    public WsConnection(WsEndpoint endpoint, IWebSocketFactory factory, RecvClock clock, RecvSequence sequence, IWsListener listener)
    {
        _endpoint = endpoint;
        _factory = factory;
        _clock = clock;
        _sequence = sequence;
        _listener = listener;
    }

    public WsEndpoint Endpoint => _endpoint;

    public string Status => Volatile.Read(ref _status);

    public int Reconnects => Volatile.Read(ref _reconnects);

    public async Task RunAsync(CancellationToken cancel)
    {
        var backoff = TimeSpan.FromSeconds(1);
        Session? previous = null;
        while (!cancel.IsCancellationRequested)
        {
            var session = new Session(this, Interlocked.Increment(ref s_connIds));
            string? failure;
            try
            {
                failure = await session.OpenAsync(cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                await session.DisposeAsync().ConfigureAwait(false);
                break;
            }

            if (failure is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
                SetStatus($"нет связи: {failure}; повтор через {backoff.TotalSeconds:0} с");
                if (!await DelayAsync(backoff, cancel).ConfigureAwait(false)) break;
                backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, TimeSpan.FromSeconds(60).Ticks));
                continue;
            }

            backoff = TimeSpan.FromSeconds(1);
            SetStatus("подключено");
            if (previous is not null)
            {
                // Плановая замена: старое закрываем, когда новое уже получило данные.
                var old = previous;
                _ = session.FirstMessage.ContinueWith(_ => old.CloseAsync("rotation"), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
                previous = null;
            }

            var rotateTask = _endpoint.RotateAfter is { } rotate ? Task.Delay(rotate, _clock.Time, cancel) : Task.Delay(Timeout.Infinite, cancel);
            var finished = await Task.WhenAny(session.Completion, rotateTask).ConfigureAwait(false);
            if (cancel.IsCancellationRequested)
            {
                await session.CloseAsync("stop").ConfigureAwait(false);
                break;
            }

            if (finished == rotateTask && !session.Completion.IsCompleted)
            {
                previous = session;
                SetStatus("плановая замена соединения");
                continue;
            }

            Interlocked.Increment(ref _reconnects);
            SetStatus("переподключение: " + session.EndReason);
            await session.DisposeAsync().ConfigureAwait(false);
            if (!await DelayAsync(TimeSpan.FromSeconds(1), cancel).ConfigureAwait(false)) break;
        }

        if (previous is not null) await previous.CloseAsync("stop").ConfigureAwait(false);
        SetStatus("остановлено");
    }

    private void SetStatus(string status) => Volatile.Write(ref _status, status);

    private async Task<bool> DelayAsync(TimeSpan delay, CancellationToken cancel)
    {
        try
        {
            await Task.Delay(delay, _clock.Time, cancel).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Одно физическое соединение: приём в своей задаче, пинги, тишина.</summary>
    private sealed class Session(WsConnection owner, int connId) : IAsyncDisposable
    {
        private readonly IWebSocketChannel _socket = owner._factory.Create();
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _firstMessage = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task _completion = Task.CompletedTask;
        private long _lastMessageUs;
        private volatile bool _planned;
        private int _closedReported;
        private int _disposed;

        public Task Completion => _completion;

        public Task FirstMessage => _firstMessage.Task;

        public string EndReason { get; private set; } = string.Empty;

        /// <summary>Подключиться и подписаться. Возвращает причину неудачи или <c>null</c>.</summary>
        public async Task<string?> OpenAsync(CancellationToken cancel)
        {
            var endpoint = owner._endpoint;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(endpoint.ConnectTimeout);
            try
            {
                await _socket.ConnectAsync(endpoint.Uri, timeout.Token).ConfigureAwait(false);
                foreach (var message in endpoint.SubscribeMessages)
                {
                    await _socket.SendTextAsync(message, timeout.Token).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or IOException or System.Net.Http.HttpRequestException)
            {
                cancel.ThrowIfCancellationRequested();
                return exception is OperationCanceledException ? "нет ответа за " + endpoint.ConnectTimeout.TotalSeconds + " с" : exception.Message;
            }

            _lastMessageUs = owner._clock.NowUs();
            owner._listener.OnOpen(endpoint, connId, _lastMessageUs);
            var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, _stop.Token);
            _completion = Task.WhenAll(ReceiveLoopAsync(linked.Token), KeepAliveAsync(linked.Token)).ContinueWith(
                _ => linked.Dispose(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return null;
        }

        private async Task ReceiveLoopAsync(CancellationToken cancel)
        {
            var buffer = new ArrayBufferWriter<byte>(64 * 1024);
            var reason = "closed";
            try
            {
                while (!cancel.IsCancellationRequested)
                {
                    buffer.ResetWrittenCount();
                    var (type, closeReason) = await _socket.ReceiveAsync(buffer, cancel).ConfigureAwait(false);
                    if (type == WsMessageType.Close)
                    {
                        reason = "closed by exchange: " + closeReason;
                        break;
                    }

                    var now = owner._clock.NowUs();
                    Volatile.Write(ref _lastMessageUs, now);
                    owner._listener.OnMessage(owner._endpoint, connId, buffer.WrittenSpan, now, owner._sequence.Next());
                    _firstMessage.TrySetResult();
                }
            }
            catch (OperationCanceledException)
            {
                reason = _planned ? "rotation" : EndReason.Length > 0 ? EndReason : "stopped";
            }
            catch (Exception exception) when (exception is WebSocketException or IOException or InvalidOperationException)
            {
                reason = exception.Message;
            }
            finally
            {
                if (EndReason.Length == 0) EndReason = reason;
                CancelQuietly();
                _firstMessage.TrySetResult();
                ReportClosed();
            }
        }

        private async Task KeepAliveAsync(CancellationToken cancel)
        {
            var endpoint = owner._endpoint;
            var step = TimeSpan.FromSeconds(1);
            var sincePing = TimeSpan.Zero;
            try
            {
                while (!cancel.IsCancellationRequested)
                {
                    await Task.Delay(step, owner._clock.Time, cancel).ConfigureAwait(false);
                    sincePing += step;
                    if (endpoint.PingMessage is { } ping && sincePing >= endpoint.PingInterval)
                    {
                        sincePing = TimeSpan.Zero;
                        await _socket.SendTextAsync(ping, cancel).ConfigureAwait(false);
                    }

                    var silentUs = owner._clock.NowUs() - Volatile.Read(ref _lastMessageUs);
                    if (silentUs > endpoint.SilenceTimeout.Ticks / 10)
                    {
                        EndReason = $"no data for {endpoint.SilenceTimeout.TotalSeconds:0} s";
                        CancelQuietly();
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception) when (exception is WebSocketException or IOException or InvalidOperationException)
            {
                EndReason = "ping failed: " + exception.Message;
                CancelQuietly();
            }
        }

        private void ReportClosed()
        {
            if (Interlocked.Exchange(ref _closedReported, 1) != 0) return;
            owner._listener.OnClosed(owner._endpoint, connId, owner._clock.NowUs(), EndReason, _planned);
        }

        public async Task CloseAsync(string reason)
        {
            _planned = reason is "rotation" or "stop";
            EndReason = reason;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await _socket.CloseAsync(reason, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or IOException or InvalidOperationException)
            {
            }

            CancelQuietly();
            try
            {
                await _completion.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            await DisposeAsync().ConfigureAwait(false);
        }

        private void CancelQuietly()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try
            {
                _stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            await _socket.DisposeAsync().ConfigureAwait(false);
            _stop.Dispose();
        }
    }
}
