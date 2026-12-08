namespace QuantumBook.Core.Security;

public enum PasswordStrengthLevel
{
    TooShort,
    Weak,
    Fair,
    Good,
    Strong,
}

/// <summary>Простая и понятная оценка пароля при создании профиля.</summary>
public static class PasswordStrength
{
    public const int MinimumLength = 8;

    public static PasswordStrengthLevel Evaluate(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (password.Length < MinimumLength)
        {
            return PasswordStrengthLevel.TooShort;
        }

        if (password.Distinct().Count() < 4)
        {
            return PasswordStrengthLevel.Weak;
        }

        var classes = 0;
        if (password.Any(char.IsLower)) classes++;
        if (password.Any(char.IsUpper)) classes++;
        if (password.Any(char.IsDigit)) classes++;
        if (password.Any(c => !char.IsLetterOrDigit(c))) classes++;

        var score = 0;
        if (password.Length >= 12) score++;
        if (password.Length >= 16) score++;
        if (classes >= 2) score++;
        if (classes >= 3) score++;

        return score switch
        {
            <= 1 => PasswordStrengthLevel.Weak,
            2 => PasswordStrengthLevel.Fair,
            3 => PasswordStrengthLevel.Good,
            _ => PasswordStrengthLevel.Strong,
        };
    }

    /// <summary>Пароль годится для профиля: не короче 8 символов и не «слабый».</summary>
    public static bool IsAcceptable(PasswordStrengthLevel level) => level >= PasswordStrengthLevel.Fair;

    public static string Label(PasswordStrengthLevel level) => level switch
    {
        PasswordStrengthLevel.TooShort => "Слишком короткий",
        PasswordStrengthLevel.Weak => "Слабый",
        PasswordStrengthLevel.Fair => "Средний",
        PasswordStrengthLevel.Good => "Хороший",
        PasswordStrengthLevel.Strong => "Надёжный",
        _ => throw new ArgumentOutOfRangeException(nameof(level)),
    };
}
