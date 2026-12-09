using System.Collections.Immutable;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;

namespace QuantumBook.MarketData.OrderBook;

/// <summary>Состояние книги одного потока (ORDERBOOK_ENGINE.md §2).</summary>
public enum BookState
{
    Empty = 0,
    /// <summary>Подписка есть, ждём снимок; изменения копятся в ограниченном буфере.</summary>
    Buffering,
    /// <summary>Снимок загружен, ждём первое изменение, сходящееся со снимком.</summary>
    Syncing,
    Live,
    /// <summary>Разрыв, пересечение или сброс биржи: книга очищена, нужен новый снимок.</summary>
    Resyncing,
    /// <summary>Нет событий дольше порога.</summary>
    Stale,
    /// <summary>Поток без гарантии непрерывности давно не сверялся со снимком REST.</summary>
    Unverified,
}

public enum SyncAction
{
    Apply = 1,
    /// <summary>Событие старше книги или повтор — отбросить.</summary>
    DropOld,
    /// <summary>Снимка ещё нет — отложить в буфер.</summary>
    Buffer,
    /// <summary>Разрыв или несовпадение — очистить книгу и синхронизироваться заново.</summary>
    Resync,
}

public readonly record struct SyncDecision(SyncAction Action, string? Reason = null)
{
    public static SyncDecision Apply { get; } = new(SyncAction.Apply);
    public static SyncDecision Buffer { get; } = new(SyncAction.Buffer);

    public static SyncDecision DropOld(string? reason = null) => new(SyncAction.DropOld, reason);

    public static SyncDecision Resync(string reason) => new(SyncAction.Resync, reason);
}

/// <summary>Что правилу биржи нужно знать о книге.</summary>
public readonly record struct BookSyncState(
    BookState State,
    bool HasSnapshot,
    long SnapshotUpdateId,
    long LastUpdateId,
    bool FirstDeltaApplied,
    long? FirstBufferedFirstUpdateId,
    long? FirstBufferedLastUpdateId);

/// <summary>
/// Правило синхронизации стакана конкретной биржи и потока (EXCHANGE_ADAPTER_CONTRACT.md §4). Чистая функция
/// от события и состояния книги; живёт в адаптере биржи, движок книги одинаков для всех.
/// </summary>
public interface IBookSyncRule
{
    string Name { get; }

    /// <summary>Снимок приходит в самом потоке (Bybit <c>orderbook.N</c>); иначе нужен снимок REST.</summary>
    bool SnapshotInStream { get; }

    /// <summary>Документация биржи гарантирует непрерывность номеров, то есть разрыв всегда виден.</summary>
    bool GuaranteesContinuity { get; }

    SyncDecision OnSnapshot(BookEvent snapshot, in BookSyncState state);

    SyncDecision OnDelta(BookEvent delta, in BookSyncState state);
}

/// <summary>Наблюдатель изменений уровней (факт, ORDERBOOK_ENGINE.md §6): Δq = новое − старое.</summary>
public interface IBookChangeListener
{
    void OnLevelChanged(bool isBid, long price, long oldQty, long newQty, in EventMeta meta);

    /// <summary>Книга заменена снимком или очищена: изменения до и после не сравниваются.</summary>
    void OnBookReset(long epoch, in EventMeta meta);
}

/// <summary>
/// Создаёт наблюдателя изменений для книги потока (хранилище пишет применённые изменения и контрольные снимки).
/// <paramref name="book"/> отдаёт текущую книгу; вызывается только из потока актора.
/// </summary>
public interface IBookListenerFactory
{
    IBookChangeListener? CreateBookListener(StreamKey stream, Func<L2Book> book);
}

public sealed record BookFeedOptions
{
    /// <summary>Сколько изменений держать, пока нет снимка. Переполнение — видимый пропуск и новая синхронизация.</summary>
    public int BufferCapacity { get; init; } = 50_000;

    /// <summary>Нет событий дольше — состояние «нет обновлений».</summary>
    public long StaleAfterUs { get; init; } = 3_000_000;

    /// <summary>Как часто сверять со снимком REST потоки без гарантии непрерывности.</summary>
    public long VerifyEveryUs { get; init; } = 5 * 60 * 1_000_000L;

    /// <summary>Сколько расхождений записывать в причину при несовпадении со снимком.</summary>
    public int MaxReportedDifferences { get; init; } = 10;
}

/// <summary>Счётчики книги (видны в окне диагностики, DATA_QUALITY.md §5).</summary>
public sealed class BookFeedCounters
{
    public long Applied { get; internal set; }
    public long Dropped { get; internal set; }
    public long Buffered { get; internal set; }
    public long BufferOverflows { get; internal set; }
    public long Resyncs { get; internal set; }
    public long Crossed { get; internal set; }
    public long Snapshots { get; internal set; }
    public long Verifications { get; internal set; }
    public long Mismatches { get; internal set; }
}

public enum SnapshotCheckResult
{
    Match = 1,
    Mismatch,
    /// <summary>Снимок не на том же номере или книга не в рабочем состоянии — сравнивать нельзя.</summary>
    NotComparable,
}

/// <summary>Неизменяемый снимок книги для UI (ORDERBOOK_ENGINE.md §8): верх N уровней каждой стороны и состояние.</summary>
public sealed record BookFrame(
    StreamKey Stream,
    BookState State,
    long Epoch,
    long LastUpdateId,
    long EventTimeUs,
    ImmutableArray<PriceLevel> Bids,
    ImmutableArray<PriceLevel> Asks,
    long? BidKnownFloor,
    long? AskKnownCeiling)
{
    /// <summary>Книге можно доверять как текущей.</summary>
    public bool IsTrusted => State is BookState.Live;
}
