using System.Text.Json;

namespace FanPilot.Control;

/// <summary>
/// Optional fan health tracking. While a fan holds a steady speed setting, its RPM is averaged per day for
/// that setting (in 10% steps). Comparing recent weeks with the fan's own starting point shows a fan that
/// is slowly losing speed (dust, a clogged filter, or a wearing bearing), plus run time and unexpected stops.
/// Everything stays on this PC, in health.json next to the settings.
/// </summary>
public sealed class HealthTracker
{
    static readonly string FilePath = Path.Combine(ConfigStore.Dir, "health.json");
    const int KeepDays = 180, BaselineDays = 7, RecentDays = 7, MinSteadySeconds = 15;

    sealed class DayStats
    {
        public Dictionary<int, double> RpmSum { get; set; } = new();   // speed step (10, 20 … 100) → RPM sum
        public Dictionary<int, int> RpmCount { get; set; } = new();
        public double RunSeconds { get; set; }
        public int Stops { get; set; }
    }
    sealed class FanData
    {
        public string? BaselineFrom { get; set; }                        // yyyy-MM-dd; null = first recorded day
        public int BaselineDayStops { get; set; }                        // stops already counted that day when "I cleaned it" was pressed
        // "I know about it": the warning is set aside until something gets worse
        public DateTime? AckedAt { get; set; }
        public int AckStops { get; set; }                                // total stops recorded when acknowledged
        public double? AckChange { get; set; }                           // speed change % when acknowledged
        public SortedDictionary<string, DayStats> Days { get; set; } = new();
    }
    sealed class Steady { public int Step = -1; public DateTime Since; }

    readonly object _lock = new();
    Dictionary<string, FanData> _fans = new();
    readonly Dictionary<string, Steady> _steady = new();
    DateTime _lastSave = DateTime.UtcNow, _lastTick = DateTime.MinValue;
    bool _dirty;

    public HealthTracker()
    {
        try
        {
            if (File.Exists(FilePath))
                _fans = JsonSerializer.Deserialize<Dictionary<string, FanData>>(File.ReadAllText(FilePath)) ?? new();
        }
        catch (Exception ex) { ErrorLog.Add("Fan health history", ex); _fans = new(); }
    }

    static string Today(DateTime now) => now.ToString("yyyy-MM-dd");

    /// <summary>Called every control tick for each fan, with its actual speed setting and RPM.</summary>
    public void Observe(string id, float? duty, int? rpm, DateTime nowLocal)
    {
        lock (_lock)
        {
            if (!_fans.TryGetValue(id, out var fan)) _fans[id] = fan = new();
            var day = Today(nowLocal);
            if (!fan.Days.TryGetValue(day, out var st)) fan.Days[day] = st = new();
            double dt = _lastTick == DateTime.MinValue ? 0 : Math.Clamp((DateTime.UtcNow - _lastTick).TotalSeconds, 0, 10);
            if (rpm > 0) st.RunSeconds += dt;

            // only count RPM once the setting has been steady for a while, close to a 10% step
            if (!_steady.TryGetValue(id, out var sd)) _steady[id] = sd = new();
            int step = duty is float d && Math.Abs(d - MathF.Round(d / 10) * 10) <= 1.5f ? (int)MathF.Round(d / 10) * 10 : -1;
            if (step != sd.Step) { sd.Step = step; sd.Since = DateTime.UtcNow; }
            else if (step >= 10 && rpm > 0 && (DateTime.UtcNow - sd.Since).TotalSeconds >= MinSteadySeconds)
            {
                st.RpmSum[step] = st.RpmSum.GetValueOrDefault(step) + rpm.Value;
                st.RpmCount[step] = st.RpmCount.GetValueOrDefault(step) + 1;
            }
            _dirty = true;
        }
    }

    /// <summary>Called once per control tick (after all fans), to keep time and save now and then.</summary>
    public void EndTick()
    {
        _lastTick = DateTime.UtcNow;
        if (_dirty && DateTime.UtcNow - _lastSave > TimeSpan.FromMinutes(10)) Save();
    }

