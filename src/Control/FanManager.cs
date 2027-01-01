using System.Diagnostics;
using System.Text.Json;
using FanPilot.Hardware;

namespace FanPilot.Control;

public sealed record SensorDto(string Id, string Name, string DefaultName, string Kind, float? Value);
public sealed record ChannelDto(
    string Id, string Name, string Mode, bool Controllable, bool IsPump, bool IsGpu, bool Hidden,
    float? Duty, int? Rpm, float ManualPercent, List<string> SourceSensorIds, string? EffectiveSource, List<string> EffectiveSources,
    float MinPercent, string? Override, CalibrationResult? Calibration, string? CalibrationStatus,
    int LearnProgress, double? LearnEffectPer10, bool LearnActive, string? SameAs, string? FanType,
    string? Group, List<CurvePoint>? Curve, float? RestsBelowPercent);
public sealed record UsualDto(string SensorId, string Name, double?[] ByLevel);
public sealed record DeviceDto(string Name, string? Info, string? Error);
public sealed record StateDto(
    long Time, List<SensorDto> Sensors, List<ChannelDto> Channels,
    List<AlertDto> Alerts, List<DeviceDto> Devices, bool SafetyActive, bool Calibrating,
    float? CpuLoad, string LoadLevel, List<UsualDto> Usual, bool LearningEnabled,
    string? ActiveSchedule, bool HealthEnabled, string Profile, List<NoticeDto> Notices, long ResumeCount,
    List<string>? HeaderReadouts, int MutedCount);

public sealed class ChannelPatch
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    public FanMode? Mode { get; set; }
    public float? ManualPercent { get; set; }
    public string? SourceSensorId { get; set; }
    public List<string>? SourceSensorIds { get; set; }
    public bool ClearSource { get; set; }
    public bool? Hidden { get; set; }
    public float? MinPercent { get; set; }
    public List<CurvePoint>? Curve { get; set; }
    /// <summary>Back to the normal Auto (setpoint/learning) curve.</summary>
    public bool ClearCurve { get; set; }
}

public sealed record NoticeDto(long Id, string Title, string Text);
/// <summary>A warning: Key stays the same when only the numbers in it change, so it can be muted.</summary>
public sealed record AlertDto(string Key, string Text, bool Muteable);

/// <summary>
/// The control loop. Each tick: read every sensor, decide each fan's duty, apply the safety layer, write.
/// Safety rules (all modes except System):
///   • any CPU/GPU/liquid sensor at its Max setpoint + EmergencyMarginC → 100%
///   • Kraken pump reports 0 RPM for 3 s → every app-controlled fan to 100%
///   • a fan's Auto source sensor stops reporting → that fan to 100%
/// On shutdown every fan is handed back to the BIOS / Kraken firmware.
/// </summary>
public sealed class FanManager : BackgroundService
{
    readonly ILogger<FanManager> _log;
    readonly object _lock = new();
    readonly AppConfig _cfg;
    readonly List<IHardwareBackend> _backends = new();
    readonly Dictionary<string, Runtime> _rt = new();
    readonly List<string> _deviceErrors = new();
    KrakenBackend? _kraken;
    DateTime _lastTick = DateTime.UtcNow, _lastCamCheck = DateTime.MinValue, _lastKrakenRetry = DateTime.UtcNow;
    bool _camRunning;

    public History History { get; } = new();
    public StateDto? State { get; private set; }

    sealed class Runtime
    {
        public float Output = -1;          // last duty we commanded (-1 = none yet)
        public float AutoTarget = -1;      // hysteresis memory
        public float RaisedAtTemp;
        public DateTime? ZeroRpmSince;
        public bool EverSpun, StopLogged;
        public float? RestDuty;   // highest speed setting seen while it sat at 0 RPM (to learn zero-RPM fans)   // false = probably an empty header: no 0 RPM warning for it
        public float Integral;             // (kept for compatibility)
        public Dictionary<string, float> Integrals = new();   // learning Auto's correction, per sensor
        public string? RaisedBy;           // sensor that last pushed the speed up (for hysteresis)
        public bool LearnActive;
        public DateTime LastRaise;         // when Auto last raised this fan (hold before lowering)
    }

    // Smoothing (Settings → Cooling → Calm ↔ Responsive)
    readonly Dictionary<string, float> _smoothTemp = new();
    float? _smoothLoad;
    int _stableLevel = -1, _pendingLevel = -1;
    DateTime _pendingSince;
    float Calm => Math.Clamp(_cfg.Smoothness, 0, 100) / 100f;
    float TempTauSec => 1 + 11 * Calm;          // how slowly a spike in temperature is followed
    float HoldSec => 5 + 40 * Calm;             // after raising a fan, wait this long before lowering it
    float DeadbandPct => 1 + 4 * Calm;          // ignore Auto changes smaller than this
    float LevelUpSec => 2 + 8 * Calm;           // a heavier load must last this long before Auto plans for it
    float LevelDownSec => 5 + 25 * Calm;        // and a lighter one this long before it relaxes
    float LoadTauSec => 1 + 7 * Calm;

    /// <summary>Follows a value with an exponential average; temperatures fall back a bit slower than they rise.</summary>
    static float Ease(float? prev, float raw, float dt, float tauUp, float tauDown)
    {
        if (prev is not float p || !float.IsFinite(p)) return raw;
        float tau = raw > p ? tauUp : tauDown;
        return p + (raw - p) * (1 - MathF.Exp(-dt / Math.Max(0.1f, tau)));
    }

    /// <summary>The load level Auto plans for: changes only once the new level has lasted a while.</summary>
    int StableLevel(float? cpuLoad, float dt, DateTime now)
    {
        if (cpuLoad is float l) _smoothLoad = Ease(_smoothLoad, l, dt, LoadTauSec, LoadTauSec);
        int raw = Learner.Level(_smoothLoad);
        if (_stableLevel < 0) { _stableLevel = raw; _pendingLevel = raw; _pendingSince = now; return raw; }
        if (raw == _stableLevel) { _pendingLevel = raw; return _stableLevel; }
        if (raw != _pendingLevel) { _pendingLevel = raw; _pendingSince = now; }
        double need = raw > _stableLevel ? LevelUpSec : LevelDownSec;
        if ((now - _pendingSince).TotalSeconds >= need) _stableLevel = raw;
        return _stableLevel;
    }

    readonly Learner _learn = new();
    MotherboardBackend? _mb;

    // ---------- calibration ----------
    // One fan at a time: spin to 100% for max RPM, step down to find where it stops, then step up
    // from the stop to find where it restarts. Minimum speed becomes "starts at" + 5%.
    //   Max:      100%, wait for the RPM to settle → top speed
    //   Curve:    90, 80, … % (down to the pump's floor, or 0% for fans) → speed curve, until it stops
    //   Prime:    spin it back up a little above the last speed it was turning at
    //   Fine:     from there, down in 2% steps → where exactly it stalls
    //   Stopped:  hold until it has truly stopped (0 RPM for 3 s)
    //   Restart:  up in 2% steps from there, giving it time to spin up → lowest speed that restarts it
    // Each step waits only until the RPM has settled (stable for ~1.5 s), with a time limit.
    enum CalPhase { Max, Curve, Prime, Fine, Stopped, Restart }
    sealed class CalJob
    {
        public required string Id;
        public CalPhase Phase = CalPhase.Max;
        public float Duty = 100;
        public DateTime StepStart;
        public float LastRunning = 100;
        public DateTime? ZeroSince;
        public readonly List<(DateTime T, int Rpm)> Samples = new();
        public CalibrationResult Result = new();
    }
    readonly Queue<string> _calQueue = new();
    CalJob? _cal;
    string? _calMessage;
    // per-step timing: at least MinSettle, at most MaxSettle (spin-up from a stop gets longer)
    const double MinSettleSec = 2.5, MaxSettleSec = 8, MaxSettleTopSec = 10, SpinUpSec = 6;

    // identify: 100% → low → 100% so you can see/hear which fan it is
    readonly Dictionary<string, DateTime> _identify = new();
    // Duplicates: other headers whose speed followed this fan during Identify, or a header tracking the pump.
    readonly Dictionary<string, (int High, int Low)> _idWatch = new();   // other fan → RPM while ours was at 100% / low
    readonly Dictionary<string, string> _sameAs = new();                  // fan id → the fan it duplicates
    readonly Dictionary<string, List<int>> _rpmHistory = new();
    public bool Identify(string id)
    {
        lock (_lock)
        {
            if (!AllChannels().Any(c => c.Id == id && c.Controllable)) return false;
            _identify[id] = DateTime.UtcNow;
            foreach (var k in _idWatch.Keys.Where(k => k.StartsWith(id + ">")).ToList()) _idWatch.Remove(k);
            return true;
        }
    }

    void WatchOthers(string id, bool high)
    {
        foreach (var other in AllChannels().Where(c => c.Id != id && !_identify.ContainsKey(c.Id)))
        {
            var key = id + ">" + other.Id;
            var cur = _idWatch.GetValueOrDefault(key);
            int rpm = other.Rpm ?? 0;
            _idWatch[key] = high ? (Math.Max(cur.High, rpm), cur.Low) : (cur.High, cur.Low == 0 ? rpm : Math.Min(cur.Low, rpm));
        }
    }

