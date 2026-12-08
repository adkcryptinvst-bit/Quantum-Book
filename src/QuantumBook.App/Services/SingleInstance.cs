namespace QuantumBook.App.Services;

/// <summary>
/// Один экземпляр приложения на пользователя Windows: именованный мьютекс и событие «покажись».
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    private const string MutexName = @"Local\QuantumBook.SingleInstance";
    private const string ActivateEventName = @"Local\QuantumBook.Activate";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activate;
    private readonly CancellationTokenSource _stop = new();
    private Thread? _listener;

    private SingleInstance(Mutex mutex, EventWaitHandle activate)
    {
        _mutex = mutex;
        _activate = activate;
    }

    public static SingleInstance? TryAcquire()
    {
        var mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            return null;
        }

        var activate = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        return new SingleInstance(mutex, activate);
    }

    public static void SignalExisting()
    {
        if (EventWaitHandle.TryOpenExisting(ActivateEventName, out var handle))
        {
            using (handle)
            {
                handle.Set();
            }
        }
    }

    /// <summary>Вызывает <paramref name="onActivate"/> каждый раз, когда кто-то запускает приложение повторно.</summary>
    public void Listen(Action onActivate)
    {
        _listener = new Thread(() =>
        {
            var handles = new WaitHandle[] { _activate, _stop.Token.WaitHandle };
            while (WaitHandle.WaitAny(handles) == 0)
            {
                onActivate();
            }
        })
        {
            IsBackground = true,
            Name = "QuantumBook.SingleInstance",
        };
        _listener.Start();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener?.Join(TimeSpan.FromSeconds(1));
        _activate.Dispose();
        _mutex.ReleaseMutex();
        _mutex.Dispose();
        _stop.Dispose();
    }
}
