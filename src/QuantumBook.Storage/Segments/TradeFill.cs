using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;

namespace QuantumBook.Storage.Segments;

/// <summary>Итог записи дозаполнения: файл, сколько сделок дописано, создан ли файл этой записью.</summary>
public sealed record TradeFillCommit(string Path, long Records, bool Created);

/// <summary>
/// Дозаполнение сделок дня из архива биржи (план 4А.8): недостающие сделки пишутся в отдельный файл
/// <c>trade-{вариант}.archive.qbt</c> рядом с нашей записью <c>trade-{вариант}.qbt</c>, которая не меняется никогда.
/// Сделки копятся во временном файле рядом (<c>*.tmp</c>), он сбрасывается на диск и только потом становится файлом
/// дозаполнения: файл появляется целым или не появляется. Если файл дозаполнения уже есть, новые сделки дописываются в
/// него блоками (файлы рынка только растут). Не потокобезопасен; вызывать под замком хранилища.
/// </summary>
public sealed class TradeFillWriter : IDisposable
{
    public const string TempSuffix = ".tmp";

    private readonly SegmentAppender _temp;
    private readonly string _path;
    private readonly InstrumentId _id;
    private readonly DateOnly _day;
    private readonly string _variant;
    private readonly int _zstdLevel;
    private readonly int _blockRecords;
    private bool _done;

    private TradeFillWriter(SegmentAppender temp, string path, InstrumentId id, DateOnly day, string variant, int zstdLevel, int blockRecords)
    {
        _temp = temp;
        _path = path;
        _id = id;
        _day = day;
        _variant = variant;
        _zstdLevel = zstdLevel;
        _blockRecords = blockRecords;
    }

    /// <summary>Файл дозаполнения дня.</summary>
    public string Path => _path;

    /// <summary>Сколько сделок добавлено.</summary>
    public long Records { get; private set; }

    /// <param name="variant">Вариант потока сделок (<c>agg</c> или <c>raw</c>), без окончания <c>.archive</c>.</param>
    public static TradeFillWriter Begin(string dataRoot, InstrumentId id, DateOnly day, string variant, int zstdLevel = 3, int blockRecords = 65_536)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blockRecords);
        var archiveVariant = SegmentFormat.ArchiveVariant(variant);
        var path = SegmentFormat.FilePath(dataRoot, id, day, SegmentKind.Trades, archiveVariant);
        var temp = path + TempSuffix;
        if (File.Exists(temp)) File.Delete(temp); // остаток прерванной записи: он не стал файлом дозаполнения
        return new TradeFillWriter(SegmentAppender.Open(temp, SegmentKind.Trades, id, day, archiveVariant, zstdLevel), path, id, day, archiveVariant, zstdLevel, blockRecords);
    }

    public void Add(TradeEvent trade)
    {
        ArgumentNullException.ThrowIfNull(trade);
        ObjectDisposedException.ThrowIf(_done, this);
        if (trade.Instrument != _id) throw new ArgumentException($"сделка {trade.Instrument}, а файл {_id}", nameof(trade));
        Append(_temp, trade, _blockRecords);
        Records++;
    }

    /// <summary>
    /// Сделка в блок; блок закрывается по числу записей и на скачке времени биржи больше 2 с, как у живой записи
    /// (<see cref="MarketStoreOptions.SplitBlockOnJumpUs"/>): по заголовкам блоков видно, какое время дозаполнено.
    /// </summary>
    private static void Append(SegmentAppender appender, TradeEvent trade, int blockRecords)
    {
        var time = trade.Meta.EventTimeUs;
        if (appender.Count > 0 && Math.Abs(time - appender.LastAddedUs) > SplitBlockOnJumpUs) appender.CloseBlock();
        appender.Add(time, 0, (codec, buffer) => codec.WriteTrade(buffer, trade));
        if (appender.Count >= blockRecords) appender.CloseBlock();
    }

    private static readonly long SplitBlockOnJumpUs = new MarketStoreOptions().SplitBlockOnJumpUs;

    /// <summary>
    /// Переносит записанное в файл дозаполнения. Ничего не добавлено — временный файл удаляется, файл дня не трогается.
    /// </summary>
    public TradeFillCommit Commit()
    {
        ObjectDisposedException.ThrowIf(_done, this);
        _done = true;
        var temp = _temp.Path;
        try
        {
            _temp.CloseBlock();
            _temp.Sync();
        }
        finally
        {
            _temp.Dispose();
        }

        if (Records == 0)
        {
            File.Delete(temp);
            return new TradeFillCommit(_path, 0, false);
        }

        if (!File.Exists(_path))
        {
            File.Move(temp, _path, overwrite: false);
            return new TradeFillCommit(_path, Records, true);
        }

        // Файл уже есть: дописываем блоками. Открытие проверяет его и отрезает оборванный хвост прошлой записи.
        using (var appender = SegmentAppender.Open(_path, SegmentKind.Trades, _id, _day, _variant, _zstdLevel))
        {
            foreach (var trade in SegmentReader.ReadTrades(temp)) Append(appender, trade, _blockRecords);

            appender.CloseBlock();
            appender.Sync();
        }

        File.Delete(temp);
        return new TradeFillCommit(_path, Records, false);
    }

    /// <summary>Без <see cref="Commit"/> записанное отбрасывается (временный файл удаляется).</summary>
    public void Dispose()
    {
        if (_done) return;
        _done = true;
        var temp = _temp.Path;
        _temp.Dispose();
        try
        {
            File.Delete(temp);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Останется *.tmp: его уберёт следующая запись дозаполнения или бюджет диска через сутки.
        }
    }
}

