using System.Globalization;
using System.Numerics;

namespace QuantumBook.MarketData.Numerics;

/// <summary>Почему строка не разобралась в целое число фиксированного масштаба.</summary>
public enum DecimalParseError
{
    None = 0,
    /// <summary>Пустая строка.</summary>
    Empty,
    /// <summary>Посторонний символ (пробел, запятая, буква, кавычка).</summary>
    InvalidCharacter,
    /// <summary>Экспонента (<c>1e-3</c>) — биржи так числа не присылают, это признак ошибки.</summary>
    Exponent,
    /// <summary>Знак там, где число не может быть отрицательным, или знак <c>+</c>.</summary>
    Sign,
    /// <summary>Ненулевые знаки после запятой глубже масштаба инструмента: округлять нельзя.</summary>
    ExcessPrecision,
    /// <summary>Число не помещается в <see cref="long"/> при этом масштабе.</summary>
    Overflow,
    /// <summary>Нарушен формат: нет цифр до или после точки, две точки.</summary>
    Format,
}

/// <summary>
/// Цены и количества как целые числа в фиксированном десятичном масштабе инструмента (ADR-0002):
/// <c>value = units × 10^-scale</c>. Разбор идёт прямо из строки биржи без <see cref="double"/> и без округления.
/// </summary>
public static class FixedDecimal
{
    public const int MaxScale = 18;

    private static readonly long[] Powers =
    [
        1L, 10L, 100L, 1_000L, 10_000L, 100_000L, 1_000_000L, 10_000_000L, 100_000_000L, 1_000_000_000L,
        10_000_000_000L, 100_000_000_000L, 1_000_000_000_000L, 10_000_000_000_000L, 100_000_000_000_000L,
        1_000_000_000_000_000L, 10_000_000_000_000_000L, 100_000_000_000_000_000L, 1_000_000_000_000_000_000L,
    ];

