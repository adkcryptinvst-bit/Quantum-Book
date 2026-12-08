namespace QuantumBook.Core.Security;

/// <summary>Состояние неверных попыток входа паролем. Хранится в профиле, поэтому перезапуск паузу не сбрасывает.</summary>
public sealed record LoginAttemptState(int ConsecutiveFailures = 0, int PauseCount = 0, DateTimeOffset? PausedUntilUtc = null);

/// <summary>
/// 5 неверных паролей подряд → пауза 60 с; каждая следующая серия удваивает паузу, максимум 15 минут.
/// Успешный вход (паролем или Windows Hello) сбрасывает всё.
/// </summary>
public static class LoginAttemptPolicy
{
    public const int FailuresPerPause = 5;
    public static readonly TimeSpan FirstPause = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MaxPause = TimeSpan.FromMinutes(15);

    /// <summary>Сколько ещё ждать. Если часы ПК перевели назад, ожидание не бывает длиннее максимальной паузы.</summary>
    public static TimeSpan RemainingPause(LoginAttemptState state, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.PausedUntilUtc is not { } until || until <= nowUtc)
        {
            return TimeSpan.Zero;
        }

        var remaining = until - nowUtc;
        return remaining > MaxPause ? MaxPause : remaining;
    }

    public static bool IsPaused(LoginAttemptState state, DateTimeOffset nowUtc) => RemainingPause(state, nowUtc) > TimeSpan.Zero;

    public static int AttemptsLeft(LoginAttemptState state) => Math.Max(0, FailuresPerPause - state.ConsecutiveFailures);

    public static TimeSpan PauseFor(int pauseNumber)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pauseNumber, 1);
        var seconds = (long)FirstPause.TotalSeconds << Math.Min(pauseNumber - 1, 10);
        var pause = TimeSpan.FromSeconds(seconds);
        return pause > MaxPause ? MaxPause : pause;
    }

    public static LoginAttemptState RegisterFailure(LoginAttemptState state, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (IsPaused(state, nowUtc))
        {
            return state;
        }

        var failures = state.ConsecutiveFailures + 1;
        if (failures < FailuresPerPause)
        {
            return state with { ConsecutiveFailures = failures, PausedUntilUtc = null };
        }

        var pauseNumber = state.PauseCount + 1;
        return new LoginAttemptState(0, pauseNumber, nowUtc + PauseFor(pauseNumber));
    }

    public static LoginAttemptState RegisterSuccess() => new();
}
