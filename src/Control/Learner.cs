using System.Text.Json;

namespace FanPilot.Control;

/// <summary>
/// The learning part of Auto. For every fan it learns, from normal use of your PC:
///   • how warm its temperature source settles at each level of CPU load (idle / light / busy / heavy), and
///   • how much that fan actually cools it: "+10% speed ≈ −1.4 °C".
/// Model per fan:  settled temp ≈ base[load level] − effect × fan speed %.
/// It only learns from settled moments (temperature steady, fan speed steady), using recursive least squares,
/// so it keeps adapting slowly as seasons, dust and room temperature change.
///
/// Auto then picks the lowest fan speed the model says will hold your target temperature, adds a small
/// correction for whatever the model gets wrong, and jumps to the right speed as soon as CPU load changes,
/// before the temperature has had time to rise. Until a fan has learned enough, Auto uses the setpoint curve.
/// </summary>
public sealed class Learner
{
    public const int Levels = 4;                       // idle, light, busy, heavy
    public static readonly string[] LevelNames = { "idle", "light", "busy", "heavy" };
    static readonly string FilePath = Path.Combine(ConfigStore.Dir, "learning.json");

    public sealed class ChannelModel
    {
        public string SensorId { get; set; } = "";
        public double[] Theta { get; set; } = new double[Levels + 1];   // base temp per level, then effect (°C per 1 %)
        public double[] P { get; set; } = new double[(Levels + 1) * (Levels + 1)];
        public int[] Counts { get; set; } = new int[Levels];
        public int Samples { get; set; }
        public float MinDuty { get; set; } = 101;
        public float MaxDuty { get; set; } = -1;
    }

    public sealed class Store
    {
        public Dictionary<string, ChannelModel> Channels { get; set; } = new();
        /// <summary>Usual temperature of each CPU/liquid sensor per load level.</summary>
        public Dictionary<string, double[]> Averages { get; set; } = new();
        public Dictionary<string, int[]> AverageCounts { get; set; } = new();
    }

    sealed class Track
    {
        public double LastTemp = double.NaN, Slope;
        public float LastDuty = -1;
        public DateTime DutySteadySince = DateTime.UtcNow, LastSample = DateTime.MinValue;
    }

    Store _s = new();
    readonly Dictionary<string, Track> _track = new();
    DateTime _lastSave = DateTime.UtcNow;

    public Learner()
    {
        try
        {
            if (File.Exists(FilePath)) _s = JsonSerializer.Deserialize<Store>(File.ReadAllText(FilePath)) ?? new();
        }
        catch { _s = new(); }
        _s.Channels ??= new(); _s.Averages ??= new(); _s.AverageCounts ??= new();
        // Drop anything an older build's maths ruined (see Bound): those fans simply learn again.
        foreach (var k in _s.Channels.Where(kv => !Sane(kv.Value)).Select(kv => kv.Key).ToList())
        {
            _s.Channels.Remove(k);
            ErrorLog.Add($"Learning: discarded damaged data for {k}; it will be learned again.");
        }
        foreach (var k in _s.Averages.Where(kv => kv.Value is not { Length: Levels } || kv.Value.Any(v => !double.IsFinite(v))).Select(kv => kv.Key).ToList())
        { _s.Averages.Remove(k); _s.AverageCounts.Remove(k); }
        foreach (var m in _s.Channels.Values) Bound(m.P);
        // Older files keyed models by fan only; now it's "fan|sensor" so a fan can learn several sensors.
        foreach (var k in _s.Channels.Keys.Where(k => !k.Contains('|')).ToList())
        {
            var m = _s.Channels[k];
            _s.Channels.Remove(k);
            _s.Channels[Key(k, m.SensorId)] = m;
        }
    }

    /// <summary>Models are kept per fan *and* sensor, so a fan following several sensors learns each.</summary>
    public static string Key(string channelId, string sensorId) => channelId + "|" + sensorId;

    public static int Level(float? cpuLoad) => cpuLoad switch
    {
        null => 1,
        < 15 => 0,
        < 40 => 1,
        < 75 => 2,
        _ => 3,
    };

