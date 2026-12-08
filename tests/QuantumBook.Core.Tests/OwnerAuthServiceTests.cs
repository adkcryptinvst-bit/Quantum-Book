using QuantumBook.Core.Profile;
using QuantumBook.Core.Security;

namespace QuantumBook.Core.Tests;

public class OwnerAuthServiceTests
{
    private const string Password = "quantum-book-2026";

    private static (OwnerAuthService Service, ProfileStore Store, ManualTimeProvider Time) Create(TempHome home)
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 8, 21, 0, 0, TimeSpan.Zero));
        var store = new ProfileStore(home.Paths);
        var profile = new OwnerProfile
        {
            Version = OwnerProfile.CurrentVersion,
            Name = "ADK",
            CreatedUtc = time.GetUtcNow(),
            Password = PasswordHasher.Create(Password, PasswordHasher.MinimumIterations),
        };
        store.Save(profile);
        return (new OwnerAuthService(store, profile, time, new AuthLog(home.Paths, time)), store, time);
    }

    [Fact]
    public void Верный_пароль_впускает_и_пишет_журнал_без_пароля()
    {
        using var home = new TempHome();
        var (service, _, _) = Create(home);

        Assert.Equal(LoginOutcome.Success, service.TryPassword(Password).Outcome);
        var log = string.Concat(Directory.GetFiles(home.Paths.LogsDirectory).Select(File.ReadAllText));
        Assert.Contains("password\tsuccess", log, StringComparison.Ordinal);
        Assert.DoesNotContain(Password, log, StringComparison.Ordinal);
    }

    [Fact]
    public void Пять_ошибок_дают_паузу_которая_переживает_перезапуск()
    {
        using var home = new TempHome();
        var (service, store, time) = Create(home);

        for (var i = 4; i >= 1; i--)
        {
            var wrong = service.TryPassword("неверный");
            Assert.Equal(LoginOutcome.WrongPassword, wrong.Outcome);
            Assert.Equal(i, wrong.AttemptsLeft);
        }

        var paused = service.TryPassword("неверный");
        Assert.Equal(LoginOutcome.Paused, paused.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(60), paused.Pause);

        // «Перезапуск»: новый сервис читает профиль с диска.
        var reloaded = store.Load().Profile!;
        var restarted = new OwnerAuthService(store, reloaded, time, new AuthLog(home.Paths, time));
        Assert.Equal(LoginOutcome.Paused, restarted.TryPassword(Password).Outcome);

        time.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(LoginOutcome.Success, restarted.TryPassword(Password).Outcome);
        Assert.Equal(new LoginAttemptState(), store.Load().Profile!.Attempts);
    }

    [Fact]
    public void Windows_Hello_сбрасывает_счётчик_и_позволяет_сменить_пароль()
    {
        using var home = new TempHome();
        var (service, store, _) = Create(home);
        service.TryPassword("неверный");
        service.RegisterHelloSuccess();
        Assert.Equal(LoginAttemptPolicy.FailuresPerPause, service.AttemptsLeft);

        service.ChangePassword("новый-пароль-2027");
        var reloaded = store.Load().Profile!;
        Assert.True(PasswordHasher.Verify("новый-пароль-2027", reloaded.Password));
        Assert.False(PasswordHasher.Verify(Password, reloaded.Password));
    }

    [Fact]
    public void Слабый_пароль_не_принимается_при_создании_и_смене()
    {
        using var home = new TempHome();
        var (service, _, time) = Create(home);
        Assert.Throws<ArgumentException>(() => service.ChangePassword("12345678"));
        Assert.Throws<ArgumentException>(() => OwnerAuthService.CreateProfile("ADK", "password", false, 15, true, time));
        Assert.Throws<ArgumentException>(() => OwnerAuthService.CreateProfile("  ", Password, false, 15, true, time));
    }
}
