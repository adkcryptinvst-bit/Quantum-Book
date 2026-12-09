using System.Text.Json;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Numerics;

namespace QuantumBook.Exchanges.Rest;

/// <summary>Шаги и свойства инструмента, как их дала биржа (строки шагов — без потери точности).</summary>
public sealed record ExchangeInstrumentInfo(
    InstrumentId Id,
    string TickSize,
    string LotSize,
    string? MinQty,
    string BaseAsset,
    string QuoteAsset,
    string? SettleAsset,
    ContractType ContractType,
    int? FundingIntervalHours,
    InstrumentStatus Status);

/// <summary>Разбор справочников бирж и сборка версии спецификации (FAILURE_RECOVERY.md №9: смена шага — новая версия).</summary>
public static class ExchangeInstruments
{
    /// <summary><c>GET /fapi/v1/exchangeInfo</c> (Binance USDⓈ-M): фильтры <c>PRICE_FILTER.tickSize</c> и <c>LOT_SIZE.stepSize</c>.</summary>
    public static ExchangeInstrumentInfo ParseBinanceExchangeInfo(ReadOnlyMemory<byte> json, InstrumentId id)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("symbols", out var symbols) || symbols.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException("exchangeInfo: нет списка symbols");
        }

        foreach (var s in symbols.EnumerateArray())
        {
            if (s.GetProperty("symbol").GetString() != id.Symbol) continue;
            string? tick = null, lot = null, minQty = null;
            foreach (var f in s.GetProperty("filters").EnumerateArray())
            {
                switch (f.GetProperty("filterType").GetString())
                {
                    case "PRICE_FILTER":
                        tick = f.GetProperty("tickSize").GetString();
                        break;
                    case "LOT_SIZE":
                        lot = f.GetProperty("stepSize").GetString();
                        minQty = f.TryGetProperty("minQty", out var m) ? m.GetString() : null;
                        break;
                }
            }

            var contract = s.TryGetProperty("contractType", out var ct) ? ct.GetString() : null;
            return new ExchangeInstrumentInfo(
                id,
                tick ?? throw new FormatException($"exchangeInfo {id.Symbol}: нет PRICE_FILTER.tickSize"),
                lot ?? throw new FormatException($"exchangeInfo {id.Symbol}: нет LOT_SIZE.stepSize"),
                minQty,
                s.GetProperty("baseAsset").GetString()!,
                s.GetProperty("quoteAsset").GetString()!,
                s.TryGetProperty("marginAsset", out var margin) ? margin.GetString() : null,
                contract == "PERPETUAL" ? ContractType.Perpetual : contract is null or "" ? ContractType.Spot : ContractType.Dated,
                contract == "PERPETUAL" ? 8 : null,
                s.GetProperty("status").GetString() switch
                {
                    "TRADING" => InstrumentStatus.Trading,
                    "SETTLING" or "CLOSE" or "DELIVERED" => InstrumentStatus.Delisted,
                    _ => InstrumentStatus.Halted,
                });
        }

        throw new FormatException($"exchangeInfo: символ {id.Symbol} не найден");
    }

    /// <summary><c>GET /v5/market/instruments-info</c> (Bybit): <c>priceFilter.tickSize</c>, <c>lotSizeFilter.qtyStep</c>, <c>fundingInterval</c> в минутах.</summary>
    public static ExchangeInstrumentInfo ParseBybitInstrumentsInfo(ReadOnlyMemory<byte> json, InstrumentId id)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var code = root.GetProperty("retCode").GetInt32();
        if (code != 0) throw new FormatException($"instruments-info: retCode {code}: {root.GetProperty("retMsg").GetString()}");
        foreach (var s in root.GetProperty("result").GetProperty("list").EnumerateArray())
        {
            if (s.GetProperty("symbol").GetString() != id.Symbol) continue;
            var contract = s.TryGetProperty("contractType", out var ct) ? ct.GetString() : null;
            int? fundingHours = s.TryGetProperty("fundingInterval", out var fi) && fi.ValueKind == JsonValueKind.Number && fi.GetInt32() % 60 == 0 && fi.GetInt32() > 0
                ? fi.GetInt32() / 60
                : null;
            return new ExchangeInstrumentInfo(
                id,
                s.GetProperty("priceFilter").GetProperty("tickSize").GetString()!,
                s.GetProperty("lotSizeFilter").GetProperty("qtyStep").GetString()!,
                s.GetProperty("lotSizeFilter").TryGetProperty("minOrderQty", out var mq) ? mq.GetString() : null,
                s.GetProperty("baseCoin").GetString()!,
                s.GetProperty("quoteCoin").GetString()!,
                s.TryGetProperty("settleCoin", out var settle) ? settle.GetString() : null,
                contract is "LinearPerpetual" or "InversePerpetual" ? ContractType.Perpetual : contract is "LinearFutures" or "InverseFutures" ? ContractType.Dated : ContractType.Spot,
                fundingHours,
                s.GetProperty("status").GetString() switch
                {
                    "Trading" => InstrumentStatus.Trading,
                    "Closed" or "Delivering" => InstrumentStatus.Delisted,
                    _ => InstrumentStatus.Halted,
                });
        }

        throw new FormatException($"instruments-info: символ {id.Symbol} не найден");
    }

    /// <summary>
    /// Спецификация по данным биржи. Если есть сохранённая и шаги те же — она без изменений (версия и масштаб
    /// записанных чисел сохраняются). Если шаг изменился — новая версия (масштаб растёт только для более мелкого шага).
    /// </summary>
    public static InstrumentSpec Build(ExchangeInstrumentInfo info, long validFromUs, InstrumentSpec? cached = null)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (cached is null || cached.Id != info.Id)
        {
            var spec = InstrumentSpec.FromExchangeSteps(info.Id, info.TickSize, info.LotSize, info.BaseAsset, info.QuoteAsset, QuantityUnit.Base, validFromUs);
            return spec with
            {
                ContractType = info.ContractType,
                SettleAsset = info.SettleAsset,
                MinQtyUnits = info.MinQty is { } m && FixedDecimal.TryParse(m.AsSpan(), spec.QtyDecimals, out var units, out _) ? units : null,
                FundingIntervalHours = info.FundingIntervalHours,
                Status = info.Status,
            };
        }

        var result = cached;
        if (!SameStep(info.TickSize, cached.TickUnits, cached.PriceDecimals)) result = result.WithTickSize(info.TickSize, validFromUs);
        if (!SameStep(info.LotSize, cached.LotUnits, cached.QtyDecimals)) result = result.WithLotSize(info.LotSize, validFromUs);
        if (result.Status != info.Status || result.FundingIntervalHours != info.FundingIntervalHours)
        {
            result = result with { Status = info.Status, FundingIntervalHours = info.FundingIntervalHours ?? result.FundingIntervalHours };
        }

        return result;
    }

    private static bool SameStep(string step, long units, int decimals)
        => FixedDecimal.TryParse(step.AsSpan(), decimals, out var parsed, out _) && parsed == units;
}

