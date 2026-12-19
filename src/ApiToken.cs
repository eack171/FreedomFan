using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace FanPilot;

/// <summary>
/// The background service runs with full system rights, so only Freedom Fan's own window may change
/// anything. The service keeps a random key in a file that only SYSTEM and Administrators can read;
/// Freedom Fan's window (which runs as admin) reads it and sends it with every change. Ordinary
/// programs can't read the file, so they can't send commands (and can't push a fake "update").
/// </summary>
public static class ApiToken
{
    public const string Header = "X-FreedomFan-Token";
    static readonly string FilePath = Path.Combine(ConfigStore.Dir, "api.token");

    /// <summary>For the service / engine: read the key, creating it (locked down) the first time.</summary>
    public static string LoadOrCreate()
    {
        var existing = TryRead();
        if (existing != null) return existing;

        Directory.CreateDirectory(ConfigStore.Dir);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        var sec = new FileSecurity();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl, AccessControlType.Allow));

        using (var fs = new FileInfo(FilePath).Create(FileMode.Create, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, sec))
        using (var w = new StreamWriter(fs))
            w.Write(token);
        return token;
    }

    /// <summary>For the window: read the key (needs admin rights, which Freedom Fan always runs with).</summary>
    public static string? TryRead()
    {
        try { return File.Exists(FilePath) ? File.ReadAllText(FilePath).Trim() is { Length: > 0 } t ? t : null : null; }
        catch { return null; }
    }

    public static bool Matches(string? given, string expected) =>
        given != null && CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(given), System.Text.Encoding.UTF8.GetBytes(expected));
}
