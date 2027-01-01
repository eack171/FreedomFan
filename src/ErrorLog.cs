namespace FanPilot;

/// <summary>
/// Keeps recent problems so "Copy diagnostics" can show what went wrong. Saved to errors.log in the settings
/// folder, so a crash or restart doesn't wipe the evidence. Also notices when the last run ended unexpectedly.
/// </summary>
public static class ErrorLog
{
    static readonly Queue<string> Items = new();
    static string LogPath => Path.Combine(ConfigStore.Dir, "errors.log");
    static string RunningPath => Path.Combine(ConfigStore.Dir, "running.marker");
    const long MaxBytes = 256 * 1024;
    static bool _persist;
    static DateTime _lastHeartbeat;

    /// <summary>When this run of the service started.</summary>
    public static DateTime StartedAt { get; private set; } = DateTime.Now;
    /// <summary>Set when the previous run didn't shut down cleanly (crash, power loss, killed).</summary>
    public static string? PreviousRunProblem { get; private set; }

    /// <summary>Call once when the service starts: loads earlier entries and checks how the last run ended.</summary>
    public static void StartService()
    {
        _persist = true;
        StartedAt = DateTime.Now;
        try
        {
            Directory.CreateDirectory(ConfigStore.Dir);
            if (File.Exists(LogPath))
                lock (Items)
                    foreach (var line in File.ReadLines(LogPath).TakeLast(20)) Items.Enqueue(line);
            if (File.Exists(RunningPath))
            {
                var last = File.GetLastWriteTime(RunningPath);
                PreviousRunProblem = $"Freedom Fan stopped unexpectedly last time (around {last:d MMM h:mm tt}) and was started again. "
                                     + "If this keeps happening, use Copy diagnostics (Settings → Diagnostics).";
                Add("Previous run ended unexpectedly (last seen " + last.ToString("yyyy-MM-dd HH:mm") + ").");
            }
            Add($"Service started (build {typeof(ErrorLog).Assembly.GetName().Version}).");
            File.WriteAllText(RunningPath, DateTime.Now.ToString("O"));
        }
        catch { }
    }

    /// <summary>The tray icon / window process: save its problems to the same log (tagged "[window]").</summary>
    public static void StartWindow()
    {
        _persist = true;
        _tag = "[window] ";
    }
    static string _tag = "";

    /// <summary>Called by the control loop; keeps the "still running" marker fresh (about once a minute).</summary>
    public static void Heartbeat()
    {
        if (!_persist || DateTime.UtcNow - _lastHeartbeat < TimeSpan.FromMinutes(1)) return;
        _lastHeartbeat = DateTime.UtcNow;
        try { File.SetLastWriteTime(RunningPath, DateTime.Now); } catch { }
    }

    /// <summary>A clean shutdown: no "stopped unexpectedly" warning next time.</summary>
    public static void CleanStop(string why)
    {
        Add("Service stopped: " + why);
        try { File.Delete(RunningPath); } catch { }
    }

    public static void Add(string where, Exception ex) => Add($"{where}: {ex.GetType().Name}: {ex.Message}");

    static readonly Dictionary<string, (DateTime Logged, int Skipped)> Repeats = new();

    /// <summary>A crash: includes where in the code it happened.</summary>
    public static void Crash(string where, Exception ex)
    {
        var at = string.Join(" ← ", (ex.StackTrace ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("at ")).Take(4));
        var key = where + ex.GetType().Name + ex.Message;
        lock (Repeats)
        {
            // The same failure every second would push everything else out of the log.
            Repeats.TryGetValue(key, out var r);
            if (DateTime.UtcNow - r.Logged < TimeSpan.FromMinutes(10)) { Repeats[key] = (r.Logged, r.Skipped + 1); return; }
            if (Repeats.Count > 200) Repeats.Clear();
            Repeats[key] = (DateTime.UtcNow, 0);
            if (r.Skipped > 0) at += $"; and {r.Skipped} more times since it was last logged";
        }
        Add($"CRASH in {where}: {ex.GetType().Name}: {ex.Message} [{at}]");
    }

    public static void Add(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {_tag}{message}";
        lock (Items)
        {
            Items.Enqueue(line);
            while (Items.Count > 25) Items.Dequeue();
            if (!_persist) return;
            try
            {
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > MaxBytes)
                    File.Move(LogPath, Path.Combine(ConfigStore.Dir, "errors.old.log"), overwrite: true);
                File.AppendAllText(LogPath, line + Environment.NewLine);
            }
            catch { }
        }
    }

    public static string Recent()
    {
        var up = DateTime.Now - StartedAt;
        var head = $"Service running since {StartedAt:yyyy-MM-dd HH:mm} ({(int)up.TotalHours}h {up.Minutes}m)";
        // read the file when there is one: it also has what the tray icon / window logged
        List<string> lines;
        try { lines = _persist && File.Exists(LogPath) ? File.ReadLines(LogPath).TakeLast(25).ToList() : null!; }
        catch { lines = null!; }
        lock (Items) lines ??= Items.ToList();
        return head + "\n" + (lines.Count == 0 ? "Recent errors: none" : "Recent errors and events:\n  " + string.Join("\n  ", lines));
    }
}