/// <summary>Время сервера биржи и смещение часов ПК (DATA_FLOW.md §6, FAILURE_RECOVERY.md №11).</summary>
public static class ServerTime
{
    /// <summary><c>GET /fapi/v1/time</c> → <c>{"serverTime": ms}</c>; результат в мкс.</summary>
    public static long ParseBinance(ReadOnlyMemory<byte> json)
    {
        using var doc = JsonDocument.Parse(json);
        return checked(doc.RootElement.GetProperty("serverTime").GetInt64() * 1000);
    }

    /// <summary><c>GET /v5/market/time</c> → <c>result.timeNano</c> (строка, нс) или <c>time</c> (мс); результат в мкс.</summary>
    public static long ParseBybit(ReadOnlyMemory<byte> json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("result", out var r) && r.TryGetProperty("timeNano", out var nano)
            && long.TryParse(nano.GetString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ns))
        {
            return ns / 1000;
        }

        return checked(root.GetProperty("time").GetInt64() * 1000);
    }
}

/// <summary>
/// Смещение часов ПК относительно биржи: <c>время сервера − середина запроса</c>. Из последних замеров берётся тот,
/// у которого кратчайший путь туда-обратно (меньше всего ошибки сети).
/// </summary>
public sealed class ClockOffsetEstimator
{
    private readonly Queue<(long OffsetUs, long RoundTripUs)> _samples = new();
    private readonly object _lock = new();

    public void Add(long localSendUs, long localRecvUs, long serverUs)
    {
        var rtt = localRecvUs - localSendUs;
        if (rtt < 0) return;
        var offset = serverUs - (localSendUs + (rtt / 2));
        lock (_lock)
        {
            _samples.Enqueue((offset, rtt));
            while (_samples.Count > 8) _samples.Dequeue();
        }
    }

    /// <summary>Смещение в мкс (плюс — часы ПК отстают) и путь туда-обратно лучшего замера; <c>null</c>, если замеров нет.</summary>
    public (long OffsetUs, long RoundTripUs)? Best
    {
        get
        {
            lock (_lock)
            {
                return _samples.Count == 0 ? null : _samples.MinBy(s => s.RoundTripUs);
            }
        }
    }
}
