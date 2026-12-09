using System.Collections.Concurrent;
using System.Threading.Channels;
using QuantumBook.MarketData.Instruments;

namespace QuantumBook.MarketData.Pipeline;

/// <summary>
/// Очередь и цикл актора (DATA_FLOW.md §2): ограниченная очередь входов, один читатель, такт таймера.
/// Переполнение не теряет кадры молча: поток помечается, и перед его следующим кадром актор получает
/// «обрыв: переполнение очереди» и «связь есть» — стакан пересинхронизируется, сделки догружаются, интервал виден.
/// Часы приходят снаружи (<c>Func&lt;long&gt;</c>), ядро само время не читает.
/// </summary>
public sealed class ActorRunner : IAsyncDisposable
{
    public const string OverflowReason = "queue overflow";

    private readonly InstrumentActor _actor;
    private readonly Func<long> _clockUs;
    private readonly Channel<ActorInput> _channel;
    private readonly ConcurrentDictionary<StreamKey, long> _overflowing = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly TimeSpan _tick;
    private Task? _loop;
    private Task? _ticker;
    private long _overflows;

    public ActorRunner(InstrumentActor actor, Func<long> clockUs, int capacity = 65_536, TimeSpan? tick = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(clockUs);
        _actor = actor;
        _clockUs = clockUs;
        _tick = tick ?? DefaultTick;
        _channel = Channel.CreateBounded<ActorInput>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    /// <summary>Такт таймера актора вживую; повтор из журнала тактирует так же (по времени получения).</summary>
    public static readonly TimeSpan DefaultTick = TimeSpan.FromMilliseconds(250);

    public InstrumentActor Actor => _actor;

    /// <summary>Сколько раз очередь была переполнена (каждый раз — видимый пропуск потока).</summary>
    public long Overflows => Interlocked.Read(ref _overflows);

    public int QueueLength => _channel.Reader.Count;

    public void Start()
    {
        _loop ??= Task.Run(() => RunAsync(_stop.Token));
        _ticker ??= Task.Run(() => TickAsync(_stop.Token));
    }

    /// <summary>Кадр от соединения. Никогда не блокирует.</summary>
    public void Post(in RawFrame frame)
    {
        var stream = frame.Stream;
        if (_overflowing.ContainsKey(stream))
        {
            var now = frame.RecvTimeUs;
            if (!_channel.Writer.TryWrite(ActorInput.Down(stream, now, OverflowReason)) || !_channel.Writer.TryWrite(ActorInput.Up(stream, now)))
            {
                return;
            }

            _overflowing.TryRemove(stream, out _);
        }

        if (!_channel.Writer.TryWrite(ActorInput.OfFrame(frame)) && _overflowing.TryAdd(stream, frame.RecvTimeUs))
        {
            Interlocked.Increment(ref _overflows);
        }
    }

    /// <summary>Смена связи или отказ запроса. Если очередь полна, поток помечается переполненным — обрыв дойдёт до актора раньше следующего кадра.</summary>
    public void PostControl(in ActorInput input)
    {
        if (input.Kind == ActorInputKind.Frame)
        {
            Post(input.Frame);
            return;
        }

        if (!_channel.Writer.TryWrite(input) && input.Kind is ActorInputKind.StreamDown or ActorInputKind.StreamUp && _overflowing.TryAdd(input.Stream, input.TimeUs))
        {
            Interlocked.Increment(ref _overflows);
        }
    }

    private async Task RunAsync(CancellationToken cancel)
    {
        var reader = _channel.Reader;
        try
        {
            while (await reader.WaitToReadAsync(cancel).ConfigureAwait(false))
            {
                while (reader.TryRead(out var input))
                {
                    _actor.Process(input, _clockUs());
                }
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
        }
    }

    private async Task TickAsync(CancellationToken cancel)
    {
        using var timer = new PeriodicTimer(_tick);
        try
        {
            while (await timer.WaitForNextTickAsync(cancel).ConfigureAwait(false))
            {
                _channel.Writer.TryWrite(ActorInput.Tick(_clockUs()));
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _channel.Writer.TryComplete();
        if (_loop is not null) await _loop.ConfigureAwait(false);
        if (_ticker is not null) await _ticker.ConfigureAwait(false);
        _stop.Dispose();
    }
}
