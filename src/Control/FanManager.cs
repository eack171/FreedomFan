using System.Diagnostics;
using System.Text.Json;
using FanPilot.Hardware;

namespace FanPilot.Control;

public sealed record SensorDto(string Id, string Name, string Kind, float? Value);
public sealed record ChannelDto(
    string Id, string Name, string Mode, bool Controllable, bool IsPump,
    float? Duty, int? Rpm, float ManualPercent, string? SourceSensorId, string? EffectiveSource,
    float MinPercent, string? Override);
public sealed record DeviceDto(string Name, string? Info, string? Error);
public sealed record StateDto(
    long Time, List<SensorDto> Sensors, List<ChannelDto> Channels,
    List<string> Alerts, List<DeviceDto> Devices, bool SafetyActive);

public sealed class ChannelPatch
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    public FanMode? Mode { get; set; }
    public float? ManualPercent { get; set; }
    public string? SourceSensorId { get; set; }
    public bool ClearSource { get; set; }
    public float? MinPercent { get; set; }
    public List<CurvePoint>? Curve { get; set; }
}

/// <summary>
/// The control loop. Each tick: read every sensor, decide each fan's duty, apply the safety layer, write.
/// Safety rules (all modes except System):
///   • any CPU/GPU/liquid sensor at or above its critical temp → 100%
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
    }

    public FanManager(AppConfig cfg, ILogger<FanManager> log) { _cfg = cfg; _log = log; }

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
            _cfg.CpuCriticalC = Math.Clamp(s.CpuCriticalC, 60, 100);
            _cfg.GpuCriticalC = Math.Clamp(s.GpuCriticalC, 60, 100);
            _cfg.LiquidCriticalC = Math.Clamp(s.LiquidCriticalC, 40, 60);
            _cfg.RampUpPerSec = Math.Clamp(s.RampUpPerSec, 1, 100);
            _cfg.RampDownPerSec = Math.Clamp(s.RampDownPerSec, 0.5f, 100);
            _cfg.HysteresisC = Math.Clamp(s.HysteresisC, 0, 10);
            _cfg.AllowUnknownKraken = s.AllowUnknownKraken;
            ConfigStore.Save(_cfg);
        }
    }

    public bool PatchChannel(ChannelPatch p)
    {
        lock (_lock)
        {
            if (!_cfg.Channels.TryGetValue(p.Id, out var c)) return false;
            if (p.Name != null) c.Name = string.IsNullOrWhiteSpace(p.Name) ? null : p.Name.Trim()[..Math.Min(p.Name.Trim().Length, 40)];
            if (p.Mode is FanMode m) c.Mode = m;
            if (p.ManualPercent is float mp) c.ManualPercent = Math.Clamp(mp, 0, 100);
            if (p.ClearSource) c.SourceSensorId = null;
            else if (p.SourceSensorId != null) c.SourceSensorId = p.SourceSensorId;
            if (p.MinPercent is float mn) c.MinPercent = Math.Clamp(mn, 0, 100);
            if (p.Curve is { Count: >= 2 }) c.Curve = p.Curve.OrderBy(x => x.TempC)
                .Select(x => new CurvePoint { TempC = x.TempC, Percent = Math.Clamp(x.Percent, 0, 100) }).ToList();
            if (_rt.TryGetValue(p.Id, out var rt)) rt.AutoTarget = -1;
            ConfigStore.Save(_cfg);
            return true;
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
            while (!ct.IsCancellationRequested)
            {
                try { lock (_lock) Tick(); }
                catch (Exception ex) { _log.LogError(ex, "Tick failed"); }
                try { await Task.Delay(_cfg.PollMs, ct); } catch (OperationCanceledException) { }
            }
        }
        finally
        {
            lock (_lock)
            {
                _log.LogInformation("Stopping: handing all fans back to system control.");
                foreach (var b in _backends) { try { b.Dispose(); } catch (Exception ex) { _log.LogError(ex, "Release failed"); } }
            }
        }
    }

    void OpenBackends()
    {
        try
        {
            var mb = new MotherboardBackend();
            mb.Open();
            _backends.Add(mb);
        }
        catch (Exception ex)
        {
            _deviceErrors.Add("Motherboard: " + ex.Message);
            _log.LogError(ex, "Motherboard backend failed");
        }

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

        EnsureChannels();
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

    IEnumerable<IFanChannel> AllChannels() => _backends.SelectMany(b => b.Channels);
    IEnumerable<ITempSensor> AllSensors() => _backends.SelectMany(b => b.Sensors);

    void Tick()
    {
        var now = DateTime.UtcNow;
        float dt = (float)Math.Clamp((now - _lastTick).TotalSeconds, 0.1, 5);
        _lastTick = now;

        if (_kraken is { Connected: false } && now - _lastKrakenRetry > TimeSpan.FromSeconds(10))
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

        // --- safety checks ---
        bool critical = false;
        foreach (var s in sensors)
        {
            if (s.ValueC is not float v) continue;
            float limit = s.Kind switch
            {
                SensorKind.Cpu => _cfg.CpuCriticalC,
                SensorKind.Gpu => _cfg.GpuCriticalC,
                SensorKind.Liquid => _cfg.LiquidCriticalC,
                _ => float.MaxValue
            };
            if (v >= limit) { critical = true; alerts.Add($"{s.Name} at {v:0.0} °C (critical {limit:0} °C): fans forced to 100%."); }
        }

        bool pumpStalled = false;
        foreach (var ch in AllChannels())
        {
            var rt = _rt[ch.Id];
            bool shouldSpin = ch.IsPump || (ch.DutyPercent ?? 0) >= 30;
            if (ch.Rpm == 0 && shouldSpin) rt.ZeroRpmSince ??= now; else rt.ZeroRpmSince = null;
            if (rt.ZeroRpmSince is DateTime since)
            {
                var secs = (now - since).TotalSeconds;
                if (ch.IsPump && secs >= 3) { pumpStalled = true; alerts.Add("Kraken pump reports 0 RPM: all fans forced to 100%. Check the pump's power cable."); }
                else if (!ch.IsPump && secs >= 5) alerts.Add($"{Name(ch)} reports 0 RPM while it should be spinning (unplugged, stalled, or zero-RPM fan).");
            }
        }

        if (_camRunning)
            alerts.Add("NZXT software is running (" + string.Join(", ", KrakenBackend.NzxtProcesses()) +
                       "). Quit it from the tray or Task Manager so it doesn't fight FanPilot over the Kraken.");

        bool safety = critical || pumpStalled;

        // --- per-channel control ---
        var chDtos = new List<ChannelDto>();
        foreach (var ch in AllChannels())
        {
            var cc = _cfg.Channels[ch.Id];
            var rt = _rt[ch.Id];
            float min = cc.MinPercent ?? (ch.IsPump ? 50 : 20);
            if (ch.IsPump) min = Math.Max(min, 30);
            string? src = cc.SourceSensorId ?? DefaultSource(ch, sensors);
            string? overrideReason = null;

            if (!ch.Controllable || cc.Mode == FanMode.System)
            {
                if (ch.Controllable) ch.ReleaseToSystem();
                rt.Output = -1; rt.AutoTarget = -1;
            }
            else
            {
                float target;
                if (safety) { target = 100; overrideReason = critical ? "Critical temperature" : "Pump stopped"; }
                else if (cc.Mode == FanMode.Manual) target = Math.Max(cc.ManualPercent, min);
                else if (src == null || !values.TryGetValue(src, out var sv) || sv is not float temp)
                {
                    target = 100; overrideReason = "Source sensor not reporting";
                    alerts.Add($"{Name(ch)}: its temperature source stopped reporting, running at 100%.");
                }
                else target = AutoTarget(cc, rt, temp, min, KindOf(src, sensors));

                float current = rt.Output >= 0 ? rt.Output : (ch.DutyPercent ?? target);
                float output = (overrideReason != null || cc.Mode == FanMode.Manual)
                    ? target
                    : target > current ? Math.Min(target, current + _cfg.RampUpPerSec * dt)
                                       : Math.Max(target, current - _cfg.RampDownPerSec * dt);

                try { ch.SetDuty(output); rt.Output = output; }
                catch (Exception ex) { alerts.Add($"{Name(ch)}: couldn't set speed ({ex.Message})."); }
            }

            chDtos.Add(new ChannelDto(
                ch.Id, Name(ch), (ch.Controllable ? cc.Mode : FanMode.System).ToString(), ch.Controllable, ch.IsPump,
                ch.DutyPercent, ch.Rpm, cc.ManualPercent, cc.SourceSensorId, src, min, overrideReason));
        }

        // --- snapshot + history ---
        var devices = new List<DeviceDto>();
        foreach (var e in _deviceErrors) devices.Add(new DeviceDto("Startup", null, e));
        if (_kraken != null)
            devices.Add(new DeviceDto(_kraken.Name,
                _kraken.ProductId is int pid ? $"USB 0x{pid:X4}, firmware {_kraken.Firmware ?? "?"}" + (_kraken.Verified ? "" : " (unverified model)") : null,
                _kraken.Error));

        long t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var hist = new Dictionary<string, float?>();
        foreach (var s in sensors.Where(s => s.Kind != SensorKind.Other)) hist[s.Id] = s.ValueC;
        foreach (var c in chDtos) { hist["duty:" + c.Id] = c.Duty; hist["rpm:" + c.Id] = c.Rpm; }
        History.Add(t, hist);

        State = new StateDto(t,
            sensors.Select(s => new SensorDto(s.Id, s.Name, s.Kind.ToString(), s.ValueC)).ToList(),
            chDtos, alerts.Distinct().ToList(), devices, safety);
    }

    string Name(IFanChannel ch) => _cfg.Channels.TryGetValue(ch.Id, out var c) && c.Name != null ? c.Name : ch.DefaultName;

    /// <summary>Radiator/case fans follow liquid temp when there is one; the pump follows the CPU.</summary>
    static string? DefaultSource(IFanChannel ch, List<ITempSensor> sensors)
    {
        var cpu = sensors.FirstOrDefault(s => s.Kind == SensorKind.Cpu)?.Id;
        var liquid = sensors.FirstOrDefault(s => s.Kind == SensorKind.Liquid && s.ValueC != null)?.Id;
        return ch.IsPump ? cpu ?? liquid : liquid ?? cpu;
    }

    static SensorKind KindOf(string id, List<ITempSensor> sensors) =>
        sensors.FirstOrDefault(s => s.Id == id)?.Kind ?? SensorKind.Other;

    static readonly List<CurvePoint> LiquidCurve = new()
    {
        new() { TempC = 28, Percent = 0 }, new() { TempC = 34, Percent = 50 },
        new() { TempC = 40, Percent = 80 }, new() { TempC = 45, Percent = 100 },
    };
    static readonly List<CurvePoint> CpuCurve = new()
    {
        new() { TempC = 45, Percent = 0 }, new() { TempC = 60, Percent = 40 },
        new() { TempC = 75, Percent = 70 }, new() { TempC = 85, Percent = 100 },
    };

    /// <summary>
    /// Temporary Auto: a curve with hysteresis (the learning controller replaces this in a later milestone).
    /// Raises immediately; only lowers once the temp has fallen HysteresisC below where it last raised.
    /// </summary>
    float AutoTarget(ChannelConfig cc, Runtime rt, float temp, float min, SensorKind kind)
    {
        var curve = cc.Curve ?? (kind == SensorKind.Liquid ? LiquidCurve : CpuCurve);
        float want = Math.Max(min, Interp(curve, temp));
        if (rt.AutoTarget < 0 || want >= rt.AutoTarget) { rt.AutoTarget = want; rt.RaisedAtTemp = temp; }
        else if (temp <= rt.RaisedAtTemp - _cfg.HysteresisC) { rt.AutoTarget = want; rt.RaisedAtTemp = temp; }
        return rt.AutoTarget;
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
