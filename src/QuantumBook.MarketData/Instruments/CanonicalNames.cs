namespace QuantumBook.MarketData.Instruments;

/// <summary>Строковые имена канонической модели (как в JSON Schema).</summary>
public static class CanonicalNames
{
    public static string Of(Venue venue) => venue switch
    {
        Venue.Bybit => "bybit",
        Venue.Binance => "binance",
        _ => throw new ArgumentOutOfRangeException(nameof(venue), venue, null),
    };

    public static bool TryParseVenue(string text, out Venue venue)
    {
        switch (text)
        {
            case "bybit": venue = Venue.Bybit; return true;
            case "binance": venue = Venue.Binance; return true;
            default: venue = default; return false;
        }
    }

    public static string Of(MarketType market) => market switch
    {
        MarketType.Spot => "spot",
        MarketType.LinearPerp => "linear_perp",
        MarketType.LinearFuture => "linear_future",
        MarketType.InversePerp => "inverse_perp",
        MarketType.InverseFuture => "inverse_future",
        _ => throw new ArgumentOutOfRangeException(nameof(market), market, null),
    };

    public static bool TryParseMarket(string text, out MarketType market)
    {
        switch (text)
        {
            case "spot": market = MarketType.Spot; return true;
            case "linear_perp": market = MarketType.LinearPerp; return true;
            case "linear_future": market = MarketType.LinearFuture; return true;
            case "inverse_perp": market = MarketType.InversePerp; return true;
            case "inverse_future": market = MarketType.InverseFuture; return true;
            default: market = default; return false;
        }
    }

    public static string Of(ContractType value) => value switch
    {
        ContractType.Spot => "spot",
        ContractType.Perpetual => "perpetual",
        ContractType.Dated => "dated",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null),
    };

    public static ContractType ParseContractType(string text) => text switch
    {
        "spot" => ContractType.Spot,
        "perpetual" => ContractType.Perpetual,
        "dated" => ContractType.Dated,
        _ => throw new FormatException($"contractType «{text}»"),
    };

    public static string Of(QuantityUnit value) => value switch
    {
        QuantityUnit.Base => "base",
        QuantityUnit.Contracts => "contracts",
        QuantityUnit.Quote => "quote",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null),
    };

    public static QuantityUnit ParseQuantityUnit(string text) => text switch
    {
        "base" => QuantityUnit.Base,
        "contracts" => QuantityUnit.Contracts,
        "quote" => QuantityUnit.Quote,
        _ => throw new FormatException($"quantityUnit «{text}»"),
    };

    public static string Of(InstrumentStatus value) => value switch
    {
        InstrumentStatus.Trading => "trading",
        InstrumentStatus.Halted => "halted",
        InstrumentStatus.Delisted => "delisted",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null),
    };

    public static InstrumentStatus ParseStatus(string text) => text switch
    {
        "trading" => InstrumentStatus.Trading,
        "halted" => InstrumentStatus.Halted,
        "delisted" => InstrumentStatus.Delisted,
        _ => throw new FormatException($"status «{text}»"),
    };
}
