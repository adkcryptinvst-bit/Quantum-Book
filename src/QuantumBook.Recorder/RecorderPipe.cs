using System.IO.Pipes;
using System.Text.Json;

namespace QuantumBook.Recorder;

/// <summary>
/// Сторона записи: принимает окна по именованному каналу (до <c>maxClients</c> одновременно: окно перезапускается,
/// старое соединение ещё не закрыто) и отвечает на каждый запрос. Ошибка одного соединения не трогает запись.
/// </summary>
public sealed class RecorderServer : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly IRecorderHandler _handler;
    private readonly int _maxClients;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _loops = [];
    private long _requests;
    private long _failures;

    public RecorderServer(string pipeName, IRecorderHandler handler, int maxClients = 4)
    {
        ArgumentException.ThrowIfNullOrEmpty(pipeName);
        ArgumentNullException.ThrowIfNull(handler);
        _pipeName = pipeName;
        _handler = handler;
        _maxClients = maxClients;
    }

    public long Requests => Interlocked.Read(ref _requests);

    public long Failures => Interlocked.Read(ref _failures);

    public void Start()
    {
        for (var i = 0; i < _maxClients; i++)
        {
            _loops.Add(Task.Run(AcceptLoopAsync));
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, _maxClients, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                await ServeAsync(pipe).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or EndOfStreamException)
            {
                // Окно закрылось или прислало мусор: ждём следующее подключение.
                Interlocked.Increment(ref _failures);
                await Task.Delay(100).ConfigureAwait(false);
            }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        while (!_stop.IsCancellationRequested)
        {
            var payload = await RecorderProtocol.ReadAsync(pipe, _stop.Token).ConfigureAwait(false);
            if (payload is null) return;
            Interlocked.Increment(ref _requests);
            RecorderResponse response;
            try
            {
                var request = RecorderProtocol.ParseRequest(payload);
                response = request is null ? RecorderResponse.Fail("пустой запрос") : _handler.Handle(request);
            }
            catch (JsonException exception)
            {
                response = RecorderResponse.Fail("запрос не разобран: " + exception.Message);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException && !(exception is OperationCanceledException && _stop.IsCancellationRequested))
            {
                // Любой сбой обработки — ответ с причиной: окно не ждёт до тайм-аута, канал живёт дальше.
                response = RecorderResponse.Fail(exception.Message);
            }

            await RecorderProtocol.WriteAsync(pipe, RecorderProtocol.Serialize(response), _stop.Token).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_loops).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _stop.Dispose();
    }
}

/// <summary>Записи нет или она не ответила вовремя.</summary>
public sealed class RecorderUnavailableException : Exception
{
    public RecorderUnavailableException()
    {
    }

    public RecorderUnavailableException(string message)
        : base(message)
    {
    }

    public RecorderUnavailableException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>Сторона окна: одно соединение с записью, запросы по очереди, переподключение при обрыве.</summary>
public sealed class RecorderClient : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private NamedPipeClientStream? _pipe;

    public RecorderClient(string pipeName)
    {
        ArgumentException.ThrowIfNullOrEmpty(pipeName);
        _pipeName = pipeName;
    }

    public async Task<RecorderResponse> SendAsync(RecorderRequest request, TimeSpan timeout, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _gate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(timeout);
            try
            {
                if (_pipe is not { IsConnected: true })
                {
                    await DropAsync().ConfigureAwait(false);
                    var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    try
                    {
                        await pipe.ConnectAsync(limit.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        await pipe.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }

                    _pipe = pipe;
                }

                await RecorderProtocol.WriteAsync(_pipe, RecorderProtocol.Serialize(request), limit.Token).ConfigureAwait(false);
                var payload = await RecorderProtocol.ReadAsync(_pipe, limit.Token).ConfigureAwait(false)
                              ?? throw new RecorderUnavailableException("запись закрыла канал");
                return RecorderProtocol.ParseResponse(payload) ?? throw new RecorderUnavailableException("пустой ответ записи");
            }
            catch (OperationCanceledException exception) when (!cancel.IsCancellationRequested)
            {
                await DropAsync().ConfigureAwait(false);
                throw new RecorderUnavailableException("запись не ответила вовремя", exception);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or TimeoutException)
            {
                await DropAsync().ConfigureAwait(false);
                throw new RecorderUnavailableException("нет связи с записью: " + exception.Message, exception);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task DropAsync()
    {
        if (_pipe is { } pipe)
        {
            _pipe = null;
            await pipe.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await DropAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }
}

/// <summary>
/// Окно ↔ запись: раз в <c>interval</c> спрашивает снимок. <see cref="Latest"/> — последний полученный снимок,
/// <see cref="Connected"/> — ответила ли запись на последний запрос.
/// </summary>
public sealed class RecorderLink : IAsyncDisposable
{
    private readonly RecorderClient _client;
    private readonly TimeSpan _interval;
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;
    private RecorderSnapshot? _latest;
    private string? _error = "ещё нет связи с записью";
    private long _lastContactTicks;

    public RecorderLink(RecorderClient client, TimeSpan interval)
    {
        _client = client;
        _interval = interval;
    }

    public RecorderSnapshot? Latest => Volatile.Read(ref _latest);

    public bool Connected => Volatile.Read(ref _error) is null;

    /// <summary>Почему связи нет (или <see langword="null"/>).</summary>
    public string? Error => Volatile.Read(ref _error);

    /// <summary>Когда запись последний раз ответила (UTC), или <see langword="null"/>.</summary>
    public DateTime? LastContact => Interlocked.Read(ref _lastContactTicks) is var t && t > 0 ? new DateTime(t, DateTimeKind.Utc) : null;

    /// <summary>Сколько подряд запросов не получили ответа.</summary>
    public int Misses { get; private set; }

    public void Start() => _loop ??= Task.Run(LoopAsync);

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            await PollAsync(_stop.Token).ConfigureAwait(false);
            try
            {
                await Task.Delay(_interval, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Один запрос снимка (вызывается циклом; в тестах — напрямую).</summary>
    public async Task PollAsync(CancellationToken cancel)
    {
        try
        {
            var response = await _client.SendAsync(new RecorderRequest { Op = RecorderOp.Snapshot }, TimeSpan.FromSeconds(2), cancel).ConfigureAwait(false);
            if (response is { Ok: true, Snapshot: { } snapshot })
            {
                Volatile.Write(ref _latest, snapshot);
                Volatile.Write(ref _error, null);
                Interlocked.Exchange(ref _lastContactTicks, DateTime.UtcNow.Ticks);
                Misses = 0;
            }
            else
            {
                Volatile.Write(ref _error, response.Error ?? "запись не прислала снимок");
                Misses++;
            }
        }
        catch (RecorderUnavailableException exception)
        {
            Volatile.Write(ref _error, exception.Message);
            Misses++;
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Команда записи (эталоны, полнота, обновление, остановка).</summary>
    public async Task<RecorderResponse> CommandAsync(RecorderRequest request, CancellationToken cancel = default)
    {
        try
        {
            return await _client.SendAsync(request, TimeSpan.FromSeconds(10), cancel).ConfigureAwait(false);
        }
        catch (RecorderUnavailableException exception)
        {
            return RecorderResponse.Fail(exception.Message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is { } loop)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        await _client.DisposeAsync().ConfigureAwait(false);
        _stop.Dispose();
    }
}
