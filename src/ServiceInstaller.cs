using System.Diagnostics;
using System.ServiceProcess;

namespace FanPilot;

/// <summary>Self-install: FreedomFan.exe --install / --uninstall (no PowerShell script needed).</summary>
public static class ServiceInstaller
{
    const string Name = "FreedomFan";
    static readonly string InstallDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FreedomFan");
    static readonly string InstalledExe = Path.Combine(InstallDir, "FreedomFan.exe");
    public static string InstalledExePath => InstalledExe;

    public static int Run(string[] args)
    {
        try
        {
            bool uninstall = args.Contains("--uninstall", StringComparer.OrdinalIgnoreCase);
            StopIfRunning();
            RemoveLegacyService();

            if (uninstall)
            {
                Sc($"delete {Name}");
                TrayTask.Remove();
                try { Directory.Delete(InstallDir, recursive: true); } catch { }
                DashboardWindow.Message($"Freedom Fan removed. Fans are back under BIOS / Kraken control.\n\nYour settings are kept in {ConfigStore.Dir}.");
                return 0;
            }

            // Copy this exe into Program Files so the service doesn't depend on Downloads etc.
            Directory.CreateDirectory(InstallDir);
            var self = Environment.ProcessPath!;
            if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase))
                File.Copy(self, InstalledExe, overwrite: true);

            if (!ServiceExists())
            {
                Sc($"create {Name} binPath= \"\\\"{InstalledExe}\\\"\" start= auto DisplayName= \"Freedom Fan\"");
                Sc($"description {Name} \"Freedom Fan by Eack171. Controls motherboard and NZXT Kraken fans. Dashboard: http://127.0.0.1:8737\"");
                // Windows restarts it if it ever crashes.
                Sc($"failure {Name} reset= 60 actions= restart/2000/restart/5000/restart/10000");
            }
            Sc($"start {Name}");
            try { TrayTask.Set(true); } catch { }

            DashboardWindow.Message("Freedom Fan is installed and running in the background. It starts with Windows.\n\n" +
                                    "Double-click FreedomFan.exe any time to open the control panel.");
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

    // ---------- "Start with Windows" switch in Settings ----------

    public static bool IsAutoStart()
    {
        try
        {
            if (!ServiceExists()) return false;
            using var sc = new ServiceController(Name);
            return sc.StartType == ServiceStartMode.Automatic;
        }
        catch { return false; }
    }

    static bool IsRunning()
    {
        if (!ServiceExists()) return false;
        using var sc = new ServiceController(Name);
        return sc.Status != ServiceControllerStatus.Stopped;
    }

    /// <summary>Installs the background service if needed and sets it to start with Windows. Doesn't start it.</summary>
    public static void EnableAutoStart()
    {
        RemoveLegacyService();
        if (!IsRunning())
        {
            // Copy the running exe into Program Files so the service doesn't depend on Downloads etc.
            Directory.CreateDirectory(InstallDir);
            var self = Environment.ProcessPath!;
            if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase))
                File.Copy(self, InstalledExe, overwrite: true);
        }
        if (!ServiceExists())
        {
            Sc($"create {Name} binPath= \"\\\"{InstalledExe}\\\"\" start= auto DisplayName= \"Freedom Fan\"");
            Sc($"description {Name} \"Freedom Fan by Eack171. Controls motherboard and NZXT Kraken fans.\"");
            Sc($"failure {Name} reset= 60 actions= restart/2000/restart/5000/restart/10000");
        }
        else Sc($"config {Name} start= auto");
    }

    /// <summary>Stops it starting with Windows. A running service keeps running until shutdown.</summary>
    public static void DisableAutoStart()
    {
        if (ServiceExists()) Sc($"config {Name} start= demand");
    }

    /// <summary>What Windows says about the service, plus the last log lines: works while the service is down.</summary>
    public static string Describe()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Installed copy: {InstalledExe} (build-{BuildOf(InstalledExe)})");
        sb.AppendLine($"This window:    {Environment.ProcessPath} (build-{BuildOf(Environment.ProcessPath!)})");
        foreach (var verb in new[] { "query", "qc" })
            try
            {
                using var p = Process.Start(new ProcessStartInfo("sc.exe", $"{verb} {Name}")
                    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
                sb.AppendLine(p.StandardOutput.ReadToEnd().Trim());
                p.WaitForExit(5000);
            }
            catch (Exception ex) { sb.AppendLine($"sc {verb}: {ex.Message}"); }
        sb.AppendLine().AppendLine("Last lines of errors.log:");
        try { foreach (var l in File.ReadLines(Path.Combine(ConfigStore.Dir, "errors.log")).TakeLast(20)) sb.AppendLine("  " + l); }
        catch (Exception ex) { sb.AppendLine("  " + ex.Message); }
        return sb.ToString().Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
    }

    /// <summary>Build number of a Freedom Fan exe (0 if unknown).</summary>
    public static int BuildOf(string exe)
    {
        try { return File.Exists(exe) && Version.TryParse(FileVersionInfo.GetVersionInfo(exe).FileVersion, out var v) ? v.Build : 0; }
        catch { return 0; }
    }

    /// <summary>
    /// The installed copy (the one the service runs) is older than this one: replace it with this exe.
    /// Stops the service and any other Freedom Fan windows (they're only the UI), copies, restarts the service,
    /// and points "start with Windows" at the installed copy.
    /// </summary>
    public static void UpgradeInstalledFrom(string newerExe)
    {
        // Copy next to the target first: the installed file is only replaced by a complete one.
        Directory.CreateDirectory(InstallDir);
        var incoming = Path.Combine(InstallDir, "FreedomFan.incoming.exe");
        File.Copy(newerExe, incoming, overwrite: true);
        bool autoStart = IsAutoStart();
        try
        {
            StopIfRunning();
            foreach (var p in Process.GetProcessesByName("FreedomFan"))
            {
                if (p.Id == Environment.ProcessId) continue;
                try { p.Kill(); p.WaitForExit(5000); } catch { }
            }
            for (int i = 0; ; i++)
            {
                try { File.Move(incoming, InstalledExe, overwrite: true); break; }
                catch when (i < 10) { Thread.Sleep(500); }
            }
        }
        finally
        {
            try { File.Delete(incoming); } catch { }
            // Whether or not the swap worked, never leave the fans without their service.
            try { StartService(); } catch (Exception ex) { ErrorLog.Add("Starting the service after upgrading it", ex.InnerException ?? ex); }
        }
        if (autoStart) try { TrayTask.Set(true); } catch { }
    }

    public static void StartService()
    {
        using var sc = new ServiceController(Name);
        if (sc.Status == ServiceControllerStatus.Stopped)
        {
            sc.Start();
            sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
        }
    }

    /// <summary>Earlier test builds were called FanPilot; remove that service so two don't fight over the fans.</summary>
    static void RemoveLegacyService()
    {
        if (!ServiceController.GetServices().Any(s => s.ServiceName == "FanPilot")) return;
        try
        {
            using var old = new ServiceController("FanPilot");
            if (old.Status != ServiceControllerStatus.Stopped)
            {
                old.Stop();
                old.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
            }
        }
        catch { }
        Sc("delete FanPilot");
    }

    public static bool ServiceExists() => ServiceController.GetServices().Any(s => s.ServiceName == Name);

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
