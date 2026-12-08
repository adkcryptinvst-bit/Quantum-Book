using Windows.Security.Credentials.UI;

namespace QuantumBook.App.Services;

public sealed record HelloAvailability(bool Available, string? Reason);

/// <summary>
/// Windows Hello (лицо, отпечаток или PIN Windows) через UserConsentVerifier.
/// Это проверка присутствия владельца на уровне учётной записи Windows.
/// Диалог привязан к нашему окну, для этого нужна Windows 11 (сборка 22000+).
/// </summary>
internal static class WindowsHello
{
    public static async Task<HelloAvailability> CheckAsync()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            return new(false, "Вход через Windows Hello из окна приложения доступен в Windows 11.");
        }

        try
        {
            var availability = await UserConsentVerifier.CheckAvailabilityAsync();
            return availability switch
            {
                UserConsentVerifierAvailability.Available => new(true, null),
                UserConsentVerifierAvailability.DeviceNotPresent => new(false, "Нет устройства Windows Hello (камеры, сканера или PIN)."),
                UserConsentVerifierAvailability.NotConfiguredForUser => new(false, "Windows Hello не настроен: Параметры → Учётные записи → Варианты входа."),
                UserConsentVerifierAvailability.DisabledByPolicy => new(false, "Windows Hello отключён политикой компьютера."),
                UserConsentVerifierAvailability.DeviceBusy => new(false, "Устройство Windows Hello сейчас занято."),
                _ => new(false, "Windows Hello недоступен."),
            };
        }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            return new(false, "Windows Hello недоступен: " + exception.Message);
        }
    }

    /// <summary>Показывает системный диалог Windows Hello поверх окна <paramref name="window"/>.</summary>
    public static async Task<(bool Verified, string Reason)> VerifyAsync(nint window, string message)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            return (false, "unsupported-os");
        }

        try
        {
            var result = await UserConsentVerifierInterop.RequestVerificationForWindowAsync(window, message);
            return result switch
            {
                UserConsentVerificationResult.Verified => (true, "verified"),
                UserConsentVerificationResult.Canceled => (false, "canceled"),
                UserConsentVerificationResult.RetriesExhausted => (false, "retries-exhausted"),
                UserConsentVerificationResult.DeviceBusy => (false, "device-busy"),
                UserConsentVerificationResult.DeviceNotPresent => (false, "device-not-present"),
                UserConsentVerificationResult.NotConfiguredForUser => (false, "not-configured"),
                UserConsentVerificationResult.DisabledByPolicy => (false, "disabled-by-policy"),
                _ => (false, "unknown"),
            };
        }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            return (false, "error:" + exception.HResult.ToString("X8", System.Globalization.CultureInfo.InvariantCulture));
        }
    }
}
