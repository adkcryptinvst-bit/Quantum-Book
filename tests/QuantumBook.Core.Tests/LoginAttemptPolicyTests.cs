using QuantumBook.Core.Security;

namespace QuantumBook.Core.Tests;

public class LoginAttemptPolicyTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 21, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Четыре_ошибки_без_паузы_пятая_даёт_паузу_60_секунд()
    {
        var state = new LoginAttemptState();
        for (var i = 1; i <= 4; i++)
        {
            state = LoginAttemptPolicy.RegisterFailure(state, T0);
            Assert.False(LoginAttemptPolicy.IsPaused(state, T0));
            Assert.Equal(5 - i, LoginAttemptPolicy.AttemptsLeft(state));
        }

        state = LoginAttemptPolicy.RegisterFailure(state, T0);
        Assert.Equal(TimeSpan.FromSeconds(60), LoginAttemptPolicy.RemainingPause(state, T0));
        Assert.Equal(TimeSpan.FromSeconds(13), LoginAttemptPolicy.RemainingPause(state, T0.AddSeconds(47)));
        Assert.False(LoginAttemptPolicy.IsPaused(state, T0.AddSeconds(60)));
        Assert.Equal(5, LoginAttemptPolicy.AttemptsLeft(state));
    }

    [Fact]
    public void Ошибки_во_время_паузы_не_считаются()
    {
        var state = FailTimes(new LoginAttemptState(), 5, T0);
        var during = LoginAttemptPolicy.RegisterFailure(state, T0.AddSeconds(10));
        Assert.Equal(state, during);
    }

    [Theory]
    [InlineData(1, 60)]
    [InlineData(2, 120)]
    [InlineData(3, 240)]
    [InlineData(4, 480)]
    [InlineData(5, 900)]
    [InlineData(40, 900)]
    public void Каждая_следующая_пауза_вдвое_длиннее_но_не_больше_15_минут(int pauseNumber, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), LoginAttemptPolicy.PauseFor(pauseNumber));

    [Fact]
    public void Вторая_серия_ошибок_даёт_паузу_120_секунд()
    {
        var state = FailTimes(new LoginAttemptState(), 5, T0);
        var afterPause = T0.AddSeconds(61);
        state = FailTimes(state, 5, afterPause);
        Assert.Equal(TimeSpan.FromSeconds(120), LoginAttemptPolicy.RemainingPause(state, afterPause));
    }

    [Fact]
    public void Успешный_вход_сбрасывает_всё()
    {
        var state = FailTimes(new LoginAttemptState(), 5, T0);
        state = LoginAttemptPolicy.RegisterSuccess();
        Assert.Equal(new LoginAttemptState(), state);
        Assert.Equal(TimeSpan.FromSeconds(60), LoginAttemptPolicy.RemainingPause(FailTimes(state, 5, T0), T0));
    }

    [Fact]
    public void Перевод_часов_назад_не_делает_паузу_длиннее_15_минут()
    {
        var state = FailTimes(new LoginAttemptState(), 5, T0);
        Assert.Equal(LoginAttemptPolicy.MaxPause, LoginAttemptPolicy.RemainingPause(state, T0.AddDays(-1)));
    }

    private static LoginAttemptState FailTimes(LoginAttemptState state, int times, DateTimeOffset now)
    {
        for (var i = 0; i < times; i++)
        {
            state = LoginAttemptPolicy.RegisterFailure(state, now);
        }

        return state;
    }
}
