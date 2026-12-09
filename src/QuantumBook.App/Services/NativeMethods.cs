using System.Runtime.InteropServices;

namespace QuantumBook.App.Services;

internal static partial class NativeMethods
{
    private const int VkCapital = 0x14;

    [LibraryImport("user32.dll")]
    private static partial short GetKeyState(int virtualKey);

    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;

    [LibraryImport("kernel32.dll")]
    private static partial uint SetThreadExecutionState(uint flags);

    /// <summary>
    /// Не давать Windows уходить в сон, пока идёт запись (экран гаснуть может). Действует для вызывающего потока —
    /// вызывать из потока интерфейса, он живёт всё время работы приложения.
    /// </summary>
    public static bool KeepSystemAwake(bool awake) =>
        OperatingSystem.IsWindows() && SetThreadExecutionState(awake ? EsContinuous | EsSystemRequired : EsContinuous) != 0;

    /// <summary>Включён ли Caps Lock (только Windows; на других системах — «нет»).</summary>
    public static bool IsCapsLockOn() => OperatingSystem.IsWindows() && (GetKeyState(VkCapital) & 1) != 0;
}
