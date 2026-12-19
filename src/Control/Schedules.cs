using System.Globalization;
using System.Text.Json;

namespace FanPilot.Control;

/// <summary>Works out which schedule (if any) is active right now.</summary>
public static class Schedules
{
    public static readonly string[] Profiles = ["Quiet", "Balanced", "Cool", "Custom"];

    static int Minutes(string hhmm) =>
        TimeOnly.TryParseExact(hhmm, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t.Hour * 60 + t.Minute : -1;

    static int DayBit(DayOfWeek d) => 1 << (((int)d + 6) % 7);   // Monday = bit 0

    public static bool IsActive(ScheduleRule r, DateTime now)
    {
        if (!r.Enabled || r.Days == 0) return false;
        int start = Minutes(r.Start), end = Minutes(r.End), m = now.Hour * 60 + now.Minute;
        if (start < 0 || end < 0 || start == end) return false;
        if (start < end) return (r.Days & DayBit(now.DayOfWeek)) != 0 && m >= start && m < end;
        // runs past midnight: the part after midnight belongs to the day it started
        if (m >= start) return (r.Days & DayBit(now.DayOfWeek)) != 0;
        return m < end && (r.Days & DayBit(now.AddDays(-1).DayOfWeek)) != 0;
    }

    /// <summary>The first enabled schedule that covers this moment.</summary>
    public static ScheduleRule? Active(AppConfig cfg, DateTime now) =>
        cfg.SchedulesEnabled ? cfg.Schedules.FirstOrDefault(r => IsActive(r, now)) : null;

    public static int BalanceOf(ScheduleRule r, int normal) => r.Profile switch
    {
        "Quiet" => 10,
        "Cool" => 90,
        "Custom" => Math.Clamp(r.Balance, 0, 100),
        _ => normal,
    };

    static string Hhmm(string? s) => s != null && Minutes(s) >= 0 ? s : "00:00";

    /// <summary>Validates schedules sent from the control panel.</summary>
    public static List<ScheduleRule> Parse(JsonElement v)
    {
        var list = new List<ScheduleRule>();
        foreach (var e in v.EnumerateArray().Take(20))
        {
            var r = e.Deserialize<ScheduleRule>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
            r.Name = string.IsNullOrWhiteSpace(r.Name) ? "Schedule" : new string(r.Name.Trim().Where(c => !char.IsControl(c)).Take(30).ToArray());
            r.Days &= 127;
            r.Start = Hhmm(r.Start); r.End = Hhmm(r.End);
            if (!Profiles.Contains(r.Profile)) r.Profile = "Quiet";
            r.Balance = Math.Clamp(r.Balance, 0, 100);
            if (r.MaxSpeed is int ms) r.MaxSpeed = Math.Clamp(ms, 20, 100);
            if (r.ScreenBrightness is int b) r.ScreenBrightness = Math.Clamp(b, 0, 100);
            list.Add(r);
        }
        return list;
    }
}