    // ---------- learning ----------

    public void ObserveAverage(string sensorId, float temp, int level)
    {
        if (!_s.Averages.TryGetValue(sensorId, out var avg)) { avg = new double[Levels]; _s.Averages[sensorId] = avg; }
        if (!_s.AverageCounts.TryGetValue(sensorId, out var cnt)) { cnt = new int[Levels]; _s.AverageCounts[sensorId] = cnt; }
        // slow average (~2 minutes of samples per "memory"), quicker while it's new
        double a = cnt[level] < 100 ? 1.0 / (cnt[level] + 1) : 0.01;
        avg[level] += a * (temp - avg[level]);
        cnt[level]++;
    }

    public void Observe(string channelId, string sensorId, float temp, float duty, int level, DateTime now, float dt)
    {
        var m = Model(channelId, sensorId, temp);
        if (!_track.TryGetValue(channelId, out var t)) { t = new Track(); _track[channelId] = t; }

        if (!double.IsNaN(t.LastTemp)) t.Slope = 0.9 * t.Slope + 0.1 * ((temp - t.LastTemp) / Math.Max(0.2, dt));
        t.LastTemp = temp;
        if (t.LastDuty < 0 || Math.Abs(duty - t.LastDuty) > 2) { t.DutySteadySince = now; t.LastDuty = duty; }

        bool settled = Math.Abs(t.Slope) < 0.02 && (now - t.DutySteadySince).TotalSeconds > 30;
        if (!settled || (now - t.LastSample).TotalSeconds < 10) return;
        t.LastSample = now;

        // recursive least squares on: temp = base[level] - effect * duty
        int n = Levels + 1;
        var x = new double[n];
        x[level] = 1;
        x[Levels] = -duty;
        const double lambda = 0.998;                  // slowly forgets, so it keeps up with changes
        var Px = new double[n];
        for (int i = 0; i < n; i++) for (int j = 0; j < n; j++) Px[i] += m.P[i * n + j] * x[j];
        double denom = lambda;
        for (int i = 0; i < n; i++) denom += x[i] * Px[i];
        if (!(double.IsFinite(denom) && denom >= lambda)) { m.P = FreshP(); return; }   // rounding broke P: start it over
        var k = Px.Select(v => v / denom).ToArray();
        double err = temp;
        for (int i = 0; i < n; i++) err -= x[i] * m.Theta[i];
        for (int i = 0; i < n; i++) m.Theta[i] += k[i] * err;
        var newP = new double[n * n];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
                newP[i * n + j] = (m.P[i * n + j] - k[i] * Px[j]) / lambda;
        Bound(newP);
        m.P = newP;
        m.Theta[Levels] = Math.Clamp(m.Theta[Levels], 0, 1);   // a fan can't heat things up; cap at 1 °C per %

        if (!Sane(m))
        {
            _s.Channels.Remove(channelId);
            _track.Remove(channelId);
            ErrorLog.Add($"Learning: results for {channelId} stopped making sense, so it was started over.");
            return;
        }

        m.Counts[level]++;
        m.Samples++;
        m.MinDuty = Math.Min(m.MinDuty, duty);
        m.MaxDuty = Math.Max(m.MaxDuty, duty);
    }

    // P says how unsure the model still is about each number. Forgetting old samples makes it grow all the time,
    // and for anything not currently being exercised (a PC idling for days at one fan speed) nothing shrinks it
    // again. Unlimited, it reached absurd sizes after about two days and rounding errors turned the whole model
    // into NaN. So it may never be less sure than it was at the very start.
    static double MaxP(int i) => i < Levels ? 400 : 0.01;

    static double[] FreshP()
    {
        int n = Levels + 1;
        var p = new double[n * n];
        for (int i = 0; i < n; i++) p[i * n + i] = MaxP(i);
        return p;
    }

