namespace QuantumBook.MarketData.Instruments;

/// <summary>Спецификации инструментов по версиям.</summary>
public interface IInstrumentCatalog
{
    /// <summary>Спецификация нужной версии; исключение, если её нет (это ошибка конвейера, а не данных биржи).</summary>
    InstrumentSpec Resolve(InstrumentId id, int specVersion);
}

/// <summary>Простой каталог в памяти. Хранилище (этап 4) держит его копию в SQLite.</summary>
public sealed class InstrumentCatalog : IInstrumentCatalog
{
    private readonly Dictionary<(InstrumentId, int), InstrumentSpec> _specs = [];
    private readonly Dictionary<InstrumentId, InstrumentSpec> _latest = [];

    public InstrumentCatalog(params IEnumerable<InstrumentSpec> specs)
    {
        ArgumentNullException.ThrowIfNull(specs);
        foreach (var spec in specs) Add(spec);
    }

    public void Add(InstrumentSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (!_specs.TryAdd((spec.Id, spec.SpecVersion), spec) && _specs[(spec.Id, spec.SpecVersion)] != spec)
        {
            throw new InvalidOperationException($"{spec.Id} версия {spec.SpecVersion} уже есть с другими значениями");
        }

        if (!_latest.TryGetValue(spec.Id, out var latest) || latest.SpecVersion < spec.SpecVersion) _latest[spec.Id] = spec;
    }

    public InstrumentSpec Resolve(InstrumentId id, int specVersion)
        => _specs.TryGetValue((id, specVersion), out var spec)
            ? spec
            : throw new KeyNotFoundException($"нет спецификации {id} версии {specVersion}");

    public InstrumentSpec Latest(InstrumentId id)
        => _latest.TryGetValue(id, out var spec) ? spec : throw new KeyNotFoundException($"нет спецификации {id}");
}
