using System.Collections.Immutable;
using QuantumBook.MarketData.Events;

namespace QuantumBook.MarketData.OrderBook;

/// <summary>
/// Одна сторона стакана: отсортированные массивы, лучшая цена — в конце. Изменения идут в основном у лучшей цены,
/// поэтому вставка и удаление сдвигают мало элементов; поиск — двоичный. Ключ: цена у бидов, минус цена у асков.
/// Структура выбрана как самая простая из быстрых; замена — только по бенчмарку (ORDERBOOK_ENGINE.md §1).
/// </summary>
public sealed class BookSide
{
    private long[] _keys;
    private long[] _qtys;

    internal BookSide(bool isBid, int capacity = 1024)
    {
        IsBid = isBid;
        _keys = new long[capacity];
        _qtys = new long[capacity];
    }

    public bool IsBid { get; }

    public int Count { get; private set; }

    private long ToKey(long price) => IsBid ? price : -price;

    private long ToPrice(long key) => IsBid ? key : -key;

    /// <summary>Количество на цене (0, если уровня нет).</summary>
    public long Get(long price)
    {
        var i = Array.BinarySearch(_keys, 0, Count, ToKey(price));
        return i >= 0 ? _qtys[i] : 0;
    }

    /// <summary>Ставит абсолютное количество; 0 удаляет уровень. Возвращает прежнее количество.</summary>
    public long Set(long price, long qty)
    {
        var key = ToKey(price);
        var i = Array.BinarySearch(_keys, 0, Count, key);
        if (i >= 0)
        {
            var old = _qtys[i];
            if (qty == 0)
            {
                Count--;
                if (i < Count)
                {
                    Array.Copy(_keys, i + 1, _keys, i, Count - i);
                    Array.Copy(_qtys, i + 1, _qtys, i, Count - i);
                }
            }
            else
            {
                _qtys[i] = qty;
            }

            return old;
        }

        if (qty == 0) return 0; // удаление неизвестного уровня — норма (Binance)
        var at = ~i;
        if (Count == _keys.Length) Grow();
        if (at < Count)
        {
            Array.Copy(_keys, at, _keys, at + 1, Count - at);
            Array.Copy(_qtys, at, _qtys, at + 1, Count - at);
        }

        _keys[at] = key;
        _qtys[at] = qty;
        Count++;
        return 0;
    }

    private void Grow()
    {
        var size = _keys.Length * 2;
        Array.Resize(ref _keys, size);
        Array.Resize(ref _qtys, size);
    }

    public void Clear() => Count = 0;

    /// <summary>Загрузка снимка: сортировка один раз, нулевые уровни пропускаются, повтор цены — берётся последняя запись.</summary>
    public void Load(ImmutableArray<PriceLevel> levels)
    {
        var items = new (long Key, int Index, long Qty)[levels.Length];
        var n = 0;
        for (var i = 0; i < levels.Length; i++)
        {
            if (levels[i].Qty == 0) continue;
            items[n++] = (ToKey(levels[i].Price), i, levels[i].Qty);
        }

        Array.Sort(items, 0, n); // по ключу, затем по порядку в снимке
        if (n > _keys.Length)
        {
            _keys = new long[n];
            _qtys = new long[n];
        }

        var count = 0;
        for (var i = 0; i < n; i++)
        {
            if (i + 1 < n && items[i + 1].Key == items[i].Key) continue; // оставляем последнюю запись цены
            _keys[count] = items[i].Key;
            _qtys[count] = items[i].Qty;
            count++;
        }

        Count = count;
    }

    public bool TryGetBest(out PriceLevel level)
    {
        if (Count == 0)
        {
            level = default;
            return false;
        }

        level = new PriceLevel(ToPrice(_keys[Count - 1]), _qtys[Count - 1]);
        return true;
    }

    /// <summary>Уровень по номеру от лучшего (0 — лучший).</summary>
    public PriceLevel this[int fromBest]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(fromBest);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(fromBest, Count);
            var i = Count - 1 - fromBest;
            return new PriceLevel(ToPrice(_keys[i]), _qtys[i]);
        }
    }

    /// <summary>Копирует до <c>destination.Length</c> лучших уровней (лучший первым). Возвращает число скопированных.</summary>
    public int CopyTop(Span<PriceLevel> destination)
    {
        var n = Math.Min(destination.Length, Count);
        for (var k = 0; k < n; k++)
        {
            var i = Count - 1 - k;
            destination[k] = new PriceLevel(ToPrice(_keys[i]), _qtys[i]);
        }

        return n;
    }

    public ImmutableArray<PriceLevel> Top(int levels)
    {
        var n = Math.Min(levels, Count);
        var result = new PriceLevel[n];
        CopyTop(result);
        return ImmutableArray.Create(result);
    }

    /// <summary>Оставляет только <paramref name="maxLevels"/> лучших уровней (стаканы ограниченной глубины Bybit).</summary>
    public int TrimTo(int maxLevels)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxLevels);
        if (Count <= maxLevels) return 0;
        var drop = Count - maxLevels;
        Array.Copy(_keys, drop, _keys, 0, maxLevels);
        Array.Copy(_qtys, drop, _qtys, 0, maxLevels);
        Count = maxLevels;
        return drop;
    }

    /// <summary>Самая дальняя от лучшей цены известная цена стороны.</summary>
    public long? WorstPrice => Count == 0 ? null : ToPrice(_keys[0]);

    /// <summary>Все уровни от лучшего к худшему.</summary>
    public IEnumerable<PriceLevel> Levels()
    {
        for (var i = Count - 1; i >= 0; i--) yield return new PriceLevel(ToPrice(_keys[i]), _qtys[i]);
    }

    /// <summary>Цена «не хуже» границы: для бидов — выше или равна, для асков — ниже или равна.</summary>
    internal bool IsWithin(long price, long boundary) => IsBid ? price >= boundary : price <= boundary;
}

/// <summary>Стакан L2 (Market-by-Price): цена → суммарное количество. MBO не имитируется (ADR-0007).</summary>
public sealed class L2Book
{
    public BookSide Bids { get; } = new(isBid: true);

    public BookSide Asks { get; } = new(isBid: false);

    public void Clear()
    {
        Bids.Clear();
        Asks.Clear();
    }

    public void Load(ImmutableArray<PriceLevel> bids, ImmutableArray<PriceLevel> asks)
    {
        Bids.Load(bids);
        Asks.Load(asks);
    }

    /// <summary>Лучший бид не меньше лучшего аска — книга испорчена.</summary>
    public bool IsCrossed
        => Bids.TryGetBest(out var bid) && Asks.TryGetBest(out var ask) && bid.Price >= ask.Price;

    public int TrimTo(int levelsPerSide) => Bids.TrimTo(levelsPerSide) + Asks.TrimTo(levelsPerSide);
}
