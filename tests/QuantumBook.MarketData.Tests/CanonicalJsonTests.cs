using System.Text.Json.Nodes;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Serialization;

namespace QuantumBook.MarketData.Tests;

/// <summary>Примеры JSON Schema (<c>docs/architecture/schemas/examples</c>) разбираются в типы C# и обратно без потерь.</summary>
public sealed class CanonicalJsonTests
{
    private static readonly string ExamplesDir = Path.Combine(AppContext.BaseDirectory, "SchemaExamples");

    public static TheoryData<string> EventExamples()
    {
        var data = new TheoryData<string>();
        foreach (var file in Directory.GetFiles(ExamplesDir, "*.json").Order(StringComparer.Ordinal))
        {
            if (!Path.GetFileName(file).StartsWith("instrument-", StringComparison.Ordinal)) data.Add(Path.GetFileName(file));
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(EventExamples))]
    public void Пример_события_туда_и_обратно(string file)
    {
        var json = File.ReadAllText(Path.Combine(ExamplesDir, file));
        var catalog = Specs.Catalog();
        var parsed = CanonicalJson.Deserialize(json, catalog);
        var written = CanonicalJson.Serialize(parsed, catalog);

        Assert.True(JsonNode.DeepEquals(Normalize(JsonNode.Parse(json)!), Normalize(JsonNode.Parse(written)!)), $"{file}\nожидалось: {json}\nполучено: {written}");

        // Второй круг даёт ту же строку: запись детерминирована.
        Assert.Equal(written, CanonicalJson.Serialize(CanonicalJson.Deserialize(written, catalog), catalog));
    }

    [Fact]
    public void Все_примеры_найдены() => Assert.Equal(10, EventExamples().Count);

    [Theory]
    [InlineData("instrument-binance-btcusdt.json")]
    [InlineData("instrument-binance-coinm.json")]
    public void Пример_спецификации_туда_и_обратно(string file)
    {
        var json = File.ReadAllText(Path.Combine(ExamplesDir, file));
        var spec = CanonicalJson.DeserializeInstrument(json);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(CanonicalJson.SerializeInstrument(spec))));
    }

    [Fact]
    public void Пример_спецификации_Binance_совпадает_с_тестовой()
    {
        var json = File.ReadAllText(Path.Combine(ExamplesDir, "instrument-binance-btcusdt.json"));
        Assert.Equal(Specs.BinancePerp, CanonicalJson.DeserializeInstrument(json));
    }

    [Fact]
    public void Цена_вне_масштаба_не_округляется()
    {
        var json = File.ReadAllText(Path.Combine(ExamplesDir, "trade-bybit.json")).Replace("\"59670.1\"", "\"59670.15\"", StringComparison.Ordinal);
        var ex = Assert.Throws<FormatException>(() => CanonicalJson.Deserialize(json, Specs.Catalog()));
        Assert.Contains("ExcessPrecision", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Неизвестный_флаг_ошибка()
    {
        var json = File.ReadAllText(Path.Combine(ExamplesDir, "liquidation-binance.json")).Replace("\"incomplete\"", "\"maybe\"", StringComparison.Ordinal);
        Assert.Throws<FormatException>(() => CanonicalJson.Deserialize(json, Specs.Catalog()));
    }

    [Fact]
    public void Время_биржи_и_получения_не_смешиваются()
    {
        var json = File.ReadAllText(Path.Combine(ExamplesDir, "trade-binance-aggtrade.json"));
        var trade = (TradeEvent)CanonicalJson.Deserialize(json, Specs.Catalog());
        Assert.Equal(1796169600040000, trade.Meta.EventTimeUs);
        Assert.Equal(1796169600041000, trade.Meta.PublishTimeUs);
        Assert.Equal(1796169600063512, trade.Meta.RecvTimeUs);
        Assert.Equal(EventFlags.Archive, trade.Meta.Flags);
    }

    /// <summary>Пустой список флагов и <c>isReset: false</c> у изменения — то же, что отсутствие поля.</summary>
    private static JsonObject Normalize(JsonNode node)
    {
        var obj = node.AsObject();
        if (obj["flags"] is JsonArray { Count: 0 }) obj.Remove("flags");
        if (obj["type"]?.GetValue<string>() == "book_delta" && obj["isReset"]?.GetValue<bool>() == false) obj.Remove("isReset");
        return obj;
    }
}
