using System.Text;
using QuantumBook.Core.Updates;

namespace QuantumBook.Core.Tests;

/// <summary>Процесс записи отдельно от окна (ADR-0014): файл recorder.json, выбор новой сборки, защита от уборки.</summary>
public sealed class RecorderInfoTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 17, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Файл_записи_читается_и_удаляется_только_своим_процессом()
    {
        using var home = new TempHome();
        var app = Path.Combine(home.Root, "app");
        Assert.Null(RecorderInfo.Read(app));
        var info = new RecorderInfo(4242, Path.Combine(app, "versions", "build-60-main", "QuantumBook.exe"), "0.4.60 (main)", 60, Now);
        info.Write(app);
        Assert.Equal(info, RecorderInfo.Read(app));

        // Новая версия записи уже записала свой файл: старая при выходе его не удаляет.
        RecorderInfo.Delete(app, 1111);
        Assert.NotNull(RecorderInfo.Read(app));
        RecorderInfo.Delete(app, 4242);
        Assert.Null(RecorderInfo.Read(app));
    }

    [Fact]
    public void Повреждённый_файл_записи_не_мешает()
    {
        using var home = new TempHome();
        var app = Path.Combine(home.Root, "app");
        Directory.CreateDirectory(app);
        File.WriteAllText(RecorderInfo.PathIn(app), "{не json");
        Assert.Null(RecorderInfo.Read(app));
    }

    [Fact]
    public void Самая_новая_целая_сборка_выбирается_по_номеру()
    {
        using var home = new TempHome();
        var app = Path.Combine(home.Root, "app");
        Assert.Null(UpdateInstaller.NewestExe(app));
        Install(app, 60, "main");
        Install(app, 63, "pr11");
        Install(app, 61, "main");
        Directory.CreateDirectory(Path.Combine(app, "versions", "build-70-main")); // не докачана: нет exe и build.json
        Assert.Equal(Path.Combine(app, "versions", "build-63-pr11", "QuantumBook.exe"), UpdateInstaller.NewestExe(app));
    }

    [Fact]
    public async Task Уборка_не_удаляет_версию_которая_пишет_рынок()
    {
        using var home = new TempHome();
        var app = Path.Combine(home.Root, "app");
        foreach (var run in new[] { 50, 51, 52, 53, 54 }) Install(app, run, "main");
        new RecorderInfo(1, Path.Combine(app, "versions", "build-50-main", "QuantumBook.exe"), "0.4.50 (main)", 50, Now).Write(app);
        using var http = new HttpClient(new UpdateTests.FakeGitHub
        {
            Files =
            {
                ["https://api.github.com/repos/adkcryptinvst-bit/Quantum-Book/releases?per_page=100"] = Encoding.UTF8.GetBytes("[]"),
            },
        });
        var checker = new UpdateChecker(http, app, new BuildInfo(54, "main", "0.4.54", "abc"), Path.Combine(app, "versions", "build-54-main"), new ManualTimeProvider(Now));
        await checker.CheckAsync(null, TestContext.Current.CancellationToken);
        var left = Directory.GetDirectories(Path.Combine(app, "versions")).Select(Path.GetFileName).Order(StringComparer.Ordinal);
        Assert.Equal(["build-50-main", "build-52-main", "build-53-main", "build-54-main"], left);
    }

    private static void Install(string app, int run, string channel)
    {
        var directory = Path.Combine(app, "versions", ReleaseCatalog.Tag(run, channel));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "QuantumBook.exe"), "exe");
        File.WriteAllText(Path.Combine(directory, "build.json"), $$"""{"run":{{run}},"channel":"{{channel}}","version":"0.4.{{run}}","commit":"abc"}""");
    }
}
