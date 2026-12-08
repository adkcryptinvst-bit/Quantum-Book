using QuantumBook.Core.Security;

namespace QuantumBook.Core.Profile;

public enum LoginOutcome
{
    Success,
    WrongPassword,
    Paused,
}

public sealed record LoginResult(LoginOutcome Outcome, int AttemptsLeft, TimeSpan Pause);

/// <summary>Вход владельца: пароль, Windows Hello, счётчик попыток, смена пароля.</summary>
public sealed class OwnerAuthService
{
    private readonly ProfileStore _store;
    private readonly TimeProvider _time;
    private readonly AuthLog _log;

    public OwnerAuthService(ProfileStore store, OwnerProfile profile, TimeProvider time, AuthLog log)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(log);
        _store = store;
        _time = time;
        _log = log;
        Profile = profile;
    }

    public OwnerProfile Profile { get; private set; }

    /// <summary>Последняя ошибка записи профиля на диск (счётчик попыток всё равно работает в памяти).</summary>
    public string? LastSaveProblem { get; private set; }

    public TimeSpan RemainingPause() => LoginAttemptPolicy.RemainingPause(Profile.Attempts, _time.GetUtcNow());

    public int AttemptsLeft => LoginAttemptPolicy.AttemptsLeft(Profile.Attempts);

    /// <summary>Создаёт новый профиль. Пароль должен пройти <see cref="PasswordStrength.IsAcceptable"/>.</summary>
    public static OwnerProfile CreateProfile(string name, string password, bool windowsHello, int? autoLockMinutes, bool lockWithWindows, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0 || trimmed.Length > OwnerProfile.MaxNameLength)
        {
            throw new ArgumentException($"Имя профиля: от 1 до {OwnerProfile.MaxNameLength} символов.", nameof(name));
        }

        if (!PasswordStrength.IsAcceptable(PasswordStrength.Evaluate(password)))
        {
            throw new ArgumentException("Пароль слишком слабый.", nameof(password));
        }

        return new OwnerProfile
        {
            Version = OwnerProfile.CurrentVersion,
            Name = trimmed,
            CreatedUtc = time.GetUtcNow(),
            Password = PasswordHasher.Create(password),
            WindowsHello = windowsHello,
            AutoLockMinutes = autoLockMinutes,
            LockWithWindows = lockWithWindows,
        };
    }

    /// <summary>Проверка пароля. Медленная (около полсекунды) намеренно: вызывать не из потока интерфейса.</summary>
    public LoginResult TryPassword(string password)
    {
        var now = _time.GetUtcNow();
        if (LoginAttemptPolicy.IsPaused(Profile.Attempts, now))
        {
            _log.Write("password", "refused-paused");
            return new(LoginOutcome.Paused, 0, RemainingPause());
        }

        if (PasswordHasher.Verify(password, Profile.Password))
        {
            Update(Profile with { Attempts = LoginAttemptPolicy.RegisterSuccess() });
            _log.Write("password", "success");
            return new(LoginOutcome.Success, LoginAttemptPolicy.FailuresPerPause, TimeSpan.Zero);
        }

        Update(Profile with { Attempts = LoginAttemptPolicy.RegisterFailure(Profile.Attempts, now) });
        var pause = RemainingPause();
        _log.Write("password", pause > TimeSpan.Zero ? "wrong-paused" : "wrong");
        return pause > TimeSpan.Zero
            ? new(LoginOutcome.Paused, 0, pause)
            : new(LoginOutcome.WrongPassword, AttemptsLeft, TimeSpan.Zero);
    }

    /// <summary>Windows Hello подтвердил владельца: счётчик ошибок сбрасывается.</summary>
    public void RegisterHelloSuccess()
    {
        Update(Profile with { Attempts = LoginAttemptPolicy.RegisterSuccess() });
        _log.Write("windows-hello", "success");
    }

    public void RegisterHelloFailure(string reason) => _log.Write("windows-hello", "failed:" + reason);

    public void ChangePassword(string newPassword)
    {
        if (!PasswordStrength.IsAcceptable(PasswordStrength.Evaluate(newPassword)))
        {
            throw new ArgumentException("Пароль слишком слабый.", nameof(newPassword));
        }

        Update(Profile with { Password = PasswordHasher.Create(newPassword), Attempts = LoginAttemptPolicy.RegisterSuccess() });
        _log.Write("password", "changed");
    }

    public void LogLock(string reason) => _log.Write("lock", reason);

    private void Update(OwnerProfile profile)
    {
        Profile = profile;
        try
        {
            _store.Save(profile);
            LastSaveProblem = null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LastSaveProblem = exception.Message;
        }
    }
}
