using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;

namespace QuantumBook.Storage.Segments;

/// <summary>Почему в файле стакана записан контрольный снимок.</summary>
public enum BookCheckpointReason
{
    /// <summary>Книга загружена снимком биржи (новая эпоха).</summary>
    Snapshot = 1,
    /// <summary>Книга очищена (разрыв, пересечение, обрыв связи): до следующего снимка она неизвестна.</summary>
    Cleared,
    /// <summary>Раз в 5 минут — чтобы читать с любого места, не проходя день с начала.</summary>
    Periodic,
    /// <summary>Первая запись файла (новый день или новый запуск записи).</summary>
    FileStart,
}

/// <summary>Запись файла стакана: изменение уровня или контрольный снимок.</summary>
public abstract record BookRecord(EventMeta Meta);

/// <summary>Уровень изменился на бирже и применён к книге (количество абсолютное, 0 — уровня нет).</summary>
public sealed record BookChange(EventMeta Meta, bool IsBid, long Price, long Qty) : BookRecord(Meta);

/// <summary>
/// Книга целиком в этот момент (уровни от лучшего). Снимок, сделанный посреди события биржи, уже содержит изменения
/// этого события, сделанные до него; остальные изменения события идут следом.
/// </summary>
public sealed record BookCheckpoint(EventMeta Meta, long Epoch, BookCheckpointReason Reason, ImmutableArray<PriceLevel> Bids, ImmutableArray<PriceLevel> Asks) : BookRecord(Meta);

/// <summary>
/// Кодирование записей внутри блока. Состояние (предыдущие значения для разностей) сбрасывается в начале каждого
/// блока, поэтому блок читается без предыдущих.
/// </summary>
internal sealed class SegmentCodec
{
    private const int SameMeta = 1;
    private const int HasPublish = 1 << 1;

    private EventMeta _meta;
    private bool _hasMeta;
    private long _price;
    private long _numericId;
    private long _venueSeq;
    private long _first;
    private long _last;

    public void Reset()
    {
        _meta = default;
        _hasMeta = false;
        _price = 0;
        _numericId = 0;
        _venueSeq = 0;
        _first = 0;
        _last = 0;
    }

    // ---------- Время и происхождение ----------

    private int MetaBits(in EventMeta meta)
        => _hasMeta && meta == _meta ? SameMeta : (meta.PublishTimeUs.HasValue ? HasPublish : 0);

    private void WriteMeta(ArrayBufferWriter<byte> buffer, in EventMeta meta, int bits)
    {
        if ((bits & SameMeta) != 0) return;
        Varint.WriteSigned(buffer, meta.EventTimeUs - _meta.EventTimeUs);
        if (meta.PublishTimeUs is { } publish) Varint.WriteSigned(buffer, publish - meta.EventTimeUs);
        Varint.WriteSigned(buffer, meta.RecvTimeUs - meta.EventTimeUs);
        Varint.WriteSigned(buffer, meta.RecvSeq - _meta.RecvSeq);
        Varint.Write(buffer, (ulong)meta.Source);
        Varint.Write(buffer, (ulong)meta.Flags);
        _meta = meta;
        _hasMeta = true;
    }

    private EventMeta ReadMeta(ReadOnlySpan<byte> span, ref int at, int bits)
    {
        if ((bits & SameMeta) != 0)
        {
            if (!_hasMeta) throw new FormatException("ссылка на предыдущее время в первой записи блока");
            return _meta;
        }

        var eventTime = _meta.EventTimeUs + Varint.ReadSigned(span, ref at);
        long? publish = (bits & HasPublish) != 0 ? eventTime + Varint.ReadSigned(span, ref at) : null;
        var recv = eventTime + Varint.ReadSigned(span, ref at);
        var seq = _meta.RecvSeq + Varint.ReadSigned(span, ref at);
        var source = (EventSource)Varint.Read(span, ref at);
        var flags = (EventFlags)Varint.Read(span, ref at);
        _meta = new EventMeta(eventTime, publish, recv, seq, source, flags);
        _hasMeta = true;
        return _meta;
    }

