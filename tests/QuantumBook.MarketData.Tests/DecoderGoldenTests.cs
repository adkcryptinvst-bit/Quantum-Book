using System.Text;
using System.Text.Json;
using QuantumBook.Exchanges.Binance;
using QuantumBook.Exchanges.Bybit;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;
using QuantumBook.MarketData.Serialization;

namespace QuantumBook.MarketData.Tests;

/// <summary>
/// Эталоны декодеров (EXCHANGE_ADAPTER_CONTRACT.md §6): «сырые кадры → канонические события» совпадают построчно с
/// ожидаемым JSON. Кадры синтетические, по форматам из официальной документации бирж; ожидаемые события записаны
/// вручную. Настоящие записи — в 2Б после решения Q2.
/// </summary>
public sealed class DecoderGoldenTests
{
    internal sealed record GoldenCase(string Name, InstrumentSpec Spec, string Kind, string Variant, Func<IFrameDecoder> Decoder, string About);

    internal static readonly GoldenCase[] Cases =
    [
        new("binance-perp-aggtrade", Specs.BinancePerp, "trade", "agg", () => new BinanceAggTradeDecoder(Specs.BinancePerp), "агрегированные сделки: сторона по «m», кадр в обёртке {stream,data} и без неё; цена с экспонентой и чужой символ → отметка качества"),
        new("binance-perp-depth", Specs.BinancePerp, "book", "diff", () => new BinanceDepthDecoder(Specs.BinancePerp), "изменения стакана U/u/pu; количество точнее шага лота → отметка качества, кадр не публикуется"),
        new("binance-perp-depth-snapshot", Specs.BinancePerp, "book", "diff", () => new BinanceDepthSnapshotDecoder(Specs.BinancePerp, 1000), "снимок REST: время биржи из «T»"),
        new("binance-perp-markprice", Specs.BinancePerp, "funding", "mark", () => new BinanceMarkPriceDecoder(Specs.BinancePerp), "ставка финансирования из markPrice (прогноз), интервал из справочника; пустая ставка «r» события не даёт"),
        new("binance-perp-forceorder", Specs.BinancePerp, "liquidation", "force", () => new BinanceForceOrderDecoder(Specs.BinancePerp), "ликвидации: сторона позиции по «S», цена «ap» или цена заявки «p»; поток неполный (Binance шлёт не все)"),
        new("binance-spot-trade", Specs.BinanceSpot, "trade", "raw", () => new BinanceTradeDecoder(Specs.BinanceSpot, BinanceTimeUnit.Microseconds), "сделка spot, время в микросекундах"),
        new("binance-spot-depth", Specs.BinanceSpot, "book", "diff", () => new BinanceDepthDecoder(Specs.BinanceSpot, BinanceTimeUnit.Microseconds), "изменения стакана spot, время в микросекундах"),
        new("binance-spot-depth-snapshot", Specs.BinanceSpot, "book", "diff", () => new BinanceDepthSnapshotDecoder(Specs.BinanceSpot, 5000, BinanceTimeUnit.Microseconds), "снимок REST spot: времени биржи нет → время получения"),
        new("bybit-perp-trade", Specs.BybitPerp, "trade", "public", () => new BybitTradeDecoder(Specs.BybitPerp), "сделки: блок-сделка и RPI отмечены флагами; чужая тема → отметка качества"),
        new("bybit-perp-orderbook", Specs.BybitPerp, "book", "depth_50", () => new BybitOrderbookDecoder(Specs.BybitPerp), "orderbook.50: снимок, изменение, сброс u=1; поток full"),
        new("bybit-perp-orderbook-rest", Specs.BybitPerp, "book", "full", () => new BybitOrderbookSnapshotDecoder(Specs.BybitPerp, QuantumBook.MarketData.Events.BookKind.Full, 1000), "снимок REST; retCode ≠ 0 → отметка качества"),
        new("bybit-perp-liquidation", Specs.BybitPerp, "liquidation", "all", () => new BybitLiquidationDecoder(Specs.BybitPerp), "ликвидация: цена банкротства, поток полный"),
        new("bybit-perp-ticker", Specs.BybitPerp, "ticker", "main", () => new BybitTickerDecoder(Specs.BybitPerp), "tickers: ставка финансирования и открытый интерес; кадр только с ценой маркировки событий не даёт"),
    ];

    public static TheoryData<string> Names() => new(Cases.Select(c => c.Name));

    internal static string GoldenDir => Path.Combine(AppContext.BaseDirectory, "Golden");

