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
                DashboardWindow.Message($"FanPilot removed. Fans are back under BIOS / Kraken control.\n\nYour settings are kept in {ConfigStore.Dir}.");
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

            DashboardWindow.Message("FanPilot is installed and running in the background. It starts with Windows.\n\n" +
                                    "Double-click FanPilot.exe any time to open the control panel.");
            // Give the service a moment to start listening before opening the window.
            for (int i = 0; i < 40; i++)
            {
                try
                {
                    using var probe = new System.Net.Sockets.TcpClient();
                    if (probe.ConnectAsync("127.0.0.1", 8737).Wait(250) && probe.Connected) break;
                }
                catch { }
                Thread.Sleep(250);
            }
            DashboardWindow.Run("http://127.0.0.1:8737");
            return 0;
        }
        catch (Exception ex)
        {
            DashboardWindow.Message("Install failed: " + ex.Message, error: true);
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
