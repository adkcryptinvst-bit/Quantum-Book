using QuantumBook.Core.Profile;
using QuantumBook.Core.Security;

namespace QuantumBook.Core.Tests;

public class ProfileStoreTests
{
    private static readonly ManualTimeProvider Time = new(new DateTimeOffset(2026, 12, 8, 21, 0, 0, TimeSpan.Zero));

    private static OwnerProfile NewProfile() => new()
    {
        Version = OwnerProfile.CurrentVersion,
        Name = "ADK",
        CreatedUtc = Time.GetUtcNow(),
        Password = PasswordHasher.Create("quantum-book-2026", PasswordHasher.MinimumIterations),
        WindowsHello = true,
        AutoLockMinutes = 15,
    };

    [Fact]
    public void Нет_файла_значит_первый_запуск()
    {
        using var home = new TempHome();
        Assert.Equal(ProfileLoadStatus.Missing, new ProfileStore(home.Paths).Load().Status);
    }

    [Fact]
    public void Сохранённый_профиль_читается_без_изменений()
    {
        using var home = new TempHome();
        var store = new ProfileStore(home.Paths);
        var profile = NewProfile() with { Attempts = new LoginAttemptState(3, 1, Time.GetUtcNow().AddSeconds(30)) };
        store.Save(profile);

        var loaded = store.Load();
        Assert.Equal(ProfileLoadStatus.Loaded, loaded.Status);
        Assert.Equal(profile, loaded.Profile);
        Assert.DoesNotContain("quantum-book-2026", File.ReadAllText(store.FilePath), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{ это не json")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"version\":1}")]
    [InlineData("{\"version\":1,\"name\":\"\",\"createdUtc\":\"2026-12-08T21:00:00Z\",\"password\":{\"algorithm\":\"PBKDF2-HMAC-SHA256\",\"iterations\":600000,\"salt\":\"AAAAAAAAAAAAAAAAAAAAAA==\",\"hash\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=\"}}")]
    public void Повреждённый_файл_распознаётся_и_не_перезаписывается(string content)
    {
        using var home = new TempHome();
        var store = new ProfileStore(home.Paths);
        Directory.CreateDirectory(home.Paths.ProfileDirectory);
        File.WriteAllText(store.FilePath, content);

        var result = store.Load();
        Assert.Equal(ProfileLoadStatus.Corrupt, result.Status);
        Assert.False(string.IsNullOrWhiteSpace(result.Problem));
        Assert.Equal(content, File.ReadAllText(store.FilePath));
    }

    [Fact]
    public void Профиль_другой_версии_не_читается()
    {
        using var home = new TempHome();
        var store = new ProfileStore(home.Paths);
        Directory.CreateDirectory(home.Paths.ProfileDirectory);
        File.WriteAllText(store.FilePath, "{\"version\":2,\"name\":\"ADK\"}");
        Assert.Equal(ProfileLoadStatus.UnsupportedVersion, store.Load().Status);
    }

    [Fact]
    public void Сброс_профиля_переименовывает_файл_а_не_удаляет()
    {
        using var home = new TempHome();
        var store = new ProfileStore(home.Paths);
        store.Save(NewProfile());

        var backup = store.MoveToBackup(Time.GetUtcNow());
        Assert.True(File.Exists(backup));
        Assert.Equal(ProfileLoadStatus.Missing, store.Load().Status);
    }

    [Fact]
    public void Не_сохраняет_неверный_профиль()
    {
        using var home = new TempHome();
        var store = new ProfileStore(home.Paths);
        Assert.Throws<InvalidOperationException>(() => store.Save(NewProfile() with { Name = " " }));
        Assert.False(File.Exists(store.FilePath));
    }
}