    /// <summary>10 в степени <paramref name="scale"/> (0…18).</summary>
    public static long Pow10(int scale)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(scale);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(scale, MaxScale);
        return Powers[scale];
    }

    /// <summary>Разбор UTF-8 строки биржи (без кавычек).</summary>
    public static bool TryParse(ReadOnlySpan<byte> utf8, int scale, out long units, out DecimalParseError error, bool allowNegative = false)
        => TryParseCore(utf8, scale, allowNegative, out units, out error);

    /// <summary>Разбор строки.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, int scale, out long units, out DecimalParseError error, bool allowNegative = false)
        => TryParseCore(text, scale, allowNegative, out units, out error);

    /// <summary>Разбор с исключением — для настроек и тестов, не для потока биржи.</summary>
    public static long Parse(string text, int scale, bool allowNegative = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        return TryParse(text.AsSpan(), scale, out var units, out var error, allowNegative)
            ? units
            : throw new FormatException($"«{text}» не разбирается в масштабе {scale}: {error}");
    }

    private static bool TryParseCore<T>(ReadOnlySpan<T> s, int scale, bool allowNegative, out long units, out DecimalParseError error)
        where T : unmanaged, IBinaryInteger<T>
    {
        ArgumentOutOfRangeException.ThrowIfNegative(scale);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(scale, MaxScale);
        units = 0;
        if (s.IsEmpty)
        {
            error = DecimalParseError.Empty;
            return false;
        }

        var i = 0;
        var negative = false;
        var first = int.CreateTruncating(s[0]);
        if (first == '+')
        {
            error = DecimalParseError.Sign;
            return false;
        }

        if (first == '-')
        {
            if (!allowNegative)
            {
                error = DecimalParseError.Sign;
                return false;
            }

            negative = true;
            i = 1;
        }

        ulong acc = 0;
        var intDigits = 0;
        for (; i < s.Length; i++)
        {
            var c = int.CreateTruncating(s[i]);
            if (c is < '0' or > '9') break;
            if (!TryAppendDigit(ref acc, c - '0'))
            {
                error = DecimalParseError.Overflow;
                return false;
            }

            intDigits++;
        }

        var fracUsed = 0;
        if (i < s.Length && int.CreateTruncating(s[i]) == '.')
        {
            if (intDigits == 0)
            {
                error = DecimalParseError.Format;
                return false;
            }

            i++;
            var fracDigits = 0;
            for (; i < s.Length; i++)
            {
                var c = int.CreateTruncating(s[i]);
                if (c is < '0' or > '9') break;
                fracDigits++;
                if (fracUsed < scale)
                {
                    if (!TryAppendDigit(ref acc, c - '0'))
                    {
                        error = DecimalParseError.Overflow;
                        return false;
                    }

                    fracUsed++;
                }
                else if (c != '0')
                {
                    error = DecimalParseError.ExcessPrecision;
                    return false;
                }
            }

            if (fracDigits == 0)
            {
                error = DecimalParseError.Format;
                return false;
            }
        }

        if (i < s.Length)
        {
            var c = int.CreateTruncating(s[i]);
            error = c is 'e' or 'E' ? DecimalParseError.Exponent : c == '.' ? DecimalParseError.Format : DecimalParseError.InvalidCharacter;
            return false;
        }

        if (intDigits == 0)
        {
            error = DecimalParseError.Format;
            return false;
        }

        for (; fracUsed < scale; fracUsed++)
        {
            if (!TryAppendDigit(ref acc, 0))
            {
                error = DecimalParseError.Overflow;
                return false;
            }
        }

        units = negative ? -(long)acc : (long)acc;
        error = DecimalParseError.None;
        return true;
    }

    private static bool TryAppendDigit(ref ulong acc, int digit)
    {
        // Не больше long.MaxValue, чтобы знак минус всегда был представим.
        const ulong limit = long.MaxValue;
        if (acc > (limit - (ulong)digit) / 10) return false;
        acc = (acc * 10) + (ulong)digit;
        return true;
    }

    /// <summary>
    /// Каноническая строка: ровно <paramref name="scale"/> знаков после точки (<c>59668.0</c>, <c>0.310</c>);
    /// ноль пишется как <c>0</c>. Так записаны примеры JSON Schema.
    /// </summary>
    public static string Format(long units, int scale)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(scale);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(scale, MaxScale);
        if (units == 0) return "0";
        if (scale == 0) return units.ToString(CultureInfo.InvariantCulture);
        var magnitude = units < 0 ? (ulong)(-(units + 1)) + 1UL : (ulong)units;
        var pow = (ulong)Powers[scale];
        var whole = magnitude / pow;
        var frac = magnitude % pow;
        var sign = units < 0 ? "-" : string.Empty;
        return string.Create(CultureInfo.InvariantCulture, $"{sign}{whole}.{frac.ToString(CultureInfo.InvariantCulture).PadLeft(scale, '0')}");
    }

    /// <summary>Сколько значащих знаков после точки (<c>"0.10"</c> → 1, <c>"1"</c> → 0). Для шага цены и лота.</summary>
    public static int SignificantDecimals(ReadOnlySpan<char> text)
    {
        var dot = text.IndexOf('.');
        if (dot < 0) return 0;
        var frac = text[(dot + 1)..].TrimEnd('0');
        return frac.Length;
    }

    /// <summary>Перевод между масштабами. Увеличение масштаба точно (если нет переполнения); уменьшение — только без потери знаков.</summary>
    public static bool TryRescale(long units, int fromScale, int toScale, out long result)
    {
        result = 0;
        if (fromScale is < 0 or > MaxScale || toScale is < 0 or > MaxScale) return false;
        if (toScale == fromScale)
        {
            result = units;
            return true;
        }

        if (toScale > fromScale)
        {
            var factor = Powers[toScale - fromScale];
            var wide = (Int128)units * factor;
            if (wide > long.MaxValue || wide < long.MinValue) return false;
            result = (long)wide;
            return true;
        }

        var divisor = Powers[fromScale - toScale];
        if (units % divisor != 0) return false;
        result = units / divisor;
        return true;
    }
}