    /// <summary>A fan that should be spinning stopped.</summary>
    public void Stopped(string id, DateTime nowLocal)
    {
        lock (_lock)
        {
            if (!_fans.TryGetValue(id, out var fan)) _fans[id] = fan = new();
            var day = Today(nowLocal);
            if (!fan.Days.TryGetValue(day, out var st)) fan.Days[day] = st = new();
            st.Stops++;
            _dirty = true;
        }
    }

    /// <summary>"I cleaned it": the next week becomes this fan's new starting point.</summary>
    public void ResetBaseline(string id)
    {
        lock (_lock)
        {
            if (!_fans.TryGetValue(id, out var fan)) return;
            fan.BaselineFrom = Today(DateTime.Now);
            fan.BaselineDayStops = fan.Days.TryGetValue(fan.BaselineFrom, out var today) ? today.Stops : 0;
            fan.AckedAt = null; fan.AckChange = null; fan.AckStops = 0;   // fresh start
            _dirty = true;
        }
        Save();
    }

    /// <summary>Acknowledge this fan's current warning. It comes back only if the fan gets worse
    /// (stops again, or slows down a further 3%).</summary>
    public void Acknowledge(string id, bool isPump)
    {
        var rep = Report(id, isPump);
        lock (_lock)
        {
            if (!_fans.TryGetValue(id, out var fan)) return;
            fan.AckedAt = DateTime.Now;
            fan.AckStops = fan.Days.Values.Sum(d => d.Stops);
            fan.AckChange = rep.ChangePercent;
            _dirty = true;
        }
        Save();
    }

    public void Unacknowledge(string id)
    {
        lock (_lock)
        {
            if (!_fans.TryGetValue(id, out var fan)) return;
            fan.AckedAt = null; fan.AckChange = null; fan.AckStops = 0;
            _dirty = true;
        }
        Save();
    }

    public void Clear()
    {
        lock (_lock) { _fans.Clear(); _steady.Clear(); _dirty = true; }
        Save();
    }

