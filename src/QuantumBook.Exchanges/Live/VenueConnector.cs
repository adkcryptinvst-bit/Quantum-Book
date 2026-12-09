using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using QuantumBook.Exchanges.Rest;
using QuantumBook.Exchanges.Transport;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;

namespace QuantumBook.Exchanges.Live;

/// <summary>Общие службы живого сбора: часы получения, сквозной номер, сокеты, REST, журнал.</summary>
public sealed record LiveContext
{
    public required RecvClock Clock { get; init; }
    public required RecvSequence Sequence { get; init; }
    public required IWebSocketFactory Sockets { get; init; }
    public required IRestTransport Rest { get; init; }

    /// <summary>Сырой журнал (может отсутствовать — тогда кадры только обрабатываются).</summary>
    public IRawFrameSink? Journal { get; init; }
}

/// <summary>Поток биржи: как его обрабатывает актор, как он называется у биржи и через какое соединение идёт.</summary>
public sealed record VenueFeed(StreamBinding Binding, string WireName, string Endpoint);

public sealed record ConnectionStatus(string Name, string Status, int Reconnects);

/// <summary>Состояние связи биржи для окна «Диагностика».</summary>
public sealed record VenueStatus
{
    public required Venue Venue { get; init; }
    public required ImmutableArray<ConnectionStatus> Connections { get; init; }

    /// <summary>Смещение часов ПК относительно биржи, мс (плюс — часы ПК отстают).</summary>
    public double? ClockOffsetMs { get; init; }

    public double? RoundTripMs { get; init; }
    public string? RestIssue { get; init; }
    public long? LimitedUntilUs { get; init; }
    public long RestRequests { get; init; }
}

