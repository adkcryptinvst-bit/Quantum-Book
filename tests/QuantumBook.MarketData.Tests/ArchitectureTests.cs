using System.Reflection;
using QuantumBook.Exchanges;
using QuantumBook.MarketData.OrderBook;

namespace QuantumBook.MarketData.Tests;

/// <summary>
/// Границы сборок (SYSTEM_ARCHITECTURE.md §4): ядро данных не знает ни бирж, ни хранилища, ни интерфейса; адаптеры
/// бирж не знают хранилища и интерфейса; хранилище не знает бирж и сети;
/// процесс записи (ADR-0014) не знает интерфейса. Новые сборки (Analytics, Chart, AI)
/// добавляются в таблицу в своём этапе.
/// </summary>
public sealed class ArchitectureTests
{
    private static readonly Dictionary<string, string[]> Forbidden = new()
    {
        ["QuantumBook.Core"] = ["QuantumBook.MarketData", "QuantumBook.Exchanges", "QuantumBook.App", "Avalonia"],
        ["QuantumBook.MarketData"] = ["QuantumBook.Exchanges", "QuantumBook.Storage", "QuantumBook.App", "Avalonia", "System.Net.Http", "System.Net.WebSockets"],
        ["QuantumBook.Exchanges"] = ["QuantumBook.Storage", "QuantumBook.App", "Avalonia"],
        ["QuantumBook.Storage"] = ["QuantumBook.Exchanges", "QuantumBook.App", "Avalonia", "System.Net.Http", "System.Net.WebSockets"],
        ["QuantumBook.Recorder"] = ["QuantumBook.App", "Avalonia"],
    };

    private static Assembly Load(string name) => name switch
    {
        "QuantumBook.Core" => typeof(QuantumBook.Core.Common.QuantumPaths).Assembly,
        "QuantumBook.MarketData" => typeof(BookFeed).Assembly,
        "QuantumBook.Exchanges" => typeof(ExchangeStreams).Assembly,
        "QuantumBook.Storage" => typeof(QuantumBook.Storage.RawJournal.RawJournalWriter).Assembly,
        "QuantumBook.Recorder" => typeof(QuantumBook.Recorder.RecorderProtocol).Assembly,
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    public static TheoryData<string> Assemblies() => new(Forbidden.Keys);

    [Theory]
    [MemberData(nameof(Assemblies))]
    public void Сборка_не_ссылается_на_запрещённое(string assembly)
    {
        var references = Load(assembly).GetReferencedAssemblies().Select(a => a.Name ?? string.Empty).ToList();
        foreach (var prefix in Forbidden[assembly])
        {
            Assert.DoesNotContain(references, r => r.StartsWith(prefix, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Ядро_данных_не_читает_часы_само()
    {
        // Время — только из событий и аргументов (ADR-0008): ни одного обращения к DateTime.Now/UtcNow в типах ядра.
        var types = typeof(BookFeed).Assembly.GetTypes();
        foreach (var type in types)
        {
            foreach (var method in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                var body = method.GetMethodBody()?.GetILAsByteArray();
                if (body is null) continue;
                foreach (var forbidden in ClockTokens)
                {
                    Assert.False(ContainsToken(body, forbidden), $"{type.Name}.{method.Name} читает системные часы");
                }
            }
        }
    }

    private static readonly int[] ClockTokens = ResolveClockTokens();

    private static int[] ResolveClockTokens()
    {
        // Метаданные-токены get_Now/get_UtcNow в самой сборке ядра (если на них есть ссылки).
        var module = typeof(BookFeed).Assembly.ManifestModule;
        var targets = new[]
        {
            typeof(DateTime).GetProperty(nameof(DateTime.Now))!.GetMethod!,
            typeof(DateTime).GetProperty(nameof(DateTime.UtcNow))!.GetMethod!,
            typeof(DateTimeOffset).GetProperty(nameof(DateTimeOffset.Now))!.GetMethod!,
            typeof(DateTimeOffset).GetProperty(nameof(DateTimeOffset.UtcNow))!.GetMethod!,
        };
        var tokens = new List<int>();
        for (var row = 1; row < 1 << 16; row++)
        {
            var token = 0x0A000000 | row; // MemberRef
            MethodBase? resolved;
            try
            {
                resolved = module.ResolveMethod(token);
            }
            catch (ArgumentException)
            {
                break;
            }

            if (resolved is not null && targets.Contains(resolved)) tokens.Add(token);
        }

        return [.. tokens];
    }

    private static bool ContainsToken(byte[] il, int token)
    {
        var bytes = BitConverter.GetBytes(token);
        for (var i = 1; i + 4 <= il.Length; i++)
        {
            if (il[i - 1] is 0x28 or 0x6F && il.AsSpan(i, 4).SequenceEqual(bytes)) return true; // call / callvirt
        }

        return false;
    }
}