    /// <summary>Another header whose speed dropped a lot when only our fan was slowed down is reading the same fan.</summary>
    void ConcludeIdentify(string id)
    {
        foreach (var (key, v) in _idWatch.Where(kv => kv.Key.StartsWith(id + ">")).ToList())
        {
            var other = key[(id.Length + 1)..];
            if (v.High > 300 && v.Low < v.High * 0.75) { _sameAs[other] = id; _sameAs.Remove(id); }
            else if (_sameAs.GetValueOrDefault(other) == id) _sameAs.Remove(other);
            _idWatch.Remove(key);
        }
    }

    /// <summary>A motherboard header running at pump speed and tracking the Kraken pump is the pump's speed wire.</summary>
    void DetectPumpTach()
    {
        var pump = AllChannels().FirstOrDefault(c => c.IsPump);
        if (pump == null || !_rpmHistory.TryGetValue(pump.Id, out var ph) || ph.Count < 30) return;
        foreach (var ch in AllChannels().Where(c => !c.IsPump && !c.Id.StartsWith("kraken/")))
        {
            if (!_rpmHistory.TryGetValue(ch.Id, out var h) || h.Count < 30) continue;
            int n = Math.Min(h.Count, ph.Count);
            var ratios = Enumerable.Range(0, n).Where(i => h[^(i + 1)] > 800 && ph[^(i + 1)] > 800)
                .Select(i => h[^(i + 1)] / (double)ph[^(i + 1)]).ToList();
            if (ratios.Count < 25) continue;
            double mean = ratios.Average(), sd = Math.Sqrt(ratios.Average(r => (r - mean) * (r - mean)));
            if (mean is > 0.8 and < 1.25 && sd / mean < 0.05) _sameAs.TryAdd(ch.Id, pump.Id);
        }
    }

    List<ChannelDto> SortByOrder(List<ChannelDto> list)
    {
        if (_cfg.FanOrder.Count == 0) return list;
        int Rank(string id) { int i = _cfg.FanOrder.IndexOf(id); return i < 0 ? int.MaxValue : i; }
        return list.Select((c, i) => (c, i)).OrderBy(x => Rank(x.c.Id)).ThenBy(x => x.i).Select(x => x.c).ToList();
    }

    /// <summary>What kind of fan the calibration found, in plain words.</summary>
    static string? FanType(IFanChannel ch, CalibrationResult? cal)
    {
        if (ch.IsPump) return "Pump";
        if (cal?.MaxRpm is not int max) return null;
        string control = cal.Warning != null ? "3-pin fan (speed not adjustable on this header's mode)" : "speed-controlled fan";
        string size = max switch
        {
            < 1300 => "likely a 140 mm or quiet 120 mm fan",
            < 2200 => "likely a 120 mm fan",
            < 3200 => "likely a high-speed 120 mm or 92 mm fan",
            _ => "a very fast fan (or a pump/speed wire)",
        };
        return $"{char.ToUpper(control[0])}{control[1..]} · {size}";
    }

    public FanManager(AppConfig cfg, HealthTracker health, ILogger<FanManager> log) { _cfg = cfg; _health = health; _log = log; }
    readonly HealthTracker _health;
    readonly Queue<NoticeDto> _notices = new();
    long _noticeId = DateTime.UtcNow.Ticks / 10_000_000, _resumeCount;
    DateTime _lastSmoothTick;
    string? _lastTickError;
    DateTime _lastTickErrorAt;
    readonly Dictionary<string, DateTime> _hotSince = new(), _lastNotified = new();
    readonly Dictionary<string, string> _healthLevel = new();
    DateTime _lastHealthCheck = DateTime.MinValue;
    /// <summary>Goes up each time the PC wakes from sleep (the Kraken screen re-connects when it changes).</summary>
    public long ResumeCount => Interlocked.Read(ref _resumeCount);

    void Notify(string key, string title, string text, TimeSpan quiet)
    {
        if (!_cfg.NotifyEnabled) return;
        if (_lastNotified.TryGetValue(key, out var last) && DateTime.UtcNow - last < quiet) return;
        _lastNotified[key] = DateTime.UtcNow;
        _notices.Enqueue(new NoticeDto(++_noticeId, title, text));
        while (_notices.Count > 10) _notices.Dequeue();
    }
    ScheduleRule? _activeSchedule;
    /// <summary>The schedule in effect right now (null = none, or schedules are off).</summary>
    public ScheduleRule? ActiveSchedule { get { lock (_lock) return _activeSchedule; } }
    public HealthTracker Health => _health;

    // ---------- public API used by the web endpoints ----------

