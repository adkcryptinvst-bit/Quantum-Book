using System.Collections.Immutable;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.OrderBook;
using QuantumBook.MarketData.Trades;

namespace QuantumBook.MarketData.Pipeline;

/// <summary>Чем поток является для актора инструмента.</summary>
public enum StreamRole
{
    Book = 1,
    Trades,
    /// <summary>Тикер: funding, OI, mark/index (Bybit <c>tickers</c>, Binance <c>markPrice</c>).</summary>
    Ticker,
    Liquidations,
}

/// <summary>
/// Как актор обрабатывает поток: декодер кадров WebSocket, декодер ответов REST (снимок стакана или догрузка сделок),
/// правило стакана или режим нумерации сделок. Всё биржевое приходит снаружи (из <c>QuantumBook.Exchanges</c>).
/// </summary>
public sealed record StreamBinding
{
    public required StreamKey Key { get; init; }
    public required StreamRole Role { get; init; }
    public required IFrameDecoder Decoder { get; init; }

    /// <summary>Для кадров с <see cref="EventSource.Rest"/>: снимок стакана или догрузка сделок.</summary>
    public IFrameDecoder? RestDecoder { get; init; }

    public IBookSyncRule? BookRule { get; init; }
    public TradeSequenceMode TradeMode { get; init; } = TradeSequenceMode.Contiguous;

    /// <summary>Нет кадров дольше — поток «нет обновлений» (DATA_QUALITY.md §1). Стакан считает это сам.</summary>
    public long StaleAfterUs { get; init; } = 60_000_000;
}

/// <summary>
/// Запросы актора к транспорту биржи. Вызываются из потока актора и не должны блокировать: транспорт ставит работу
/// в очередь и потом возвращает ответ кадром <see cref="EventSource.Rest"/> или отказ <see cref="ActorInputKind.RequestFailed"/>.
/// </summary>
public interface IVenueRequests
{
    void RequestBookSnapshot(StreamKey stream);

    void RequestTradeBackfill(StreamKey stream, long fromSeq, long toSeq);

    void RequestRecentTrades(StreamKey stream);
}

public enum ActorInputKind
{
    Frame = 1,
    StreamUp,
    StreamDown,
    RequestFailed,
    Tick,
}

/// <summary>Вход актора: кадр, смена связи потока, отказ запроса или такт таймера. Порядок входов — порядок обработки.</summary>
public readonly record struct ActorInput(ActorInputKind Kind, RawFrame Frame, StreamKey Stream, long TimeUs, string? Reason)
{
    public static ActorInput OfFrame(in RawFrame frame) => new(ActorInputKind.Frame, frame, frame.Stream, frame.RecvTimeUs, null);

    public static ActorInput Up(StreamKey stream, long timeUs) => new(ActorInputKind.StreamUp, default, stream, timeUs, null);

    public static ActorInput Down(StreamKey stream, long timeUs, string reason) => new(ActorInputKind.StreamDown, default, stream, timeUs, reason);

    public static ActorInput Failed(StreamKey stream, long timeUs, string reason) => new(ActorInputKind.RequestFailed, default, stream, timeUs, reason);

    public static ActorInput Tick(long nowUs) => new(ActorInputKind.Tick, default, default, nowUs, null);
}

/// <summary>
/// Приёмник сырого журнала (реализация — <c>QuantumBook.Storage</c>): кадры и смены связи потоков, чтобы повтор
/// дал актору те же входы. Не блокирует.
/// </summary>
public interface IRawFrameSink
{
    void Write(in RawFrame frame);

    /// <summary>Смена связи или отказ запроса (такты не пишутся: повтор строит их сам по времени).</summary>
    void WriteControl(in ActorInput input, long recvSeq);
}

/// <summary>Состояние одного потока для окна «Диагностика» (DATA_QUALITY.md §1, §5). Неизменяемый снимок.</summary>
public sealed record StreamHealth
{
    public required StreamKey Stream { get; init; }
    public required StreamRole Role { get; init; }
    public required StreamState State { get; init; }
    public required bool Connected { get; init; }

    /// <summary>Последняя причина смены состояния или проблема (на английском, как в журнале качества).</summary>
    public string? Reason { get; init; }

    public long Frames { get; init; }
    public long Events { get; init; }
    public double FramesPerSecond { get; init; }
    public double? LatencyP50Ms { get; init; }
    public double? LatencyP99Ms { get; init; }
    public long Gaps { get; init; }
    public double GapSeconds { get; init; }
    public long Resyncs { get; init; }
    public long Duplicates { get; init; }
    public long Late { get; init; }
    public long ParseErrors { get; init; }
    public long Backfilled { get; init; }
    public long LastEventTimeUs { get; init; }
}

/// <summary>
/// Кадр инструмента для UI (ADR-0010): только канонические типы, без форматов бирж. Публикуется актором по такту
/// таймера; UI берёт последний.
/// </summary>
public sealed record InstrumentFrame
{
    public required InstrumentSpec Spec { get; init; }
    public required long Version { get; init; }
    public required long NowUs { get; init; }
    public required ImmutableArray<StreamHealth> Streams { get; init; }
    public BookFrame? Book { get; init; }

    /// <summary>Последние сделки, новые первыми.</summary>
    public required ImmutableArray<TradeEvent> Tape { get; init; }

    public FundingEvent? Funding { get; init; }
    public OpenInterestEvent? OpenInterest { get; init; }

    /// <summary>Последние ликвидации, новые первыми.</summary>
    public required ImmutableArray<LiquidationEvent> Liquidations { get; init; }

    /// <summary>Наибольшее отставание обработки от получения за последнюю секунду (возраст очереди).</summary>
    public double QueueLagMs { get; init; }

    public long ProcessingErrors { get; init; }
    public string? LastProcessingError { get; init; }
}
