using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Numerics;
using QuantumBook.MarketData.Pipeline;

namespace QuantumBook.Exchanges.Json;

/// <summary>Ошибка разбора кадра: превращается в отметку качества, а не в исключение наружу.</summary>
internal sealed class FrameParseException(string reason) : Exception(reason);

/// <summary>
/// Общая часть декодеров JSON. Числа читаются из сырых UTF-8 байтов без <see cref="double"/> и без промежуточных
/// строк (<see cref="JsonMarshal.GetRawUtf8Value"/>), цены и количества — сразу в целые единицы масштаба.
/// </summary>
public abstract class JsonFrameDecoder : IFrameDecoder
{
    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 16 };

    protected JsonFrameDecoder(InstrumentSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        Spec = spec;
    }

    public InstrumentSpec Spec { get; }

    public void Decode(in RawFrame frame, ICanonicalSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(frame.Bytes, DocumentOptions);
        }
        catch (JsonException ex)
        {
            ReportParseError(frame, sink, "invalid json: " + ex.Message);
            return;
        }

        using (doc)
        {
            // События кадра копятся и публикуются, только если весь кадр разобран: половина кадра хуже, чем ничего.
            var pending = new List<MarketEvent>(4);
            try
            {
                DecodeRoot(doc.RootElement, frame, pending);
            }
            catch (FrameParseException ex)
            {
                ReportParseError(frame, sink, ex.Message);
                return;
            }
            catch (InvalidOperationException ex)
            {
                ReportParseError(frame, sink, "unexpected json shape: " + ex.Message);
                return;
            }
            catch (KeyNotFoundException ex)
            {
                ReportParseError(frame, sink, "missing field: " + ex.Message);
                return;
            }

            foreach (var e in pending) sink.Publish(e);
        }
    }

    /// <summary>Разбор корня кадра. Ошибки — через <see cref="Fail"/>.</summary>
    protected abstract void DecodeRoot(JsonElement root, in RawFrame frame, List<MarketEvent> output);

    private void ReportParseError(in RawFrame frame, ICanonicalSink sink, string reason)
    {
        sink.Publish(new QualityEvent
        {
            Instrument = Spec.Id,
            SpecVersion = Spec.SpecVersion,
            Meta = new EventMeta(frame.RecvTimeUs, null, frame.RecvTimeUs, frame.RecvSeq, EventSource.Derived, EventFlags.ParseError),
            Stream = frame.Stream,
            State = StreamState.Gap,
            FromUs = frame.RecvTimeUs,
            ToUs = frame.RecvTimeUs,
            Reason = "parse_error: " + reason,
            Recovered = false,
        });
    }

    protected static Exception Fail(string reason) => new FrameParseException(reason);

    protected static EventMeta Meta(in RawFrame frame, long eventTimeUs, long? publishTimeUs, EventFlags flags = EventFlags.None)
        => new(eventTimeUs, publishTimeUs, frame.RecvTimeUs, frame.RecvSeq, frame.Source, flags | SourceFlags(frame.Source));

    private static EventFlags SourceFlags(EventSource source) => source == EventSource.Archive ? EventFlags.Archive : EventFlags.None;

    // ---------- Поля ----------

    protected static JsonElement Field(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null
            ? v
            : throw Fail($"нет поля «{name}»");

    protected static bool TryField(JsonElement obj, string name, out JsonElement value)
        => obj.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null;

    protected static string Text(JsonElement obj, string name)
    {
        var v = Field(obj, name);
        return v.ValueKind == JsonValueKind.String ? v.GetString()! : throw Fail($"«{name}» должно быть строкой");
    }

    /// <summary>Целое: число JSON или строка из цифр (Bybit присылает часть чисел строками).</summary>
    protected static long Number(JsonElement obj, string name) => IntOf(Field(obj, name), name);

    protected static long? OptNumber(JsonElement obj, string name) => TryField(obj, name, out var v) ? IntOf(v, name) : null;

    private static long IntOf(JsonElement v, string name)
    {
        switch (v.ValueKind)
        {
            case JsonValueKind.Number when v.TryGetInt64(out var n):
                return n;
            case JsonValueKind.String:
                var raw = Unquote(JsonMarshal.GetRawUtf8Value(v));
                if (long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var s)) return s;
                break;
        }

        throw Fail($"«{name}» — не целое число");
    }

    protected static bool Bool(JsonElement obj, string name, bool fallback = false)
    {
        if (!TryField(obj, name, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Fail($"«{name}» — не логическое значение"),
        };
    }

    protected long Price(JsonElement obj, string name) => FixedOf(Field(obj, name), Spec.PriceDecimals, name);

    protected long Qty(JsonElement obj, string name) => FixedOf(Field(obj, name), Spec.QtyDecimals, name);

    protected long? OptQty(JsonElement obj, string name) => TryField(obj, name, out var v) ? FixedOf(v, Spec.QtyDecimals, name) : null;

    protected static long FixedOf(JsonElement v, int scale, string name)
    {
        if (v.ValueKind != JsonValueKind.String) throw Fail($"«{name}» должно быть десятичной строкой");
        var raw = Unquote(JsonMarshal.GetRawUtf8Value(v));
        return FixedDecimal.TryParse(raw, scale, out var units, out var error)
            ? units
            : throw Fail($"«{name}» = «{System.Text.Encoding.UTF8.GetString(raw)}»: {error} (масштаб {scale})");
    }

    protected static bool TryFixedOf(JsonElement v, int scale, out long units, out DecimalParseError error)
    {
        units = 0;
        error = DecimalParseError.InvalidCharacter;
        return v.ValueKind == JsonValueKind.String && FixedDecimal.TryParse(Unquote(JsonMarshal.GetRawUtf8Value(v)), scale, out units, out error);
    }

    /// <summary>Редкие величины (funding, OI, опорные цены) — точный <see cref="decimal"/>, без экспоненты.</summary>
    protected static decimal Dec(JsonElement obj, string name) => DecOf(Field(obj, name), name);

    protected static decimal? OptDec(JsonElement obj, string name)
    {
        if (!TryField(obj, name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.String && v.GetString()!.Length == 0) return null;
        return DecOf(v, name);
    }

    private static decimal DecOf(JsonElement v, string name)
    {
        if (v.ValueKind != JsonValueKind.String) throw Fail($"«{name}» должно быть десятичной строкой");
        var raw = Unquote(JsonMarshal.GetRawUtf8Value(v));
        return decimal.TryParse(raw, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d)
            ? d
            : throw Fail($"«{name}» — не десятичное число");
    }

    /// <summary>Уровни стакана <c>[["цена","количество"], …]</c>.</summary>
    protected ImmutableArray<PriceLevel> Levels(JsonElement obj, string name)
    {
        var array = Field(obj, name);
        if (array.ValueKind != JsonValueKind.Array) throw Fail($"«{name}» должно быть массивом");
        var builder = ImmutableArray.CreateBuilder<PriceLevel>(array.GetArrayLength());
        foreach (var level in array.EnumerateArray())
        {
            if (level.ValueKind != JsonValueKind.Array || level.GetArrayLength() < 2) throw Fail($"«{name}»: уровень должен быть [цена, количество]");
            builder.Add(new PriceLevel(FixedOf(level[0], Spec.PriceDecimals, name), FixedOf(level[1], Spec.QtyDecimals, name)));
        }

        return builder.MoveToImmutable();
    }

    protected void CheckSymbol(JsonElement obj, string name)
    {
        var symbol = Text(obj, name);
        if (!string.Equals(symbol, Spec.Id.Symbol, StringComparison.Ordinal)) throw Fail($"символ «{symbol}», ожидается {Spec.Id.Symbol}");
    }

    private static ReadOnlySpan<byte> Unquote(ReadOnlySpan<byte> raw)
        => raw.Length >= 2 && raw[0] == (byte)'"' && raw[^1] == (byte)'"' ? raw[1..^1] : raw;

    /// <summary>Миллисекунды биржи → микросекунды.</summary>
    protected static long MsToUs(long ms) => checked(ms * 1000);
}
