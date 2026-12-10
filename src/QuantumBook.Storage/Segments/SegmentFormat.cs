using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using QuantumBook.MarketData.Instruments;

namespace QuantumBook.Storage.Segments;

/// <summary>Что лежит в файле дня (DATABASE_DESIGN.md §1).</summary>
public enum SegmentKind
{
    /// <summary>Сделки одного потока: <c>trade-{вариант}.qbt</c>.</summary>
    Trades = 1,
    /// <summary>Применённые изменения стакана и контрольные снимки: <c>book-{вариант}.qbb</c>.</summary>
    Book,
    /// <summary>Funding, открытый интерес, ликвидации и отметки качества всех потоков: <c>events.qbm</c>.</summary>
    Events,
}

/// <summary>
/// Сегменты хранилища (DATABASE_DESIGN.md §3). Файл = заголовок + блоки. Блок = заголовок 40 байт (<c>QSB1</c>,
/// длины, число записей, наименьшее и наибольшее время биржи, CRC-32 заголовка и данных) + записи, сжатые zstd.
/// Записи внутри блока — построчно, числа — разностью с предыдущей записью (zigzag-varint); блок читается сам по себе.
/// Путь: <c>{data}\{биржа}\{рынок}\{символ}\{yyyy}\{MM}\{dd}\{файл}</c>, день — UTC.
/// </summary>
public static class SegmentFormat
{
    public const uint FileMagic = 0x47455351; // "QSEG"
    public const uint BlockMagic = 0x31425351; // "QSB1"
    public const ushort Version = 1;
    public const int BlockHeaderSize = 40;
    public const int CrcOffset = 32;
    public const string EventsFile = "events.qbm";

    public static string DayDirectory(string dataRoot, InstrumentId id, DateOnly day)
        => Path.Combine(
            InstrumentDirectory(dataRoot, id),
            day.Year.ToString("D4", CultureInfo.InvariantCulture),
            day.Month.ToString("D2", CultureInfo.InvariantCulture),
            day.Day.ToString("D2", CultureInfo.InvariantCulture));

    public static string InstrumentDirectory(string dataRoot, InstrumentId id)
        => Path.Combine(dataRoot, CanonicalNames.Of(id.Venue), CanonicalNames.Of(id.Market), id.Symbol);

    /// <summary>
    /// Вариант в имени файла: у сделок — <c>agg</c> (агрегаты Binance) или <c>raw</c> (отдельные сделки), у стакана —
    /// вариант потока (<c>diff</c>, <c>full</c>, <c>depth_200</c>), у событий — пусто.
    /// </summary>
    public static string TradeVariant(bool aggregate) => aggregate ? "agg" : "raw";

    /// <summary>Окончание варианта у файла дозаполнения из архива биржи: <c>trade-agg.archive.qbt</c> рядом с <c>trade-agg.qbt</c>.</summary>
    public const string ArchiveSuffix = ".archive";

    /// <summary>Вариант файла дозаполнения сделок из архива биржи (план 4А.8).</summary>
    public static string ArchiveVariant(string variant) => variant + ArchiveSuffix;

    /// <summary>Файл дозаполнения из архива: вариант кончается на <see cref="ArchiveSuffix"/>; <paramref name="baseVariant"/> — вариант потока.</summary>
    public static bool IsArchiveVariant(string variant, out string baseVariant)
    {
        ArgumentNullException.ThrowIfNull(variant);
        if (variant.Length > ArchiveSuffix.Length && variant.EndsWith(ArchiveSuffix, StringComparison.Ordinal))
        {
            baseVariant = variant[..^ArchiveSuffix.Length];
            return true;
        }

        baseVariant = variant;
        return false;
    }