    // ---------- Сделки ----------

    private const int TradeHasVenueSeq = 1 << 2;
    private const int TradeHasFirst = 1 << 3;
    private const int TradeHasLast = 1 << 4;
    private const int TradeHasNormalQty = 1 << 5;
    private const int TradeAggregate = 1 << 6;
    private const int TradeSpecVersion = 1 << 7;

    private const int IdNumeric = 0;
    private const int IdGuid = 1;
    private const int IdText = 2;

    public void WriteTrade(ArrayBufferWriter<byte> buffer, TradeEvent t)
    {
        var bits = MetaBits(t.Meta);
        if (t.VenueSeq.HasValue) bits |= TradeHasVenueSeq;
        if (t.FirstTradeId.HasValue) bits |= TradeHasFirst;
        if (t.LastTradeId.HasValue) bits |= TradeHasLast;
        if (t.NormalQty.HasValue) bits |= TradeHasNormalQty;
        if (t.IsAggregate) bits |= TradeAggregate;
        if (t.SpecVersion != 1) bits |= TradeSpecVersion;

        var idKind = IdText;
        long numeric = 0;
        Guid guid = default;
        if (long.TryParse(t.TradeId, NumberStyles.None, CultureInfo.InvariantCulture, out numeric)
            && numeric.ToString(CultureInfo.InvariantCulture) == t.TradeId)
        {
            idKind = IdNumeric;
        }
        else if (Guid.TryParseExact(t.TradeId, "D", out guid) && guid.ToString("D") == t.TradeId)
        {
            idKind = IdGuid;
        }

        var head = buffer.GetSpan(2);
        head[0] = (byte)bits;
        head[1] = (byte)((int)t.Aggressor | (idKind << 2));
        buffer.Advance(2);
        WriteMeta(buffer, t.Meta, bits);
        if ((bits & TradeSpecVersion) != 0) Varint.Write(buffer, (uint)t.SpecVersion);
        switch (idKind)
        {
            case IdNumeric:
                Varint.WriteSigned(buffer, numeric - _numericId);
                _numericId = numeric;
                break;
            case IdGuid:
                guid.TryWriteBytes(buffer.GetSpan(16));
                buffer.Advance(16);
                break;
            default:
                WriteText(buffer, t.TradeId);
                break;
        }

        if (t.VenueSeq is { } venueSeq)
        {
            Varint.WriteSigned(buffer, venueSeq - _venueSeq);
            _venueSeq = venueSeq;
        }

        Varint.WriteSigned(buffer, t.Price - _price);
        _price = t.Price;
        Varint.WriteSigned(buffer, t.Qty);
        if (t.FirstTradeId is { } first)
        {
            Varint.WriteSigned(buffer, first - _first);
            _first = first;
        }

        if (t.LastTradeId is { } last)
        {
            Varint.WriteSigned(buffer, last - _last);
            _last = last;
        }

        if (t.NormalQty is { } normal) Varint.WriteSigned(buffer, normal - t.Qty);
    }

    public TradeEvent ReadTrade(ReadOnlySpan<byte> span, ref int at, InstrumentId instrument)
    {
        int bits = span[at++];
        int second = span[at++];
        var meta = ReadMeta(span, ref at, bits);
        var specVersion = (bits & TradeSpecVersion) != 0 ? (int)Varint.Read(span, ref at) : 1;
        string id;
        switch (second >> 2)
        {
            case IdNumeric:
                _numericId += Varint.ReadSigned(span, ref at);
                id = _numericId.ToString(CultureInfo.InvariantCulture);
                break;
            case IdGuid:
                id = new Guid(span.Slice(at, 16)).ToString("D");
                at += 16;
                break;
            case IdText:
                id = ReadText(span, ref at);
                break;
            default:
                throw new FormatException("неизвестный вид номера сделки");
        }

        long? venueSeq = null;
        if ((bits & TradeHasVenueSeq) != 0)
        {
            _venueSeq += Varint.ReadSigned(span, ref at);
            venueSeq = _venueSeq;
        }

        _price += Varint.ReadSigned(span, ref at);
        var qty = Varint.ReadSigned(span, ref at);
        long? first = null, last = null, normal = null;
        if ((bits & TradeHasFirst) != 0)
        {
            _first += Varint.ReadSigned(span, ref at);
            first = _first;
        }

        if ((bits & TradeHasLast) != 0)
        {
            _last += Varint.ReadSigned(span, ref at);
            last = _last;
        }

        if ((bits & TradeHasNormalQty) != 0) normal = qty + Varint.ReadSigned(span, ref at);
        return new TradeEvent
        {
            Instrument = instrument,
            SpecVersion = specVersion,
            Meta = meta,
            TradeId = id,
            VenueSeq = venueSeq,
            Price = _price,
            Qty = qty,
            Aggressor = (Aggressor)(second & 3),
            IsAggregate = (bits & TradeAggregate) != 0,
            FirstTradeId = first,
            LastTradeId = last,
            NormalQty = normal,
        };
    }