    static void Bound(double[] p)
    {
        int n = Levels + 1;
        var scale = new double[n];
        for (int i = 0; i < n; i++) scale[i] = p[i * n + i] > MaxP(i) ? Math.Sqrt(MaxP(i) / p[i * n + i]) : 1;
        for (int i = 0; i < n; i++)
            for (int j = i; j < n; j++)
                p[i * n + j] = p[j * n + i] = (p[i * n + j] + p[j * n + i]) / 2 * scale[i] * scale[j];
        for (int i = 0; i < n; i++) p[i * n + i] += MaxP(i) * 1e-9;
    }

    static bool Sane(ChannelModel? m) =>
        m is { Theta.Length: Levels + 1, P.Length: (Levels + 1) * (Levels + 1), Counts.Length: Levels }
        && m.Theta.All(double.IsFinite) && m.P.All(double.IsFinite)
        && m.Theta.Take(Levels).All(b => b is > -100 and < 300)
        && m.Theta[Levels] is >= 0 and <= 1;

    ChannelModel Model(string channelId, string sensorId, float temp)
    {
        if (_s.Channels.TryGetValue(channelId, out var m) && m.SensorId == sensorId) return m;
        // new fan, or it now follows a different sensor: start fresh
        m = new ChannelModel { SensorId = sensorId };
        for (int i = 0; i < Levels; i++) m.Theta[i] = temp;
        m.Theta[Levels] = 0.05;
        m.P = FreshP();
        _s.Channels[channelId] = m;
        _track.Remove(channelId);
        return m;
    }

    // ---------- using what's learned ----------

    /// <summary>0–100: how far along a fan's learning is.</summary>
    public int Progress(string channelId)
    {
        if (!_s.Channels.TryGetValue(channelId, out var m)) return 0;
        // needs enough settled samples AND to have seen the fan at a range of speeds
        double samples = Math.Min(1, m.Samples / 40.0);
        double spread = Math.Min(1, Math.Max(0, m.MaxDuty - m.MinDuty) / 15.0);
        return (int)Math.Round(100 * Math.Min(samples, spread));
    }

    public bool Ready(string channelId, string sensorId, int level) =>
        _s.Channels.TryGetValue(channelId, out var m) && m.SensorId == sensorId &&
        m.Samples >= 40 && m.Counts[level] >= 6 && m.MaxDuty - m.MinDuty >= 15;

    /// <summary>°C of cooling per +1 % fan speed, or null if not learned.</summary>
    public double? Effect(string channelId) =>
        _s.Channels.TryGetValue(channelId, out var m) && m.Samples >= 40 ? m.Theta[Levels] : null;

    /// <summary>The fan speed the model says holds the target, or null if it can't say yet.</summary>
    public float? DutyFor(string channelId, int level, float target, float minDuty)
    {
        if (!_s.Channels.TryGetValue(channelId, out var m)) return null;
        double effect = m.Theta[Levels];
        if (effect < 0.01) return minDuty;   // this fan barely changes that temperature: keep it quiet
        var duty = (float)((m.Theta[level] - target) / effect);
        return float.IsFinite(duty) ? duty : null;   // null: Auto uses the setpoint curve
    }

    public double? Average(string sensorId, int level) =>
        _s.Averages.TryGetValue(sensorId, out var a) && _s.AverageCounts.TryGetValue(sensorId, out var c) && c[level] >= 30 ? a[level] : null;

    public string? FollowedSensor(string channelId) => _s.Channels.TryGetValue(channelId, out var m) ? m.SensorId : null;

    public void Reset(string? channelId)
    {
        if (channelId == null) { _s = new Store(); _track.Clear(); }
        else
        {
            foreach (var k in _s.Channels.Keys.Where(k => k == channelId || k.StartsWith(channelId + "|")).ToList())
            {
                _s.Channels.Remove(k);
                _track.Remove(k);
            }
        }
        Save();
    }

    public void SaveIfDue(DateTime now)
    {
        if ((now - _lastSave).TotalMinutes >= 5) Save();
    }

    public void Save()
    {
        _lastSave = DateTime.UtcNow;
        try
        {
            Directory.CreateDirectory(ConfigStore.Dir);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_s));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch { }
    }
}
