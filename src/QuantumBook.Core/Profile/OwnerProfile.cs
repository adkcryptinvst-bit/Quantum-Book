using QuantumBook.Core.Security;

namespace QuantumBook.Core.Profile;

/// <summary>Локальный профиль владельца: <c>C:\Quantum Book\profile\owner.json</c>.</summary>
public sealed record OwnerProfile
{
    public const int CurrentVersion = 1;
    public const int MaxNameLength = 40;

    public required int Version { get; init; }
    public required string Name { get; init; }
    public required DateTimeOffset CreatedUtc { get; init; }
    public required StoredPassword Password { get; init; }

    /// <summary>Разрешён ли вход через Windows Hello.</summary>
    public bool WindowsHello { get; init; }

    /// <summary>Минуты бездействия до блокировки; <c>null</c> — не блокировать.</summary>
    public int? AutoLockMinutes { get; init; } = 15;

    /// <summary>Блокировать приложение, когда блокируется сеанс Windows (Win+L).</summary>
    public bool LockWithWindows { get; init; } = true;

    public LoginAttemptState Attempts { get; init; } = new();

    public static readonly IReadOnlyList<int?> AutoLockChoices = [5, 15, 60, null];

    /// <summary>Что не так с профилем; <c>null</c>, если всё в порядке.</summary>
    public string? Validate()
    {
        if (Version != CurrentVersion) return $"версия профиля {Version}, ожидается {CurrentVersion}";
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > MaxNameLength) return "имя профиля пустое или слишком длинное";
        if (Password is null || !PasswordHasher.IsWellFormed(Password, out _, out _)) return "повреждена запись о пароле";
        if (AutoLockMinutes is { } minutes && (minutes < 1 || minutes > 24 * 60)) return "недопустимый срок автоблокировки";
        if (Attempts is null || Attempts.ConsecutiveFailures < 0 || Attempts.PauseCount < 0) return "повреждён счётчик попыток";
        return null;
    }
}