/// <summary>
/// Сделки дня для графика и отчётов (план 4А.8): наша запись <c>trade-{вариант}.qbt</c> и дозаполнение из архива
/// <c>trade-{вариант}.archive.qbt</c> одним потоком по времени биржи. При равном времени наша сделка идёт первой; повтор
/// одной и той же сделки (тот же номер в пределах 10 минут) отбрасывается — так ничего не задваивается, даже если
/// пересборка из журнала позже добавила в день часть, которая уже была дозаполнена.
/// </summary>
public static class TradeDay
{
    /// <summary>Окно поиска повторов: одна сделка в записи и в архиве расходится по времени не больше чем на миллисекунды.</summary>
    public const long DuplicateWindowUs = 10L * 60 * 1_000_000;

    public static string RecordedPath(string dataRoot, InstrumentId id, DateOnly day, string variant)
        => SegmentFormat.FilePath(dataRoot, id, day, SegmentKind.Trades, variant);

    public static string ArchivePath(string dataRoot, InstrumentId id, DateOnly day, string variant)
        => SegmentFormat.FilePath(dataRoot, id, day, SegmentKind.Trades, SegmentFormat.ArchiveVariant(variant));

    /// <summary>Сделки дня в [<paramref name="fromUs"/>, <paramref name="toUs"/>] по времени биржи.</summary>
    public static IEnumerable<TradeEvent> Read(string dataRoot, InstrumentId id, DateOnly day, string variant, long fromUs = long.MinValue, long toUs = long.MaxValue)
    {
        var recorded = RecordedPath(dataRoot, id, day, variant);
        var archive = ArchivePath(dataRoot, id, day, variant);
        var hasRecorded = File.Exists(recorded);
        var hasArchive = File.Exists(archive);
        var source = (hasRecorded, hasArchive) switch
        {
            (true, true) => Merge(SegmentReader.ReadTrades(recorded, fromUs, toUs), SegmentReader.ReadTrades(archive, fromUs, toUs)),
            (true, false) => SegmentReader.ReadTrades(recorded, fromUs, toUs),
            (false, true) => SegmentReader.ReadTrades(archive, fromUs, toUs),
            _ => [],
        };
        return source.Where(t => t.Meta.EventTimeUs >= fromUs && t.Meta.EventTimeUs <= toUs);
    }

    /// <summary>Слияние двух потоков по времени (запись первой при равенстве) без повторов по номеру сделки.</summary>
    public static IEnumerable<TradeEvent> Merge(IEnumerable<TradeEvent> recorded, IEnumerable<TradeEvent> archive)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        ArgumentNullException.ThrowIfNull(archive);
        return Join(recorded, archive, dedup: true);
    }

    /// <summary>
    /// Слияние двух потоков по времени без отбрасывания повторов — для сверки с архивом, которая сама считает повторы
    /// и должна видеть, из какого файла каждая сделка.
    /// </summary>
    public static IEnumerable<TradeEvent> Interleave(IEnumerable<TradeEvent> recorded, IEnumerable<TradeEvent> archive)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        ArgumentNullException.ThrowIfNull(archive);
        return Join(recorded, archive, dedup: false);
    }

    private static IEnumerable<TradeEvent> Join(IEnumerable<TradeEvent> recorded, IEnumerable<TradeEvent> archive, bool dedup)
    {
        using var a = recorded.GetEnumerator();
        using var b = archive.GetEnumerator();
        var hasA = a.MoveNext();
        var hasB = b.MoveNext();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var order = new Queue<(long TimeUs, string Key)>();
        while (hasA || hasB)
        {
            TradeEvent next;
            if (hasA && (!hasB || a.Current.Meta.EventTimeUs <= b.Current.Meta.EventTimeUs))
            {
                next = a.Current;
                hasA = a.MoveNext();
            }
            else
            {
                next = b.Current;
                hasB = b.MoveNext();
            }

            if (!dedup)
            {
                yield return next;
                continue;
            }

            var time = next.Meta.EventTimeUs;
            while (order.Count > 0 && order.Peek().TimeUs < time - DuplicateWindowUs) seen.Remove(order.Dequeue().Key);
            var key = Key(next.TradeId);
            if (!seen.Add(key)) continue;
            order.Enqueue((time, key));
            yield return next;
        }
    }

    /// <summary>Номер сделки для сравнения: UUID — в одном написании (живой поток и архив могут писать по-разному).</summary>
    private static string Key(string tradeId) => Guid.TryParse(tradeId, out var guid) ? guid.ToString("D") : tradeId;
}
