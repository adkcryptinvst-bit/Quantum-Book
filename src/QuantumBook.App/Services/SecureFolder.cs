using System.Security.AccessControl;
using System.Security.Principal;

namespace QuantumBook.App.Services;

/// <summary>
/// Папка профиля доступна только текущему пользователю Windows (и системе).
/// Наследование прав от родительской папки отключается.
/// </summary>
internal static class SecureFolder
{
    public static void EnsureOwnerOnly(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }

        var user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("Не удалось определить пользователя Windows.");
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));

        var directory = new DirectoryInfo(path);
        if (directory.Exists)
        {
            directory.SetAccessControl(security);
        }
        else
        {
            directory.Create(security);
        }
    }
}