    public void Save()
    {
        try
        {
            string json;
            lock (_lock)
            {
                var cutoff = Today(DateTime.Now.AddDays(-KeepDays));
                foreach (var f in _fans.Values)
                    foreach (var k in f.Days.Keys.Where(k => string.CompareOrdinal(k, cutoff) < 0).ToList()) f.Days.Remove(k);
                json = JsonSerializer.Serialize(_fans);
                _dirty = false;
            }
            Directory.CreateDirectory(ConfigStore.Dir);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, FilePath, true);
            _lastSave = DateTime.UtcNow;
        }
        catch (Exception ex) { ErrorLog.Add("Fan health history", ex); }
    }

    public sealed record TrendPoint(string Day, int Rpm);
    public sealed record FanHealth(string Id, string Status, string Level, double? ChangePercent, int DaysTracked,
        string? Since, double RunHoursWeek, int StopsWeek, int? Step, List<TrendPoint> Trend, string? BaselineFrom,
        bool Acknowledged = false, string? AcknowledgedOn = null, bool CanAcknowledge = false);

    /// <summary>Plain-language health for one fan.</summary>
    public FanHealth Report(string id, bool isPump)
    {
        lock (_lock)
        {
            if (!_fans.TryGetValue(id, out var fan) || fan.Days.Count == 0)
                return new(id, "Collecting data", "info", null, 0, null, 0, 0, null, new(), null);

            var days = fan.Days.ToList();
            var weekAgo = Today(DateTime.Now.AddDays(-RecentDays));
            var recent = days.Where(d => string.CompareOrdinal(d.Key, weekAgo) > 0).ToList();
            double runWeek = recent.Sum(d => d.Value.RunSeconds) / 3600;
            // after "I cleaned it", only stops since then count
            int StopsAfterReset(KeyValuePair<string, DayStats> d) => fan.BaselineFrom is not string bf ? d.Value.Stops
                : string.CompareOrdinal(d.Key, bf) < 0 ? 0
                : d.Key == bf ? Math.Max(0, d.Value.Stops - fan.BaselineDayStops) : d.Value.Stops;
            int stopsWeek = recent.Sum(StopsAfterReset);

            // the step this fan spends most of its time at gives the steadiest comparison
            var stepTotals = new Dictionary<int, int>();
            foreach (var (_, st) in days) foreach (var (k, c) in st.RpmCount) stepTotals[k] = stepTotals.GetValueOrDefault(k) + c;

            // baseline: the first week of data (from BaselineFrom if the user reset it); recent: the last week
            var baseStart = fan.BaselineFrom ?? days[0].Key;
            var baseDays = days.Where(d => string.CompareOrdinal(d.Key, baseStart) >= 0).Take(BaselineDays).ToList();
            var baseEnd = baseDays.Count > 0 ? baseDays[^1].Key : baseStart;
            var recentAfterBase = recent.Where(d => string.CompareOrdinal(d.Key, baseEnd) > 0).ToList();

            double? Avg(IEnumerable<KeyValuePair<string, DayStats>> set, int step)
            {
                double sum = 0; int n = 0;
                foreach (var (_, st) in set)
                    if (st.RpmCount.TryGetValue(step, out var c) && c > 0) { sum += st.RpmSum[step]; n += c; }
                return n >= 20 ? sum / n : null;
            }

            // compare every step both periods have, weighted by how much they were used
            double wSum = 0, wChange = 0;
            foreach (var (step, total) in stepTotals)
                if (Avg(baseDays, step) is double b && b > 0 && Avg(recentAfterBase, step) is double r)
                { wChange += (r - b) / b * total; wSum += total; }
            double? change = wSum > 0 ? Math.Round(wChange / wSum * 100, 1) : null;

            int? mainStep = stepTotals.Count > 0 ? stepTotals.MaxBy(kv => kv.Value).Key : null;
            var trend = mainStep is int ms
                ? days.Where(d => d.Value.RpmCount.GetValueOrDefault(ms) > 0)
                      .Select(d => new TrendPoint(d.Key, (int)Math.Round(d.Value.RpmSum[ms] / d.Value.RpmCount[ms]))).TakeLast(90).ToList()
                : new List<TrendPoint>();

            string status, level;
            if (stopsWeek > 0) { status = $"Stopped unexpectedly {stopsWeek} time{(stopsWeek == 1 ? "" : "s")} this week. Check its cable{(isPump ? "" : " and that nothing is blocking it")}."; level = "bad"; }
            else if (change is null) { status = baseDays.Count < BaselineDays
                ? (fan.BaselineFrom != null ? $"Fresh start after cleaning: learning its new normal ({baseDays.Count} of {BaselineDays} days)" : $"Learning what's normal for this fan ({baseDays.Count} of {BaselineDays} days)")
                : "Collecting data"; level = "info"; }
            else if (change <= -12) { status = isPump ? "Running noticeably slower than it used to. Check the pump's power cable." : "Noticeably slower than it used to be. Clean it (and the dust filter), or the fan may be wearing out."; level = "bad"; }
            else if (change <= -5) { status = isPump ? "A little slower than it used to be." : "A little slower than it used to be. Probably dust: a clean should help."; level = "warn"; }
            else { status = isPump ? "Running at its normal speed." : "Running at its normal speed: no sign of dust or wear."; level = "ok"; }

            // An acknowledged warning stays set aside while nothing gets worse.
            bool acked = false;
            if (fan.AckedAt is DateTime ackAt && level is "warn" or "bad")
            {
                int stopsNow = days.Sum(d => d.Value.Stops);   // compared with the same total taken when acknowledged
                bool worse = stopsNow > fan.AckStops || (change is double ch && fan.AckChange is double ac && ch < ac - 3)
                             || (change is double && fan.AckChange is null && level == "bad" && stopsWeek == 0);
                if (!worse) acked = true;
            }
            return new(id, status, level, change, days.Count, days[0].Key, Math.Round(runWeek, 1), stopsWeek, mainStep, trend, fan.BaselineFrom,
                acked, acked ? fan.AckedAt!.Value.ToString("d MMM") : null, level is "warn" or "bad");
        }
    }
}