    /// <summary>Кадры эталона: <c>{"recvTimeUs","recvSeq","source","frame"}</c> на строку; байты кадра — как в файле.</summary>
    internal static List<RawFrame> ReadFrames(GoldenCase c)
    {
        var stream = Specs.Key(c.Spec, c.Kind, c.Variant);
        var frames = new List<RawFrame>();
        foreach (var line in File.ReadLines(Path.Combine(GoldenDir, c.Name + ".input.jsonl")))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            frames.Add(new RawFrame(
                1,
                r.GetProperty("recvTimeUs").GetInt64(),
                r.GetProperty("recvSeq").GetInt64(),
                stream,
                CanonicalJson.ParseSource(r.GetProperty("source").GetString()!),
                Encoding.UTF8.GetBytes(r.GetProperty("frame").GetRawText())));
        }

        return frames;
    }

    internal static List<MarketEvent> DecodeAll(GoldenCase c)
    {
        var decoder = c.Decoder();
        var sink = new EventCollector();
        foreach (var frame in ReadFrames(c)) decoder.Decode(frame, sink);
        return [.. sink.Events];
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Эталон_декодера(string name)
    {
        var c = Cases.Single(x => x.Name == name);
        var catalog = Specs.Catalog();
        var actual = DecodeAll(c).Select(e => CanonicalJson.Serialize(e, catalog)).ToList();
        var expected = File.ReadAllLines(Path.Combine(GoldenDir, name + ".expected.jsonl")).Where(l => l.Length > 0).ToList();

        for (var i = 0; i < Math.Min(actual.Count, expected.Count); i++)
        {
            Assert.True(expected[i] == actual[i], $"{name}, событие {i + 1}\nожидалось: {expected[i]}\nполучено:  {actual[i]}");
        }

        Assert.True(expected.Count == actual.Count, $"{name}: событий {actual.Count}, ожидалось {expected.Count}\n{string.Join('\n', actual)}");
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Декодер_детерминирован(string name)
    {
        var c = Cases.Single(x => x.Name == name);
        var catalog = Specs.Catalog();
        var first = DecodeAll(c).Select(e => CanonicalJson.Serialize(e, catalog));
        var second = DecodeAll(c).Select(e => CanonicalJson.Serialize(e, catalog));
        Assert.Equal(first, second);
    }

    [Fact]
    public void Битый_JSON_даёт_отметку_качества_а_не_исключение()
    {
        var sink = new EventCollector();
        var key = Specs.Key(Specs.BinancePerp, "trade", "agg");
        new BinanceAggTradeDecoder(Specs.BinancePerp).Decode(Frames.Of(key, 10, 1, "{\"e\":\"aggTrade\","), sink);
        var q = Assert.IsType<QualityEvent>(Assert.Single(sink.Events));
        Assert.StartsWith("parse_error: invalid json", q.Reason, StringComparison.Ordinal);
        Assert.Equal(EventFlags.ParseError, q.Meta.Flags);
        Assert.Equal(StreamState.Gap, q.State);
    }

    [Fact]
    public void Нет_обязательного_поля()
    {
        var sink = new EventCollector();
        var key = Specs.Key(Specs.BybitPerp, "trade", "public");
        new BybitTradeDecoder(Specs.BybitPerp).Decode(Frames.Of(key, 10, 1, "{\"topic\":\"publicTrade.BTCUSDT\",\"ts\":1,\"data\":[{\"T\":1,\"s\":\"BTCUSDT\",\"S\":\"Buy\",\"v\":\"0.001\",\"i\":\"x\"}]}"), sink);
        var q = Assert.IsType<QualityEvent>(Assert.Single(sink.Events));
        Assert.Equal("parse_error: нет поля «p»", q.Reason);
    }

    [Fact]
    public void Плохая_сделка_в_пачке_не_публикует_половину_кадра()
    {
        var sink = new EventCollector();
        var key = Specs.Key(Specs.BybitPerp, "trade", "public");
        var json = "{\"topic\":\"publicTrade.BTCUSDT\",\"ts\":1,\"data\":[" +
                   "{\"T\":1,\"s\":\"BTCUSDT\",\"S\":\"Buy\",\"v\":\"0.001\",\"p\":\"1.0\",\"i\":\"a\"}," +
                   "{\"T\":1,\"s\":\"BTCUSDT\",\"S\":\"Buy\",\"v\":\"0.001\",\"p\":\"1.05\",\"i\":\"b\"}]}";
        new BybitTradeDecoder(Specs.BybitPerp).Decode(Frames.Of(key, 10, 1, json), sink);
        Assert.IsType<QualityEvent>(Assert.Single(sink.Events));
    }
}
