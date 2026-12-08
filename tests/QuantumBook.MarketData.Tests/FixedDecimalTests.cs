using QuantumBook.MarketData.Numerics;

namespace QuantumBook.MarketData.Tests;

/// <summary>Граничные строки (CANONICAL_MARKET_DATA.md §9): точный результат или явная ошибка, никогда не округление.</summary>
public sealed class FixedDecimalTests
{
    [Theory]
    [InlineData("0.1", 1, 1L)]
    [InlineData("67412.50", 1, 674125L)]
    [InlineData("67412.5", 2, 6741250L)]
    [InlineData("0", 3, 0L)]
    [InlineData("0.000", 3, 0L)]
    [InlineData("100", 0, 100L)]
    [InlineData("0.00150000", 5, 150L)]
    [InlineData("59668.00", 1, 596680L)]
    [InlineData("00012.3", 1, 123L)]
    [InlineData("9223372036854775807", 0, long.MaxValue)]
    [InlineData("92233720368.54775807", 8, long.MaxValue)]
    public void Точные_значения(string text, int scale, long expected)
    {
        Assert.True(FixedDecimal.TryParse(text.AsSpan(), scale, out var units, out var error), error.ToString());
        Assert.Equal(expected, units);
        Assert.True(FixedDecimal.TryParse(System.Text.Encoding.UTF8.GetBytes(text), scale, out var utf8Units, out _));
        Assert.Equal(expected, utf8Units);
    }

    [Theory]
    [InlineData("", 1, DecimalParseError.Empty)]
    [InlineData("1e-3", 3, DecimalParseError.Exponent)]
    [InlineData("59668e0", 1, DecimalParseError.Exponent)]
    [InlineData("1E5", 0, DecimalParseError.Exponent)]
    [InlineData("-0", 1, DecimalParseError.Sign)]
    [InlineData("-1.5", 1, DecimalParseError.Sign)]
    [InlineData("+1", 1, DecimalParseError.Sign)]
    [InlineData("0.0005", 3, DecimalParseError.ExcessPrecision)]
    [InlineData("67412.55", 1, DecimalParseError.ExcessPrecision)]
    [InlineData(".5", 1, DecimalParseError.Format)]
    [InlineData("5.", 1, DecimalParseError.Format)]
    [InlineData("1.2.3", 2, DecimalParseError.Format)]
    [InlineData("1,5", 1, DecimalParseError.InvalidCharacter)]
    [InlineData(" 1", 1, DecimalParseError.InvalidCharacter)]
    [InlineData("1 ", 1, DecimalParseError.InvalidCharacter)]
    [InlineData("NaN", 1, DecimalParseError.InvalidCharacter)]
    [InlineData("9223372036854775808", 0, DecimalParseError.Overflow)]
    [InlineData("92233720368.54775808", 8, DecimalParseError.Overflow)]
    [InlineData("100000000000", 9, DecimalParseError.Overflow)]
    public void Явные_ошибки(string text, int scale, DecimalParseError expected)
    {
        Assert.False(FixedDecimal.TryParse(text.AsSpan(), scale, out _, out var error));
        Assert.Equal(expected, error);
    }

    [Fact]
    public void Отрицательные_только_если_разрешены()
    {
        Assert.True(FixedDecimal.TryParse("-0.000212".AsSpan(), 6, out var rate, out _, allowNegative: true));
        Assert.Equal(-212, rate);
        Assert.True(FixedDecimal.TryParse("-0".AsSpan(), 1, out var zero, out _, allowNegative: true));
        Assert.Equal(0, zero);
    }

    [Theory]
    [InlineData(596680L, 1, "59668.0")]
    [InlineData(310L, 3, "0.310")]
    [InlineData(0L, 3, "0")]
    [InlineData(100L, 0, "100")]
    [InlineData(-212L, 6, "-0.000212")]
    [InlineData(long.MinValue, 0, "-9223372036854775808")]
    [InlineData(long.MinValue, 18, "-9.223372036854775808")]
    public void Каноническая_строка(long units, int scale, string expected)
        => Assert.Equal(expected, FixedDecimal.Format(units, scale));

    [Fact]
    public void Туда_и_обратно_для_случайных_значений()
    {
        var rng = Seeds.For(1);
        for (var i = 0; i < 10_000; i++)
        {
            var scale = rng.Next(0, 10);
            var units = rng.NextInt64(0, long.MaxValue);
            var text = FixedDecimal.Format(units, scale);
            Assert.True(FixedDecimal.TryParse(text.AsSpan(), scale, out var back, out _));
            Assert.Equal(units, back);
        }
    }

    [Theory]
    [InlineData("0.10", 1)]
    [InlineData("0.01000000", 2)]
    [InlineData("1", 0)]
    [InlineData("0.5", 1)]
    [InlineData("10.0", 0)]
    public void Значащие_знаки_шага(string step, int expected)
        => Assert.Equal(expected, FixedDecimal.SignificantDecimals(step));

    [Fact]
    public void Смена_масштаба()
    {
        Assert.True(FixedDecimal.TryRescale(596680, 1, 2, out var up));
        Assert.Equal(5966800, up);
        Assert.True(FixedDecimal.TryRescale(5966800, 2, 1, out var down));
        Assert.Equal(596680, down);
        Assert.False(FixedDecimal.TryRescale(5966805, 2, 1, out _)); // потеря знака
        Assert.False(FixedDecimal.TryRescale(long.MaxValue, 0, 1, out _)); // переполнение
    }
}