    public AppConfig GetConfig()
    {
        lock (_lock) return JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(_cfg))!;
    }

    public void UpdateSettings(AppConfig s)
    {
        lock (_lock)
        {
            _cfg.PollMs = Math.Clamp(s.PollMs, 500, 5000);
            _cfg.Cpu = Clean(s.Cpu, 30, 95);
            _cfg.Gpu = Clean(s.Gpu, 30, 95);
            _cfg.Liquid = Clean(s.Liquid, 25, 50);
            _cfg.Other = Clean(s.Other, 25, 95);
            foreach (var r in _rt.Values) r.AutoTarget = -1;
            _cfg.RampUpPerSec = Math.Clamp(s.RampUpPerSec, 1, 100);
            _cfg.RampDownPerSec = Math.Clamp(s.RampDownPerSec, 0.5f, 100);
            _cfg.HysteresisC = Math.Clamp(s.HysteresisC, 0, 10);
            _cfg.Smoothness = Math.Clamp(s.Smoothness, 0, 100);
            _cfg.AllowUnknownKraken = s.AllowUnknownKraken;
            _cfg.AutoCheckUpdates = s.AutoCheckUpdates;
            _cfg.MinimizeToTray = s.MinimizeToTray;
            if (s.TraySensorId != null) _cfg.TraySensorId = s.TraySensorId == "" ? null : s.TraySensorId;
            ConfigStore.Save(_cfg);
        }
    }

    /// <summary>
    /// Saves just the settings that changed (each Settings field saves on its own). Accepts e.g.
    /// { "pollMs": 1000 } or { "cpu": { "maxC": 75 } }. Returns false for an unknown key.
    /// </summary>
    public string? PatchSettings(JsonElement patch)
    {
        lock (_lock)
        {
            foreach (var p in patch.EnumerateObject())
            {
                var v = p.Value;
                switch (p.Name.ToLowerInvariant())
                {
                    case "pollms": _cfg.PollMs = Math.Clamp(v.GetInt32(), 500, 5000); break;
                    case "rampuppersec": _cfg.RampUpPerSec = Math.Clamp(v.GetSingle(), 1, 100); break;
                    case "rampdownpersec": _cfg.RampDownPerSec = Math.Clamp(v.GetSingle(), 0.5f, 100); break;
                    case "hysteresisc": _cfg.HysteresisC = Math.Clamp(v.GetSingle(), 0, 10); break;
                    case "smoothness": _cfg.Smoothness = Math.Clamp(v.GetInt32(), 0, 100); break;
                    case "allowunknownkraken": _cfg.AllowUnknownKraken = v.GetBoolean(); break;
                    case "autocheckupdates": _cfg.AutoCheckUpdates = v.GetBoolean(); break;
                    case "minimizetotray": _cfg.MinimizeToTray = v.GetBoolean(); break;
                    case "krakenmode": _cfg.KrakenMode = v.GetString() == "Off" ? "Off" : "Auto"; ApplyKrakenMode(); break;
                    case "gpufancontrol":
                        bool on = v.GetBoolean();
                        if (!on)   // hand GPU fans straight back to the graphics driver
                            foreach (var g in _backends.SelectMany(b => b.Channels).Where(c => c.IsGpu))
                                try { g.ReleaseToSystem(); } catch { }
                        _cfg.GpuFanControl = on;
                        EnsureChannels();
                        break;
                    case "theme": _cfg.Theme = ParseTheme(v); break;
                    case "fanorder":
                        _cfg.FanOrder = v.EnumerateArray().Select(x => x.GetString()).OfType<string>()
                            .Where(x => x.Length <= 200).Distinct().Take(100).ToList();
                        break;
                    case "learningenabled": _cfg.LearningEnabled = v.GetBoolean(); break;
                    case "autobalance": _cfg.AutoBalance = Math.Clamp(v.GetInt32(), 0, 100); break;
                    case "schedulesenabled": _cfg.SchedulesEnabled = v.GetBoolean(); break;
                    case "profile": _cfg.Profile = v.GetString() is "Quiet" or "Balanced" or "Cool" ? v.GetString()! : "Auto"; break;
                    case "profilehotkeys": _cfg.ProfileHotkeys = v.GetBoolean(); break;
                    case "notifyenabled": _cfg.NotifyEnabled = v.GetBoolean(); break;
                    case "setupdone": _cfg.SetupDone = v.GetBoolean(); break;
                    case "headerreadouts":
                        _cfg.HeaderReadouts = v.ValueKind == JsonValueKind.Array
                            ? v.EnumerateArray().Select(x => x.GetString()).OfType<string>().Where(x => x.Length <= 200).Distinct().Take(12).ToList() : null;
                        break;
                    case "mutedalerts":
                        _cfg.MutedAlerts = v.EnumerateArray().Select(x => x.GetString()).OfType<string>().Where(x => x.Length <= 400).Distinct().Take(50).ToList();
                        break;
                    case "notifytemps": _cfg.NotifyTemps = v.GetBoolean(); break;
                    case "notifyfanstops": _cfg.NotifyFanStops = v.GetBoolean(); break;
                    case "notifyhealth": _cfg.NotifyHealth = v.GetBoolean(); break;
                    case "schedules": _cfg.Schedules = Schedules.Parse(v); break;
                    case "healthenabled":
                        _cfg.HealthEnabled = v.GetBoolean();
                        if (!_cfg.HealthEnabled) _health.Save();
                        break;
                    case "traystyle": _cfg.TrayStyle = v.GetString() == "Flag" ? "Flag" : "Clear"; break;
                    case "traysensorid":
                        var t = v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                        _cfg.TraySensorId = string.IsNullOrEmpty(t) ? null : t; break;
                    case "cpu": _cfg.Cpu = MergeSetpoint(_cfg.Cpu, v, 30, 95); break;
                    case "gpu": _cfg.Gpu = MergeSetpoint(_cfg.Gpu, v, 30, 95); break;
                    case "liquid": _cfg.Liquid = MergeSetpoint(_cfg.Liquid, v, 25, 50); break;
                    case "other": _cfg.Other = MergeSetpoint(_cfg.Other, v, 25, 95); break;
                    default: return $"Unknown setting '{p.Name}'.";
                }
            }
            foreach (var r in _rt.Values) r.AutoTarget = -1;
            ConfigStore.Save(_cfg);
            return null;
        }
    }

    static readonly HashSet<string> ThemeColorNames = new() { "bg", "panel", "panel2", "line", "text", "muted", "accent", "onAccent",
        "ok", "warn", "bad", "flagRed", "flagWhite", "flagBlue" };
    static readonly System.Text.RegularExpressions.Regex HexColor = new("^#[0-9a-fA-F]{6}$");

    static readonly string[] BuiltInThemes = { "freedom", "betsy", "gadsden", "gold", "a250", "plain" };
    static readonly string[] Headers = { "stars", "betsy", "gadsden", "gold", "a250", "plain" };

    static string? CleanName(string? n)
    {
        if (n == null) return null;
        var t = new string(n.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return t.Length is >= 1 and <= 30 ? t : null;
    }

    static Dictionary<string, string> CleanColors(JsonElement v)
    {
        var d = new Dictionary<string, string>();
        if (v.ValueKind == JsonValueKind.Object)
            foreach (var c in v.EnumerateObject())
                if (ThemeColorNames.Contains(c.Name) && c.Value.ValueKind == JsonValueKind.String &&
                    c.Value.GetString() is { } hex && HexColor.IsMatch(hex))
                    d[c.Name] = hex;
        return d;
    }

    static ThemeConfig ParseTheme(JsonElement v)
    {
        var t = new ThemeConfig();
        string? preset = null;
        foreach (var p in v.EnumerateObject())
        {
            switch (p.Name.ToLowerInvariant())
            {
                case "preset": preset = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null; break;
                case "header":
                    if (p.Value.GetString() is { } hd && Headers.Contains(hd)) t.Header = hd;
                    break;
                case "custompresets":
                    if (p.Value.ValueKind != JsonValueKind.Array) break;
                    foreach (var e in p.Value.EnumerateArray().Take(20))
                    {
                        if (e.ValueKind != JsonValueKind.Object) continue;
                        string? name = null, header = "stars"; Dictionary<string, string> colors = new();
                        foreach (var f in e.EnumerateObject())
                        {
                            if (f.Name.Equals("name", StringComparison.OrdinalIgnoreCase)) name = CleanName(f.Value.GetString());
                            if (f.Name.Equals("header", StringComparison.OrdinalIgnoreCase) && f.Value.GetString() is { } h && Headers.Contains(h)) header = h;
                            if (f.Name.Equals("colors", StringComparison.OrdinalIgnoreCase)) colors = CleanColors(f.Value);
                        }
                        if (name != null && t.CustomPresets.All(x => x.Name != name))
                            t.CustomPresets.Add(new CustomTheme { Name = name, Header = header, Colors = colors });
                    }
                    break;
            }
        }
        // the chosen theme must be a built-in one or one of the presets just saved
        t.Preset = preset != null && (BuiltInThemes.Contains(preset) ||
                   (preset.StartsWith("custom:") && t.CustomPresets.Any(x => "custom:" + x.Name == preset)))
            ? preset : "freedom";
        return t;
    }

    static Setpoint MergeSetpoint(Setpoint cur, JsonElement v, float lo, float hi)
    {
        var sp = new Setpoint { IdleC = cur.IdleC, MaxC = cur.MaxC };
        foreach (var p in v.EnumerateObject())
        {
            if (p.Name.Equals("idleC", StringComparison.OrdinalIgnoreCase)) sp.IdleC = p.Value.GetSingle();
            if (p.Name.Equals("maxC", StringComparison.OrdinalIgnoreCase)) sp.MaxC = p.Value.GetSingle();
        }
        return Clean(sp, lo, hi);
    }

    /// <summary>
    /// The backup file: full settings, with every fan's temperature source written out explicitly
    /// (even ones on "Default") plus a readable summary of who follows what.
    /// </summary>
    public AppConfig ExportConfig()
    {
        lock (_lock)
        {
            var copy = JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(_cfg))!;
            var sensors = AllSensors().ToList();
            copy.FanSummary = new();
            foreach (var ch in AllChannels())
            {
                if (!copy.Channels.TryGetValue(ch.Id, out var cc)) continue;
                var srcs = Sources(ch, cc, sensors);
                cc.SourceSensorIds = srcs.Count > 0 ? srcs : null;
                cc.SourceSensorId = null;
                var names = srcs.Select(id => sensors.FirstOrDefault(s => s.Id == id) is { } se ? SensorName(se) : id).ToList();
                copy.FanSummary.Add(new FanSummary
                {
                    Fan = Name(ch),
                    Mode = cc.Mode.ToString(),
                    Follows = names.Count > 0 ? string.Join(" + ", names) : "(none)",
                    FollowsSensorId = string.Join(",", srcs),
                });
            }
            return copy;
        }
    }

    static Setpoint Clean(Setpoint? sp, float lo, float hi)
    {
        sp ??= new Setpoint { IdleC = lo, MaxC = hi };
        float idle = Math.Clamp(sp.IdleC, lo, hi - 3);
        float max = Math.Clamp(sp.MaxC, idle + 3, hi);
        return new Setpoint { IdleC = idle, MaxC = max };
    }

    /// <summary>Queue one fan (or all controllable fans when id is null) for calibration.</summary>
    public int StartCalibration(string? id)
    {
        lock (_lock)
        {
            var ids = AllChannels().Where(c => c.Controllable && (id == null || c.Id == id)).Select(c => c.Id).ToList();
            foreach (var x in ids)
                if (_cal?.Id != x && !_calQueue.Contains(x)) _calQueue.Enqueue(x);
            _calMessage = null;
            return ids.Count;
        }
    }

    public void CancelCalibration()
    {
        lock (_lock) { _calQueue.Clear(); _cal = null; _calMessage = "Calibration cancelled."; }
    }

    public string Diagnostics()
    {
        lock (_lock)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"Freedom Fan {typeof(FanManager).Assembly.GetName().Version} on {Environment.OSVersion}");
            sb.AppendLine("NZXT processes: " + string.Join(", ", KrakenBackend.NzxtProcesses()));
            sb.AppendLine(KrakenBackend.HidReport());
            if (_kraken != null) sb.AppendLine($"Kraken: connected={_kraken.Connected} pid={_kraken.ProductId:X4} fw={_kraken.Firmware} error={_kraken.Error}\nKraken probe: {_kraken.LastProbe}");
            foreach (var e in _deviceErrors) sb.AppendLine("Startup error: " + e);
            foreach (var ch in AllChannels()) sb.AppendLine($"Channel {ch.Id} '{ch.DefaultName}' controllable={ch.Controllable} rpm={ch.Rpm} duty={ch.DutyPercent}");
            foreach (var se in AllSensors()) sb.AppendLine($"Sensor {se.Id} '{se.Name}' {se.Kind} {se.ValueC}");
            sb.AppendLine(ErrorLog.Recent());
            return sb.ToString();
        }
    }

    /// <summary>Restore a settings backup: general settings, setpoints, and per-fan names/modes/calibration.</summary>
    public void ImportConfig(AppConfig incoming)
    {
        UpdateSettings(incoming);
        lock (_lock)
        {
            if (incoming.Screen != null) _cfg.Screen = incoming.Screen;
            foreach (var (id, c) in incoming.Channels)
                _cfg.Channels[id] = c;
            _cfg.SchedulesEnabled = incoming.SchedulesEnabled;
            if (incoming.Schedules != null) _cfg.Schedules = Schedules.Parse(JsonSerializer.SerializeToElement(incoming.Schedules));
            _cfg.HealthEnabled = incoming.HealthEnabled;
            _cfg.HeaderReadouts = incoming.HeaderReadouts?.Take(12).ToList();
            _cfg.MutedAlerts = incoming.MutedAlerts?.Take(50).ToList() ?? new();
            // backups from before v4: "Balanced" meant "my normal setting", which is now "Auto"
            _cfg.Profile = incoming.ConfigVersion < 4 && incoming.Profile == "Balanced" ? "Auto"
                : incoming.Profile is "Quiet" or "Balanced" or "Cool" ? incoming.Profile : "Auto";
            _cfg.ProfileHotkeys = incoming.ProfileHotkeys;
            _cfg.NotifyEnabled = incoming.NotifyEnabled; _cfg.NotifyTemps = incoming.NotifyTemps;
            _cfg.NotifyFanStops = incoming.NotifyFanStops; _cfg.NotifyHealth = incoming.NotifyHealth;
            if (incoming.FanOrder is { Count: > 0 }) _cfg.FanOrder = incoming.FanOrder.Take(100).ToList();
            foreach (var (id, n) in incoming.SensorNames ?? new())
                _cfg.SensorNames[id] = n;          // fans not present on this PC are kept but simply unused
            foreach (var r in _rt.Values) { r.AutoTarget = -1; }
            ConfigStore.Save(_cfg);
        }
    }

    public void RenameSensor(string id, string? name)
    {
        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(name)) _cfg.SensorNames.Remove(id);
            else _cfg.SensorNames[id] = name.Trim()[..Math.Min(name.Trim().Length, 40)];
            ConfigStore.Save(_cfg);
        }
    }

    public KrakenBackend? Kraken => _kraken;

    public ScreenConfig GetScreenConfig()
    {
        lock (_lock) return JsonSerializer.Deserialize<ScreenConfig>(JsonSerializer.Serialize(_cfg.Screen))!;
    }

    static string? CleanLabel(string? l)
    {
        l = l?.Trim();
        if (string.IsNullOrEmpty(l)) return null;
        l = new string(l.Where(ch => !char.IsControl(ch)).ToArray());
        return l.Length > 16 ? l[..16] : l;
    }

    public void UpdateScreenConfig(ScreenConfig c)
    {
        lock (_lock)
        {
            _cfg.Screen = new ScreenConfig
            {
                Mode = c.Mode,
                Brightness = Math.Clamp(c.Brightness, 0, 100),
                Rotation = ((c.Rotation / 90) & 3) * 90,
                OverlaySensorId = string.IsNullOrEmpty(c.OverlaySensorId) ? null : c.OverlaySensorId,
                OverlaySensorId2 = string.IsNullOrEmpty(c.OverlaySensorId2) ? null : c.OverlaySensorId2,
                OverlayKind = c.OverlayKind is "None" or "Temp" or "TwoTemps" or "Clock" or "Fans" ? c.OverlayKind : "None",
                Clock24h = c.Clock24h,
                MaxFps = Math.Clamp(c.MaxFps, 1, 30),
                TextScale = Math.Clamp(c.TextScale == 0 ? 100 : c.TextScale, 60, 200),
                ColorReadouts = c.ColorReadouts,
                ShowLabels = c.ShowLabels,
                Label1 = CleanLabel(c.Label1),
                Label2 = CleanLabel(c.Label2),
                OverlayPosition = c.OverlayPosition is "Top" or "Middle" ? c.OverlayPosition : "Bottom",
                OverlayBackground = c.OverlayBackground,
                ImageFit = c.ImageFit is "Fit" or "Stretch" ? c.ImageFit : "Fill",
                ImageZoom = Math.Clamp(c.ImageZoom, 50, 300),
                ImageOffsetX = Math.Clamp(c.ImageOffsetX, -100, 100),
                ImageOffsetY = Math.Clamp(c.ImageOffsetY, -100, 100),
            };
            ConfigStore.Save(_cfg);
        }
    }

    public void SetTraySensor(string? id)
    {
        lock (_lock) { _cfg.TraySensorId = string.IsNullOrEmpty(id) ? null : id; ConfigStore.Save(_cfg); }
    }

    public bool PatchChannel(ChannelPatch p)
    {
        lock (_lock)
        {
            if (!_cfg.Channels.TryGetValue(p.Id, out var c)) return false;
            if (p.Name != null) c.Name = string.IsNullOrWhiteSpace(p.Name) ? null : p.Name.Trim()[..Math.Min(p.Name.Trim().Length, 40)];
            if (p.MinPercent is float mn) c.MinPercent = Math.Clamp(mn, 0, 100);
            if (p.Hidden is bool h) c.Hidden = h;
            // How the fan is driven is shared across linked fans; name, minimum and hidden stay per fan.
            var targets = c.Group == null ? new List<(string Id, ChannelConfig Cfg)> { (p.Id, c) }
                : _cfg.Channels.Where(kv => kv.Value.Group == c.Group).Select(kv => (kv.Key, kv.Value)).ToList();
            foreach (var (tid, t) in targets)
            {
                if (p.Mode is FanMode m) t.Mode = m;
                if (p.ManualPercent is float mp) t.ManualPercent = Math.Clamp(mp, 0, 100);
                if (p.ClearSource) { t.SourceSensorId = null; t.SourceSensorIds = null; }
                else if (p.SourceSensorIds != null)
                {
                    var list = p.SourceSensorIds.Where(x => !string.IsNullOrEmpty(x)).Distinct().ToList();
                    t.SourceSensorIds = list.Count > 0 ? list : null;
                    t.SourceSensorId = null;
                }
                else if (p.SourceSensorId != null) { t.SourceSensorId = p.SourceSensorId; t.SourceSensorIds = null; }
                if (p.ClearCurve) t.Curve = null;
                else if (p.Curve is { Count: >= 2 }) t.Curve = CleanCurve(p.Curve);
                if (_rt.TryGetValue(tid, out var rt)) rt.AutoTarget = -1;
            }
            ConfigStore.Save(_cfg);
            return true;
        }
    }

    public static string AlertKey(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"\d+([.,]\d+)?", "#");
    /// <summary>Safety warnings (something is too hot, the pump stopped) are always shown.</summary>
    static bool IsSafetyAlert(string text) => text.Contains("forced to 100%") || text.StartsWith("Kraken pump reports 0 RPM");

    List<AlertDto> BuildAlerts(List<string> alerts) => alerts.Distinct()
        .Select(a => new AlertDto(AlertKey(a), a, !IsSafetyAlert(a)))
        .Where(a => !a.Muteable || !_cfg.MutedAlerts.Contains(a.Key)).ToList();

    static List<CurvePoint> CleanCurve(List<CurvePoint> pts) => pts.Take(12)
        .Select(x => new CurvePoint { TempC = Math.Clamp(MathF.Round(x.TempC, 1), 0, 110), Percent = Math.Clamp(MathF.Round(x.Percent), 0, 100) })
        .OrderBy(x => x.TempC).ToList();

    /// <summary>Links fans into a group (copying the first fan's settings to the others), or unlinks them (empty name).</summary>
    public string? SetGroup(string? name, List<string> ids)
    {
        lock (_lock)
        {
            var chans = ids.Distinct().Where(_cfg.Channels.ContainsKey).ToList();
            if (string.IsNullOrWhiteSpace(name))
            {
                foreach (var id in chans) _cfg.Channels[id].Group = null;
                ConfigStore.Save(_cfg);
                return null;
            }
            if (chans.Count < 2) return "Pick at least two fans to link.";
            var all = AllChannels().ToDictionary(x => x.Id);
            if (chans.Any(id => all.TryGetValue(id, out var ch) && (ch.IsPump || !ch.Controllable)))
                return "The pump and fans Freedom Fan can't control can't be linked.";
            name = new string(name.Trim().Where(ch => !char.IsControl(ch)).Take(30).ToArray());
            // dissolve groups that would be left with one fan
            var lead = _cfg.Channels[chans[0]];
            foreach (var id in chans)
            {
                var t = _cfg.Channels[id];
                t.Group = name;
                if (id == chans[0]) continue;
                t.Mode = lead.Mode; t.ManualPercent = lead.ManualPercent;
                t.SourceSensorId = lead.SourceSensorId; t.SourceSensorIds = lead.SourceSensorIds?.ToList();
                t.Curve = lead.Curve?.Select(x => new CurvePoint { TempC = x.TempC, Percent = x.Percent }).ToList();
            }
            foreach (var g in _cfg.Channels.Values.Where(x => x.Group != null).GroupBy(x => x.Group).Where(g => g.Count() < 2).ToList())
                foreach (var x in g) x.Group = null;
            ConfigStore.Save(_cfg);
            return null;
        }
    }

    public void SetAllModes(FanMode mode)
    {
        lock (_lock)
        {
            foreach (var c in _cfg.Channels.Values) c.Mode = mode;
            ConfigStore.Save(_cfg);
        }
    }

    // ---------- loop ----------

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Yield();
        lock (_lock) OpenBackends();

        try
        {
            var lastTick = DateTime.UtcNow;
            while (!ct.IsCancellationRequested)
            {
                // Waking from sleep: the fan chip and the Kraken can come back reset, so take control again.
                var gap = DateTime.UtcNow - lastTick;
                if (gap > TimeSpan.FromMilliseconds(Math.Max(20_000, _cfg.PollMs * 10)))
                    try { lock (_lock) Resume(gap); } catch (Exception ex) { _log.LogError(ex, "Re-connecting after sleep failed"); }
                lastTick = DateTime.UtcNow;
                var tickStart = DateTime.UtcNow;
                try { lock (_lock) Tick(); }
                catch (Exception ex)
                {
                    _log.LogError(ex, "Tick failed");
                    // a repeating failure is logged once every 5 minutes, not every second
                    var what = ex.GetType().Name + ex.Message;
                    if (what != _lastTickError || DateTime.UtcNow - _lastTickErrorAt > TimeSpan.FromMinutes(5))
                    { ErrorLog.Crash("the control loop", ex); _lastTickError = what; _lastTickErrorAt = DateTime.UtcNow; }
                }
                var took = DateTime.UtcNow - tickStart;
                if (took > TimeSpan.FromSeconds(5))
                    ErrorLog.Add($"Control loop was slow: one pass took {took.TotalSeconds:0.0} s (a device may have stopped answering).");
                try { await Task.Delay(_cfg.PollMs, ct); } catch (OperationCanceledException) { }
            }
        }
        finally
        {
            lock (_lock)
            {
                _log.LogInformation("Stopping: handing all fans back to system control.");
                _learn.Save();
                if (_cfg.HealthEnabled) _health.Save();
                foreach (var b in _backends) { try { b.Dispose(); } catch (Exception ex) { _log.LogError(ex, "Release failed"); } }
            }
        }
    }

    /// <summary>After sleep (or a long stall): re-open every device and re-apply fan control from scratch.</summary>
    void Resume(TimeSpan gap)
    {
        _log.LogInformation("Resumed after {Gap}: re-connecting devices.", gap);
        ErrorLog.Add($"Wake from sleep: re-connected all devices after a {gap.TotalMinutes:0} min gap.");
        foreach (var b in _backends) { try { b.Dispose(); } catch { } }
        _backends.Clear();
        _mb = null; _kraken = null;
        _deviceErrors.Clear();
        foreach (var rt in _rt.Values) { rt.Output = -1; rt.AutoTarget = -1; rt.ZeroRpmSince = null; }
        _identify.Clear();
        OpenBackends();
        Interlocked.Increment(ref _resumeCount);
    }

    void OpenBackends()
    {
        try
        {
            var mb = new MotherboardBackend();
            mb.Open();
            _backends.Add(mb);
            _mb = mb;
        }
        catch (Exception ex)
        {
            _deviceErrors.Add("Motherboard: " + ex.Message);
            _log.LogError(ex, "Motherboard backend failed");
        }

        if (_cfg.KrakenMode != "Off") StartKraken();
        EnsureChannels();
    }

    void StartKraken()
    {
        try
        {
            _kraken = new KrakenBackend(() => _cfg, _log);
            _kraken.Open();
            _backends.Add(_kraken);
        }
        catch (Exception ex)
        {
            _deviceErrors.Add("Kraken: " + ex.Message);
            _log.LogError(ex, "Kraken backend failed");
        }
    }

    /// <summary>Turns Kraken support on ("Auto") or off ("Off", for PCs without one) without a restart.</summary>
    void ApplyKrakenMode()
    {
        if (_cfg.KrakenMode == "Off" && _kraken != null)
        {
            try { _kraken.Dispose(); } catch { }
            _backends.Remove(_kraken);
            _kraken = null;
        }
        else if (_cfg.KrakenMode != "Off" && _kraken == null)
        {
            StartKraken();
            EnsureChannels();
        }
    }

    public object LearningInfo()
    {
        lock (_lock)
        {
            return AllChannels().Select(ch => new
            {
                id = ch.Id,
                name = Name(ch),
                progress = _learn.Progress(PrimaryKey(ch)),
                effectPer10 = _learn.Effect(PrimaryKey(ch)) is double e ? Math.Round(e * 10, 1) : (double?)null,
                follows = string.Join(" + ", Sources(ch, _cfg.Channels[ch.Id], AllSensors().ToList())
                    .Select(id => AllSensors().FirstOrDefault(x => x.Id == id) is { } se ? SensorName(se) : id)),
            }).ToList();
        }
    }

    public void ResetLearning(string? channelId)
    {
        lock (_lock)
        {
            _learn.Reset(string.IsNullOrEmpty(channelId) ? null : channelId);
            foreach (var r in _rt.Values) r.Integrals.Clear();
        }
    }

    /// <summary>Adds config + runtime state for any channel that appeared (e.g. Kraken connected late).</summary>
    void EnsureChannels()
    {
        bool added = false;
        foreach (var ch in AllChannels())
        {
            if (!_cfg.Channels.ContainsKey(ch.Id))
            {
                _cfg.Channels[ch.Id] = new ChannelConfig { MinPercent = ch.IsPump ? 50 : 20 };
                added = true;
            }
            if (!_rt.ContainsKey(ch.Id)) _rt[ch.Id] = new Runtime();
        }
        if (added) ConfigStore.Save(_cfg);
    }

    // GPU fans only exist for Freedom Fan when "Control GPU fans" is on.
    IEnumerable<IFanChannel> AllChannels() => _backends.SelectMany(b => b.Channels).Where(c => !c.IsGpu || _cfg.GpuFanControl);
    IEnumerable<ITempSensor> AllSensors() => _backends.SelectMany(b => b.Sensors);

    void Tick()
    {
        var now = DateTime.UtcNow;
        float dt = (float)Math.Clamp((now - _lastTick).TotalSeconds, 0.1, 5);
        _lastTick = now;

        // Retry a missing Kraken every 10 s if we've seen one before, otherwise just once a minute.
        if (_kraken is { Connected: false } &&
            now - _lastKrakenRetry > TimeSpan.FromSeconds(_kraken.ProductId == null ? 60 : 10))
        {
            _lastKrakenRetry = now;
            try { _kraken.TryConnect(); } catch (Exception ex) { _log.LogWarning(ex, "Kraken retry failed"); }
        }
        EnsureChannels();

        foreach (var b in _backends)
        {
            try { b.Update(); } catch (Exception ex) { _log.LogWarning(ex, "{B} update failed", b.Name); }
        }

        if (now - _lastCamCheck > TimeSpan.FromSeconds(10))
        {
            _lastCamCheck = now;
            _camRunning = KrakenBackend.NzxtProcesses().Count > 0;
        }

        var sensors = AllSensors().ToList();
        var values = sensors.ToDictionary(s => s.Id, s => s.ValueC);
        var alerts = new List<string>();
        int level = Learner.Level(_mb?.CpuLoad);   // the real load right now (for learning)
        float sdt = _lastSmoothTick == default ? 0 : (float)Math.Clamp((now - _lastSmoothTick).TotalSeconds, 0, 10);
        _lastSmoothTick = now;
        int controlLevel = StableLevel(_mb?.CpuLoad, sdt, now);
        // Auto follows smoothed temperatures, so a few seconds' spike (common on Ryzen CPUs) doesn't
        // move the fans. Close to Max it uses the real value, so heat is never answered late.
        var autoTemps = new Dictionary<string, float>();
        foreach (var se in sensors)
        {
            if (se.ValueC is not float raw) { _smoothTemp.Remove(se.Id); continue; }
            float sm = Ease(_smoothTemp.TryGetValue(se.Id, out var pv) ? pv : null, raw, sdt, TempTauSec, TempTauSec * 1.5f);
            _smoothTemp[se.Id] = sm;
            autoTemps[se.Id] = raw >= SetpointFor(se.Kind).MaxC - 3 ? Math.Max(raw, sm) : sm;
        }
        foreach (var se in sensors)
            if (se.Kind is SensorKind.Cpu or SensorKind.Liquid && se.ValueC is float tv) _learn.ObserveAverage(se.Id, tv, level);
        _learn.SaveIfDue(now);

        // --- safety checks ---
        bool critical = false;
        foreach (var s in sensors)
        {
            if (s.ValueC is not float v) continue;
            if (s.Kind == SensorKind.Other) continue;
            if (s.Kind == SensorKind.Gpu && !_cfg.GpuFanControl) continue;   // GPU cooling is the graphics driver's job
            float limit = SetpointFor(s.Kind).MaxC + _cfg.EmergencyMarginC;
            if (v >= limit) { critical = true; alerts.Add($"{SensorName(s)} at {v:0.0} °C, {_cfg.EmergencyMarginC:0} °C over its Max setpoint: all fans forced to 100%."); }
        }

        bool pumpStalled = false;
        foreach (var ch in AllChannels())
        {
            var rt = _rt[ch.Id];
            _cfg.Channels.TryGetValue(ch.Id, out var scc);
            float duty = ch.DutyPercent ?? 0;
            bool busy = _cal?.Id == ch.Id || _calQueue.Contains(ch.Id) || _identify.ContainsKey(ch.Id);

            // Learn zero-RPM fans: if it sat at 0 RPM at some speed and later spun up by itself when asked
            // for more, resting at that speed is normal for this fan, not a fault.
            if (ch.Rpm > 0)
            {
                if (rt.RestDuty is float rd && rt.EverSpun && !ch.IsPump && !busy && scc != null && rd <= 60 && rd > (scc.RestsBelowPercent ?? 0))
                {
                    scc.RestsBelowPercent = MathF.Ceiling(rd);
                    ConfigStore.Save(_cfg);
                }
                rt.RestDuty = null;
                rt.EverSpun = true;
            }
            else if (ch.Rpm == 0 && rt.EverSpun && !busy) rt.RestDuty = Math.Max(rt.RestDuty ?? 0, duty);

            // Only a fan asked to run fast that still reports 0 RPM is a problem. "Fast" is above where this
            // fan normally rests (learned, or from calibration), and never below 50%.
            float high = ch.IsPump ? 0 : Math.Clamp(Math.Max(50, Math.Max((scc?.RestsBelowPercent ?? 0) + 20,
                (scc?.Calibration?.StartsAtPercent ?? 0) + 20)), 50, 90);
            bool shouldSpin = ch.IsPump || duty >= high;
            if (ch.Rpm == 0 && shouldSpin && !busy) rt.ZeroRpmSince ??= now; else { rt.ZeroRpmSince = null; rt.StopLogged = false; }
            if (rt.ZeroRpmSince is DateTime since)
            {
                var secs = (now - since).TotalSeconds;
                if (ch.IsPump && secs >= 3) { pumpStalled = true; alerts.Add("Kraken pump reports 0 RPM: all fans forced to 100%. Check the pump's power cable."); }
                double limit = ch.IsPump ? 5 : 8;   // give a fan time to spin up from a standstill
                if (secs >= limit && rt.EverSpun && !rt.StopLogged)
                {
                    rt.StopLogged = true;
                    if (_cfg.HealthEnabled) _health.Stopped(ch.Id, DateTime.Now);
                    if (_cfg.NotifyFanStops && !IsHidden(ch))
                        Notify("stop:" + ch.Id, $"{Name(ch)} stopped", ch.IsPump ? "The Kraken pump reports 0 RPM. All fans are at 100%. Check the pump's power cable."
                            : $"It reports 0 RPM while set to {duty:0}%. Check that it's plugged in and nothing is blocking it.", TimeSpan.FromMinutes(30));
                }
                if (!ch.IsPump && secs >= limit && rt.EverSpun && !IsHidden(ch))
                    alerts.Add($"{Name(ch)} reports 0 RPM while set to {duty:0}% (it should be spinning by now). Check that it's plugged in and nothing is blocking it.");
            }
        }

        if (_camRunning && _kraken != null)
            alerts.Add("NZXT software is running (" + string.Join(", ", KrakenBackend.NzxtProcesses()) +
                       "). Quit it from the tray or Task Manager so it doesn't fight Freedom Fan over the Kraken.");

        bool safety = critical || pumpStalled;
        _activeSchedule = Schedules.Active(_cfg, DateTime.Now);
        if (ConfigStore.LoadProblem is string lp) alerts.Add(lp);
        ErrorLog.Heartbeat();
        if (ErrorLog.PreviousRunProblem is string pr && DateTime.Now - ErrorLog.StartedAt < TimeSpan.FromMinutes(10)) alerts.Add(pr);
        if (_cfg.NotifyEnabled && _cfg.NotifyTemps)
            foreach (var sn in sensors.Where(x => x.Kind is SensorKind.Cpu or SensorKind.Liquid || (x.Kind == SensorKind.Gpu && _cfg.GpuFanControl)))
            {
                var sp = SetpointFor(sn.Kind);
                if (sn.ValueC is float v && v > sp.MaxC)
                {
                    _hotSince.TryAdd(sn.Id, now);
                    if ((now - _hotSince[sn.Id]).TotalSeconds >= 30)
                        Notify("hot:" + sn.Id, $"{SensorName(sn)} is running hot",
                            $"{v:0} °C, above its Max of {sp.MaxC:0} °C for 30 seconds. Fans are speeding up to bring it down.", TimeSpan.FromMinutes(15));
                }
                else _hotSince.Remove(sn.Id);
            }
        if (_cfg.NotifyEnabled && _cfg.NotifyHealth && _cfg.HealthEnabled && DateTime.UtcNow - _lastHealthCheck > TimeSpan.FromHours(1))
        {
            _lastHealthCheck = DateTime.UtcNow;
            foreach (var ch in AllChannels().Where(c => !IsHidden(c)))
            {
                var rep = _health.Report(ch.Id, ch.IsPump);
                var before = _healthLevel.GetValueOrDefault(ch.Id);
                _healthLevel[ch.Id] = rep.Acknowledged ? "ack" : rep.Level;
                if (rep.Level == "bad" && !rep.Acknowledged && before != "bad" && before != null)
                    Notify("health:" + ch.Id, $"{Name(ch)} needs attention", rep.Status, TimeSpan.FromDays(1));
            }
        }
        int? speedCap = _activeSchedule?.MaxSpeed;
        var nowLocal = DateTime.Now;
        if (_cfg.HealthEnabled)
        {
            foreach (var ch in AllChannels()) _health.Observe(ch.Id, ch.DutyPercent, ch.Rpm, nowLocal);
            _health.EndTick();
        }
        foreach (var ch in AllChannels())
        {
            if (!_rpmHistory.TryGetValue(ch.Id, out var rpmHist)) _rpmHistory[ch.Id] = rpmHist = new();
            rpmHist.Add(ch.Rpm ?? 0);
            if (rpmHist.Count > 120) rpmHist.RemoveAt(0);
        }
        if (safety && (_cal != null || _calQueue.Count > 0))
        {
            _calQueue.Clear(); _cal = null;
            _calMessage = "Calibration stopped by a safety override. Run it again once temps are normal.";
        }
        if (_cal == null && _calQueue.Count > 0)
        {
            var next = _calQueue.Dequeue();
            if (AllChannels().Any(c => c.Id == next && c.Controllable))
                _cal = new CalJob { Id = next, StepStart = now };
        }
        if (_calMessage != null) alerts.Add(_calMessage);

        // --- per-channel control ---
        var chDtos = new List<ChannelDto>();
        foreach (var ch in AllChannels())
        {
            var cc = _cfg.Channels[ch.Id];
            var rt = _rt[ch.Id];
            float min = cc.MinPercent ?? (ch.IsPump ? 50 : 20);
            if (ch.IsPump) min = Math.Max(min, 30);
            var srcs = Sources(ch, cc, sensors);
            string? src = srcs.FirstOrDefault();
            string? overrideReason = null;
            string? calStatus = _cal?.Id == ch.Id ? CalStep(ch, cc, now)
                              : _calQueue.Contains(ch.Id) ? "Waiting to calibrate…" : null;

            // Identify: 100% for 3 s, low for 2 s, 100% for 3 s, then back to normal.
            if (calStatus == null && _identify.TryGetValue(ch.Id, out var idStart))
            {
                double idT = (now - idStart).TotalSeconds;
                if (safety || idT >= 8.5) { _identify.Remove(ch.Id); rt.Output = -1; }
                else
                {
                    try { ch.SetDuty(idT < 3 || idT >= 5 ? 100 : Math.Max(min, 20)); } catch { }
                    calStatus = idT < 3 ? "Identifying: this fan is speeding up to full…"
                              : idT < 5 ? "Identifying: now slowing down…"
                              : "Identifying: and back up to full…";
                }
            }

            if (calStatus != null)
            {
                // Calibration owns this fan right now (CalStep already set its duty).
                rt.AutoTarget = -1;
            }
            else if (!ch.Controllable || cc.Mode == FanMode.System)
            {
                if (ch.Controllable) ch.ReleaseToSystem();
                rt.Output = -1; rt.AutoTarget = -1;
            }
            else
            {
                float target;
                if (safety) { target = 100; overrideReason = critical ? "Over max temperature" : "Pump stopped"; }
                else if (cc.Mode == FanMode.Manual) target = Math.Max(cc.ManualPercent, min);
                else
                {
                    var live = srcs.Where(id => values.TryGetValue(id, out var v) && v is float).ToList();
                    if (live.Count == 0)
                    {
                        target = 100; overrideReason = "Source sensor not reporting";
                        if (!IsHidden(ch)) alerts.Add($"{Name(ch)}: its temperature source stopped reporting, running at 100%.");
                    }
                    else
                    {
                        if (live.Count < srcs.Count && !IsHidden(ch))
                            alerts.Add($"{Name(ch)}: one of its temperature sources stopped reporting; following the others.");
                        target = AutoTarget(ch.Id, cc, rt, live.Select(id => (id, autoTemps.TryGetValue(id, out var at) ? at : values[id]!.Value, KindOf(id, sensors))).ToList(), min, controlLevel, dt);
                        if (speedCap is int cap && !ch.IsPump) target = Math.Min(target, Math.Max(cap, min));
                    }
                }

                if (!float.IsFinite(target) || target < 0) { target = 100; overrideReason = "Calculation problem"; rt.AutoTarget = -1; }
                float current = rt.Output >= 0 ? rt.Output : (ch.DutyPercent ?? target);
                float output = (overrideReason != null || cc.Mode == FanMode.Manual)
                    ? target
                    : target > current ? Math.Min(target, current + _cfg.RampUpPerSec * dt)
                                       : Math.Max(target, current - _cfg.RampDownPerSec * dt);

                try { ch.SetDuty(output); rt.Output = output; }
                catch (Exception ex) { if (!IsHidden(ch)) alerts.Add($"{Name(ch)}: couldn't set speed ({ex.Message})."); }
            }

            // Learn from every fan we know the speed of (Auto, Manual or System), but not mid-calibration.
            if (calStatus == null && overrideReason == null && ch.DutyPercent is float ld)
                foreach (var sid in srcs)
                    if (values.TryGetValue(sid, out var lv) && lv is float ltemp)
                        _learn.Observe(Learner.Key(ch.Id, sid), sid, ltemp, ld, level, now, dt);

            chDtos.Add(new ChannelDto(
                ch.Id, Name(ch), (ch.Controllable ? cc.Mode : FanMode.System).ToString(), ch.Controllable, ch.IsPump, ch.IsGpu, cc.Hidden,
                ch.DutyPercent, ch.Rpm, cc.ManualPercent,
                cc.SourceSensorIds ?? (cc.SourceSensorId != null ? new List<string> { cc.SourceSensorId } : new List<string>()),
                src, srcs, min, overrideReason,
                cc.Calibration, calStatus,
                src == null ? 0 : _learn.Progress(Learner.Key(ch.Id, src)),
                src != null && _learn.Effect(Learner.Key(ch.Id, src)) is double ef ? Math.Round(ef * 10, 1) : null,
                cc.Mode == FanMode.Auto && rt.LearnActive,
                _sameAs.TryGetValue(ch.Id, out var dup) && AllChannels().FirstOrDefault(x => x.Id == dup) is { } dupCh ? Name(dupCh) : null,
                FanType(ch, cc.Calibration),
                cc.Group, cc.Curve, cc.RestsBelowPercent));
        }

        // --- snapshot + history ---
        var devices = new List<DeviceDto>();
        foreach (var e in _deviceErrors) devices.Add(new DeviceDto("Startup", null, e));
        if (_cfg.GpuFanControl && _mb != null)
        {
            int gpuFans = AllChannels().Count(c => c.IsGpu);
            devices.Add(new DeviceDto(_mb.GpuName ?? "Graphics card",
                gpuFans > 0 ? $"GPU fan control on: {gpuFans} fan control{(gpuFans == 1 ? "" : "s")} found."
                            : "GPU fan control is on, but this card doesn't let Windows apps set its fan speed.",
                gpuFans > 0 ? null : (_mb.GpuName?.Contains("AMD", StringComparison.OrdinalIgnoreCase) == true || _mb.GpuName?.Contains("Radeon", StringComparison.OrdinalIgnoreCase) == true
                    ? "Many AMD Radeon cards (especially RX 7000) keep fan control in the card's firmware; use AMD Software's Fan Tuning instead."
                    : null)));
        }
        if (_kraken != null)
            devices.Add(_kraken.ProductId == null
                ? new DeviceDto("NZXT Kraken", "Not detected. That's fine if this PC doesn't have one: turn Kraken support off in Settings.", null)
                : new DeviceDto(_kraken.Name,
                    $"USB 0x{_kraken.ProductId:X4}, firmware {_kraken.Firmware ?? "?"}" + (_kraken.Verified ? "" : " (unverified model)"),
                    _kraken.Error));

        long t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var hist = new Dictionary<string, float?>();
        foreach (var s in sensors.Where(s => s.Kind != SensorKind.Other)) hist[s.Id] = s.ValueC;
        foreach (var c in chDtos) { hist["duty:" + c.Id] = c.Duty; hist["rpm:" + c.Id] = c.Rpm; }
        History.Add(t, hist);

        State = new StateDto(t,
            sensors.Select(s => new SensorDto(s.Id, SensorName(s), s.Name, s.Kind.ToString(), s.ValueC)).ToList(),
            SortByOrder(chDtos), BuildAlerts(alerts), devices, safety, _cal != null || _calQueue.Count > 0,
            _mb?.CpuLoad, Learner.LevelNames[level],
            sensors.Where(x => x.Kind is SensorKind.Cpu or SensorKind.Liquid)
                   .Select(x => new UsualDto(x.Id, SensorName(x), Enumerable.Range(0, Learner.Levels).Select(l => _learn.Average(x.Id, l) is double a ? Math.Round(a, 1) : (double?)null).ToArray()))
                   .ToList(),
            _cfg.LearningEnabled,
            _activeSchedule is { } sch ? $"{sch.Name} ({(sch.Profile == "Custom" ? "custom" : sch.Profile.ToLowerInvariant())}{(sch.MaxSpeed is int mx ? $", max {mx}%" : "")})" : null,
            _cfg.HealthEnabled, _cfg.Profile, _notices.ToList(), _resumeCount, _cfg.HeaderReadouts?.ToList(),
            _cfg.MutedAlerts.Count);
    }

    /// <summary>The sensors a fan follows: its chosen list, its single chosen sensor, or the default.</summary>
    static List<string> Sources(IFanChannel ch, ChannelConfig cc, List<ITempSensor> sensors)
    {
        if (cc.SourceSensorIds is { Count: > 0 } list) return list.ToList();
        if (cc.SourceSensorId != null) return new() { cc.SourceSensorId };
        return DefaultSource(ch, sensors) is { } d ? new() { d } : new();
    }

    string PrimaryKey(IFanChannel ch) =>
        Learner.Key(ch.Id, Sources(ch, _cfg.Channels[ch.Id], AllSensors().ToList()).FirstOrDefault() ?? "");

    string SensorName(ITempSensor s) => _cfg.SensorNames.TryGetValue(s.Id, out var n) ? n : s.Name;

    /// <summary>Hidden fans don't raise alerts (the pump's safety alert always shows).</summary>
    bool IsHidden(IFanChannel ch) => !ch.IsPump && _cfg.Channels.TryGetValue(ch.Id, out var c) && c.Hidden;
    string Name(IFanChannel ch) => _cfg.Channels.TryGetValue(ch.Id, out var c) && c.Name != null ? c.Name : ch.DefaultName;

    /// <summary>Radiator/case fans follow liquid temp when there is one; the pump follows the CPU.</summary>
    static string? DefaultSource(IFanChannel ch, List<ITempSensor> sensors)
    {
        var cpu = sensors.FirstOrDefault(s => s.Kind == SensorKind.Cpu)?.Id;
        var liquid = sensors.FirstOrDefault(s => s.Kind == SensorKind.Liquid && s.ValueC != null)?.Id;
        if (ch.IsGpu) return sensors.FirstOrDefault(s => s.Kind == SensorKind.Gpu)?.Id ?? cpu;
        return ch.IsPump ? cpu ?? liquid : liquid ?? cpu;
    }

    static SensorKind KindOf(string id, List<ITempSensor> sensors) =>
        sensors.FirstOrDefault(s => s.Id == id)?.Kind ?? SensorKind.Other;

    /// <summary>Idle and Max setpoints for a sensor kind ("Cpu", "Gpu", "Liquid", other), for the Kraken screen colours.</summary>
    public (float Idle, float Max) SetpointOf(string kind)
    {
        var sp = SetpointFor(Enum.TryParse<SensorKind>(kind, out var k) ? k : SensorKind.Other);
        return (sp.IdleC, sp.MaxC);
    }

    Setpoint SetpointFor(SensorKind k) => k switch
    {
        SensorKind.Cpu => _cfg.Cpu,
        SensorKind.Gpu => _cfg.Gpu,
        SensorKind.Liquid => _cfg.Liquid,
        _ => _cfg.Other,
    };

    /// <summary>
    /// Auto: minimum speed at/below the Idle setpoint, rising to 100% at the Max setpoint.
    /// The rise is eased (gentle just above idle, steeper near max) so fans stay quiet for small bumps.
    /// Raises immediately; only lowers once the temp has fallen HysteresisC below where it last raised.
    /// (The learning controller will later aim for these same setpoints.)
    /// </summary>
    /// <summary>
    /// Auto for one fan: each sensor it follows asks for a speed (learned, or from that sensor's own
    /// setpoint curve) and the fan runs at the highest request, so it serves whichever is hottest.
    /// </summary>
    float AutoTarget(string id, ChannelConfig cc, Runtime rt, List<(string Id, float Temp, SensorKind Kind)> sources,
                     float min, int level, float dt)
    {
        float want = -1;
        string? winner = null;
        float winnerTemp = 0;
        bool winnerLearned = false;
        foreach (var (sid, temp, kind) in sources)
        {
            float d = Demand(id, cc, rt, sid, temp, kind, min, level, dt, out bool learned);
            if (d > want) { want = d; winner = sid; winnerTemp = temp; winnerLearned = learned; }
        }
        rt.LearnActive = winnerLearned;
        var now = DateTime.UtcNow;

        // Everything this fan follows is at or below its Idle setpoint: go to the minimum, no matter what the
        // smoothing rules say (they're for riding out a load, not for keeping fans up once the PC has cooled).
        // A custom curve decides for itself, so this only applies to the setpoint curve and learned Auto.
        if (cc.Curve == null && sources.Count > 0 && sources.All(x => x.Temp <= SetpointFor(x.Kind).IdleC))
        {
            rt.AutoTarget = min; rt.RaisedAtTemp = winnerTemp; rt.RaisedBy = winner;
            return min;
        }

        if (rt.AutoTarget < 0) { rt.AutoTarget = want; rt.RaisedAtTemp = winnerTemp; rt.RaisedBy = winner; rt.LastRaise = now; return want; }

        // Up: only for a real change (bigger than the deadband), then hold it for a while.
        if (want > rt.AutoTarget + DeadbandPct || (want > rt.AutoTarget && want >= 99))
        {
            rt.AutoTarget = want; rt.RaisedAtTemp = winnerTemp; rt.RaisedBy = winner; rt.LastRaise = now;
            return want;
        }
        // Down: not for a small dip, not during the hold after a raise, and (for the setpoint curve) only once
        // the temperature that raised it has really fallen. Settling the last few percent onto the minimum counts
        // as a real change, so a fan can't get stuck just above it.
        bool bigDrop = want < rt.AutoTarget - DeadbandPct || (want <= min + 0.5f && rt.AutoTarget > want + 0.5f);
        bool held = (now - rt.LastRaise).TotalSeconds < HoldSec;
        bool cooled = winnerLearned || winner != rt.RaisedBy || winnerTemp <= rt.RaisedAtTemp - _cfg.HysteresisC;
        if (bigDrop && !held && cooled)
        {
            rt.AutoTarget = want; rt.RaisedAtTemp = winnerTemp; rt.RaisedBy = winner;
        }
        return rt.AutoTarget;
    }

    /// <summary>The speed one sensor asks for.</summary>
    float Demand(string id, ChannelConfig cc, Runtime rt, string sid, float temp, SensorKind kind, float min, int level, float dt, out bool learned)
    {
        var sp = SetpointFor(kind);
        float curve;
        if (cc.Curve is { Count: >= 2 }) curve = Math.Max(min, Interp(cc.Curve, temp));
        else
        {
            float x = Math.Clamp((temp - sp.IdleC) / Math.Max(1, sp.MaxC - sp.IdleC), 0, 1);
            curve = min + (100 - min) * (0.4f * x + 0.6f * x * x);
        }

        learned = false;
        var key = Learner.Key(id, sid);
        if (_cfg.LearningEnabled && cc.Curve == null && _learn.Ready(key, sid, level) &&
            _learn.DutyFor(key, level, Target(sp), min) is float model)
        {
            // Learned: the quietest speed the model says holds the target, plus a small correction (PI)
            // for whatever the model gets wrong. A change of load level changes "model" at once, so fans
            // react to a game starting before the temperature has climbed.
            float target = Target(sp);
            float error = temp - target;
            float integral = Math.Clamp(rt.Integrals.GetValueOrDefault(sid) + 0.05f * error * dt, -25, 25);
            float gain = 3f * (1 - 0.5f * Calm);   // calmer = gentler reaction to being off target
            float want = Math.Clamp(model + gain * error + integral, min, 100);
            if (!float.IsFinite(want)) { rt.Integrals.Remove(sid); return curve; }   // never steer by a broken number
            if (temp <= sp.IdleC - 1) { want = min; integral = Math.Min(integral, 0); }
            if (temp >= sp.MaxC - 3) want = Math.Max(want, curve);   // near Max the setpoint curve always wins
            rt.Integrals[sid] = integral;
            learned = true;
            return want;
        }
        rt.Integrals.Remove(sid);
        return curve;
    }

    /// <summary>The temperature learning Auto aims for, between Idle and Max depending on the Quiet ↔ Cool balance.</summary>
    int EffectiveBalance => _cfg.Profile switch
    {
        "Quiet" => 10,
        "Balanced" => 50,
        "Cool" => 90,
        _ => _activeSchedule is { } r ? Schedules.BalanceOf(r, _cfg.AutoBalance) : _cfg.AutoBalance,
    };
    float Target(Setpoint sp) => sp.MaxC - (sp.MaxC - sp.IdleC) * (0.2f + 0.8f * EffectiveBalance / 100f);

    /// <summary>Advances the calibration state machine for the fan being calibrated. Returns a status line.</summary>
    string CalStep(IFanChannel ch, ChannelConfig cc, DateTime now)
    {
        var job = _cal!;
        float floor = ch.IsPump ? Math.Max(cc.MinPercent ?? 50, 30) : 0;
        ch.SetDuty(job.Duty);

        int rpm = ch.Rpm ?? 0;
        job.Samples.Add((now, rpm));
        job.Samples.RemoveAll(x => (now - x.T).TotalSeconds > 4);
        double elapsed = (now - job.StepStart).TotalSeconds;

        // Settled = RPM stable over the last ~1.5 s (within 3% or 30 RPM), after a minimum wait.
        var old = job.Samples.FirstOrDefault(x => (now - x.T).TotalSeconds >= 1.5);
        bool stable = old != default && Math.Abs(rpm - old.Rpm) <= Math.Max(30, old.Rpm * 0.03);
        double limit = job.Phase switch
        {
            CalPhase.Max => MaxSettleTopSec,
            CalPhase.Restart => SpinUpSec,
            CalPhase.Stopped => 15,
            _ => MaxSettleSec,
        };
        bool settled = job.Phase == CalPhase.Stopped
            ? false
            : elapsed >= MinSettleSec && (stable || elapsed >= limit);
        if (job.Phase == CalPhase.Restart) settled = rpm > 0 || elapsed >= SpinUpSec;

        string Status(string step, int pct) => $"Calibrating ({pct}%): {step} · {job.Duty:0}% → {(ch.Rpm?.ToString() ?? "–")} RPM";

        switch (job.Phase)
        {
            case CalPhase.Max:
                if (!settled) return Status("measuring top speed", 5);
                if (rpm == 0) return FinishCal(ch, cc, "no RPM signal at 100%, so it can't be calibrated (no speed wire, or nothing plugged in).");
                job.Result.MaxRpm = rpm;
                job.Result.Points.Add(new RpmPoint { Percent = 100, Rpm = rpm });
                Next(job, CalPhase.Curve, 90, now);
                return Status("measuring the speed curve", 10);

            case CalPhase.Curve:
                if (!settled) return Status("measuring the speed curve", 10 + (int)((100 - job.Duty) * 0.5));
                job.Result.Points.Add(new RpmPoint { Percent = job.Duty, Rpm = rpm });
                if (rpm == 0 && !ch.IsPump)
                {
                    // stopped somewhere between here and the last speed it was turning at: get it turning
                    // again, then narrow it down from above
                    Next(job, CalPhase.Prime, Math.Min(100, job.LastRunning + 10), now);
                    return Status("finding exactly where it stops", 65);
                }
                job.LastRunning = job.Duty;
                if (job.Duty <= floor)
                {
                    job.Result.MinRpm = rpm;
                    return FinishCal(ch, cc, null);
                }
                Next(job, CalPhase.Curve, Math.Max(floor, job.Duty - 10), now);
                return Status("measuring the speed curve", 10 + (int)((100 - job.Duty) * 0.5));

            case CalPhase.Prime:
                if (!(rpm > 0 && settled) && elapsed < MaxSettleSec) return Status("finding exactly where it stops", 67);
                Next(job, CalPhase.Fine, Math.Max(0, job.LastRunning - 2), now);
                return Status("finding exactly where it stops", 70);

            case CalPhase.Fine:
                if (!settled) return Status("finding exactly where it stops", 70);
                if (rpm > 0)
                {
                    job.LastRunning = job.Duty;
                    if (job.Duty <= 0) { job.Result.MinRpm = rpm; return FinishCal(ch, cc, null); }
                    Next(job, CalPhase.Fine, Math.Max(0, job.Duty - 2), now);
                    return Status("finding exactly where it stops", 72);
                }
                job.Result.LowestRunningPercent = job.LastRunning;
                job.Result.StopsAtPercent = job.Duty;
                Next(job, CalPhase.Stopped, job.Duty, now);
                return Status("waiting for it to stop completely", 80);

            case CalPhase.Stopped:
                if (rpm == 0) job.ZeroSince ??= now; else job.ZeroSince = null;
                if (job.ZeroSince is DateTime z && (now - z).TotalSeconds >= 3 || elapsed >= 15)
                {
                    Next(job, CalPhase.Restart, Math.Min(100, job.Duty + 2), now);
                    return Status("finding the lowest speed that restarts it", 85);
                }
                return Status("waiting for it to stop completely", 82);

            case CalPhase.Restart:
                if (!settled) return Status("finding the lowest speed that restarts it", 88);
                if (rpm > 0) { job.Result.StartsAtPercent = job.Duty; return FinishCal(ch, cc, null); }
                if (job.Duty >= 100) return FinishCal(ch, cc, "it never restarted. Check the fan.");
                Next(job, CalPhase.Restart, Math.Min(100, job.Duty + 2), now);
                return Status("finding the lowest speed that restarts it", 90);
        }
        return Status("…", 50);
    }

    static void Next(CalJob job, CalPhase phase, float duty, DateTime now)
    {
        job.Phase = phase; job.Duty = duty; job.StepStart = now; job.Samples.Clear(); job.ZeroSince = null;
    }

    string FinishCal(IFanChannel ch, ChannelConfig cc, string? failure)
    {
        var name = Name(ch);
        var r = _cal!.Result;
        _cal = null;
        _rt[ch.Id].Output = -1;
        if (failure != null) { _calMessage = $"{name}: {failure}"; return "Calibration failed"; }

        r.When = DateTime.Now;
        // Does the speed setting actually change anything? (A 3-pin fan on a header set to PWM mode won't.)
        var lowest = r.Points.Where(p => p.Rpm > 0).OrderBy(p => p.Percent).FirstOrDefault();
        if (r.MaxRpm is int max && lowest != null && lowest.Percent <= 40 && lowest.Rpm >= max * 0.9)
            r.Warning = "The speed barely changes with the setting. If it's a 3-pin fan, set this header to DC (voltage) mode in the BIOS.";

        cc.Calibration = r;
        if (r.StartsAtPercent is float start)
            cc.MinPercent = Math.Min(100, Math.Max(start, r.LowestRunningPercent ?? 0) + 5);   // margin so it never stalls
        else if (!ch.IsPump && r.StopsAtPercent == null)
            cc.MinPercent = 0;                          // still spinning at 0%: it has its own minimum speed
        ConfigStore.Save(_cfg);
        _calMessage = r.Warning != null ? $"{name}: {r.Warning}" : null;
        return "Calibrated";
    }

    static float Interp(List<CurvePoint> c, float t)
    {
        if (t <= c[0].TempC) return c[0].Percent;
        for (int i = 1; i < c.Count; i++)
            if (t <= c[i].TempC)
                return c[i - 1].Percent + (t - c[i - 1].TempC) / (c[i].TempC - c[i - 1].TempC) * (c[i].Percent - c[i - 1].Percent);
        return c[^1].Percent;
    }
}
