using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Hashing;
using System.Text;
using QuantumBook.MarketData.Events;

namespace QuantumBook.MarketData.Determinism;

/// <summary>
/// Хэш прогона (ADR-0008): xxHash64 последовательности канонических событий в фиксированном двоичном виде.
/// Не зависит от того, как события разбиты на пакеты: хэш по одному = хэш пакетом. Два прогона одной записи
/// должны дать один хэш — так сравниваются live, история и повтор.
/// </summary>
public sealed class RunHasher : ICanonicalSink
{
    private readonly XxHash64 _hash = new();
    private readonly ArrayBufferWriter<byte> _buffer = new(256);

    public long Count { get; private set; }

    public void Publish(MarketEvent marketEvent)
    {
        ArgumentNullException.ThrowIfNull(marketEvent);
        _buffer.ResetWrittenCount();
        CanonicalBinary.Write(marketEvent, _buffer);
        _hash.Append(_buffer.WrittenSpan);
        Count++;
    }

    public ulong Current => _hash.GetCurrentHashAsUInt64();

    public string Hex => Current.ToString("x16", CultureInfo.InvariantCulture);
}

/// <summary>Фиксированное двоичное представление события для хэша (порядок полей и формат не меняются без новой версии).</summary>
public static class CanonicalBinary
{
    public const byte FormatVersion = 1;

    public static void Write(MarketEvent e, IBufferWriter<byte> w)
    {
        ArgumentNullException.ThrowIfNull(e);
        ArgumentNullException.ThrowIfNull(w);
        U8(w, FormatVersion);
        U8(w, (byte)e.Kind);
        Str(w, e.Instrument.ToString());
        I64(w, e.SpecVersion);
        I64(w, e.Meta.EventTimeUs);
        OptI64(w, e.Meta.PublishTimeUs);
        I64(w, e.Meta.RecvTimeUs);
        I64(w, e.Meta.RecvSeq);
        U8(w, (byte)e.Meta.Source);
        I64(w, (long)e.Meta.Flags);
        switch (e)
        {
            case TradeEvent t:
                Str(w, t.TradeId);
                OptI64(w, t.VenueSeq);
                I64(w, t.Price);
                I64(w, t.Qty);
                U8(w, (byte)t.Aggressor);
                U8(w, t.IsAggregate ? (byte)1 : (byte)0);
                OptI64(w, t.FirstTradeId);
                OptI64(w, t.LastTradeId);
                OptI64(w, t.NormalQty);
                break;
            case BookEvent b:
                U8(w, b.IsSnapshot ? (byte)1 : (byte)0);
                U8(w, (byte)b.BookKind.Type);
                I64(w, b.BookKind.Depth);
                I64(w, b.FirstUpdateId);
                I64(w, b.LastUpdateId);
                OptI64(w, b.PrevUpdateId);
                OptI64(w, b.CrossSeq);
                OptI64(w, b.DepthLimit);
                U8(w, b.IsReset ? (byte)1 : (byte)0);
                I64(w, b.Bids.Length);
                foreach (var level in b.Bids)
                {
                    I64(w, level.Price);
                    I64(w, level.Qty);
                }

                I64(w, b.Asks.Length);
                foreach (var level in b.Asks)
                {
                    I64(w, level.Price);
                    I64(w, level.Qty);
                }

                break;
            case FundingEvent f:
                Dec(w, f.Rate);
                OptI64(w, f.NextFundingTimeUs);
                OptI64(w, f.IntervalHours);
                OptI64(w, f.Predicted is null ? null : f.Predicted.Value ? 1 : 0);
                OptDec(w, f.MarkPrice);
                OptDec(w, f.IndexPrice);
                break;
            case OpenInterestEvent oi:
                Dec(w, oi.OpenInterest);
                OptDec(w, oi.OpenInterestValue);
                U8(w, (byte)oi.Granularity);
                break;
            case LiquidationEvent l:
                U8(w, (byte)l.LiquidatedSide);
                I64(w, l.Price);
                I64(w, l.Qty);
                U8(w, (byte)l.PriceKind);
                U8(w, (byte)l.Completeness);
                break;
            case CandleEvent c:
                Str(w, c.Interval);
                I64(w, c.OpenTimeUs);
                I64(w, c.Open);
                I64(w, c.High);
                I64(w, c.Low);
                I64(w, c.Close);
                I64(w, c.Volume);
                OptDec(w, c.QuoteVolume);
                OptI64(w, c.TakerBuyVolume);
                OptI64(w, c.TradeCount);
                U8(w, c.IsClosed ? (byte)1 : (byte)0);
                U8(w, (byte)c.Origin);
                break;
            case QualityEvent q:
                Str(w, q.Stream.ToString());
                U8(w, (byte)q.State);
                I64(w, q.FromUs);
                OptI64(w, q.ToUs);
                Str(w, q.Reason);
                OptI64(w, q.Recovered is null ? null : q.Recovered.Value ? 1 : 0);
                break;
            default:
                throw new NotSupportedException($"тип события {e.GetType().Name}");
        }
    }

    private static void U8(IBufferWriter<byte> w, byte value)
    {
        w.GetSpan(1)[0] = value;
        w.Advance(1);
    }

    private static void I64(IBufferWriter<byte> w, long value)
    {
        BinaryPrimitives.WriteInt64LittleEndian(w.GetSpan(8), value);
        w.Advance(8);
    }

    private static void OptI64(IBufferWriter<byte> w, long? value)
    {
        U8(w, value.HasValue ? (byte)1 : (byte)0);
        if (value.HasValue) I64(w, value.Value);
    }

    private static void Dec(IBufferWriter<byte> w, decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        foreach (var part in bits)
        {
            BinaryPrimitives.WriteInt32LittleEndian(w.GetSpan(4), part);
            w.Advance(4);
        }
    }

    private static void OptDec(IBufferWriter<byte> w, decimal? value)
    {
        U8(w, value.HasValue ? (byte)1 : (byte)0);
        if (value.HasValue) Dec(w, value.Value);
    }

    private static void Str(IBufferWriter<byte> w, string value)
    {
        var count = Encoding.UTF8.GetByteCount(value);
        I64(w, count);
        var span = w.GetSpan(count);
        Encoding.UTF8.GetBytes(value, span);
        w.Advance(count);
    }
}
