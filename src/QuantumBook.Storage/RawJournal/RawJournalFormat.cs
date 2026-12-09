using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;

namespace QuantumBook.Storage.RawJournal;

/// <summary>
/// Запись сырого журнала: кадр биржи (как пришёл) или смена связи потока. Из таких записей повтор восстанавливает
/// те же входы актора, что были вживую (ADR-0004).
/// </summary>
public readonly record struct JournalRecord(
    ActorInputKind Kind,
    long RecvSeq,
    long RecvTimeUs,
    int ConnId,
    EventSource Source,
    StreamKey Stream,
    ReadOnlyMemory<byte> Payload)
{
    /// <summary>Сырой кадр (только для <see cref="ActorInputKind.Frame"/>).</summary>
    public RawFrame ToFrame() => new(ConnId, RecvTimeUs, RecvSeq, Stream, Source, Payload);

    /// <summary>Вход актора, как он был вживую.</summary>
    public ActorInput ToInput() => Kind switch
    {
        ActorInputKind.Frame => ActorInput.OfFrame(ToFrame()),
        ActorInputKind.StreamUp => ActorInput.Up(Stream, RecvTimeUs),
        ActorInputKind.StreamDown => ActorInput.Down(Stream, RecvTimeUs, Encoding.UTF8.GetString(Payload.Span)),
        ActorInputKind.RequestFailed => ActorInput.Failed(Stream, RecvTimeUs, Encoding.UTF8.GetString(Payload.Span)),
        _ => throw new InvalidOperationException($"запись журнала вида {Kind} не переводится во вход актора"),
    };
}

/// <summary>
/// Формат <c>*.qraw</c> (DATABASE_DESIGN.md §1, §3, §7). Файл = заголовок + блоки. Блок = заголовок 40 байт
/// (<c>QRB1</c>, длины, число записей, время первой и последней записи, CRC-32 заголовка и данных) + записи, сжатые zstd.
/// Запись: вид, номер получения, время получения (у первой записи блока — полное, дальше разность с предыдущей),
/// соединение, источник, поток, данные. В заголовке блока — наименьшее и наибольшее время (для поиска по времени).
/// Файл ведётся на инструмент и день UTC по времени получения.
/// </summary>
public static class RawJournalFormat
{
    public const uint FileMagic = 0x57415251; // "QRAW" little-endian
    public const uint BlockMagic = 0x31425251; // "QRB1"
    public const ushort Version = 1;
    public const int BlockHeaderSize = 40;
    public const int CrcOffset = 32;
    public const string Extension = ".qraw";

    /// <summary>Путь файла дня: <c>{data}\raw\{биржа}\{рынок}\{символ}\{yyyy-MM-dd}.qraw</c>.</summary>
    public static string FilePath(string dataRoot, InstrumentId id, DateOnly day)
        => Path.Combine(Directory(dataRoot, id), day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + Extension);

    public static string Directory(string dataRoot, InstrumentId id)
        => Path.Combine(dataRoot, "raw", CanonicalNames.Of(id.Venue), CanonicalNames.Of(id.Market), id.Symbol);

    public static DateOnly DayOf(long timeUs)
    {
        const long maxUs = 253_402_300_799_999_999L; // конец 9999-12-31 от 1970-01-01, мкс
        if (timeUs <= 0) return DateOnly.FromDateTime(DateTime.UnixEpoch);
        if (timeUs >= maxUs) return DateOnly.MaxValue;
        return DateOnly.FromDateTime(DateTime.UnixEpoch.AddTicks(timeUs * 10));
    }

