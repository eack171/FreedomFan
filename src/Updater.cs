using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace FanPilot;

/// <summary>
/// In-app updates from the GitHub releases page. Every push builds "build-N"; this exe knows its own N
/// (the build stamps it into the version as 0.1.N) and compares.
///
/// Applying an update: download the new exe next to the current one, check its SHA-256 against the
/// one GitHub publishes, rename the running exe aside (Windows allows renaming a running exe), move the
/// new one into its place, then restart: the background service restarts itself; a double-clicked
/// copy starts the new exe and exits.
/// </summary>
public sealed class Updater
{
    // The repo is being renamed FanPilot → FreedomFan; try the new name first, then the old one.
    // Only the current account: an old, given-up account name could be claimed by someone else.
    static readonly string[] Repos = { "eack171/FreedomFan" };
    const string AssetName = "FreedomFan.exe";
    static readonly HttpClient Http = CreateClient();

    readonly object _lock = new();
    public int CurrentBuild { get; } = typeof(Updater).Assembly.GetName().Version?.Build ?? 0;
    public int? LatestBuild { get; private set; }
    public string? LatestTag { get; private set; }
    public string? Notes { get; private set; }
    public string? Status { get; private set; }
    public string? Error { get; private set; }
    public DateTime? CheckedAt { get; private set; }
    public bool Busy { get; private set; }
    string? _downloadUrl, _sha256;
    long _size;

    public bool Available => LatestBuild is int l && l > CurrentBuild && _downloadUrl != null;

    // ---------- progress / time left ----------
    public double Progress { get; private set; }          // 0–100, for the progress bar
    public int? EtaSeconds { get; private set; }          // whole update, from now
    double _speed;                                         // download bytes/s (smoothed)

    // ---------- across the restart ----------
    // Before restarting we note the old build and the time; the new version reads it back to learn how long
    // a restart takes on this PC (for the next estimate) and to show "What's new" since the old build.
    sealed class UpdateState
    {
        public int? FromBuild { get; set; }
        public DateTime? RestartStartedUtc { get; set; }
        public double? LastRestartSeconds { get; set; }
        public int? WhatsNewFrom { get; set; }
    }
    static readonly string StatePath = Path.Combine(ConfigStore.Dir, "update-state.json");
    UpdateState _state = new();

    public Updater()
    {
        try
        {
            if (File.Exists(StatePath)) _state = System.Text.Json.JsonSerializer.Deserialize<UpdateState>(File.ReadAllText(StatePath)) ?? new();
            if (_state.RestartStartedUtc is DateTime started)
            {
                _state.LastRestartSeconds = Math.Clamp((DateTime.UtcNow - started).TotalSeconds, 2, 120);
                if (_state.FromBuild is int from && CurrentBuild > from) _state.WhatsNewFrom = from;
                _state.RestartStartedUtc = null;
                SaveState();
            }
        }
        catch { _state = new(); }
    }

    void SaveState()
    {
        try
        {
            Directory.CreateDirectory(ConfigStore.Dir);
            File.WriteAllText(StatePath, System.Text.Json.JsonSerializer.Serialize(_state));
        }
        catch { }
    }

    /// <summary>The build you updated from, until you've seen "What's new".</summary>
    public int? WhatsNewFrom => _state.WhatsNewFrom;
    public void WhatsNewSeen() { _state.WhatsNewFrom = null; SaveState(); }

    double RestartEstimate => _state.LastRestartSeconds ?? (WindowsServiceHelpers.IsWindowsService() ? 8 : 6);
    const double CheckEstimate = 2, InstallEstimate = 1;

    void Phase(string status, double progress, double secondsLeft)
    {
        Status = status;
        Progress = progress;
        EtaSeconds = (int)Math.Ceiling(secondsLeft);
    }

    void NoteRestart()
    {
        _state.FromBuild = CurrentBuild;
        _state.RestartStartedUtc = DateTime.UtcNow;
        SaveState();
    }

