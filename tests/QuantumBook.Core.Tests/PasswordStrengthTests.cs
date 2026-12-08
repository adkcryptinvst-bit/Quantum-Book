using QuantumBook.Core.Security;

namespace QuantumBook.Core.Tests;

public class PasswordStrengthTests
{
    [Theory]
    [InlineData("", PasswordStrengthLevel.TooShort)]
    [InlineData("abc1234", PasswordStrengthLevel.TooShort)]
    [InlineData("aaaaaaaaaaaaaaaa", PasswordStrengthLevel.Weak)]
    [InlineData("password", PasswordStrengthLevel.Weak)]
    [InlineData("password1", PasswordStrengthLevel.Weak)]
    [InlineData("password12345", PasswordStrengthLevel.Fair)]
    [InlineData("Password12345", PasswordStrengthLevel.Good)]
    [InlineData("quantum-book-2026", PasswordStrengthLevel.Strong)]
    [InlineData("Квант-Книга-2026!", PasswordStrengthLevel.Strong)]
    public void Оценка_пароля(string password, PasswordStrengthLevel expected) =>
        Assert.Equal(expected, PasswordStrength.Evaluate(password));

    [Fact]
    public void Слабый_пароль_не_принимается_средний_принимается()
    {
        Assert.False(PasswordStrength.IsAcceptable(PasswordStrengthLevel.TooShort));
        Assert.False(PasswordStrength.IsAcceptable(PasswordStrengthLevel.Weak));
        Assert.True(PasswordStrength.IsAcceptable(PasswordStrengthLevel.Fair));
        Assert.Equal("Надёжный", PasswordStrength.Label(PasswordStrengthLevel.Strong));
    }
}
