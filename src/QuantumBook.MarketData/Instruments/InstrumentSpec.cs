using QuantumBook.MarketData.Numerics;

namespace QuantumBook.MarketData.Instruments;

public enum ContractType
{
    Spot = 1,
    Perpetual,
    Dated,
}

/// <summary>В чём считается количество: базовая валюта (BTC), контракты (COIN-M, Bybit inverse) или валюта котировки.</summary>
public enum QuantityUnit
{
    Base = 1,
    Contracts,
    Quote,
}

public enum InstrumentStatus
{
    Trading = 1,
    Halted,
    Delisted,
}

/// <summary>
/// Спецификация инструмента с версией (CANONICAL_MARKET_DATA.md §3, ADR-0002). Масштаб цены <see cref="PriceDecimals"/>
/// фиксируется при первом знакомстве; смена шага меняет только <see cref="TickUnits"/>, а более мелкий шаг даёт новую
/// версию с бо́льшим масштабом — старые числа переводятся точно (<see cref="ConvertPrice"/>).
/// </summary>
public sealed record InstrumentSpec
{
    public required InstrumentId Id { get; init; }
    public int SpecVersion { get; init; } = 1;
    public long ValidFromUs { get; init; }
    public ContractType? ContractType { get; init; }
    public required string BaseAsset { get; init; }
    public required string QuoteAsset { get; init; }
    public string? SettleAsset { get; init; }
    public required int PriceDecimals { get; init; }
    public required long TickUnits { get; init; }
    public required int QtyDecimals { get; init; }
    public required long LotUnits { get; init; }
    public long? MinQtyUnits { get; init; }
    public required QuantityUnit QuantityUnit { get; init; }
    public decimal? ContractSize { get; init; }
    public long? DeliveryTimeUs { get; init; }
    public int? FundingIntervalHours { get; init; }
    public InstrumentStatus Status { get; init; } = InstrumentStatus.Trading;
    public string? SourceRawSha256 { get; init; }

    public MarketType Market => Id.Market;

    /// <summary>Спецификация из строк биржи: шаг цены <c>"0.10"</c> → масштаб 1, шаг 1; лот <c>"0.001"</c> → масштаб 3, шаг 1.</summary>
    public static InstrumentSpec FromExchangeSteps(
        InstrumentId id, string tickSize, string lotSize, string baseAsset, string quoteAsset, QuantityUnit quantityUnit, long validFromUs)
    {
        ArgumentNullException.ThrowIfNull(tickSize);
        ArgumentNullException.ThrowIfNull(lotSize);
        var priceDecimals = FixedDecimal.SignificantDecimals(tickSize);
        var qtyDecimals = FixedDecimal.SignificantDecimals(lotSize);
        var tick = FixedDecimal.Parse(tickSize, priceDecimals);
        var lot = FixedDecimal.Parse(lotSize, qtyDecimals);
        if (tick <= 0 || lot <= 0) throw new ArgumentException("шаг цены и лот должны быть больше нуля");
        return new InstrumentSpec
        {
            Id = id,
            ValidFromUs = validFromUs,
            BaseAsset = baseAsset,
            QuoteAsset = quoteAsset,
            PriceDecimals = priceDecimals,
            TickUnits = tick,
            QtyDecimals = qtyDecimals,
            LotUnits = lot,
            QuantityUnit = quantityUnit,
        };
    }

    /// <summary>
    /// Новая версия при смене шага цены. Если новый шаг укладывается в текущий масштаб, масштаб не меняется и
    /// записанные числа остаются верными как есть. Если шаг мельче — масштаб растёт.
    /// </summary>
    public InstrumentSpec WithTickSize(string tickSize, long validFromUs)
    {
        ArgumentNullException.ThrowIfNull(tickSize);
        var decimals = Math.Max(PriceDecimals, FixedDecimal.SignificantDecimals(tickSize));
        var tick = FixedDecimal.Parse(tickSize, decimals);
        if (tick <= 0) throw new ArgumentException("шаг цены должен быть больше нуля", nameof(tickSize));
        return this with { SpecVersion = SpecVersion + 1, ValidFromUs = validFromUs, PriceDecimals = decimals, TickUnits = tick };
    }

    /// <summary>Новая версия при смене шага количества (лота).</summary>
    public InstrumentSpec WithLotSize(string lotSize, long validFromUs)
    {
        ArgumentNullException.ThrowIfNull(lotSize);
        var decimals = Math.Max(QtyDecimals, FixedDecimal.SignificantDecimals(lotSize));
        var lot = FixedDecimal.Parse(lotSize, decimals);
        if (lot <= 0) throw new ArgumentException("лот должен быть больше нуля", nameof(lotSize));
        var minQty = MinQtyUnits is { } m && FixedDecimal.TryRescale(m, QtyDecimals, decimals, out var rescaled) ? rescaled : MinQtyUnits;
        return this with { SpecVersion = SpecVersion + 1, ValidFromUs = validFromUs, QtyDecimals = decimals, LotUnits = lot, MinQtyUnits = minQty };
    }

    /// <summary>Перевод цены, записанной в версии <paramref name="from"/>, в масштаб версии <paramref name="to"/>.</summary>
    public static long ConvertPrice(long units, InstrumentSpec from, InstrumentSpec to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        return FixedDecimal.TryRescale(units, from.PriceDecimals, to.PriceDecimals, out var result)
            ? result
            : throw new OverflowException($"цена {units} не переводится из масштаба {from.PriceDecimals} в {to.PriceDecimals}");
    }

    /// <summary>Перевод количества между версиями.</summary>
    public static long ConvertQty(long units, InstrumentSpec from, InstrumentSpec to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        return FixedDecimal.TryRescale(units, from.QtyDecimals, to.QtyDecimals, out var result)
            ? result
            : throw new OverflowException($"количество {units} не переводится из масштаба {from.QtyDecimals} в {to.QtyDecimals}");
    }

    public string FormatPrice(long units) => FixedDecimal.Format(units, PriceDecimals);

    public string FormatQty(long units) => FixedDecimal.Format(units, QtyDecimals);

    /// <summary>Цена лежит на сетке шага.</summary>
    public bool IsOnTick(long priceUnits) => priceUnits % TickUnits == 0;
}
