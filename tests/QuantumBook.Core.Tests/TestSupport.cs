using QuantumBook.Core.Common;

namespace QuantumBook.Core.Tests;

/// <summary>Подменные часы: время двигается только вручную.</summary>
internal sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    private long _ticks;

    public override DateTimeOffset GetUtcNow() => _now;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _ticks;

    public void Advance(TimeSpan by)
    {
        _now += by;
        _ticks += by.Ticks;
    }

    /// <summary>Переводит только «настенные» часы, как если бы владелец поменял время в Windows.</summary>
    public void SetWallClock(DateTimeOffset value) => _now = value;
}

/// <summary>Временная папка вместо C:\Quantum Book, удаляется после теста.</summary>
internal sealed class TempHome : IDisposable
{
    public TempHome()
    {
        Root = Path.Combine(Path.GetTempPath(), "qb-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Paths = new QuantumPaths(Root);
    }

    public string Root { get; }
    public QuantumPaths Paths { get; }

    public void Dispose()
    {
        if (Directory.Exists(Root))
        {
            Directory.Delete(Root, recursive: true);
        }
    }
}
