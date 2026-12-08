using System.Security.Cryptography;

namespace QuantumBook.Core.Security;

/// <summary>Сохранённое проверочное значение пароля. Сам пароль нигде не хранится.</summary>
public sealed record StoredPassword(string Algorithm, int Iterations, string Salt, string Hash);

/// <summary>
/// PBKDF2-HMAC-SHA256, 600 000 итераций (рекомендация OWASP), соль 16 байт, результат 32 байта,
/// сравнение за постоянное время. Алгоритм записан в профиле, чтобы позже перейти на Argon2id.
/// </summary>
public static class PasswordHasher
{
    public const string Algorithm = "PBKDF2-HMAC-SHA256";
    public const int DefaultIterations = 600_000;
    public const int MinimumIterations = 100_000;
    public const int SaltBytes = 16;
    public const int HashBytes = 32;

    public static StoredPassword Create(string password, int iterations = DefaultIterations)
    {
        ArgumentNullException.ThrowIfNull(password);
        ArgumentOutOfRangeException.ThrowIfLessThan(iterations, MinimumIterations);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Derive(password, salt, iterations, HashBytes);
        return new StoredPassword(Algorithm, iterations, Convert.ToBase64String(salt), Convert.ToBase64String(hash));
    }

    public static bool Verify(string password, StoredPassword stored)
    {
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(stored);
        if (!IsWellFormed(stored, out var salt, out var expected))
        {
            return false;
        }

        var actual = Derive(password, salt, stored.Iterations, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>Проверяет, что запись профиля о пароле цела и понятна этой версии приложения.</summary>
    public static bool IsWellFormed(StoredPassword stored, out byte[] salt, out byte[] hash)
    {
        salt = [];
        hash = [];
        if (stored.Algorithm != Algorithm || stored.Iterations < MinimumIterations)
        {
            return false;
        }

        try
        {
            salt = Convert.FromBase64String(stored.Salt);
            hash = Convert.FromBase64String(stored.Hash);
        }
        catch (FormatException)
        {
            return false;
        }

        return salt.Length >= SaltBytes && hash.Length == HashBytes;
    }

    internal static byte[] Derive(string password, byte[] salt, int iterations, int length) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, length);
}
