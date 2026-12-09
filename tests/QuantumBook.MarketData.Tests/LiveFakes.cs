using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using QuantumBook.Exchanges.Transport;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;

namespace QuantumBook.MarketData.Tests;

/// <summary>Запросы актора к бирже — только записываются.</summary>
internal sealed class FakeRequests : IVenueRequests
{
    public List<string> Calls { get; } = [];

    public void RequestBookSnapshot(StreamKey stream) => Calls.Add($"snapshot {stream.Kind}/{stream.Variant}");

    public void RequestTradeBackfill(StreamKey stream, long fromSeq, long toSeq) => Calls.Add($"backfill {fromSeq}..{toSeq}");

    public void RequestRecentTrades(StreamKey stream) => Calls.Add("recent");
}

/// <summary>REST биржи без сети: ответ по пути запроса.</summary>
internal sealed class FakeRest : IRestTransport
{
    private readonly ConcurrentDictionary<string, Func<Uri, RestResponse>> _routes = new(StringComparer.Ordinal);

    public ConcurrentQueue<Uri> Requests { get; } = new();

    public void On(string path, string json, int status = 200)
        => _routes[path] = _ => new RestResponse(status, Encoding.UTF8.GetBytes(json), 1, 2, status is >= 200 and < 300 ? null : $"HTTP {status}");

    public void On(string path, Func<Uri, RestResponse> answer) => _routes[path] = answer;

    public Task<RestResponse> GetAsync(Uri uri, CancellationToken cancel)
    {
        Requests.Enqueue(uri);
        return Task.FromResult(_routes.TryGetValue(uri.AbsolutePath, out var answer)
            ? answer(uri)
            : new RestResponse(0, ReadOnlyMemory<byte>.Empty, 1, 2, "no route in test"));
    }

    public long? BlockedUntilUs(string host) => null;
}

/// <summary>Сокеты биржи без сети: тест кладёт сообщения и закрывает соединение со стороны «биржи».</summary>
internal sealed class FakeSockets : IWebSocketFactory
{
    public ConcurrentQueue<FakeSocket> Created { get; } = new();

    /// <summary>Сколько следующих подключений должны не удаться.</summary>
    public int FailNextConnects { get; set; }

    public IWebSocketChannel Create()
    {
        var socket = new FakeSocket(this);
        Created.Enqueue(socket);
        return socket;
    }

    public FakeSocket? Connected(string pathPart)
        => Created.LastOrDefault(s => s.Uri is not null && s.Uri.ToString().Contains(pathPart, StringComparison.Ordinal) && s.IsOpen);

    public async Task<FakeSocket> WaitConnectedAsync(string pathPart, int count = 1)
    {
        for (var i = 0; i < 500; i++)
        {
            var open = Created.Where(s => s.Uri is not null && s.Uri.ToString().Contains(pathPart, StringComparison.Ordinal) && s.IsOpen).ToList();
            if (open.Count >= 1 && Created.Count(s => s.Uri is not null && s.Uri.ToString().Contains(pathPart, StringComparison.Ordinal) && s.WasOpened) >= count) return open[^1];
            await Task.Delay(10);
        }

        throw new TimeoutException($"нет соединения {pathPart}");
    }
}

internal sealed class FakeSocket(FakeSockets owner) : IWebSocketChannel
{
    private readonly Channel<(WsMessageType Type, string Text)> _incoming = Channel.CreateUnbounded<(WsMessageType, string)>();

    public Uri? Uri { get; private set; }
    public ConcurrentQueue<string> Sent { get; } = new();
    public bool WasOpened { get; private set; }
    public bool IsOpen { get; private set; }

    public Task ConnectAsync(Uri uri, CancellationToken cancel)
    {
        Uri = uri;
        if (owner.FailNextConnects > 0)
        {
            owner.FailNextConnects--;
            throw new System.Net.WebSockets.WebSocketException("refused in test");
        }

        WasOpened = true;
        IsOpen = true;
        return Task.CompletedTask;
    }

    public Task SendTextAsync(string text, CancellationToken cancel)
    {
        Sent.Enqueue(text);
        return Task.CompletedTask;
    }

    public void Push(string json) => _incoming.Writer.TryWrite((WsMessageType.Text, json));

    public void CloseFromServer(string reason) => _incoming.Writer.TryWrite((WsMessageType.Close, reason));

    public async ValueTask<(WsMessageType Type, string? CloseReason)> ReceiveAsync(ArrayBufferWriter<byte> buffer, CancellationToken cancel)
    {
        var (type, text) = await _incoming.Reader.ReadAsync(cancel);
        if (type == WsMessageType.Close)
        {
            IsOpen = false;
            return (WsMessageType.Close, text);
        }

        buffer.Write(Encoding.UTF8.GetBytes(text));
        return (WsMessageType.Text, null);
    }

    public Task CloseAsync(string reason, CancellationToken cancel)
    {
        IsOpen = false;
        _incoming.Writer.TryWrite((WsMessageType.Close, reason));
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        IsOpen = false;
        return ValueTask.CompletedTask;
    }
}

/// <summary>Журнал в памяти.</summary>
internal sealed class MemoryJournal : IRawFrameSink
{
    public ConcurrentQueue<RawFrame> Frames { get; } = new();
    public ConcurrentQueue<ActorInput> Controls { get; } = new();

    public void Write(in RawFrame frame) => Frames.Enqueue(frame);

    public void WriteControl(in ActorInput input, long recvSeq) => Controls.Enqueue(input);
}

internal static class Eventually
{
    public static async Task True(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        for (var waited = 0; waited < timeoutMs; waited += 10)
        {
            if (condition()) return;
            await Task.Delay(10);
        }

        Assert.Fail("не дождались: " + what);
    }
}
