using System.Diagnostics.CodeAnalysis;

namespace QuantumBook.MarketData.Instruments;

/// <summary>Биржа.</summary>
public enum Venue
{
    Bybit = 1,
    Binance = 2,
}

/// <summary>Тип рынка (CANONICAL_MARKET_DATA.md §1).</summary>
public enum MarketType
{
    Spot = 1,
    /// <summary>Бессрочный с маржой в USDT/USDC (Bybit linear, Binance USDⓈ-M).</summary>
    LinearPerp,
    LinearFuture,
    /// <summary>Бессрочный инверсный (Bybit inverse, Binance COIN-M).</summary>
    InversePerp,
    InverseFuture,
}

/// <summary>Идентификатор инструмента <c>venue:market:symbol</c>, например <c>binance:linear_perp:BTCUSDT</c>.</summary>
public readonly record struct InstrumentId
{
    public InstrumentId(Venue venue, MarketType market, string symbol)
    {
        ArgumentException.ThrowIfNullOrEmpty(symbol);
        if (!IsValidSymbol(symbol)) throw new ArgumentException($"символ «{symbol}»: допустимы A-Z, 0-9, _ и -", nameof(symbol));
        Venue = venue;
        Market = market;
        Symbol = symbol;
    }

    public Venue Venue { get; }
    public MarketType Market { get; }
    public string Symbol { get; }

    public override string ToString() => $"{CanonicalNames.Of(Venue)}:{CanonicalNames.Of(Market)}:{Symbol}";

    public static InstrumentId Parse(string text)
        => TryParse(text, out var id) ? id : throw new FormatException($"«{text}» — не идентификатор инструмента venue:market:symbol");

    public static bool TryParse([NotNullWhen(true)] string? text, out InstrumentId id)
    {
        id = default;
        if (string.IsNullOrEmpty(text)) return false;
        var parts = text.Split(':');
        if (parts.Length != 3) return false;
        if (!CanonicalNames.TryParseVenue(parts[0], out var venue) || !CanonicalNames.TryParseMarket(parts[1], out var market)) return false;
        if (!IsValidSymbol(parts[2])) return false;
        id = new InstrumentId(venue, market, parts[2]);
        return true;
    }

    private static bool IsValidSymbol(string symbol)
    {
        if (symbol.Length == 0) return false;
        foreach (var c in symbol)
        {
            if (c is not ((>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-')) return false;
        }

        return true;
    }
}

/// <summary>Поток данных инструмента: <c>instrumentId/kind/variant</c>, например <c>bybit:linear_perp:BTCUSDT/book/full</c>.</summary>
public readonly record struct StreamKey
{
    public StreamKey(InstrumentId instrument, string kind, string variant)
    {
        if (!IsValidPart(kind, allowDigits: false)) throw new ArgumentException($"вид потока «{kind}»: только a-z и _", nameof(kind));
        if (!IsValidPart(variant, allowDigits: true)) throw new ArgumentException($"вариант потока «{variant}»: только a-z, 0-9 и _", nameof(variant));
        Instrument = instrument;
        Kind = kind;
        Variant = variant;
    }

    public InstrumentId Instrument { get; }
    public string Kind { get; }
    public string Variant { get; }

    public override string ToString() => $"{Instrument}/{Kind}/{Variant}";

    public static bool TryParse([NotNullWhen(true)] string? text, out StreamKey key)
    {
        key = default;
        if (string.IsNullOrEmpty(text)) return false;
        var parts = text.Split('/');
        if (parts.Length != 3 || !InstrumentId.TryParse(parts[0], out var id)) return false;
        if (!IsValidPart(parts[1], allowDigits: false) || !IsValidPart(parts[2], allowDigits: true)) return false;
        key = new StreamKey(id, parts[1], parts[2]);
        return true;
    }

    private static bool IsValidPart(string? part, bool allowDigits)
    {
        if (string.IsNullOrEmpty(part)) return false;
        foreach (var c in part)
        {
            var ok = c is (>= 'a' and <= 'z') or '_' || (allowDigits && c is >= '0' and <= '9');
            if (!ok) return false;
        }

        return true;
    }
}