/// <summary>
/// Адаптер биржи в живом режиме (EXCHANGE_ADAPTER_CONTRACT.md): соединения, маршрутизация кадров по потокам,
/// запросы актора к REST (снимок стакана, догрузка сделок), время сервера. Декодирование и порядок — в акторе.
/// </summary>
public abstract class VenueConnector : IVenueRequests, IWsListener, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, int> _openConnections = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _restSlots = new(2, 2);
    private readonly CancellationTokenSource _stop = new();
    private readonly ClockOffsetEstimator _clockOffset = new();
    private readonly List<WsConnection> _connections = [];
    private readonly List<Task> _tasks = [];
    private ActorRunner? _runner;
    private string? _restIssue;
    private long _restRequests;

    protected VenueConnector(InstrumentSpec spec, LiveContext context)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(context);
        Spec = spec;
        Context = context;
    }

    public InstrumentSpec Spec { get; }

    public abstract Venue Venue { get; }

    public abstract IReadOnlyList<VenueFeed> Streams { get; }

    public IEnumerable<StreamBinding> Bindings => Streams.Select(s => s.Binding);

    protected LiveContext Context { get; }

    protected abstract IReadOnlyList<WsEndpoint> Endpoints { get; }

    protected abstract string RestHost { get; }

    protected abstract Uri ServerTimeUri { get; }

    protected abstract long ParseServerTimeUs(ReadOnlyMemory<byte> body);

    /// <summary>Поток кадра или <c>null</c> для служебного сообщения (ответ на подписку, pong).</summary>
    protected abstract StreamKey? Route(WsEndpoint endpoint, ReadOnlySpan<byte> message);

    protected virtual void OnControlMessage(WsEndpoint endpoint, ReadOnlySpan<byte> message)
    {
    }

    protected abstract Uri SnapshotUri(StreamKey stream);

    protected virtual Uri? BackfillUri(StreamKey stream, long fromSeq) => null;

    protected virtual Uri? RecentTradesUri(StreamKey stream) => null;

    public void Attach(ActorRunner runner) => _runner = runner;

    public void Start()
    {
        if (_runner is null) throw new InvalidOperationException("сначала Attach(runner)");
        foreach (var endpoint in Endpoints)
        {
            var connection = new WsConnection(endpoint, Context.Sockets, Context.Clock, Context.Sequence, this);
            _connections.Add(connection);
            _tasks.Add(Task.Run(() => connection.RunAsync(_stop.Token)));
        }

        _tasks.Add(Task.Run(() => ServerTimeLoopAsync(_stop.Token)));
    }

    public VenueStatus Status
    {
        get
        {
            var best = _clockOffset.Best;
            return new VenueStatus
            {
                Venue = Venue,
                Connections = [.. _connections.Select(c => new ConnectionStatus(c.Endpoint.Name, c.Status, c.Reconnects))],
                ClockOffsetMs = best?.OffsetUs / 1000.0,
                RoundTripMs = best?.RoundTripUs / 1000.0,
                RestIssue = Volatile.Read(ref _restIssue),
                LimitedUntilUs = Context.Rest.BlockedUntilUs(RestHost),
                RestRequests = Interlocked.Read(ref _restRequests),
            };
        }
    }

    // ---------- Соединения ----------

    public void OnOpen(WsEndpoint endpoint, int connId, long timeUs)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (_openConnections.AddOrUpdate(endpoint.Name, 1, (_, n) => n + 1) != 1) return;
        foreach (var stream in StreamsOf(endpoint)) PostControl(ActorInput.Up(stream.Binding.Key, timeUs));
    }

    public void OnMessage(WsEndpoint endpoint, int connId, ReadOnlySpan<byte> bytes, long recvTimeUs, long recvSeq)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        StreamKey? stream;
        try
        {
            stream = Route(endpoint, bytes);
        }
        catch (JsonException)
        {
            stream = null;
        }

        if (stream is not { } key)
        {
            OnControlMessage(endpoint, bytes);
            return;
        }

        var frame = new RawFrame(connId, recvTimeUs, recvSeq, key, EventSource.Ws, bytes.ToArray());
        Context.Journal?.Write(frame);
        _runner!.Post(frame);
    }

    public void OnClosed(WsEndpoint endpoint, int connId, long timeUs, string reason, bool planned)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (_openConnections.AddOrUpdate(endpoint.Name, 0, (_, n) => Math.Max(0, n - 1)) != 0) return;
        if (planned && _stop.IsCancellationRequested) return;
        foreach (var stream in StreamsOf(endpoint)) PostControl(ActorInput.Down(stream.Binding.Key, timeUs, reason));
    }

    protected void ReportStreamDown(StreamKey stream, string reason) => PostControl(ActorInput.Down(stream, Context.Clock.NowUs(), reason));

    /// <summary>Смена связи или отказ запроса: в журнал (с номером получения) и актору.</summary>
    private void PostControl(in ActorInput input)
    {
        Context.Journal?.WriteControl(input, Context.Sequence.Next());
        _runner?.PostControl(input);
    }

    private IEnumerable<VenueFeed> StreamsOf(WsEndpoint endpoint) => Streams.Where(s => s.Endpoint == endpoint.Name);

    // ---------- Запросы актора (из потока актора; не блокируют) ----------

    public void RequestBookSnapshot(StreamKey stream) => Fetch(stream, SnapshotUri(stream));

    public void RequestTradeBackfill(StreamKey stream, long fromSeq, long toSeq) => Fetch(stream, BackfillUri(stream, fromSeq));

    public void RequestRecentTrades(StreamKey stream) => Fetch(stream, RecentTradesUri(stream));

    private void Fetch(StreamKey stream, Uri? uri)
    {
        if (uri is null)
        {
            PostControl(ActorInput.Failed(stream, Context.Clock.NowUs(), "not supported by exchange"));
            return;
        }

        _ = Task.Run(() => FetchAsync(stream, uri, _stop.Token));
    }

    private async Task FetchAsync(StreamKey stream, Uri uri, CancellationToken cancel)
    {
        try
        {
            await _restSlots.WaitAsync(cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            Interlocked.Increment(ref _restRequests);
            var response = await Context.Rest.GetAsync(uri, cancel).ConfigureAwait(false);
            if (!response.Ok)
            {
                Volatile.Write(ref _restIssue, $"{uri.AbsolutePath}: {response.Error}");
                PostControl(ActorInput.Failed(stream, response.RecvTimeUs, response.Error ?? "error"));
                return;
            }

            // Ответ REST — такой же сырой кадр: в журнал и актору (повтор даст тот же результат).
            var frame = new RawFrame(0, response.RecvTimeUs, Context.Sequence.Next(), stream, EventSource.Rest, response.Body);
            Context.Journal?.Write(frame);
            _runner?.Post(frame);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
        }
        finally
        {
            _restSlots.Release();
        }
    }

    private async Task ServerTimeLoopAsync(CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                var response = await Context.Rest.GetAsync(ServerTimeUri, cancel).ConfigureAwait(false);
                if (response.Ok)
                {
                    _clockOffset.Add(response.SendTimeUs, response.RecvTimeUs, ParseServerTimeUs(response.Body));
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                Volatile.Write(ref _restIssue, "server time: " + exception.Message);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(60), Context.Clock.Time, cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _stop.Dispose();
        _restSlots.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Значение строкового свойства верхнего уровня JSON без разбора всего документа (маршрутизация кадров).</summary>
    protected static string? TopLevelString(ReadOnlySpan<byte> json, ReadOnlySpan<byte> property)
    {
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 64 });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) return null;
            if (reader.TokenType != JsonTokenType.PropertyName) return null;
            var match = reader.ValueTextEquals(property);
            if (!reader.Read()) return null;
            if (match) return reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            reader.Skip();
        }

        return null;
    }
}
