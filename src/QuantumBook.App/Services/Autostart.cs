using System.Runtime.Versioning;
using Microsoft.Win32;

namespace QuantumBook.App.Services;

/// <summary>
/// Запуск вместе с Windows (Q16): запись <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c> → «exe --autostart».
/// Приложение тогда стартует без окон, со значком у часов, и сразу пишет рынок; окно входа — по щелчку на значке.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Autostart
{
    public const string Argument = "--autostart";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Quantum Book";

    public static string Command(string exe) => $"\"{exe}\" {Argument}";

    /// <summary>Включает (на <paramref name="exe"/>) или выключает автозапуск. Возвращает описание ошибки или <c>null</c>.</summary>
    public static string? Apply(bool enabled, string exe)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (enabled)
            {
                var command = Command(exe);
                if (!string.Equals(key.GetValue(ValueName) as string, command, StringComparison.OrdinalIgnoreCase))
                {
                    key.SetValue(ValueName, command, RegistryValueKind.String);
                }
            }
            else if (key.GetValue(ValueName) is not null)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return null;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return e.Message;
        }
    }

    /// <summary>Если автозапуск включён, переводит его на новую версию (после установки обновления).</summary>
    public static void RetargetIfEnabled(string exe)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key?.GetValue(ValueName) is string)
            {
                key.SetValue(ValueName, Command(exe), RegistryValueKind.String);
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
        }
    }
}