    static HttpClient CreateClient()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("FreedomFan-Updater");
        h.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return h;
    }

    public object Info() => new
    {
        current = CurrentBuild == 0 ? "dev build" : $"build-{CurrentBuild}",
        currentBuild = CurrentBuild,
        latest = LatestTag,
        available = Available,
        notes = Notes,
        status = Status,
        error = Error,
        busy = Busy,
        checkedAt = CheckedAt,
        progress = Math.Round(Progress, 1),
        eta = EtaSeconds,
        restartSeconds = Math.Round(RestartEstimate),
        whatsNewFrom = WhatsNewFrom,
    };

    sealed record Asset(string Name, [property: JsonPropertyName("browser_download_url")] string Url, long Size, string? Digest);
    sealed record Release([property: JsonPropertyName("tag_name")] string Tag, string? Body, List<Asset> Assets);

    public async Task<bool> CheckAsync()
    {
        try
        {
            HttpResponseMessage? resp = null;
            foreach (var repo in Repos)
            {
                resp?.Dispose();
                resp = await Http.GetAsync($"https://api.github.com/repos/{repo}/releases/latest");
                if (resp.StatusCode != System.Net.HttpStatusCode.NotFound) break;
            }
            using var _ = resp!;
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                throw new InvalidOperationException("the update page isn't public (the GitHub repo is private).");
            resp.EnsureSuccessStatusCode();
            var rel = await resp.Content.ReadFromJsonAsync<Release>() ?? throw new InvalidOperationException("empty reply");
            var asset = rel.Assets.FirstOrDefault(a => a.Name.Equals(AssetName, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException($"the latest release has no {AssetName}.");
            lock (_lock)
            {
                LatestTag = rel.Tag;
                LatestBuild = int.TryParse(rel.Tag.Replace("build-", ""), out var n) ? n : null;
                Notes = rel.Body;
                _downloadUrl = asset.Url;
                _size = asset.Size;
                _sha256 = asset.Digest?.StartsWith("sha256:") == true ? asset.Digest[7..].ToLowerInvariant() : null;
                Error = null;
                CheckedAt = DateTime.Now;
            }
            return true;
        }
        catch (Exception ex)
        {
            lock (_lock) { Error = "Couldn't check for updates: " + ex.Message; CheckedAt = DateTime.Now; }
            return false;
        }
    }

    /// <summary>Downloads and installs the latest build, then restarts. stopHost stops the in-process engine.</summary>
    public async Task ApplyAsync(Func<Task> stopHost)
    {
        lock (_lock)
        {
            if (Busy) return;
            if (!Available) { Error = "No update available."; return; }
            Busy = true; Error = null;
        }
        var exe = Environment.ProcessPath!;
        var dir = Path.GetDirectoryName(exe)!;
        var incoming = IncomingPath;
        var old = Path.Combine(dir, "FreedomFan.old.exe");
        bool swapped = false;
        try
        {
            // 1) download, with a running time-left estimate from the measured speed
            _speed = 0;
            Phase("Downloading…", 0, 30 + CheckEstimate + InstallEstimate + RestartEstimate);
            using (var resp = await Http.GetAsync(_downloadUrl, HttpCompletionOption.ResponseHeadersRead))
            {
                resp.EnsureSuccessStatusCode();
                await using var src = await resp.Content.ReadAsStreamAsync();
                await using var dst = File.Create(incoming);
                var buf = new byte[81920];
                long total = 0, sinceTick = 0; int read;
                var tick = System.Diagnostics.Stopwatch.StartNew();
                while ((read = await src.ReadAsync(buf)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, read));
                    total += read; sinceTick += read;
                    if (tick.ElapsedMilliseconds >= 500)
                    {
                        double now = sinceTick / tick.Elapsed.TotalSeconds;
                        _speed = _speed == 0 ? now : 0.7 * _speed + 0.3 * now;
                        sinceTick = 0; tick.Restart();
                        if (_size > 0 && _speed > 0)
                        {
                            double left = (_size - total) / _speed + CheckEstimate + InstallEstimate + RestartEstimate;
                            Phase($"Downloading… {total * 100 / _size}% ({_speed / 1048576:0.0} MB/s)", total * 85.0 / _size, left);
                        }
                    }
                }
            }

            // 2) verify
            Phase("Checking download…", 88, CheckEstimate + InstallEstimate + RestartEstimate);
            if (_sha256 != null)
            {
                await using var f = File.OpenRead(incoming);
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(f)).ToLowerInvariant();
                if (hash != _sha256) throw new InvalidOperationException("the download is corrupted (checksum mismatch).");
            }
            VerifyIsFreedomFan(incoming);

            // 3) swap files
            Phase("Installing…", 92, InstallEstimate + RestartEstimate);
            if (File.Exists(old)) File.Delete(old);
            File.Move(exe, old);
            swapped = true;
            File.Move(incoming, exe);

            // 4) restart (settings live in ProgramData, so the new version picks them up as-is)
            Phase("Restarting…", 96, RestartEstimate);
            NoteRestart();
            await RestartAsync(exe, stopHost);
        }
        catch (Exception ex)
        {
            if (swapped && !File.Exists(exe) && File.Exists(old))
            {
                try { File.Move(old, exe); } catch { }
            }
            try { File.Delete(incoming); } catch { }
            lock (_lock) { Error = "Update failed: " + ex.Message; Status = null; Busy = false; EtaSeconds = null; Progress = 0; }
        }
    }

    /// <summary>
    /// Install a FreedomFan.exe the user downloaded themselves (works even when the repo is private).
    /// The file has already been saved to IncomingPath by the upload endpoint.
    /// </summary>
    public async Task InstallUploadedAsync(Func<Task> stopHost)
    {
        lock (_lock)
        {
            if (Busy) return;
            Busy = true; Error = null;
        }
        var exe = Environment.ProcessPath!;
        var old = Path.Combine(Path.GetDirectoryName(exe)!, "FreedomFan.old.exe");
        bool swapped = false;
        try
        {
            Phase("Checking file…", 40, CheckEstimate + InstallEstimate + RestartEstimate);
            VerifyIsFreedomFan(IncomingPath);
            Phase("Installing…", 80, InstallEstimate + RestartEstimate);
            if (File.Exists(old)) File.Delete(old);
            File.Move(exe, old);
            swapped = true;
            File.Move(IncomingPath, exe);
            Phase("Restarting…", 96, RestartEstimate);
            NoteRestart();
            await RestartAsync(exe, stopHost);
        }
        catch (Exception ex)
        {
            if (swapped && !File.Exists(exe) && File.Exists(old)) { try { File.Move(old, exe); } catch { } }
            try { File.Delete(IncomingPath); } catch { }
            lock (_lock) { Error = "Update failed: " + ex.Message; Status = null; Busy = false; }
            ErrorLog.Add("Install update", ex);
        }
    }

    public static string IncomingPath => Path.Combine(Path.GetDirectoryName(Environment.ProcessPath!)!, "FreedomFan.update.exe");

    /// <summary>Refuses anything that isn't a Freedom Fan build.</summary>
    static void VerifyIsFreedomFan(string path)
    {
        using (var f = File.OpenRead(path))
        {
            var head = new byte[2];
            if (f.Read(head) != 2 || head[0] != 'M' || head[1] != 'Z')
                throw new InvalidOperationException("that file isn't a Windows program.");
        }
        var info = FileVersionInfo.GetVersionInfo(path);
        if (info.ProductName != "Freedom Fan" || info.CompanyName != "Eack171")
            throw new InvalidOperationException("that file isn't a Freedom Fan build.");
    }

    static async Task RestartAsync(string exe, Func<Task> stopHost)
    {
        if (WindowsServiceHelpers.IsWindowsService())
        {
            Process.Start(new ProcessStartInfo("cmd.exe",
                "/c ping -n 3 127.0.0.1 >nul & net stop FreedomFan & net start FreedomFan")
            { CreateNoWindow = true, UseShellExecute = false });
        }
        else
        {
            await Task.Delay(400);
            await stopHost();
            Process.Start(new ProcessStartInfo(exe, $"--updated-from {Environment.ProcessId}") { UseShellExecute = true });
            Environment.Exit(0);
        }
    }

    /// <summary>Removes leftovers from a previous update.</summary>
    public static void CleanUp()
    {
        var dir = Path.GetDirectoryName(Environment.ProcessPath!)!;
        foreach (var f in new[] { "FreedomFan.old.exe", "FreedomFan.update.exe" })
        {
            try { File.Delete(Path.Combine(dir, f)); } catch { }
        }
    }
}

