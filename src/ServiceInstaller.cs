using System.Diagnostics;
using System.ServiceProcess;

namespace FanPilot;

/// <summary>Self-install: FanPilot.exe --install / --uninstall (no PowerShell script needed).</summary>
public static class ServiceInstaller
{
    const string Name = "FanPilot";
    static readonly string InstallDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FanPilot");
    static readonly string InstalledExe = Path.Combine(InstallDir, "FanPilot.exe");

    public static int Run(string[] args)
    {
        try
        {
            bool uninstall = args.Contains("--uninstall", StringComparer.OrdinalIgnoreCase);
            StopIfRunning();

            if (uninstall)
            {
                Sc($"delete {Name}");
                try { Directory.Delete(InstallDir, recursive: true); } catch { }
                Console.WriteLine("FanPilot removed. Fans are back under BIOS / Kraken control.");
                Console.WriteLine($"Your settings are kept in {ConfigStore.Dir}.");
                return 0;
            }

            // Copy this exe into Program Files so the service doesn't depend on Downloads etc.
            Directory.CreateDirectory(InstallDir);
            var self = Environment.ProcessPath!;
            if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase))
                File.Copy(self, InstalledExe, overwrite: true);

            if (!ServiceExists())
            {
                Sc($"create {Name} binPath= \"\\\"{InstalledExe}\\\"\" start= auto DisplayName= \"FanPilot fan control\"");
                Sc($"description {Name} \"Controls motherboard and NZXT Kraken fans. Dashboard: http://127.0.0.1:8737\"");
                // Windows restarts it if it ever crashes.
                Sc($"failure {Name} reset= 60 actions= restart/2000/restart/5000/restart/10000");
            }
            Sc($"start {Name}");

            Console.WriteLine("FanPilot installed and running. It starts with Windows.");
            Console.WriteLine("Dashboard: http://127.0.0.1:8737");
            try { Process.Start(new ProcessStartInfo("http://127.0.0.1:8737") { UseShellExecute = true }); } catch { }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Install failed: " + ex.Message);
            return 1;
        }
    }

    static bool ServiceExists() => ServiceController.GetServices().Any(s => s.ServiceName == Name);

    static void StopIfRunning()
    {
        if (!ServiceExists()) return;
        using var sc = new ServiceController(Name);
        if (sc.Status != ServiceControllerStatus.Stopped)
        {
            sc.Stop();
            sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
        }
    }

    static void Sc(string arguments)
    {
        using var p = Process.Start(new ProcessStartInfo("sc.exe", arguments)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        p.WaitForExit();
        if (p.ExitCode != 0 && !arguments.StartsWith("delete"))
            throw new InvalidOperationException($"sc.exe {arguments.Split(' ')[0]} failed: {p.StandardOutput.ReadToEnd().Trim()}");
    }
}
