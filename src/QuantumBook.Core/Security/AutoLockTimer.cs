namespace QuantumBook.Core.Security;

/// <summary>
/// Автоблокировка после бездействия. Считает по монотонному таймеру, поэтому перевод часов ПК на неё не влияет.
/// </summary>
public sealed class AutoLockTimer
{
    private readonly TimeProvider _time;
    private long _lastActivity;

    public AutoLockTimer(TimeProvider time, TimeSpan? timeout)
    {
        ArgumentNullException.ThrowIfNull(time);
        if (timeout is { } value)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
        }

        _time = time;
        Timeout = timeout;
        _lastActivity = time.GetTimestamp();
    }

    /// <summary>Срок бездействия; <c>null</c> — автоблокировка выключена.</summary>
    public TimeSpan? Timeout { get; }

    public void RegisterActivity() => _lastActivity = _time.GetTimestamp();

    public TimeSpan Idle => _time.GetElapsedTime(_lastActivity);

    public bool IsDue => Timeout is { } timeout && Idle >= timeout;
}
