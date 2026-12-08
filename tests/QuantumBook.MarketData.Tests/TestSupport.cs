using System.Text;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;

namespace QuantumBook.MarketData.Tests;

/// <summary>Спецификации, как их дают биржи для BTCUSDT (шаг цены и лот — из exchangeInfo / instruments-info).</summary>
internal static class Specs
{
    public const long Day = 1796169600000000; // 2026-12-02 00:00 UTC в мкс

    public static readonly InstrumentSpec BinancePerp = InstrumentSpec.FromExchangeSteps(
        new InstrumentId(Venue.Binance, MarketType.LinearPerp, "BTCUSDT"), "0.10", "0.001", "BTC", "USDT", QuantityUnit.Base, Day) with
    {
        ContractType = ContractType.Perpetual,
        SettleAsset = "USDT",
        MinQtyUnits = 1,
        FundingIntervalHours = 8,
    };

    public static readonly InstrumentSpec BinanceSpot = InstrumentSpec.FromExchangeSteps(
        new InstrumentId(Venue.Binance, MarketType.Spot, "BTCUSDT"), "0.01000000", "0.00001000", "BTC", "USDT", QuantityUnit.Base, Day) with
    {
        ContractType = ContractType.Spot,
    };

    public static readonly InstrumentSpec BybitPerp = InstrumentSpec.FromExchangeSteps(
        new InstrumentId(Venue.Bybit, MarketType.LinearPerp, "BTCUSDT"), "0.10", "0.001", "BTC", "USDT", QuantityUnit.Base, Day) with
    {
        ContractType = ContractType.Perpetual,
        SettleAsset = "USDT",
        FundingIntervalHours = 8,
    };

    public static InstrumentCatalog Catalog() => new(BinancePerp, BinanceSpot, BybitPerp);

    public static StreamKey Key(InstrumentSpec spec, string kind, string variant) => new(spec.Id, kind, variant);
}

internal static class Frames
{
    public static RawFrame Of(StreamKey stream, long recvTimeUs, long recvSeq, string json, EventSource source = EventSource.Ws)
        => new(1, recvTimeUs, recvSeq, stream, source, Encoding.UTF8.GetBytes(json));
}

/// <summary>Генератор с фиксированным зерном: тесты детерминированы (TEST_STRATEGY.md §4).</summary>
internal static class Seeds
{
    public static Random For(int run) => new(unchecked((run * 7919) + 17));
}