    // ---------- Стакан ----------

    private const int BookTypeShift = 2;
    private const int BookBid = 0;
    private const int BookAsk = 1;
    private const int BookCheckpointType = 2;

    public void WriteBook(ArrayBufferWriter<byte> buffer, BookRecord record)
    {
        var bits = MetaBits(record.Meta);
        switch (record)
        {
            case BookChange change:
                bits |= (change.IsBid ? BookBid : BookAsk) << BookTypeShift;
                WriteByte(buffer, bits);
                WriteMeta(buffer, change.Meta, bits);
                Varint.WriteSigned(buffer, change.Price - _price);
                _price = change.Price;
                Varint.WriteSigned(buffer, change.Qty);
                break;
            case BookCheckpoint checkpoint:
                bits |= BookCheckpointType << BookTypeShift;
                WriteByte(buffer, bits);
                WriteMeta(buffer, checkpoint.Meta, bits);
                Varint.Write(buffer, (ulong)checkpoint.Reason);
                Varint.WriteSigned(buffer, checkpoint.Epoch);
                WriteLevels(buffer, checkpoint.Bids);
                WriteLevels(buffer, checkpoint.Asks);
                break;
            default:
                throw new ArgumentException($"неизвестная запись стакана {record.GetType().Name}", nameof(record));
        }
    }

    public BookRecord ReadBook(ReadOnlySpan<byte> span, ref int at)
    {
        int bits = span[at++];
        var meta = ReadMeta(span, ref at, bits);
        switch ((bits >> BookTypeShift) & 3)
        {
            case BookBid:
            case BookAsk:
                _price += Varint.ReadSigned(span, ref at);
                return new BookChange(meta, ((bits >> BookTypeShift) & 3) == BookBid, _price, Varint.ReadSigned(span, ref at));
            case BookCheckpointType:
                var reason = (BookCheckpointReason)Varint.Read(span, ref at);
                var epoch = Varint.ReadSigned(span, ref at);
                var bids = ReadLevels(span, ref at);
                var asks = ReadLevels(span, ref at);
                return new BookCheckpoint(meta, epoch, reason, bids, asks);
            default:
                throw new FormatException("неизвестный вид записи стакана");
        }
    }

    private void WriteLevels(ArrayBufferWriter<byte> buffer, ImmutableArray<PriceLevel> levels)
    {
        Varint.Write(buffer, (uint)levels.Length);
        foreach (var level in levels)
        {
            Varint.WriteSigned(buffer, level.Price - _price);
            _price = level.Price;
            Varint.WriteSigned(buffer, level.Qty);
        }
    }

    private ImmutableArray<PriceLevel> ReadLevels(ReadOnlySpan<byte> span, ref int at)
    {
        var count = (int)Varint.Read(span, ref at);
        if (count > span.Length) throw new FormatException("число уровней больше блока");
        var builder = ImmutableArray.CreateBuilder<PriceLevel>(count);
        for (var i = 0; i < count; i++)
        {
            _price += Varint.ReadSigned(span, ref at);
            builder.Add(new PriceLevel(_price, Varint.ReadSigned(span, ref at)));
        }

        return builder.MoveToImmutable();
    }

