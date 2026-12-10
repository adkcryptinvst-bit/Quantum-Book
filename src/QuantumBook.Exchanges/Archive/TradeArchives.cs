using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Numerics;

namespace QuantumBook.Exchanges.Archive;

/// <summary>
/// Сделка из дневного архива биржи. Ключ сверки: Binance — номер агрегата, Bybit — <c>trdMatchID</c> (UUID).
/// <paramref name="TradeId"/> — номер так же, как его пишет живой поток (Binance — число, Bybit — UUID в нижнем регистре);
/// <paramref name="FirstId"/> и <paramref name="LastId"/> — первая и последняя сделка агрегата Binance.
/// </summary>
public readonly record struct ArchiveTrade(UInt128 Key, long TimeUs, long Price, long Qty, Aggressor Side, string? TradeId = null, long? FirstId = null, long? LastId = null, bool Rpi = false);

/// <summary>
/// Счётчики разбора архива: строки, которые не удалось прочитать, не теряются молча. Отдельно — строки с ценой мельче
/// масштаба цены инструмента (<see cref="FinerPrice"/>): формат верный, но цену нельзя записать без округления (опыт v1:
/// сделки RPI); живой поток такие сделки тоже не читает.
/// </summary>
public sealed class ArchiveParseStats
{
    /// <summary>Доля строк неверного формата, выше которой архив считается чужим форматом и день не дозаполняется.</summary>
    public const double MaxFormatRejectedShare = 0.001;

    public long Rows { get; set; }
    public long Rejected { get; set; }
    public string? FirstRejected { get; set; }
    public long FinerPrice { get; set; }
    public string? FirstFinerPrice { get; set; }
    public string? Header { get; set; }

    /// <summary>Строки неверного формата (без строк с ценой мельче масштаба).</summary>
    public long FormatRejected => Rejected - FinerPrice;

    /// <summary>Формат файла не тот: строк неверного формата больше 0,1 %.</summary>
    public bool FormatBroken => Rows > 0 && FormatRejected > Rows * MaxFormatRejectedShare;

    internal void Reject(string line)
    {
        Rejected++;
        FirstRejected ??= Cut(line);
    }

    internal void RejectFinerPrice(string line)
    {
        Rejected++;
        FinerPrice++;
        FirstFinerPrice ??= Cut(line);
    }

    private static string Cut(string line) => line.Length > 160 ? line[..160] : line;
}

/// <summary>
/// Публичные дневные архивы сделок (EXCHANGE_CAPABILITY_MATRIX.md): Binance USDⓈ-M <c>aggTrades</c> — ZIP с CHECKSUM
/// на <c>data.binance.vision</c> (появляется на следующий день около 09:00 UTC); Bybit linear — CSV.GZ на
/// <c>public.bybit.com</c>. Форматы сверены с настоящими файлами: Binance 2026-12-02; Bybit — в старом проекте (2026-11).
/// </summary>
public static class TradeArchives
{
    public const string BinanceHeader = "agg_trade_id,price,quantity,first_trade_id,last_trade_id,transact_time,is_buyer_maker";
    public const string BybitHeaderPrefix = "timestamp,symbol,side,size,price,tickDirection,trdMatchID";

    public static Uri DailyUri(InstrumentId id, DateOnly day)
    {
        var date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return id switch
        {
            { Venue: Venue.Binance, Market: MarketType.LinearPerp } => new Uri($"https://data.binance.vision/data/futures/um/daily/aggTrades/{id.Symbol}/{id.Symbol}-aggTrades-{date}.zip"),
            { Venue: Venue.Bybit, Market: MarketType.LinearPerp } => new Uri($"https://public.bybit.com/trading/{id.Symbol}/{id.Symbol}{date}.csv.gz"),
            _ => throw new NotSupportedException($"{id}: дневной архив сделок не поддержан"),
        };
    }

    /// <summary>Файл контрольной суммы (только Binance: <c>sha256  имя</c>).</summary>
    public static Uri? ChecksumUri(InstrumentId id, DateOnly day)
        => id.Venue == Venue.Binance ? new Uri(DailyUri(id, day) + ".CHECKSUM") : null;