    public static long DayStartUs(DateOnly day) => (day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) - DateTime.UnixEpoch).Ticks / 10;

    public static bool TryParseDay(string path, out DateOnly day)
        => DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(path), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    // ---------- Заголовок файла ----------

    public static byte[] FileHeader(InstrumentId id, DateOnly day)
    {
        var instrument = Encoding.UTF8.GetBytes(id.ToString());
        var dayText = Encoding.UTF8.GetBytes(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        var header = new byte[8 + 2 + instrument.Length + 2 + dayText.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(header, FileMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), Version);
        var at = 8;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(at), (ushort)instrument.Length);
        instrument.CopyTo(header, at + 2);
        at += 2 + instrument.Length;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(at), (ushort)dayText.Length);
        dayText.CopyTo(header, at + 2);
        return header;
    }

    /// <summary>Читает заголовок файла; возвращает его длину, или −1, если это не файл журнала.</summary>
    public static int ReadFileHeader(ReadOnlySpan<byte> data, out InstrumentId id, out DateOnly day)
    {
        id = default;
        day = default;
        if (data.Length < 12 || BinaryPrimitives.ReadUInt32LittleEndian(data) != FileMagic) return -1;
        if (BinaryPrimitives.ReadUInt16LittleEndian(data[4..]) != Version) return -1;
        var at = 8;
        var instrumentLength = BinaryPrimitives.ReadUInt16LittleEndian(data[at..]);
        if (data.Length < at + 2 + instrumentLength + 2) return -1;
        if (!InstrumentId.TryParse(Encoding.UTF8.GetString(data.Slice(at + 2, instrumentLength)), out id)) return -1;
        at += 2 + instrumentLength;
        var dayLength = BinaryPrimitives.ReadUInt16LittleEndian(data[at..]);
        if (data.Length < at + 2 + dayLength) return -1;
        if (!DateOnly.TryParseExact(Encoding.UTF8.GetString(data.Slice(at + 2, dayLength)), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day)) return -1;
        return at + 2 + dayLength;
    }

    // ---------- Записи ----------

    internal static void WriteRecord(ArrayBufferWriter<byte> buffer, in JournalRecord record, long previousTimeUs)
    {
        var stream = record.Stream.ToString();
        var streamBytes = Encoding.UTF8.GetByteCount(stream);
        var span = buffer.GetSpan(1 + (5 * 10) + 1 + streamBytes + record.Payload.Length);
        var at = 0;
        span[at++] = (byte)record.Kind;
        at += WriteVarint(span[at..], (ulong)record.RecvSeq);
        at += WriteVarint(span[at..], ZigZag(record.RecvTimeUs - previousTimeUs));
        at += WriteVarint(span[at..], (uint)record.ConnId);
        span[at++] = (byte)record.Source;
        at += WriteVarint(span[at..], (uint)streamBytes);
        at += Encoding.UTF8.GetBytes(stream, span[at..]);
        at += WriteVarint(span[at..], (uint)record.Payload.Length);
        record.Payload.Span.CopyTo(span[at..]);
        at += record.Payload.Length;
        buffer.Advance(at);
    }

    internal static JournalRecord ReadRecord(ReadOnlyMemory<byte> block, ref int at, ref long previousTimeUs, Dictionary<string, StreamKey> streams)
    {
        var span = block.Span;
        var kind = (ActorInputKind)span[at++];
        var seq = (long)ReadVarint(span, ref at);
        var time = previousTimeUs + UnZigZag(ReadVarint(span, ref at));
        previousTimeUs = time;
        var conn = (int)ReadVarint(span, ref at);
        var source = (EventSource)span[at++];
        var streamLength = (int)ReadVarint(span, ref at);
        var streamText = Encoding.UTF8.GetString(span.Slice(at, streamLength));
        at += streamLength;
        if (!streams.TryGetValue(streamText, out var stream))
        {
            if (!StreamKey.TryParse(streamText, out stream)) throw new FormatException($"неверный ключ потока в журнале: {streamText}");
            streams.Add(streamText, stream);
        }

        var payloadLength = (int)ReadVarint(span, ref at);
        var payload = block.Slice(at, payloadLength);
        at += payloadLength;
        return new JournalRecord(kind, seq, time, conn, source, stream, payload);
    }

    private static ulong ZigZag(long value) => (ulong)((value << 1) ^ (value >> 63));

    private static long UnZigZag(ulong value) => (long)(value >> 1) ^ -(long)(value & 1);

    private static int WriteVarint(Span<byte> span, ulong value)
    {
        var at = 0;
        while (value >= 0x80)
        {
            span[at++] = (byte)(value | 0x80);
            value >>= 7;
        }

        span[at++] = (byte)value;
        return at;
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> span, ref int at)
    {
        ulong result = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            var b = span[at++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
        }

        throw new FormatException("слишком длинное число в журнале");
    }

    // ---------- Заголовок блока ----------

    internal readonly record struct BlockHeader(int CompressedLength, int RawLength, int Count, long FirstTimeUs, long LastTimeUs, uint Crc);

    internal static void WriteBlockHeader(Span<byte> header, int compressedLength, int rawLength, int count, long firstTimeUs, long lastTimeUs)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(header, BlockMagic);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], compressedLength);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], rawLength);
        BinaryPrimitives.WriteInt32LittleEndian(header[12..], count);
        BinaryPrimitives.WriteInt64LittleEndian(header[16..], firstTimeUs);
        BinaryPrimitives.WriteInt64LittleEndian(header[24..], lastTimeUs);
        BinaryPrimitives.WriteUInt32LittleEndian(header[CrcOffset..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header[36..], 0);
    }

    internal static bool TryReadBlockHeader(ReadOnlySpan<byte> header, out BlockHeader result)
    {
        result = default;
        if (header.Length < BlockHeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(header) != BlockMagic) return false;
        var compressed = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
        var raw = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
        var count = BinaryPrimitives.ReadInt32LittleEndian(header[12..]);
        if (compressed <= 0 || raw <= 0 || count <= 0 || raw > 1 << 30 || compressed > 1 << 30) return false;
        result = new BlockHeader(compressed, raw, count, BinaryPrimitives.ReadInt64LittleEndian(header[16..]), BinaryPrimitives.ReadInt64LittleEndian(header[24..]), BinaryPrimitives.ReadUInt32LittleEndian(header[CrcOffset..]));
        return true;
    }

    /// <summary>CRC-32 первых 32 байт заголовка и сжатых данных.</summary>
    internal static uint Crc(ReadOnlySpan<byte> header, ReadOnlySpan<byte> compressed)
    {
        var crc = new System.IO.Hashing.Crc32();
        crc.Append(header[..CrcOffset]);
        crc.Append(compressed);
        return crc.GetCurrentHashAsUInt32();
    }
}
