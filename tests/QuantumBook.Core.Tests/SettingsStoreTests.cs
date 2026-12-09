using QuantumBook.Core.Profile;

namespace QuantumBook.Core.Tests;

public class SettingsStoreTests
{
    [Fact]
    public void По_умолчанию_данные_в_папке_data_и_бюджет_300_ГБ()
    {
        using var home = new TempHome();
        var (settings, problem) = new SettingsStore(home.Paths).Load();
        Assert.Null(problem);
        Assert.Equal(Path.Combine(home.Root, "data"), settings.DataPath);
        Assert.Equal(300, settings.DiskBudgetGb);
        Assert.Equal(["Bybit:BTCUSDT-PERP", "Binance:BTCUSDT-PERP"], settings.Markets);
    }

    [Fact]
    public void Настройки_до_этапа_4А_читаются_с_записью_в_фоне_и_автозапуском()
    {
        using var home = new TempHome();
        Directory.CreateDirectory(home.Paths.WorkspaceDirectory);
        var data = Path.Combine(home.Root, "data").Replace("\\", "\\\\", StringComparison.Ordinal);
        File.WriteAllText(home.Paths.SettingsFile, $$"""{"version":1,"dataPath":"{{data}}","diskBudgetGb":280,"markets":[],"theme":"quantum"}""");
        var (settings, problem) = new SettingsStore(home.Paths).Load();
        Assert.Null(problem);
        Assert.Equal(280, settings.DiskBudgetGb);
        Assert.True(settings.RunInBackground);
        Assert.True(settings.KeepAwakeWhileRecording);
        Assert.True(settings.StartWithWindows);
    }

    [Fact]
    public void Сохранённые_настройки_читаются()
    {
        using var home = new TempHome();
        var store = new SettingsStore(home.Paths);
        var settings = AppSettings.Default(home.Paths) with { DiskBudgetGb = 250 };
        store.Save(settings);
        Assert.Equal(250, store.Load().Settings.DiskBudgetGb);
    }

    [Theory]
    [InlineData("data", 300)]
    [InlineData(null, 5)]
    [InlineData(null, 20000)]
    public void Неверные_настройки_не_сохраняются(string? relativePath, int budget)
    {
        using var home = new TempHome();
        var settings = AppSettings.Default(home.Paths) with { DiskBudgetGb = budget };
        if (relativePath is not null)
        {
            settings = settings with { DataPath = relativePath };
        }

        Assert.Throws<InvalidOperationException>(() => new SettingsStore(home.Paths).Save(settings));
    }

    [Fact]
    public void Повреждённый_файл_даёт_настройки_по_умолчанию_и_описание()
    {
        using var home = new TempHome();
        var store = new SettingsStore(home.Paths);
        Directory.CreateDirectory(home.Paths.WorkspaceDirectory);
        File.WriteAllText(store.FilePath, "{ сломано");
        var (settings, problem) = store.Load();
        Assert.Equal(300, settings.DiskBudgetGb);
        Assert.NotNull(problem);
    }
}
