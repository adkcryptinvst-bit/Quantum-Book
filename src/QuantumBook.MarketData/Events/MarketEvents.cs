using System.Collections.Immutable;
using QuantumBook.MarketData.Instruments;

namespace QuantumBook.MarketData.Events;

/// <summary>Откуда пришло событие.</summary>
public enum EventSource
{
    Ws = 1,
    Rest,
    Archive,
    Replay,
    /// <summary>Порождено нашим кодом (отметки качества).</summary>
    Derived,
}

/// <summary>Флаги события (CANONICAL_MARKET_DATA.md §7).</summary>
[Flags]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711", Justification = "«flags» — термин канонической модели (поле flags в JSON Schema)")]
public enum EventFlags
{
    None = 0,
    Backfill = 1 << 0,
    Archive = 1 << 1,
    /// <summary>Оценка по L2, показывается со знаком «≈».</summary>
    Estimated = 1 << 2,
    /// <summary>Поток неполный по природе (Binance forceOrder — не больше одного события в секунду).</summary>
    Incomplete = 1 << 3,
    /// <summary>Пришло позже событий с бо́льшим временем биржи.</summary>
    Late = 1 << 4,
    Rpi = 1 << 5,
    Block = 1 << 6,
    ParseError = 1 << 7,
    /// <summary>Перед этим событием обнаружен разрыв.</summary>
    GapBefore = 1 << 8,
}

/// <summary>
/// Время и происхождение события. Время биржи и время получения ПК не смешиваются: бары строятся по
/// <see cref="EventTimeUs"/>, задержка — <see cref="RecvTimeUs"/> − <see cref="PublishTimeUs"/>.
/// </summary>
public readonly record struct EventMeta(long EventTimeUs, long? PublishTimeUs, long RecvTimeUs, long RecvSeq, EventSource Source, EventFlags Flags = EventFlags.None)
{
    public EventMeta WithFlags(EventFlags add) => this with { Flags = Flags | add };
}

public enum EventKind
{
    Trade = 1,
    BookDelta,
    BookSnapshot,
    Funding,
    OpenInterest,
    Liquidation,
    Candle,
    Quality,
}

/// <summary>Каноническое событие рынка. Всё после декодера биржи работает только с этими типами.</summary>
public abstract record MarketEvent
{
    public required InstrumentId Instrument { get; init; }
    public int SpecVersion { get; init; } = 1;
    public required EventMeta Meta { get; init; }
    public abstract EventKind Kind { get; }
}

public enum Aggressor
{
    Unknown = 0,
    Buy,
    Sell,
}

/// <summary>Сделка (CANONICAL_MARKET_DATA.md §5.1). Цена и количество — в масштабе спецификации инструмента.</summary>
public sealed record TradeEvent : MarketEvent
{
    public override EventKind Kind => EventKind.Trade;
    public required string TradeId { get; init; }
    /// <summary>Bybit <c>seq</c> (общий для пачки сделок); Binance — номер агрегата <c>a</c> или сделки <c>t</c>.</summary>
    public long? VenueSeq { get; init; }
    public required long Price { get; init; }
    public required long Qty { get; init; }
    public required Aggressor Aggressor { get; init; }
    public required bool IsAggregate { get; init; }
    /// <summary>Binance <c>f</c> — справочно, не для контроля непрерывности.</summary>
    public long? FirstTradeId { get; init; }
    public long? LastTradeId { get; init; }
    /// <summary>Binance <c>nq</c> — объём без сделок с RPI-заявками.</summary>
    public long? NormalQty { get; init; }
}

/// <summary>Уровень стакана: цена → суммарное количество (абсолютное; 0 — удалить уровень).</summary>
public readonly record struct PriceLevel(long Price, long Qty);

public enum BookKindType
{
    /// <summary>Binance <c>@depth</c>: поток изменений, снимок — REST.</summary>
    Diff = 1,
    /// <summary>Bybit <c>orderbook.N</c>: ограниченная глубина, снимок приходит в потоке.</summary>
    Depth,
    /// <summary>Bybit <c>orderbook.full</c>: только изменения, снимок — REST.</summary>
    Full,
    Rpi,
}

