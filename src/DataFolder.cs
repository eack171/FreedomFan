using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace FanPilot;

/// <summary>
/// Locks down ProgramData\FreedomFan. By default Windows lets any standard user create files in a new
/// ProgramData folder, and Freedom Fan runs as SYSTEM, so a planted file or link there could be used to
/// gain SYSTEM rights. Here only SYSTEM and Administrators may change anything; everyone else can only read.
/// Anything a non-admin planted before (links, or files they own) is removed.
/// </summary>
public static class DataFolder
{
    static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    public static void Secure()
    {
        // Only possible (and only needed) when running as SYSTEM or an administrator.
        using (var id = WindowsIdentity.GetCurrent())
            if (!new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator) && !id.IsSystem) return;
        try
        {
            var dir = Directory.CreateDirectory(ConfigStore.Dir);
            if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                // the folder itself was replaced with a link to somewhere else: remove the link, make a real folder
                Directory.Delete(dir.FullName);
                dir = Directory.CreateDirectory(ConfigStore.Dir);
            }

            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            sec.AddAccessRule(new FileSystemAccessRule(SystemSid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(Admins, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.SetOwner(Admins);
            dir.SetAccessControl(sec);

            foreach (var e in dir.EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).ToList())
            {
                try
                {
                    if (!e.Exists) continue;
                    if (e.Attributes.HasFlag(FileAttributes.ReparsePoint) || IsHardLinked(e) || !TrustedOwner(e))
                    {
                        ErrorLog.Add($"Settings folder: removed \"{e.Name}\", which wasn't created by Freedom Fan or an administrator.");
                        if (e is DirectoryInfo d) { if (d.Attributes.HasFlag(FileAttributes.ReparsePoint)) d.Delete(); else d.Delete(true); }
                        else { e.Attributes = FileAttributes.Normal; e.Delete(); }
                    }
                }
                catch (Exception ex) { ErrorLog.Add("Settings folder check", ex); }
            }
        }
        catch (Exception ex) { ErrorLog.Add("Locking the settings folder", ex); }
    }

    static bool TrustedOwner(FileSystemInfo e)
    {
        var owner = (e is DirectoryInfo d ? (FileSystemSecurity)d.GetAccessControl() : ((FileInfo)e).GetAccessControl())
            .GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        return owner != null && (owner.Equals(SystemSid) || owner.Equals(Admins));
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;   // FILETIMEs (4-byte aligned)
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation info);

    /// <summary>A file with more than one name may be a link to some other (system) file.</summary>
    static bool IsHardLinked(FileSystemInfo e)
    {
        if (e is not FileInfo) return false;
        using var h = File.OpenHandle(e.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return GetFileInformationByHandle(h, out var info) && info.NumberOfLinks > 1;
    }
}
