using QuantumBook.Core.Security;

namespace QuantumBook.Core.Tests;

public class PasswordHasherTests
{
    // Эталон PBKDF2-HMAC-SHA256 из RFC 7914, раздел 11: P="passwd", S="salt", c=1, dkLen=64.
    [Fact]
    public void Совпадает_с_опубликованным_эталоном_RFC_7914()
    {
        var expected = Convert.FromHexString(
            "55ac046e56e3089fec1691c22544b605f94185216dde0465e68b9d57c20dacbc" +
            "49ca9cccf179b645991664b39d77ef317c71b845b1e30bd509112041d3a19783");
        var actual = PasswordHasher.Derive("passwd", "salt"u8.ToArray(), 1, 64);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Верный_пароль_проходит_неверный_нет()
    {
        var stored = PasswordHasher.Create("quantum-book-2026", PasswordHasher.MinimumIterations);
        Assert.True(PasswordHasher.Verify("quantum-book-2026", stored));
        Assert.False(PasswordHasher.Verify("quantum-book-2027", stored));
        Assert.False(PasswordHasher.Verify("Quantum-book-2026", stored));
        Assert.False(PasswordHasher.Verify(string.Empty, stored));
    }

    [Fact]
    public void По_умолчанию_600000_итераций_и_новая_соль_каждый_раз()
    {
        var first = PasswordHasher.Create("одинаковый пароль 1");
        var second = PasswordHasher.Create("одинаковый пароль 1");
        Assert.Equal(PasswordHasher.DefaultIterations, first.Iterations);
        Assert.Equal(PasswordHasher.Algorithm, first.Algorithm);
        Assert.NotEqual(first.Salt, second.Salt);
        Assert.NotEqual(first.Hash, second.Hash);
    }

    [Fact]
    public void Пароль_на_кириллице_работает()
    {
        var stored = PasswordHasher.Create("Квант-Книга-2026!", PasswordHasher.MinimumIterations);
        Assert.True(PasswordHasher.Verify("Квант-Книга-2026!", stored));
        Assert.False(PasswordHasher.Verify("квант-книга-2026!", stored));
    }

    [Theory]
    [InlineData("SCRYPT", 600000, "AAAAAAAAAAAAAAAAAAAAAA==", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("PBKDF2-HMAC-SHA256", 1000, "AAAAAAAAAAAAAAAAAAAAAA==", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("PBKDF2-HMAC-SHA256", 600000, "не base64", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("PBKDF2-HMAC-SHA256", 600000, "AAAA", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("PBKDF2-HMAC-SHA256", 600000, "AAAAAAAAAAAAAAAAAAAAAA==", "AAAA")]
    public void Повреждённая_запись_не_принимает_никакой_пароль(string algorithm, int iterations, string salt, string hash)
    {
        var stored = new StoredPassword(algorithm, iterations, salt, hash);
        Assert.False(PasswordHasher.IsWellFormed(stored, out _, out _));
        Assert.False(PasswordHasher.Verify("любой", stored));
    }
}
