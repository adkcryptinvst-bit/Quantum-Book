using System.Text;
using QuantumBook.Exchanges.Rest;
using QuantumBook.MarketData.Events;
using QuantumBook.MarketData.Instruments;
using QuantumBook.MarketData.Pipeline;
using QuantumBook.MarketData.Serialization;

namespace QuantumBook.Exchanges.Live;

/// <summary>Настройки живой сессии рынка.</summary>
public sealed record MarketSessionOptions
{
    /// <summary>Корень рыночных данных (<c>C:\Quantum Book\data</c>); здесь лежит кэш спецификаций инструментов.</summary>
    public required string DataRoot { get; init; }

    public InstrumentActorOptions Actor { get; init; } = new();

    public int QueueCapacity { get; init; } = 65_536;

    /// <summary>Пауза между попытками загрузить спецификацию, если биржа не ответила и кэша нет.</summary>
    public TimeSpan InstrumentRetry { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Один инструмент одной биржи вживую: спецификация (биржа или кэш) → адаптер → актор → очередь.
/// Снаружи видны только кадр <see cref="Latest"/> и состояние связи <see cref="Status"/> (ADR-0010).
/// </summary>
public sealed class VenueSession : IAsyncDisposable
{
    private VenueSession(VenueConnector connector, ActorRunner runner, string specSource)
    {
        Connector = connector;
        Runner = runner;
        SpecSource = specSource;
    }

    public InstrumentSpec Spec => Connector.Spec;

    public VenueConnector Connector { get; }

    public ActorRunner Runner { get; }

    /// <summary>Откуда спецификация: с биржи или из кэша (если биржа не ответила).</summary>
    public string SpecSource { get; }

    public InstrumentFrame? Latest => Runner.Actor.Latest;

    public VenueStatus Status => Connector.Status;

    /// <summary>Загружает спецификацию (повторяя, пока не получится) и запускает соединения.</summary>
    public static async Task<VenueSession> StartAsync(
        InstrumentId id,
        LiveContext context,
        MarketSessionOptions options,
        ICanonicalSink? output = null,
        Action<string>? progress = null,
        CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        var (spec, source) = await InstrumentLoader.LoadAsync(id, context, options, progress, cancel).ConfigureAwait(false);
        VenueConnector connector = id switch
        {
            { Venue: Venue.Binance, Market: MarketType.LinearPerp } => new BinancePerpConnector(spec, context),
            { Venue: Venue.Bybit, Market: MarketType.LinearPerp } => new BybitLinearConnector(spec, context),
            _ => throw new NotSupportedException($"{id}: живой коннектор не реализован"),
        };

        var actor = new InstrumentActor(spec, connector.Bindings, connector, output ?? NullSink.Instance, options.Actor);
        var runner = new ActorRunner(actor, context.Clock.NowUs, options.QueueCapacity);
        connector.Attach(runner);
        runner.Start();
        connector.Start();
        return new VenueSession(connector, runner, source);
    }

    public async ValueTask DisposeAsync()
    {
        await Connector.DisposeAsync().ConfigureAwait(false);
        await Runner.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class NullSink : ICanonicalSink
    {
        public static readonly NullSink Instance = new();

        public void Publish(MarketEvent marketEvent)
        {
        }
    }
}

/// <summary>
/// Спецификация инструмента: справочник биржи, сверенный с кэшем <c>data\{биржа}\{рынок}\{символ}\instrument.json</c>.
/// Смена шага цены или лота даёт новую версию (FAILURE_RECOVERY.md №9); без связи используется кэш.
/// </summary>
public static class InstrumentLoader
{
    public static string CachePath(string dataRoot, InstrumentId id)
        => Path.Combine(dataRoot, CanonicalNames.Of(id.Venue), CanonicalNames.Of(id.Market), id.Symbol, "instrument.json");

    public static Uri InstrumentsUri(InstrumentId id) => id.Venue switch
    {
        Venue.Binance => BinancePerpConnector.InstrumentsUri,
        Venue.Bybit => BybitLinearConnector.InstrumentsUri(id.Symbol),
        _ => throw new NotSupportedException($"{id}: справочник биржи не поддержан"),
    };

    public static ExchangeInstrumentInfo Parse(InstrumentId id, ReadOnlyMemory<byte> body) => id.Venue switch
    {
        Venue.Binance => ExchangeInstruments.ParseBinanceExchangeInfo(body, id),
        Venue.Bybit => ExchangeInstruments.ParseBybitInstrumentsInfo(body, id),
        _ => throw new NotSupportedException($"{id}: справочник биржи не поддержан"),
    };

    public static InstrumentSpec? ReadCache(string dataRoot, InstrumentId id)
    {
        var path = CachePath(dataRoot, id);
        if (!File.Exists(path)) return null;
        try
        {
            var spec = CanonicalJson.DeserializeInstrument(File.ReadAllText(path, Encoding.UTF8));
            return spec.Id == id ? spec : null;
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or FormatException or KeyNotFoundException or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    public static void WriteCache(string dataRoot, InstrumentSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var path = CachePath(dataRoot, spec.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, CanonicalJson.SerializeInstrument(spec), new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    public static async Task<(InstrumentSpec Spec, string Source)> LoadAsync(
        InstrumentId id,
        LiveContext context,
        MarketSessionOptions options,
        Action<string>? progress,
        CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        var cached = ReadCache(options.DataRoot, id);
        while (true)
        {
            var response = await context.Rest.GetAsync(InstrumentsUri(id), cancel).ConfigureAwait(false);
            string issue;
            if (response.Ok)
            {
                try
                {
                    var spec = ExchangeInstruments.Build(Parse(id, response.Body), context.Clock.NowUs(), cached);
                    if (spec != cached) WriteCache(options.DataRoot, spec);
                    return (spec, cached is null || spec.SpecVersion == cached.SpecVersion ? "биржа" : $"биржа, новая версия {spec.SpecVersion}");
                }
                catch (Exception exception) when (exception is System.Text.Json.JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
                {
                    issue = exception.Message;
                }
            }
            else
            {
                issue = response.Error ?? $"HTTP {response.Status}";
            }

            if (cached is not null)
            {
                progress?.Invoke($"{id}: справочник биржи недоступен ({issue}), взята спецификация из кэша");
                return (cached, "кэш");
            }

            progress?.Invoke($"{id}: справочник биржи недоступен ({issue}), повтор через {options.InstrumentRetry.TotalSeconds:0} с");
            await Task.Delay(options.InstrumentRetry, context.Clock.Time, cancel).ConfigureAwait(false);
        }
    }
}
