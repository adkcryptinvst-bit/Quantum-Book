using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Numerics;

namespace QuantumBook.MarketData.Serialization;

/// <summary>
/// Канонический JSON событий (CANONICAL_MARKET_DATA.md §8, <c>docs/architecture/schemas</c>): эталоны тестов, экспорт,
/// отчёты. Цены и количества — десятичными строками в масштабе спецификации. Не для горячего пути.
/// </summary>
public static class CanonicalJson
{
    private static readonly JsonWriterOptions WriterOptions = new() { Indented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // ---------- Запись ----------

    public static string Serialize(MarketEvent marketEvent, IInstrumentCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(marketEvent);
        ArgumentNullException.ThrowIfNull(catalog);
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, WriterOptions))
        {
            Write(w, marketEvent, catalog);
        }

        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    public static void Write(Utf8JsonWriter w, MarketEvent e, IInstrumentCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(w);
        ArgumentNullException.ThrowIfNull(e);
        ArgumentNullException.ThrowIfNull(catalog);
        var spec = catalog.Resolve(e.Instrument, e.SpecVersion);
        w.WriteStartObject();
        w.WriteString("type", TypeName(e.Kind));
        w.WriteString("instrumentId", e.Instrument.ToString());
        w.WriteNumber("specVersion", e.SpecVersion);
        w.WriteNumber("eventTimeUs", e.Meta.EventTimeUs);
        if (e.Meta.PublishTimeUs is { } publish) w.WriteNumber("publishTimeUs", publish);
        w.WriteNumber("recvTimeUs", e.Meta.RecvTimeUs);
        w.WriteNumber("recvSeq", e.Meta.RecvSeq);
        w.WriteString("source", SourceName(e.Meta.Source));
        if (e.Meta.Flags != EventFlags.None)
        {
            w.WriteStartArray("flags");
            foreach (var (flag, name) in FlagNames)
            {
                if ((e.Meta.Flags & flag) != 0) w.WriteStringValue(name);
            }

            w.WriteEndArray();
        }

        switch (e)
        {
            case TradeEvent t:
                w.WriteString("tradeId", t.TradeId);
                if (t.VenueSeq is { } seq) w.WriteNumber("venueSeq", seq);
                w.WriteString("price", spec.FormatPrice(t.Price));
                w.WriteString("qty", spec.FormatQty(t.Qty));
                w.WriteString("aggressor", t.Aggressor switch { Aggressor.Buy => "buy", Aggressor.Sell => "sell", _ => "unknown" });
                w.WriteBoolean("isAggregate", t.IsAggregate);
                if (t.FirstTradeId is { } f) w.WriteNumber("firstTradeId", f);
                if (t.LastTradeId is { } l) w.WriteNumber("lastTradeId", l);
                if (t.NormalQty is { } nq) w.WriteString("normalQty", spec.FormatQty(nq));
                break;
            case BookEvent b:
                w.WriteString("bookKind", b.BookKind.ToString());
                w.WriteNumber("firstUpdateId", b.FirstUpdateId);
                w.WriteNumber("lastUpdateId", b.LastUpdateId);
                if (b.PrevUpdateId is { } pu) w.WriteNumber("prevUpdateId", pu);
                if (b.CrossSeq is { } cs) w.WriteNumber("crossSeq", cs);
                if (b.DepthLimit is { } depth) w.WriteNumber("depthLimit", depth);
                if (b.IsSnapshot || b.IsReset) w.WriteBoolean("isReset", b.IsReset);
                WriteLevels(w, "bids", b.Bids, spec);
                WriteLevels(w, "asks", b.Asks, spec);
                break;
            case FundingEvent fe:
                w.WriteString("rate", Dec(fe.Rate));
                if (fe.NextFundingTimeUs is { } next) w.WriteNumber("nextFundingTimeUs", next);
                if (fe.IntervalHours is { } hours) w.WriteNumber("intervalHours", hours);
                if (fe.Predicted is { } predicted) w.WriteBoolean("predicted", predicted);
                if (fe.MarkPrice is { } mark) w.WriteString("markPrice", Dec(mark));
                if (fe.IndexPrice is { } index) w.WriteString("indexPrice", Dec(index));
                break;
            case OpenInterestEvent oi:
                w.WriteString("openInterest", Dec(oi.OpenInterest));
                if (oi.OpenInterestValue is { } value) w.WriteString("openInterestValue", Dec(value));
                w.WriteString("granularity", GranularityName(oi.Granularity));
                break;
            case LiquidationEvent liq:
                w.WriteString("liquidatedSide", liq.LiquidatedSide == PositionSide.LongPosition ? "long" : "short");
                w.WriteString("price", spec.FormatPrice(liq.Price));
                w.WriteString("qty", spec.FormatQty(liq.Qty));
                w.WriteString("priceKind", liq.PriceKind switch { LiquidationPriceKind.Bankruptcy => "bankruptcy", LiquidationPriceKind.Average => "average", _ => "order" });
                w.WriteString("completeness", liq.Completeness == LiquidationCompleteness.Full ? "full" : "sampled");
                break;
            case CandleEvent c:
                w.WriteString("interval", c.Interval);
                w.WriteNumber("openTimeUs", c.OpenTimeUs);
                w.WriteString("open", spec.FormatPrice(c.Open));
                w.WriteString("high", spec.FormatPrice(c.High));
                w.WriteString("low", spec.FormatPrice(c.Low));
                w.WriteString("close", spec.FormatPrice(c.Close));
                w.WriteString("volume", spec.FormatQty(c.Volume));
                if (c.QuoteVolume is { } qv) w.WriteString("quoteVolume", Dec(qv));
                if (c.TakerBuyVolume is { } tbv) w.WriteString("takerBuyVolume", spec.FormatQty(tbv));
                if (c.TradeCount is { } count) w.WriteNumber("tradeCount", count);
                w.WriteBoolean("isClosed", c.IsClosed);
                w.WriteString("origin", c.Origin == CandleOrigin.Exchange ? "exchange" : "built");
                break;
            case QualityEvent q:
                w.WriteString("streamKey", q.Stream.ToString());
                w.WriteString("state", StateName(q.State));
                w.WriteNumber("fromUs", q.FromUs);
                if (q.ToUs is { } to) w.WriteNumber("toUs", to);
                w.WriteString("reason", q.Reason);
                if (q.Recovered is { } recovered) w.WriteBoolean("recovered", recovered);
                break;
            default:
                throw new NotSupportedException($"тип события {e.GetType().Name}");
        }

        w.WriteEndObject();
    }