/// <summary>Вид стакана: <c>diff</c>, <c>depth_50</c>, <c>full</c>, <c>rpi</c>.</summary>
public readonly record struct BookKind(BookKindType Type, int Depth)
{
    public static BookKind Diff => new(BookKindType.Diff, 0);
    public static BookKind Full => new(BookKindType.Full, 0);
    public static BookKind Rpi => new(BookKindType.Rpi, 0);

    public static BookKind DepthOf(int levels)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(levels, 1);
        return new BookKind(BookKindType.Depth, levels);
    }

    public override string ToString() => Type switch
    {
        BookKindType.Diff => "diff",
        BookKindType.Full => "full",
        BookKindType.Rpi => "rpi",
        BookKindType.Depth => $"depth_{Depth}",
        _ => throw new InvalidOperationException($"вид стакана {Type}"),
    };

    public static BookKind Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text switch
        {
            "diff" => Diff,
            "full" => Full,
            "rpi" => Rpi,
            _ when text.StartsWith("depth_", StringComparison.Ordinal) && int.TryParse(text.AsSpan(6), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0 => DepthOf(n),
            _ => throw new FormatException($"вид стакана «{text}»"),
        };
    }
}

/// <summary>
/// Изменение или снимок стакана L2 (CANONICAL_MARKET_DATA.md §5.2). Количество абсолютное, 0 — удалить уровень.
/// Номера — как у биржи: Binance <c>U</c>/<c>u</c>/<c>pu</c>; Bybit <c>u</c> (оба поля) и <c>seq</c>.
/// </summary>
public sealed record BookEvent : MarketEvent
{
    public override EventKind Kind => IsSnapshot ? EventKind.BookSnapshot : EventKind.BookDelta;
    public required bool IsSnapshot { get; init; }
    public required BookKind BookKind { get; init; }
    public long FirstUpdateId { get; init; }
    public required long LastUpdateId { get; init; }
    public long? PrevUpdateId { get; init; }
    public long? CrossSeq { get; init; }
    /// <summary>Bybit <c>u = 1</c>: перезапуск сервиса биржи, книгу нужно заменить целиком.</summary>
    public bool IsReset { get; init; }
    /// <summary>Для снимка: сколько уровней на сторону запрошено.</summary>
    public int? DepthLimit { get; init; }
    public required ImmutableArray<PriceLevel> Bids { get; init; }
    public required ImmutableArray<PriceLevel> Asks { get; init; }
}

/// <summary>Ставка финансирования и опорные цены (CANONICAL_MARKET_DATA.md §5.3). Редкие величины — <see cref="decimal"/>.</summary>
public sealed record FundingEvent : MarketEvent
{
    public override EventKind Kind => EventKind.Funding;
    public required decimal Rate { get; init; }
    public long? NextFundingTimeUs { get; init; }
    public int? IntervalHours { get; init; }
    /// <summary>Ставка ещё может измениться до расчёта (живые потоки бирж).</summary>
    public bool? Predicted { get; init; }
    public decimal? MarkPrice { get; init; }
    public decimal? IndexPrice { get; init; }
}

public enum OpenInterestGranularity
{
    /// <summary>Из потока тикеров Bybit.</summary>
    Tick = 1,
    /// <summary>Опрос REST.</summary>
    Poll,
    Bucket5Min,
    Bucket15Min,
    Bucket1Hour,
}

/// <summary>Открытый интерес (CANONICAL_MARKET_DATA.md §5.4).</summary>
public sealed record OpenInterestEvent : MarketEvent
{
    public override EventKind Kind => EventKind.OpenInterest;
    /// <summary>В единицах инструмента (BTC для linear, контракты для inverse).</summary>
    public required decimal OpenInterest { get; init; }
    /// <summary>В валюте котировки.</summary>
    public decimal? OpenInterestValue { get; init; }
    public required OpenInterestGranularity Granularity { get; init; }
}