    // ---------- Funding, OI, ликвидации, качество ----------

    private const int OptA = 1 << 2;
    private const int OptB = 1 << 3;
    private const int OptC = 1 << 4;
    private const int OptD = 1 << 5;
    private const int OptE = 1 << 6;

    /// <summary>Пишет событие; <see langword="false"/> — такой вид не хранится в файле событий.</summary>
    public static bool IsStoredEvent(MarketEvent e) => e is FundingEvent or OpenInterestEvent or LiquidationEvent or QualityEvent;

    public void WriteEvent(ArrayBufferWriter<byte> buffer, MarketEvent e)
    {
        var bits = MetaBits(e.Meta);
        switch (e)
        {
            case FundingEvent f:
                if (f.NextFundingTimeUs.HasValue) bits |= OptA;
                if (f.IntervalHours.HasValue) bits |= OptB;
                if (f.Predicted.HasValue) bits |= OptC;
                if (f.MarkPrice.HasValue) bits |= OptD;
                if (f.IndexPrice.HasValue) bits |= OptE;
                Begin(buffer, EventKind.Funding, bits, e);
                WriteDecimal(buffer, f.Rate);
                if (f.NextFundingTimeUs is { } next) Varint.WriteSigned(buffer, next - f.Meta.EventTimeUs);
                if (f.IntervalHours is { } hours) Varint.WriteSigned(buffer, hours);
                if (f.Predicted is { } predicted) WriteByte(buffer, predicted ? 1 : 0);
                if (f.MarkPrice is { } mark) WriteDecimal(buffer, mark);
                if (f.IndexPrice is { } index) WriteDecimal(buffer, index);
                break;
            case OpenInterestEvent oi:
                if (oi.OpenInterestValue.HasValue) bits |= OptA;
                Begin(buffer, EventKind.OpenInterest, bits, e);
                WriteDecimal(buffer, oi.OpenInterest);
                if (oi.OpenInterestValue is { } value) WriteDecimal(buffer, value);
                Varint.Write(buffer, (ulong)oi.Granularity);
                break;
            case LiquidationEvent l:
                Begin(buffer, EventKind.Liquidation, bits, e);
                Varint.Write(buffer, (ulong)l.LiquidatedSide);
                Varint.WriteSigned(buffer, l.Price);
                Varint.WriteSigned(buffer, l.Qty);
                Varint.Write(buffer, (ulong)l.PriceKind);
                Varint.Write(buffer, (ulong)l.Completeness);
                break;
            case QualityEvent q:
                if (q.ToUs.HasValue) bits |= OptA;
                if (q.Recovered.HasValue) bits |= OptB;
                Begin(buffer, EventKind.Quality, bits, e);
                WriteText(buffer, q.Stream.ToString());
                Varint.Write(buffer, (ulong)q.State);
                Varint.WriteSigned(buffer, q.FromUs - q.Meta.EventTimeUs);
                if (q.ToUs is { } to) Varint.WriteSigned(buffer, to - q.FromUs);
                WriteText(buffer, q.Reason);
                if (q.Recovered is { } recovered) WriteByte(buffer, recovered ? 1 : 0);
                break;
            default:
                throw new ArgumentException($"событие {e.Kind} не хранится в файле событий", nameof(e));
        }
    }

    private void Begin(ArrayBufferWriter<byte> buffer, EventKind kind, int bits, MarketEvent e)
    {
        WriteByte(buffer, (int)kind);
        WriteByte(buffer, bits);
        WriteMeta(buffer, e.Meta, bits);
        Varint.Write(buffer, (uint)e.SpecVersion);
    }

