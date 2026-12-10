using QuantumBook.Storage.Segments;

namespace QuantumBook.Storage.Catalog;

/// <summary>Дыра в данных файла: между соседними данными <paramref name="FromUs"/> и <paramref name="ToUs"/> (время биржи) нет ничего.</summary>
public sealed record DataHole(long FromUs, long ToUs)
{
    public long LengthUs => ToUs - FromUs;
}

/// <summary>
/// Дыры в данных файла по заголовкам его блоков (план 4А.9). Блок сделок или стакана закрывается на скачке времени
/// больше <see cref="MarketStoreOptions.SplitBlockOnJumpUs"/>, поэтому внутри блока дыр длиннее нет, и дыры файла — это
/// промежутки длиннее допуска между объединением отрезков блоков [наименьшее, наибольшее время]. Блоки приходят в любом
/// порядке (догрузка вживую — с прошлым временем): каждый новый отрезок продлевает край или закрывает часть дыры;
/// кусок дыры не длиннее допуска дырой больше не считается. Хранит только края и дыры, а не все блоки.
/// </summary>
public sealed class DataHoles
{
    /// <summary>Допуск для стакана: книга BTC меняется десятки раз в секунду, 5 с без изменений — данных нет.</summary>
    public const long BookToleranceUs = 5_000_000;

    /// <summary>Допуск для сделок: 10 с без сделок у BTC — почти наверняка пропуск (сверка с архивом скажет точно).</summary>
    public const long TradeToleranceUs = 10_000_000;

    private readonly List<DataHole> _holes = [];

    public DataHoles(long toleranceUs, long? firstUs = null, long? lastUs = null, IEnumerable<DataHole>? holes = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(toleranceUs);
        ToleranceUs = toleranceUs;
        FirstUs = firstUs;
        LastUs = lastUs;
        if (firstUs is not null && holes is not null) _holes.AddRange(holes.OrderBy(h => h.FromUs));
    }

    public long ToleranceUs { get; }

    public long? FirstUs { get; private set; }

    public long? LastUs { get; private set; }

    /// <summary>Дыры по возрастанию времени.</summary>
    public IReadOnlyList<DataHole> Holes => _holes;

    /// <summary>Допуск для вида файла; у событий и журнала дыры не считаются.</summary>
    public static long? ToleranceFor(CatalogKind kind) => kind switch
    {
        CatalogKind.Trades => TradeToleranceUs,
        CatalogKind.Book => BookToleranceUs,
        _ => null,
    };

    /// <summary>Файл проверяется заново целиком: всё забыть.</summary>
    public void Reset()
    {
        FirstUs = null;
        LastUs = null;
        _holes.Clear();
    }

    /// <summary>Отрезок данных одного блока.</summary>
    public void Add(long fromUs, long toUs)
    {
        if (toUs < fromUs) (fromUs, toUs) = (toUs, fromUs);
        if (FirstUs is not { } first || LastUs is not { } last)
        {
            FirstUs = fromUs;
            LastUs = toUs;
            return;
        }

        if (fromUs < first)
        {
            if (first - toUs > ToleranceUs) _holes.Insert(0, new DataHole(toUs, first));
            FirstUs = fromUs;
        }

        if (toUs > last)
        {
            if (fromUs - last > ToleranceUs) _holes.Add(new DataHole(last, fromUs));
            LastUs = toUs;
        }

        // Отрезок внутри (или задевает) известных дыр: остаются куски длиннее допуска.
        for (var i = 0; i < _holes.Count; i++)
        {
            var hole = _holes[i];
            if (fromUs >= hole.ToUs || toUs <= hole.FromUs) continue;
            _holes.RemoveAt(i);
            var insert = i;
            if (fromUs - hole.FromUs > ToleranceUs) _holes.Insert(insert++, new DataHole(hole.FromUs, fromUs));
            if (hole.ToUs - toUs > ToleranceUs) _holes.Insert(insert++, new DataHole(toUs, hole.ToUs));
            i = insert - 1;
        }
    }
}
