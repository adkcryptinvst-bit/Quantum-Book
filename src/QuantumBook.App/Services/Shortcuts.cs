using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;

namespace QuantumBook.App.Services;

/// <summary>
/// Ярлыки «Quantum Book» (рабочий стол и папка <c>C:\Quantum Book\app</c>) указывают на установленную версию из
/// <c>app\versions\…</c>. Создаются через стандартный объект Windows ShellLink.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Shortcuts
{
    public const string Name = "Quantum Book.lnk";

    public static IReadOnlyList<string> Locations(string appDirectory) =>
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Name),
        Path.Combine(appDirectory, Name),
    ];

    /// <summary>Переписывает ярлыки на <paramref name="exe"/>. Возвращает пути, которые не удалось записать.</summary>
    public static IReadOnlyList<string> PointTo(string exe, string appDirectory)
    {
        var failed = new List<string>();
        foreach (var path in Locations(appDirectory))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                Write(path, exe);
            }
            catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException)
            {
                failed.Add($"{path}: {e.Message}");
            }
        }

        return failed;
    }

    private static void Write(string path, string exe)
    {
        var link = (IShellLinkW)new ShellLink();
        try
        {
            link.SetPath(exe);
            link.SetWorkingDirectory(Path.GetDirectoryName(exe)!);
            link.SetIconLocation(exe, 0);
            link.SetDescription("Quantum Book");
            ((IPersistFile)link).Save(path, true);
        }
        finally
        {
            Marshal.FinalReleaseComObject(link);
        }
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    /// <summary>Порядок методов — как в таблице IShellLinkW; читающие методы не используются.</summary>
    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath(IntPtr file, int size, IntPtr findData, uint flags);
        void GetIDList(out IntPtr idList);
        void SetIDList(IntPtr idList);
        void GetDescription(IntPtr name, int size);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory(IntPtr directory, int size);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments(IntPtr arguments, int size);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int showCommand);
        void SetShowCmd(int showCommand);
        void GetIconLocation(IntPtr iconPath, int size, out int icon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int icon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string relativePath, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
}
