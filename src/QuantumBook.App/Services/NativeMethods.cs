using System.Runtime.InteropServices;

namespace QuantumBook.App.Services;

internal static partial class NativeMethods
{
    private const int VkCapital = 0x14;

    [LibraryImport("user32.dll")]
    private static partial short GetKeyState(int virtualKey);

    /// <summary>Включён ли Caps Lock (только Windows; на других системах — «нет»).</summary>
    public static bool IsCapsLockOn() => OperatingSystem.IsWindows() && (GetKeyState(VkCapital) & 1) != 0;
}