/// <summary>Какая позиция ликвидирована.</summary>
public enum PositionSide
{
    LongPosition = 1,
    ShortPosition,
}

public enum LiquidationPriceKind
{
    /// <summary>Цена банкротства (Bybit allLiquidation).</summary>
    Bankruptcy = 1,
    /// <summary>Средняя цена исполнения заявки ликвидации (Binance forceOrder <c>ap</c>).</summary>
    Average,
    /// <summary>Цена заявки (Binance forceOrder <c>p</c>, если исполнения нет).</summary>
    Order,
}

public enum LiquidationCompleteness
{
    /// <summary>Все ликвидации (Bybit allLiquidation).</summary>
    Full = 1,
    /// <summary>Выборка (Binance forceOrder: не больше одной в секунду на символ).</summary>
    Sampled,
}

/// <summary>Ликвидация (CANONICAL_MARKET_DATA.md §5.5).</summary>
public sealed record LiquidationEvent : MarketEvent
{
    public override EventKind Kind => EventKind.Liquidation;
    public required PositionSide LiquidatedSide { get; init; }
    public required long Price { get; init; }
    public required long Qty { get; init; }
    public required LiquidationPriceKind PriceKind { get; init; }
    public required LiquidationCompleteness Completeness { get; init; }
}

public enum CandleOrigin
{
    Exchange = 1,
    Built,
}

/// <summary>Свеча (CANONICAL_MARKET_DATA.md §5.6). Неделя начинается в понедельник 00:00 UTC.</summary>
public sealed record CandleEvent : MarketEvent
{
    public override EventKind Kind => EventKind.Candle;
    /// <summary><c>5m</c>, <c>15m</c>, <c>1h</c>, <c>4h</c>, <c>1d</c>, <c>1w</c>…</summary>
    public required string Interval { get; init; }
    public required long OpenTimeUs { get; init; }
    public required long Open { get; init; }
    public required long High { get; init; }
    public required long Low { get; init; }
    public required long Close { get; init; }
    public required long Volume { get; init; }
    public decimal? QuoteVolume { get; init; }
    public long? TakerBuyVolume { get; init; }
    public long? TradeCount { get; init; }
    public required bool IsClosed { get; init; }
    public required CandleOrigin Origin { get; init; }
}

/// <summary>Состояние потока (DATA_QUALITY.md §1).</summary>
public enum StreamState
{
    Normal = 1,
    Syncing,
    Gap,
    Stale,
    Disconnected,
    Unverified,
}

/// <summary>Отметка качества: интервал с причиной. Пропуск — это данные, а не тишина.</summary>
public sealed record QualityEvent : MarketEvent
{
    public override EventKind Kind => EventKind.Quality;
    public required StreamKey Stream { get; init; }
    public required StreamState State { get; init; }
    public required long FromUs { get; init; }
    public long? ToUs { get; init; }
    public required string Reason { get; init; }
    public bool? Recovered { get; init; }
}

/// <summary>Приёмник канонических событий (стакан, сделки, запись, хэш, тесты).</summary>
public interface ICanonicalSink
{
    void Publish(MarketEvent marketEvent);
}

/// <summary>Собирает события в список — для тестов и отчётов.</summary>
public sealed class EventCollector : ICanonicalSink
{
    private readonly List<MarketEvent> _events = [];

    public IReadOnlyList<MarketEvent> Events => _events;

    public void Publish(MarketEvent marketEvent)
    {
        ArgumentNullException.ThrowIfNull(marketEvent);
        _events.Add(marketEvent);
    }

    public IEnumerable<T> OfKind<T>() where T : MarketEvent => _events.OfType<T>();

    public void Clear() => _events.Clear();
}

/// <summary>Передаёт событие нескольким приёмникам по порядку.</summary>
public sealed class FanOutSink(params ICanonicalSink[] sinks) : ICanonicalSink
{
    public void Publish(MarketEvent marketEvent)
    {
        foreach (var sink in sinks) sink.Publish(marketEvent);
    }
}
