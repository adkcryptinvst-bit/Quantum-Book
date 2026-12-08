using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Numerics;

namespace QuantumBook.MarketData.Tests;

public sealed class InstrumentTests
{
    [Theory]
    [InlineData("binance:linear_perp:BTCUSDT", Venue.Binance, MarketType.LinearPerp, "BTCUSDT")]
    [InlineData("binance:inverse_perp:BTCUSD_PERP", Venue.Binance, MarketType.InversePerp, "BTCUSD_PERP")]
    [InlineData("bybit:spot:BTCUSDT", Venue.Bybit, MarketType.Spot, "BTCUSDT")]
    [InlineData("bybit:linear_future:BTC-26DEC26", Venue.Bybit, MarketType.LinearFuture, "BTC-26DEC26")]
    public void Идентификатор_туда_и_обратно(string text, Venue venue, MarketType market, string symbol)
    {
        var id = InstrumentId.Parse(text);
        Assert.Equal(new InstrumentId(venue, market, symbol), id);
        Assert.Equal(text, id.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("binance:BTCUSDT")]
    [InlineData("okx:spot:BTCUSDT")]
    [InlineData("binance:perp:BTCUSDT")]
    [InlineData("binance:spot:btcusdt")]
    [InlineData("binance:spot:BTC/USDT")]
    public void Неверный_идентификатор(string text) => Assert.False(InstrumentId.TryParse(text, out _));

    [Fact]
    public void Ключ_потока()
    {
        var key = Specs.Key(Specs.BybitPerp, "book", "full");
        Assert.Equal("bybit:linear_perp:BTCUSDT/book/full", key.ToString());
        Assert.True(StreamKey.TryParse(key.ToString(), out var back));
        Assert.Equal(key, back);
        Assert.Throws<ArgumentException>(() => Specs.Key(Specs.BybitPerp, "Book", "full"));
    }

    [Fact]
    public void Спецификация_из_шагов_биржи()
    {
        var s = Specs.BinanceSpot;
        Assert.Equal(2, s.PriceDecimals);
        Assert.Equal(1, s.TickUnits);
        Assert.Equal(5, s.QtyDecimals);
        Assert.Equal(1, s.LotUnits);
    }

    [Fact]
    public void Смена_шага_на_крупный_не_меняет_записанные_числа()
    {
        var v1 = Specs.BinancePerp;
        var recorded = FixedDecimal.Parse("59668.1", v1.PriceDecimals);
        var v2 = v1.WithTickSize("0.5", Specs.Day + 1);
        Assert.Equal(2, v2.SpecVersion);
        Assert.Equal(v1.PriceDecimals, v2.PriceDecimals);
        Assert.Equal(5, v2.TickUnits);
        Assert.Equal(recorded, InstrumentSpec.ConvertPrice(recorded, v1, v2));
        Assert.Equal("59668.1", v2.FormatPrice(recorded));
        Assert.False(v2.IsOnTick(recorded));
        Assert.True(v2.IsOnTick(FixedDecimal.Parse("59668.5", v2.PriceDecimals)));
    }

    [Fact]
    public void Смена_шага_на_мелкий_даёт_новую_версию_с_точным_переводом()
    {
        var v1 = Specs.BinancePerp;
        var recorded = FixedDecimal.Parse("59668.1", v1.PriceDecimals);
        var v2 = v1.WithTickSize("0.01", Specs.Day + 1);
        Assert.Equal(2, v2.PriceDecimals);
        Assert.Equal(1, v2.TickUnits);
        var converted = InstrumentSpec.ConvertPrice(recorded, v1, v2);
        Assert.Equal(5966810, converted);
        Assert.Equal(v1.FormatPrice(recorded), v2.FormatPrice(converted)[..^1]);
        Assert.Equal(recorded, InstrumentSpec.ConvertPrice(converted, v2, v1));
    }

    [Fact]
    public void Смена_лота()
    {
        var v2 = Specs.BinancePerp.WithLotSize("0.0001", Specs.Day + 1);
        Assert.Equal(4, v2.QtyDecimals);
        Assert.Equal(10, v2.MinQtyUnits);
        Assert.Equal(1270, InstrumentSpec.ConvertQty(127, Specs.BinancePerp, v2));
    }

    [Fact]
    public void Каталог_хранит_версии()
    {
        var catalog = Specs.Catalog();
        var v2 = Specs.BinancePerp.WithTickSize("0.01", Specs.Day + 1);
        catalog.Add(v2);
        Assert.Same(Specs.BinancePerp, catalog.Resolve(Specs.BinancePerp.Id, 1));
        Assert.Same(v2, catalog.Resolve(Specs.BinancePerp.Id, 2));
        Assert.Same(v2, catalog.Latest(Specs.BinancePerp.Id));
        Assert.Throws<KeyNotFoundException>(() => catalog.Resolve(Specs.BinancePerp.Id, 3));
        Assert.Throws<InvalidOperationException>(() => catalog.Add(v2 with { TickUnits = 2 }));
    }
}