    /// <summary>Имя файла: <c>trade-agg.qbt</c>, <c>book-diff.qbb</c>, <c>events.qbm</c>.</summary>
    public static string FileName(SegmentKind kind, string variant) => kind switch
    {
        SegmentKind.Trades => $"trade-{Safe(variant)}.qbt",
        SegmentKind.Book => $"book-{Safe(variant)}.qbb",
        SegmentKind.Events => EventsFile,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static string FilePath(string dataRoot, InstrumentId id, DateOnly day, SegmentKind kind, string variant)
        => Path.Combine(DayDirectory(dataRoot, id, day), FileName(kind, variant));

    private static string Safe(string variant)
    {
        if (variant.Length == 0) throw new ArgumentException("пустой вариант потока", nameof(variant));
        foreach (var c in variant)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '.')) throw new ArgumentException($"вариант потока «{variant}» не годится для имени файла", nameof(variant));
        }

        return variant;
    }

    // ---------- Заголовок файла ----------

    /// <summary>Заголовок: магия, версия, вид, инструмент, день, вариант (для событий — пустая строка).</summary>
    public static byte[] FileHeader(SegmentKind kind, InstrumentId id, DateOnly day, string variant)
    {
        var parts = new[]
        {
            Encoding.UTF8.GetBytes(id.ToString()),
            Encoding.UTF8.GetBytes(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            Encoding.UTF8.GetBytes(variant),
        };
        var header = new byte[8 + parts.Sum(p => 2 + p.Length)];
        BinaryPrimitives.WriteUInt32LittleEndian(header, FileMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), (ushort)kind);
        var at = 8;
        foreach (var part in parts)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(at), (ushort)part.Length);
            part.CopyTo(header, at + 2);
            at += 2 + part.Length;
        }

        return header;
    }

    /// <summary>Читает заголовок файла; возвращает его длину, или −1, если это не сегмент этой версии.</summary>
    public static int ReadFileHeader(ReadOnlySpan<byte> data, out SegmentHeader header)
    {
        header = default;
        if (data.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(data) != FileMagic) return -1;
        if (BinaryPrimitives.ReadUInt16LittleEndian(data[4..]) != Version) return -1;
        var kind = (SegmentKind)BinaryPrimitives.ReadUInt16LittleEndian(data[6..]);
        if (kind is not (SegmentKind.Trades or SegmentKind.Book or SegmentKind.Events)) return -1;
        var at = 8;
        var texts = new string[3];
        for (var i = 0; i < texts.Length; i++)
        {
            if (data.Length < at + 2) return -1;
            var length = BinaryPrimitives.ReadUInt16LittleEndian(data[at..]);
            if (data.Length < at + 2 + length) return -1;
            texts[i] = Encoding.UTF8.GetString(data.Slice(at + 2, length));
            at += 2 + length;
        }

        if (!InstrumentId.TryParse(texts[0], out var id)) return -1;
        if (!DateOnly.TryParseExact(texts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) return -1;
        if ((texts[2].Length == 0) != (kind == SegmentKind.Events)) return -1;
        header = new SegmentHeader(kind, id, day, texts[2]);
        return at;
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

    /// <summary>CRC-32 (IEEE, как у сырого журнала) первых 32 байт заголовка и сжатых данных.</summary>
    internal static uint Crc(ReadOnlySpan<byte> header, ReadOnlySpan<byte> compressed)
    {
        var crc = new System.IO.Hashing.Crc32();
        crc.Append(header[..CrcOffset]);
        crc.Append(compressed);
        return crc.GetCurrentHashAsUInt32();
    }
}

/// <summary>Заголовок файла сегмента.</summary>
public readonly record struct SegmentHeader(SegmentKind Kind, InstrumentId Instrument, DateOnly Day, string Variant);

/// <summary>Числа переменной длины: 7 бит на байт; знаковые — через zigzag.</summary>
internal static class Varint
{
    public static ulong ZigZag(long value) => (ulong)((value << 1) ^ (value >> 63));

    public static long UnZigZag(ulong value) => (long)(value >> 1) ^ -(long)(value & 1);

    public static void Write(System.Buffers.ArrayBufferWriter<byte> buffer, ulong value)
    {
        var span = buffer.GetSpan(10);
        var at = 0;
        while (value >= 0x80)
        {
            span[at++] = (byte)(value | 0x80);
            value >>= 7;
        }

        span[at++] = (byte)value;
        buffer.Advance(at);
    }

    public static void WriteSigned(System.Buffers.ArrayBufferWriter<byte> buffer, long value) => Write(buffer, ZigZag(value));

    public static ulong Read(ReadOnlySpan<byte> span, ref int at)
    {
        ulong result = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            var b = span[at++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
        }

        throw new FormatException("слишком длинное число в сегменте");
    }

    public static long ReadSigned(ReadOnlySpan<byte> span, ref int at) => UnZigZag(Read(span, ref at));
}
