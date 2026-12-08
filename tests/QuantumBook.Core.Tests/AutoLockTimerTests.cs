using QuantumBook.Core.Security;

namespace QuantumBook.Core.Tests;

public class AutoLockTimerTests
{
    [Fact]
    public void Блокирует_после_срока_бездействия_и_ждёт_снова_после_активности()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var timer = new AutoLockTimer(time, TimeSpan.FromMinutes(15));

        time.Advance(TimeSpan.FromMinutes(14));
        Assert.False(timer.IsDue);
        timer.RegisterActivity();
        time.Advance(TimeSpan.FromMinutes(14));
        Assert.False(timer.IsDue);
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(timer.IsDue);
    }

    [Fact]
    public void Выключенная_автоблокировка_не_срабатывает()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var timer = new AutoLockTimer(time, null);
        time.Advance(TimeSpan.FromDays(3));
        Assert.False(timer.IsDue);
    }

    [Fact]
    public void Перевод_настенных_часов_не_влияет()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var timer = new AutoLockTimer(time, TimeSpan.FromMinutes(5));
        time.SetWallClock(DateTimeOffset.UnixEpoch.AddDays(10));
        Assert.False(timer.IsDue);
    }

    [Fact]
    public void Нулевой_срок_запрещён() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new AutoLockTimer(TimeProvider.System, TimeSpan.Zero));
}