    /// <summary>Сверяет SHA-256 файла с текстом CHECKSUM Binance.</summary>
    public static bool ChecksumMatches(Stream file, string checksumText)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(checksumText);
        var expected = checksumText.Trim().Split(' ', 2)[0];
        file.Position = 0;
        var actual = Convert.ToHexStringLower(SHA256.HashData(file));
        file.Position = 0;
        return string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);
    }

    public static IEnumerable<ArchiveTrade> Read(InstrumentSpec spec, Stream file, ArchiveParseStats stats)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return spec.Id.Venue switch
        {
            Venue.Binance => ReadBinanceAggTradesZip(spec, file, stats),
            Venue.Bybit => ReadBybitTradesGz(spec, file, stats),
            _ => throw new NotSupportedException($"{spec.Id}: дневной архив сделок не поддержан"),
        };
    }

    public static IEnumerable<ArchiveTrade> ReadBinanceAggTradesZip(InstrumentSpec spec, Stream zip, ArchiveParseStats stats)
    {
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
        var entry = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("в ZIP нет CSV");
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        foreach (var trade in ReadBinanceAggTradesCsv(spec, reader, stats)) yield return trade;
    }

    public static IEnumerable<ArchiveTrade> ReadBinanceAggTradesCsv(InstrumentSpec spec, TextReader reader, ArchiveParseStats stats)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(stats);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            if (!char.IsAsciiDigit(line[0]))
            {
                if (stats.Header is null && line.Trim() == BinanceHeader)
                {
                    stats.Header = line.Trim();
                    continue;
                }

                stats.Reject(line);
                continue;
            }

            stats.Rows++;
            var c = line.Split(',');
            if (c.Length < 7
                || !long.TryParse(c[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                || !FixedDecimal.TryParse(c[2].AsSpan(), spec.QtyDecimals, out var qty, out _)
                || !long.TryParse(c[3], NumberStyles.None, CultureInfo.InvariantCulture, out var firstId)
                || !long.TryParse(c[4], NumberStyles.None, CultureInfo.InvariantCulture, out var lastId)
                || !long.TryParse(c[5], NumberStyles.None, CultureInfo.InvariantCulture, out var timeMs)
                || c[6] is not ("true" or "false" or "True" or "False"))
            {
                stats.Reject(line);
                continue;
            }

            if (!TryPrice(c[1], spec, line, stats, out var price)) continue;

            // is_buyer_maker = true → покупатель стоял в книге, агрессор — продавец.
            var side = c[6] is "true" or "True" ? Aggressor.Sell : Aggressor.Buy;
            yield return new ArchiveTrade((UInt128)(ulong)id, timeMs * 1000, price, qty, side, id.ToString(CultureInfo.InvariantCulture), firstId, lastId);
        }
    }

    public static IEnumerable<ArchiveTrade> ReadBybitTradesGz(InstrumentSpec spec, Stream gz, ArchiveParseStats stats)
    {
        using var unzip = new GZipStream(gz, CompressionMode.Decompress, leaveOpen: true);
        using var reader = new StreamReader(unzip, Encoding.UTF8);
        foreach (var trade in ReadBybitTradesCsv(spec, reader, stats)) yield return trade;
    }

    public static IEnumerable<ArchiveTrade> ReadBybitTradesCsv(InstrumentSpec spec, TextReader reader, ArchiveParseStats stats)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(stats);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            if (!char.IsAsciiDigit(line[0]))
            {
                if (stats.Header is null && line.StartsWith(BybitHeaderPrefix, StringComparison.Ordinal))
                {
                    stats.Header = line.Trim();
                    continue;
                }

                stats.Reject(line);
                continue;
            }

            stats.Rows++;
            var c = line.Split(',');
            if (c.Length < 7
                || c[1] != spec.Id.Symbol
                || !TryParseSecondsToUs(c[0], out var timeUs)
                || c[2] is not ("Buy" or "Sell")
                || !FixedDecimal.TryParse(c[3].AsSpan(), spec.QtyDecimals, out var qty, out _)
                || !Guid.TryParse(c[6], out var guid)
                || !TryRpi(c, out var rpi))
            {
                stats.Reject(line);
                continue;
            }

            if (!TryPrice(c[4], spec, line, stats, out var price)) continue;
            yield return new ArchiveTrade(UuidKey(guid), timeUs, price, qty, c[2] == "Buy" ? Aggressor.Buy : Aggressor.Sell, guid.ToString("D"), Rpi: rpi);
        }
    }

    /// <summary>Ключ сверки Bybit: UUID сделки (<c>execId</c> в потоке, <c>trdMatchID</c> в архиве) как 128-битное число.</summary>
    public static bool TryUuidKey(string text, out UInt128 key)
    {
        key = default;
        if (!Guid.TryParse(text, out var guid)) return false;
        key = UuidKey(guid);
        return true;
    }

    private static UInt128 UuidKey(Guid guid)
    {
        Span<byte> bytes = stackalloc byte[16];
        guid.TryWriteBytes(bytes, bigEndian: true, out _);
        return new UInt128(System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(bytes), System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]));
    }

    /// <summary>Цена в масштабе инструмента; цена мельче масштаба считается отдельно (<see cref="ArchiveParseStats.FinerPrice"/>).</summary>
    private static bool TryPrice(string text, InstrumentSpec spec, string line, ArchiveParseStats stats, out long price)
    {
        if (FixedDecimal.TryParse(text.AsSpan(), spec.PriceDecimals, out price, out var error)) return true;
        if (error == DecimalParseError.ExcessPrecision) stats.RejectFinerPrice(line);
        else stats.Reject(line);
        return false;
    }

    /// <summary>Колонка RPI Bybit (есть не во всех файлах): пусто, 0/1, true/false.</summary>
    private static bool TryRpi(string[] columns, out bool rpi)
    {
        rpi = false;
        if (columns.Length < 11) return true;
        switch (columns[10].Trim())
        {
            case "" or "0" or "false" or "False" or "FALSE":
                return true;
            case "1" or "true" or "True" or "TRUE":
                rpi = true;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Сделка архива как каноническое событие (тот же вид, что у живого потока): источник и флаг «архив», время получения
    /// = время биржи (настоящего нет), номер получения 0. Binance — агрегат с номером <c>a</c> в <see cref="TradeEvent.VenueSeq"/>.
    /// </summary>
    public static TradeEvent ToEvent(InstrumentSpec spec, ArchiveTrade trade)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var binance = spec.Id.Venue == Venue.Binance;
        var flags = EventFlags.Archive | (trade.Rpi ? EventFlags.Rpi : EventFlags.None);
        return new TradeEvent
        {
            Instrument = spec.Id,
            SpecVersion = spec.SpecVersion,
            Meta = new EventMeta(trade.TimeUs, null, trade.TimeUs, 0, EventSource.Archive, flags),
            TradeId = trade.TradeId ?? throw new ArgumentException("у сделки архива нет номера", nameof(trade)),
            VenueSeq = binance && long.TryParse(trade.TradeId, NumberStyles.None, CultureInfo.InvariantCulture, out var seq) ? seq : null,
            Price = trade.Price,
            Qty = trade.Qty,
            Aggressor = trade.Side,
            IsAggregate = binance,
            FirstTradeId = trade.FirstId,
            LastTradeId = trade.LastId,
        };
    }

    /// <summary>«1795046400.1028» (секунды с дробью) → микросекунды, точно, без float; лишние знаки отбрасываются.</summary>
    public static bool TryParseSecondsToUs(string text, out long timeUs)
    {
        timeUs = 0;
        ArgumentNullException.ThrowIfNull(text);
        var dot = text.IndexOf('.', StringComparison.Ordinal);
        var whole = dot < 0 ? text : text[..dot];
        if (!long.TryParse(whole, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)) return false;
        long fraction = 0;
        if (dot >= 0)
        {
            var digits = text[(dot + 1)..];
            if (digits.Length == 0 || !digits.All(char.IsAsciiDigit)) return false;
            digits = digits.Length > 6 ? digits[..6] : digits.PadRight(6, '0');
            fraction = long.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);
        }

        if (seconds > (long.MaxValue - fraction) / 1_000_000) return false; // такой строки быть не может — не исключение, а отказ
        timeUs = (seconds * 1_000_000) + fraction;
        return true;
    }
}