    public MarketEvent ReadEvent(ReadOnlySpan<byte> span, ref int at, InstrumentId instrument)
    {
        var kind = (EventKind)span[at++];
        int bits = span[at++];
        var meta = ReadMeta(span, ref at, bits);
        var specVersion = (int)Varint.Read(span, ref at);
        switch (kind)
        {
            case EventKind.Funding:
                var rate = ReadDecimal(span, ref at);
                long? next = (bits & OptA) != 0 ? meta.EventTimeUs + Varint.ReadSigned(span, ref at) : null;
                int? hours = (bits & OptB) != 0 ? (int)Varint.ReadSigned(span, ref at) : null;
                bool? predicted = (bits & OptC) != 0 ? span[at++] != 0 : null;
                decimal? mark = (bits & OptD) != 0 ? ReadDecimal(span, ref at) : null;
                decimal? index = (bits & OptE) != 0 ? ReadDecimal(span, ref at) : null;
                return new FundingEvent
                {
                    Instrument = instrument,
                    SpecVersion = specVersion,
                    Meta = meta,
                    Rate = rate,
                    NextFundingTimeUs = next,
                    IntervalHours = hours,
                    Predicted = predicted,
                    MarkPrice = mark,
                    IndexPrice = index,
                };
            case EventKind.OpenInterest:
                var oi = ReadDecimal(span, ref at);
                decimal? value = (bits & OptA) != 0 ? ReadDecimal(span, ref at) : null;
                return new OpenInterestEvent
                {
                    Instrument = instrument,
                    SpecVersion = specVersion,
                    Meta = meta,
                    OpenInterest = oi,
                    OpenInterestValue = value,
                    Granularity = (OpenInterestGranularity)Varint.Read(span, ref at),
                };
            case EventKind.Liquidation:
                return new LiquidationEvent
                {
                    Instrument = instrument,
                    SpecVersion = specVersion,
                    Meta = meta,
                    LiquidatedSide = (PositionSide)Varint.Read(span, ref at),
                    Price = Varint.ReadSigned(span, ref at),
                    Qty = Varint.ReadSigned(span, ref at),
                    PriceKind = (LiquidationPriceKind)Varint.Read(span, ref at),
                    Completeness = (LiquidationCompleteness)Varint.Read(span, ref at),
                };
            case EventKind.Quality:
                var streamText = ReadText(span, ref at);
                if (!StreamKey.TryParse(streamText, out var stream)) throw new FormatException($"неверный поток в отметке качества: {streamText}");
                var state = (StreamState)Varint.Read(span, ref at);
                var from = meta.EventTimeUs + Varint.ReadSigned(span, ref at);
                long? to = (bits & OptA) != 0 ? from + Varint.ReadSigned(span, ref at) : null;
                var reason = ReadText(span, ref at);
                bool? recovered = (bits & OptB) != 0 ? span[at++] != 0 : null;
                return new QualityEvent
                {
                    Instrument = instrument,
                    SpecVersion = specVersion,
                    Meta = meta,
                    Stream = stream,
                    State = state,
                    FromUs = from,
                    ToUs = to,
                    Reason = reason,
                    Recovered = recovered,
                };
            default:
                throw new FormatException($"неизвестный вид события {kind}");
        }
    }

    // ---------- Мелочи ----------

    private static void WriteByte(ArrayBufferWriter<byte> buffer, int value)
    {
        buffer.GetSpan(1)[0] = (byte)value;
        buffer.Advance(1);
    }

    private static void WriteText(ArrayBufferWriter<byte> buffer, string text)
    {
        var length = Encoding.UTF8.GetByteCount(text);
        Varint.Write(buffer, (uint)length);
        Encoding.UTF8.GetBytes(text, buffer.GetSpan(length));
        buffer.Advance(length);
    }

    private static string ReadText(ReadOnlySpan<byte> span, ref int at)
    {
        var length = (int)Varint.Read(span, ref at);
        var text = Encoding.UTF8.GetString(span.Slice(at, length));
        at += length;
        return text;
    }

    /// <summary>decimal — четыре 32-битных слова как есть (масштаб сохраняется).</summary>
    private static void WriteDecimal(ArrayBufferWriter<byte> buffer, decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        foreach (var word in bits) Varint.Write(buffer, (uint)word);
    }

    private static decimal ReadDecimal(ReadOnlySpan<byte> span, ref int at)
    {
        Span<int> bits = stackalloc int[4];
        for (var i = 0; i < 4; i++) bits[i] = unchecked((int)(uint)Varint.Read(span, ref at));
        return new decimal(bits);
    }
}