/// <summary>
/// Checks for updates automatically (if enabled in Settings): soon after start, then every hour.
/// A failed check (often just the network not being up yet right after boot) is retried within minutes
/// instead of waiting for the next hourly check, and a check also runs when the network comes back
/// and when the control panel is opened.
/// </summary>
public sealed class UpdateChecker(Updater updater, AppConfig cfg) : BackgroundService
{
    static readonly TimeSpan Every = TimeSpan.FromHours(1);
    static readonly SemaphoreSlim Wake = new(0);

    /// <summary>Ask for a check soon (window opened, network back). Ignored if one ran in the last few minutes.</summary>
    public static void Nudge() { if (Wake.CurrentCount == 0) Wake.Release(); }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += (_, e) => { if (e.IsAvailable) Nudge(); };
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), ct);
            DateTime lastAttempt = DateTime.MinValue;
            int failures = 0;
            bool wasOn = cfg.AutoCheckUpdates;
            while (!ct.IsCancellationRequested)
            {
                bool on = cfg.AutoCheckUpdates;
                var wait = failures == 0 ? Every : TimeSpan.FromMinutes(Math.Min(30, 2 << Math.Min(failures - 1, 4)));
                bool justTurnedOn = on && !wasOn;
                wasOn = on;
                if (on && (justTurnedOn || DateTime.UtcNow - lastAttempt >= wait))
                {
                    lastAttempt = DateTime.UtcNow;
                    bool ok = await updater.CheckAsync();
                    failures = ok ? 0 : failures + 1;
                }
                // Wake up every minute (to notice the setting being turned on), or early when nudged.
                if (await Wake.WaitAsync(TimeSpan.FromMinutes(1), ct) && on && DateTime.UtcNow - lastAttempt > TimeSpan.FromMinutes(5))
                    lastAttempt = DateTime.MinValue;
            }
        }
        catch (OperationCanceledException) { }
    }
}