    private static void WriteLevels(Utf8JsonWriter w, string name, ImmutableArray<PriceLevel> levels, InstrumentSpec spec)
    {
        w.WriteStartArray(name);
        foreach (var level in levels)
        {
            w.WriteStartArray();
            w.WriteStringValue(spec.FormatPrice(level.Price));
            w.WriteStringValue(spec.FormatQty(level.Qty));
            w.WriteEndArray();
        }

        w.WriteEndArray();
    }

    public static string SerializeInstrument(InstrumentSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("instrumentId", spec.Id.ToString());
            w.WriteNumber("specVersion", spec.SpecVersion);
            w.WriteNumber("validFromUs", spec.ValidFromUs);
            w.WriteString("market", CanonicalNames.Of(spec.Market));
            if (spec.ContractType is { } ct) w.WriteString("contractType", CanonicalNames.Of(ct));
            w.WriteString("baseAsset", spec.BaseAsset);
            w.WriteString("quoteAsset", spec.QuoteAsset);
            if (spec.SettleAsset is not null) w.WriteString("settleAsset", spec.SettleAsset);
            w.WriteNumber("priceDecimals", spec.PriceDecimals);
            w.WriteNumber("tickUnits", spec.TickUnits);
            w.WriteNumber("qtyDecimals", spec.QtyDecimals);
            w.WriteNumber("lotUnits", spec.LotUnits);
            if (spec.MinQtyUnits is { } min) w.WriteNumber("minQtyUnits", min);
            w.WriteString("quantityUnit", CanonicalNames.Of(spec.QuantityUnit));
            if (spec.ContractSize is { } size) w.WriteString("contractSize", Dec(size));
            if (spec.DeliveryTimeUs is { } delivery) w.WriteNumber("deliveryTimeUs", delivery);
            if (spec.FundingIntervalHours is { } fh) w.WriteNumber("fundingIntervalHours", fh);
            w.WriteString("status", CanonicalNames.Of(spec.Status));
            if (spec.SourceRawSha256 is not null) w.WriteString("sourceRawSha256", spec.SourceRawSha256);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    // ---------- Чтение ----------

    public static MarketEvent Deserialize(string json, IInstrumentCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(catalog);
        using var doc = JsonDocument.Parse(json);
        return Read(doc.RootElement, catalog);
    }

    public static MarketEvent Read(JsonElement root, IInstrumentCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var type = Str(root, "type");
        var id = InstrumentId.Parse(Str(root, "instrumentId"));
        var version = root.GetProperty("specVersion").GetInt32();
        var spec = catalog.Resolve(id, version);
        var meta = new EventMeta(
            Long(root, "eventTimeUs"),
            OptLong(root, "publishTimeUs"),
            Long(root, "recvTimeUs"),
            Long(root, "recvSeq"),
            ParseSource(Str(root, "source")),
            ReadFlags(root));

        return type switch
        {
            "trade" => new TradeEvent
            {
                Instrument = id, SpecVersion = version, Meta = meta,
                TradeId = Str(root, "tradeId"),
                VenueSeq = OptLong(root, "venueSeq"),
                Price = Price(root, "price", spec),
                Qty = Qty(root, "qty", spec),
                Aggressor = Str(root, "aggressor") switch { "buy" => Aggressor.Buy, "sell" => Aggressor.Sell, "unknown" => Aggressor.Unknown, var s => throw new FormatException($"aggressor «{s}»") },
                IsAggregate = root.GetProperty("isAggregate").GetBoolean(),
                FirstTradeId = OptLong(root, "firstTradeId"),
                LastTradeId = OptLong(root, "lastTradeId"),
                NormalQty = root.TryGetProperty("normalQty", out var nq) ? ParseFixed(nq.GetString(), spec.QtyDecimals, "normalQty") : null,
            },
            "book_delta" or "book_snapshot" => new BookEvent
            {
                Instrument = id, SpecVersion = version, Meta = meta,
                IsSnapshot = type == "book_snapshot",
                BookKind = BookKind.Parse(Str(root, "bookKind")),
                FirstUpdateId = OptLong(root, "firstUpdateId") ?? Long(root, "lastUpdateId"),
                LastUpdateId = Long(root, "lastUpdateId"),
                PrevUpdateId = OptLong(root, "prevUpdateId"),
                CrossSeq = OptLong(root, "crossSeq"),
                DepthLimit = root.TryGetProperty("depthLimit", out var dl) ? dl.GetInt32() : null,
                IsReset = root.TryGetProperty("isReset", out var reset) && reset.GetBoolean(),
                Bids = Levels(root, "bids", spec),
                Asks = Levels(root, "asks", spec),
            },
            "funding" => new FundingEvent
            {
                Instrument = id, SpecVersion = version, Meta = meta,
                Rate = Dec(root, "rate"),
                NextFundingTimeUs = OptLong(root, "nextFundingTimeUs"),
                IntervalHours = root.TryGetProperty("intervalHours", out var ih) ? ih.GetInt32() : null,
                Predicted = root.TryGetProperty("predicted", out var pr) ? pr.GetBoolean() : null,
                MarkPrice = OptDec(root, "markPrice"),
                IndexPrice = OptDec(root, "indexPrice"),
            },
            "open_interest" => new OpenInterestEvent
            {
                Instrument = id, SpecVersion = version, Meta = meta,
                OpenInterest = Dec(root, "openInterest"),
                OpenInterestValue = OptDec(root, "openInterestValue"),
                Granularity = ParseGranularity(Str(root, "granularity")),
            },
            "liquidation" => new LiquidationEvent
            {
                Instrument = id, SpecVersion = version, Meta = meta,
                LiquidatedSide = Str(root, "liquidatedSide") switch { "long" => PositionSide.LongPosition, "short" => PositionSide.ShortPosition, var s => throw new FormatException($"liquidatedSide «{s}»") },
                Price = Price(root, "price", spec),
                Qty = Qty(root, "qty", spec),
                PriceKind = Str(root, "priceKind") switch { "bankruptcy" => LiquidationPriceKind.Bankruptcy, "average" => LiquidationPriceKind.Average, "order" => LiquidationPriceKind.Order, var s => throw new FormatException($"priceKind «{s}»") },
                Completeness = Str(root, "completeness") switch { "full" => LiquidationCompleteness.Full, "sampled" => LiquidationCompleteness.Sampled, var s => throw new FormatException($"completeness «{s}»") },
            },
            "candle" => new CandleEvent
            {
                Instrument = id, SpecVersion = version, Meta = meta,
                Interval = Str(root, "interval"),
                OpenTimeUs = Long(root, "openTimeUs"),
                Open = Price(root, "open", spec),
                High = Price(root, "high", spec),
                Low = Price(root, "low", spec),
                Close = Price(root, "close", spec),
                Volume = Qty(root, "volume", spec),
                QuoteVolume = OptDec(root, "quoteVolume"),
                TakerBuyVolume = root.TryGetProperty("takerBuyVolume", out var tbv) ? ParseFixed(tbv.GetString(), spec.QtyDecimals, "takerBuyVolume") : null,
                TradeCount = OptLong(root, "tradeCount"),
                IsClosed = root.GetProperty("isClosed").GetBoolean(),
                Origin = Str(root, "origin") switch { "exchange" => CandleOrigin.Exchange, "built" => CandleOrigin.Built, var s => throw new FormatException($"origin «{s}»") },
            },
            "quality" => new QualityEvent
            {
                Instrument = id, SpecVersion = version, Meta = meta,
                Stream = StreamKey.TryParse(Str(root, "streamKey"), out var key) ? key : throw new FormatException("streamKey"),
                State = ParseState(Str(root, "state")),
                FromUs = Long(root, "fromUs"),
                ToUs = OptLong(root, "toUs"),
                Reason = Str(root, "reason"),
                Recovered = root.TryGetProperty("recovered", out var rec) ? rec.GetBoolean() : null,
            },
            _ => throw new FormatException($"неизвестный тип события «{type}»"),
        };
    }

    public static InstrumentSpec DeserializeInstrument(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        var id = InstrumentId.Parse(Str(r, "instrumentId"));
        if (!CanonicalNames.TryParseMarket(Str(r, "market"), out var market) || market != id.Market) throw new FormatException("market не совпадает с instrumentId");
        return new InstrumentSpec
        {
            Id = id,
            SpecVersion = r.GetProperty("specVersion").GetInt32(),
            ValidFromUs = Long(r, "validFromUs"),
            ContractType = r.TryGetProperty("contractType", out var ct) ? CanonicalNames.ParseContractType(ct.GetString()!) : null,
            BaseAsset = Str(r, "baseAsset"),
            QuoteAsset = Str(r, "quoteAsset"),
            SettleAsset = r.TryGetProperty("settleAsset", out var sa) ? sa.GetString() : null,
            PriceDecimals = r.GetProperty("priceDecimals").GetInt32(),
            TickUnits = Long(r, "tickUnits"),
            QtyDecimals = r.GetProperty("qtyDecimals").GetInt32(),
            LotUnits = Long(r, "lotUnits"),
            MinQtyUnits = OptLong(r, "minQtyUnits"),
            QuantityUnit = CanonicalNames.ParseQuantityUnit(Str(r, "quantityUnit")),
            ContractSize = OptDec(r, "contractSize"),
            DeliveryTimeUs = OptLong(r, "deliveryTimeUs"),
            FundingIntervalHours = r.TryGetProperty("fundingIntervalHours", out var fh) ? fh.GetInt32() : null,
            Status = CanonicalNames.ParseStatus(Str(r, "status")),
            SourceRawSha256 = r.TryGetProperty("sourceRawSha256", out var sha) ? sha.GetString() : null,
        };
    }

    // ---------- Имена ----------

    public static string TypeName(EventKind kind) => kind switch
    {
        EventKind.Trade => "trade",
        EventKind.BookDelta => "book_delta",
        EventKind.BookSnapshot => "book_snapshot",
        EventKind.Funding => "funding",
        EventKind.OpenInterest => "open_interest",
        EventKind.Liquidation => "liquidation",
        EventKind.Candle => "candle",
        EventKind.Quality => "quality",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public static string SourceName(EventSource source) => source switch
    {
        EventSource.Ws => "ws",
        EventSource.Rest => "rest",
        EventSource.Archive => "archive",
        EventSource.Replay => "replay",
        EventSource.Derived => "derived",
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, null),
    };

    public static EventSource ParseSource(string text) => text switch
    {
        "ws" => EventSource.Ws,
        "rest" => EventSource.Rest,
        "archive" => EventSource.Archive,
        "replay" => EventSource.Replay,
        "derived" => EventSource.Derived,
        _ => throw new FormatException($"source «{text}»"),
    };

    public static string StateName(StreamState state) => state switch
    {
        StreamState.Normal => "normal",
        StreamState.Syncing => "syncing",
        StreamState.Gap => "gap",
        StreamState.Stale => "stale",
        StreamState.Disconnected => "disconnected",
        StreamState.Unverified => "unverified",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    public static StreamState ParseState(string text) => text switch
    {
        "normal" => StreamState.Normal,
        "syncing" => StreamState.Syncing,
        "gap" => StreamState.Gap,
        "stale" => StreamState.Stale,
        "disconnected" => StreamState.Disconnected,
        "unverified" => StreamState.Unverified,
        _ => throw new FormatException($"state «{text}»"),
    };

    public static string GranularityName(OpenInterestGranularity g) => g switch
    {
        OpenInterestGranularity.Tick => "tick",
        OpenInterestGranularity.Poll => "poll",
        OpenInterestGranularity.Bucket5Min => "bucket_5m",
        OpenInterestGranularity.Bucket15Min => "bucket_15m",
        OpenInterestGranularity.Bucket1Hour => "bucket_1h",
        _ => throw new ArgumentOutOfRangeException(nameof(g), g, null),
    };

    public static OpenInterestGranularity ParseGranularity(string text) => text switch
    {
        "tick" => OpenInterestGranularity.Tick,
        "poll" => OpenInterestGranularity.Poll,
        "bucket_5m" => OpenInterestGranularity.Bucket5Min,
        "bucket_15m" => OpenInterestGranularity.Bucket15Min,
        "bucket_1h" => OpenInterestGranularity.Bucket1Hour,
        _ => throw new FormatException($"granularity «{text}»"),
    };

    private static readonly (EventFlags Flag, string Name)[] FlagNames =
    [
        (EventFlags.Backfill, "backfill"),
        (EventFlags.Archive, "archive"),
        (EventFlags.Estimated, "estimated"),
        (EventFlags.Incomplete, "incomplete"),
        (EventFlags.Late, "late"),
        (EventFlags.Rpi, "rpi"),
        (EventFlags.Block, "block"),
        (EventFlags.ParseError, "parse_error"),
        (EventFlags.GapBefore, "gap_before"),
    ];

    private static EventFlags ReadFlags(JsonElement root)
    {
        if (!root.TryGetProperty("flags", out var flags)) return EventFlags.None;
        var result = EventFlags.None;
        foreach (var item in flags.EnumerateArray())
        {
            var name = item.GetString();
            var found = Array.FindIndex(FlagNames, f => f.Name == name);
            if (found < 0) throw new FormatException($"неизвестный флаг «{name}»");
            result |= FlagNames[found].Flag;
        }

        return result;
    }

    // ---------- Числа ----------

    private static string Dec(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Str(JsonElement e, string name) => e.GetProperty(name).GetString() ?? throw new FormatException($"{name}: null");

    private static long Long(JsonElement e, string name) => e.GetProperty(name).GetInt64();

    private static long? OptLong(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.GetInt64() : null;

    private static decimal Dec(JsonElement e, string name) => ParseDecimal(Str(e, name), name);

    private static decimal? OptDec(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? ParseDecimal(v.GetString(), name) : null;

    private static decimal ParseDecimal(string? text, string name)
        => decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d)
            ? d
            : throw new FormatException($"{name}: «{text}» — не десятичное число");

    private static long Price(JsonElement e, string name, InstrumentSpec spec) => ParseFixed(Str(e, name), spec.PriceDecimals, name);

    private static long Qty(JsonElement e, string name, InstrumentSpec spec) => ParseFixed(Str(e, name), spec.QtyDecimals, name);

    private static long ParseFixed(string? text, int scale, string name)
        => FixedDecimal.TryParse(text.AsSpan(), scale, out var units, out var error)
            ? units
            : throw new FormatException($"{name}: «{text}» в масштабе {scale} — {error}");

    private static ImmutableArray<PriceLevel> Levels(JsonElement root, string name, InstrumentSpec spec)
    {
        var array = root.GetProperty(name);
        var builder = ImmutableArray.CreateBuilder<PriceLevel>(array.GetArrayLength());
        foreach (var level in array.EnumerateArray())
        {
            if (level.GetArrayLength() != 2) throw new FormatException($"{name}: уровень должен быть [цена, количество]");
            builder.Add(new PriceLevel(
                ParseFixed(level[0].GetString(), spec.PriceDecimals, name),
                ParseFixed(level[1].GetString(), spec.QtyDecimals, name)));
        }

        return builder.MoveToImmutable();
    }
}
