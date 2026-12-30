using System.Text.Json;
using System.Text.Json.Serialization;

namespace FanPilot;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FanMode
{
    /// <summary>The app does not touch the fan. Motherboard: BIOS curve. Kraken: its own built-in curve.</summary>
    System,
    /// <summary>Fixed percentage set by the user.</summary>
    Manual,
    /// <summary>App controls it from a temperature source (learning controller comes in a later milestone).</summary>
    Auto
}

public sealed class CurvePoint
{
    public float TempC { get; set; }
    public float Percent { get; set; }
}

public sealed class ChannelConfig
{
    public string? Name { get; set; }
    /// <summary>New channels start in System, so a first run only observes.</summary>
    public FanMode Mode { get; set; } = FanMode.System;
    public float ManualPercent { get; set; } = 50;
    /// <summary>Sensor id the Auto controller follows. Null = pick a sensible default.</summary>
    public string? SourceSensorId { get; set; }
    /// <summary>Several sources: Auto runs the fan for whichever needs it most (the "hottest" one,
    /// each judged against its own setpoints). Overrides SourceSensorId when set.</summary>
    public List<string>? SourceSensorIds { get; set; }
    /// <summary>Lowest duty the app will ever command (except System). Pumps are clamped to at least 30.</summary>
    public float? MinPercent { get; set; }
    /// <summary>Hidden from the fan list (e.g. a header with nothing plugged in). Doesn't change control.</summary>
    public bool Hidden { get; set; }
    /// <summary>Optional custom Auto curve. When null, Auto uses the idle/max setpoints.</summary>
    public List<CurvePoint>? Curve { get; set; }
    /// <summary>Learned: this fan stops by itself below about this speed (a zero-RPM / semi-passive fan), so 0 RPM there is normal.</summary>
    public float? RestsBelowPercent { get; set; }
    /// <summary>Linked fans share a group name: changing one changes them all (each keeps its own minimum).</summary>
    public string? Group { get; set; }
    /// <summary>Result of the last Calibrate run, if any.</summary>
    public CalibrationResult? Calibration { get; set; }
}

public sealed class CalibrationResult
{
    public DateTime When { get; set; }
    public int? MaxRpm { get; set; }
    /// <summary>Highest duty at which the fan was seen stopped (null = never stopped, even at the lowest duty tested).</summary>
    public float? StopsAtPercent { get; set; }
    /// <summary>Lowest duty that got it spinning again from a stop.</summary>
    public float? StartsAtPercent { get; set; }
    /// <summary>Lowest speed it kept turning at on the way down (before it stopped).</summary>
    public float? LowestRunningPercent { get; set; }
    /// <summary>RPM at the lowest speed tested (for fans that never stop).</summary>
    public int? MinRpm { get; set; }
    /// <summary>Anything worth telling you, e.g. the header doesn't seem to change the fan's speed.</summary>
    public string? Warning { get; set; }
    /// <summary>The speed curve: RPM at each step from 100% down.</summary>
    public List<RpmPoint> Points { get; set; } = new();
}

public sealed class RpmPoint
{
    public float Percent { get; set; }
    public int? Rpm { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ScreenMode
{
    /// <summary>The Kraken's own liquid-temperature screen.</summary>
    Liquid,
    /// <summary>The animated Freedom Fan logo (blades spin with your radiator fans).</summary>
    Logo,
    /// <summary>Your uploaded picture or GIF.</summary>
    Image,
    /// <summary>A flag-themed info screen: big temperatures, a clock, or fan speeds.</summary>
    Info
}

public sealed class ThemeConfig
{
    /// <summary>A built-in theme (freedom, betsy, gadsden, gold, a250, plain) or one of yours: "custom:Name".</summary>
    public string Preset { get; set; } = "freedom";
    /// <summary>Your own presets. Built-in themes can't be changed.</summary>
    public List<CustomTheme> CustomPresets { get; set; } = new();
    /// <summary>Top bar: stars, betsy, gadsden, gold or plain.</summary>
    public string Header { get; set; } = "stars";
    /// <summary>Colour overrides by name (e.g. "accent": "#d4af37").</summary>
    public Dictionary<string, string> Colors { get; set; } = new();
}

public sealed class CustomTheme
{
    public string Name { get; set; } = "";
    public string Header { get; set; } = "stars";
    public Dictionary<string, string> Colors { get; set; } = new();
}

public sealed class FanSummary
{
    public string Fan { get; set; } = "";
    public string Mode { get; set; } = "";
    public string Follows { get; set; } = "";
    public string? FollowsSensorId { get; set; }
}

public sealed class ScreenConfig
{
    public ScreenMode Mode { get; set; } = ScreenMode.Liquid;
    public int Brightness { get; set; } = 50;
    /// <summary>0, 90, 180 or 270.</summary>
    public int Rotation { get; set; } = 0;
    /// <summary>What's shown on top of the logo / picture, or on the info screen:
    /// "None", "Temp", "TwoTemps", "Clock" or "Fans". Null (older settings) = "Temp" if a sensor is set.</summary>
    public string? OverlayKind { get; set; }
    /// <summary>First temperature shown (Temp, TwoTemps; also shown under the Clock).</summary>
    public string? OverlaySensorId { get; set; }
    /// <summary>Second temperature (TwoTemps).</summary>
    public string? OverlaySensorId2 { get; set; }
    public bool Clock24h { get; set; }
    /// <summary>Upper limit for animation frames per second.</summary>
    public int MaxFps { get; set; } = 10;
    /// <summary>Temperatures turn amber above their Idle setpoint and red near Max.</summary>
    public bool ColorReadouts { get; set; } = true;
    /// <summary>Size of readout text on the screen, 60–200%.</summary>
    public int TextScale { get; set; } = 100;
    /// <summary>Show the small labels (like "CPU") next to readouts.</summary>
    public bool ShowLabels { get; set; } = true;
    /// <summary>Your own text for the first / second label. Empty = the sensor's (or fan's) name.</summary>
    public string? Label1 { get; set; }
    public string? Label2 { get; set; }
    /// <summary>Where readouts sit on a logo or picture: "Bottom", "Middle" or "Top".</summary>
    public string OverlayPosition { get; set; } = "Bottom";
    /// <summary>Dark pill behind readouts on a logo or picture (off = text with a shadow only).</summary>
    public bool OverlayBackground { get; set; } = true;
    /// <summary>How an uploaded picture fits the round screen: "Fill" (crop), "Fit" (whole picture) or "Stretch".</summary>
    public string ImageFit { get; set; } = "Fill";
    /// <summary>Picture zoom, 50–300%.</summary>
    public int ImageZoom { get; set; } = 100;
    /// <summary>Move the picture left/right and up/down, −100…100.</summary>
    public int ImageOffsetX { get; set; }
    public int ImageOffsetY { get; set; }
}

/// <summary>A time window (on chosen days) that changes how Auto runs.</summary>
public sealed class ScheduleRule
{
    public string Name { get; set; } = "Night";
    public bool Enabled { get; set; } = true;
    /// <summary>Days it starts on, bit 0 = Monday … bit 6 = Sunday.</summary>
    public int Days { get; set; } = 127;
    /// <summary>"HH:mm". If End is earlier than Start, it runs past midnight.</summary>
    public string Start { get; set; } = "23:00";
    public string End { get; set; } = "07:00";
    /// <summary>"Quiet", "Balanced", "Cool" or "Custom" (uses Balance).</summary>
    public string Profile { get; set; } = "Quiet";
    public int Balance { get; set; } = 40;
    /// <summary>Highest speed Auto may use for case/radiator fans (null = no limit). Safety still overrides it.</summary>
    public int? MaxSpeed { get; set; }
    /// <summary>Kraken screen brightness while active (null = leave it).</summary>
    public int? ScreenBrightness { get; set; }
}

/// <summary>Auto setpoints for one kind of sensor.</summary>
public sealed class Setpoint
{
    /// <summary>At or below this, Auto runs fans at their minimum (quiet).</summary>
    public float IdleC { get; set; }
    /// <summary>Auto reaches 100% here. It's the temperature Auto works to stay under.</summary>
    public float MaxC { get; set; }
}

public sealed class AppConfig
{
    /// <summary>Bumped when defaults change, so older config files can be brought up to date once.</summary>
    public int ConfigVersion { get; set; } = 5;

    /// <summary>Written into backups only: a readable list of which sensor each fan follows.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<FanSummary>? FanSummary { get; set; }

    public int PollMs { get; set; } = 1000;

    // Auto setpoints by sensor type. Fans sit at minimum at/below Idle and scale up to 100% at Max.
    public Setpoint Cpu { get; set; } = new() { IdleC = 50, MaxC = 75 };
    /// <summary>Only used if you point a fan at a GPU sensor. GPU fans themselves are left to the graphics driver.</summary>
    public Setpoint Gpu { get; set; } = new() { IdleC = 50, MaxC = 80 };
    public Setpoint Liquid { get; set; } = new() { IdleC = 30, MaxC = 42 };
    /// <summary>Used when a fan follows some other sensor (board, SSD...).</summary>
    public Setpoint Other { get; set; } = new() { IdleC = 40, MaxC = 70 };

    /// <summary>Emergency: any sensor this far above its Max forces every fan to 100%, in every mode but System.</summary>
    public float EmergencyMarginC { get; set; } = 5;

    /// <summary>Max change in duty per second, up and down. Slow-down is gentler so fans don't hunt.</summary>
    public float RampUpPerSec { get; set; } = 10;
    public float RampDownPerSec { get; set; } = 2;
    /// <summary>Auto won't lower a fan until the source is this many degrees below where it raised it.</summary>
    public float HysteresisC { get; set; } = 2;
    /// <summary>Auto's calm ↔ responsive setting, 0–100 (100 = calmest). Smooths spiky temperatures and load,
    /// holds a speed for a while after raising it, and ignores tiny changes, so fans don't keep ramping up
    /// and down under a changing load. Safety near Max is never slowed down.</summary>
    public int Smoothness { get; set; } = 60;

    /// <summary>"Auto" = look for an NZXT Kraken; "Off" = this PC doesn't have one, don't look.</summary>
    public string KrakenMode { get; set; } = "Auto";

    /// <summary>Let Freedom Fan control graphics-card fans too (off: the graphics driver keeps them).</summary>
    public bool GpuFanControl { get; set; } = false;

    /// <summary>Auto learns how each fan affects its temperature and uses that (otherwise: setpoint curve only).</summary>
    public bool LearningEnabled { get; set; } = true;

    /// <summary>Auto's balance, 0 = quietest (runs closer to Max), 100 = coolest (aims for Idle).</summary>
    public int AutoBalance { get; set; } = 40;
    /// <summary>Optional: schedules that change how Auto behaves at set times (e.g. quiet at night).</summary>
    public bool SchedulesEnabled { get; set; }
    public List<ScheduleRule> Schedules { get; set; } = new();
    /// <summary>Optional: track each fan's speed over weeks to spot dust or a wearing fan.</summary>
    public bool HealthEnabled { get; set; }
    /// <summary>Quick profile: "Auto" (Auto does all the work: your normal setting, and schedules apply),
    /// or a fixed "Quiet", "Balanced" or "Cool" that holds until you switch back to Auto.</summary>
    public string Profile { get; set; } = "Auto";
    /// <summary>Optional: Ctrl+Alt+0 / 1 / 2 / 3 switch to Auto / Quiet / Balanced / Cool from anywhere.</summary>
    public bool ProfileHotkeys { get; set; }
    /// <summary>False on a fresh install: the control panel opens the first-run setup guide.</summary>
    public bool SetupDone { get; set; }
    /// <summary>Temperatures shown at the top of the window, in order. Null = the usual CPU / GPU / liquid ones.</summary>
    public List<string>? HeaderReadouts { get; set; }
    /// <summary>Warnings you chose not to see again (safety warnings can't be muted).</summary>
    public List<string> MutedAlerts { get; set; } = new();
    /// <summary>Optional Windows notifications (shown by the tray icon).</summary>
    public bool NotifyEnabled { get; set; }
    public bool NotifyTemps { get; set; } = true;
    public bool NotifyFanStops { get; set; } = true;
    public bool NotifyHealth { get; set; } = true;

    /// <summary>Kraken models we haven't verified are read-only unless this is turned on.</summary>
    public bool AllowUnknownKraken { get; set; } = false;

    /// <summary>Look of the control panel: preset, top-bar style and any colours you changed.</summary>
    public ThemeConfig Theme { get; set; } = new();

    /// <summary>Kraken screen settings.</summary>
    public ScreenConfig Screen { get; set; } = new();

    /// <summary>Your own names for temperature sensors (sensor id → name).</summary>
    public Dictionary<string, string> SensorNames { get; set; } = new();
    /// <summary>Order of the fan cards, as arranged by dragging. Fans not listed go at the end.</summary>
    public List<string> FanOrder { get; set; } = new();

    /// <summary>Which sensor the taskbar tray icon shows. Null = the CPU.</summary>
    public string? TraySensorId { get; set; }

    /// <summary>Tray icon look: "Clear" (biggest, most readable number) or "Flag" (stars and stripes).</summary>
    public string TrayStyle { get; set; } = "Clear";

    /// <summary>Closing the window leaves Freedom Fan running in the tray.</summary>
    public bool MinimizeToTray { get; set; } = true;

    /// <summary>Look for a new Freedom Fan build on start and every 6 hours.</summary>
    public bool AutoCheckUpdates { get; set; } = true;

    public Dictionary<string, ChannelConfig> Channels { get; set; } = new();
}

public static class ConfigStore
{
    public static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FreedomFan");
    public static readonly string FilePath = Path.Combine(Dir, "config.json");

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppConfig Load()
    {
        // Carry settings over from the earlier "FanPilot" test builds.
        try
        {
            var legacy = Path.Combine(Path.GetDirectoryName(Dir)!, "FanPilot", "config.json");
            if (!File.Exists(FilePath) && File.Exists(legacy))
            {
                Directory.CreateDirectory(Dir);
                File.Copy(legacy, FilePath);
            }
        }
        catch { }

        try
        {
            if (File.Exists(FilePath))
            {
                var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(FilePath), Json)
                          ?? throw new InvalidDataException("The settings file is empty.");
                var text = File.ReadAllText(FilePath);
                if (!text.Contains("\"ConfigVersion\""))
                {
                    // v1 → v2: CPU Max default went from 85 °C to 75 °C.
                    if (cfg.Cpu.MaxC == 85) cfg.Cpu.MaxC = 75;
                    cfg.ConfigVersion = 2;
                }
                if (cfg.ConfigVersion < 3 || !text.Contains("\"ConfigVersion\""))
                {
                    // v3: the redesigned, more readable "Clear" tray icon becomes the default.
                    cfg.TrayStyle = "Clear";
                    cfg.ConfigVersion = 3;
                    try { Save(cfg); } catch { }
                }
                if (cfg.ConfigVersion < 5)
                {
                    // v5: first-run setup guide. Anyone upgrading has already set things up.
                    cfg.SetupDone = true;
                }
                if (cfg.ConfigVersion < 4)
                {
                    // v4: "Auto" profile added. The old "Balanced" meant "my normal setting", which is now "Auto".
                    if (cfg.Profile == "Balanced") cfg.Profile = "Auto";
                    cfg.ConfigVersion = 4;
                }
                if (cfg.ConfigVersion < 5) { cfg.ConfigVersion = 5; try { Save(cfg); } catch { } }
                return cfg;
            }
        }
        catch (Exception ex)
        {
            return Recover(ex);
        }
        return new AppConfig();
    }

    static string LastGoodPath => Path.Combine(Dir, "config.lastgood.json");

    /// <summary>Set when the settings file couldn't be read at startup; shown as a warning in the window.</summary>
    public static string? LoadProblem { get; private set; }

    /// <summary>
    /// Safe start: the settings file is damaged (a crash or power cut mid-save, a bad edit). Keep a copy of it,
    /// then use the last copy that saved cleanly, or else safe defaults (every fan on BIOS control).
    /// </summary>
    static AppConfig Recover(Exception why)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        try { File.Copy(FilePath, Path.Combine(Dir, $"config.damaged-{stamp}.json"), overwrite: true); } catch { }
        try
        {
            if (File.Exists(LastGoodPath))
            {
                var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(LastGoodPath), Json)
                          ?? throw new InvalidDataException("empty");
                var when = File.GetLastWriteTime(LastGoodPath);
                try { Save(cfg); } catch { }
                LoadProblem = $"Your settings file was damaged ({why.GetType().Name}), so Freedom Fan restored your settings from {when:d MMM, h:mm tt}. "
                              + "Changes made after that may need redoing.";
                ErrorLog.Add("Safe start: " + LoadProblem);
                return cfg;
            }
        }
        catch { }
        LoadProblem = "Your settings file was damaged and there was no good copy to restore, so Freedom Fan started with safe defaults: "
                      + "every fan is on BIOS control. Restore a backup in Settings → Updates & backup, or run the setup guide in Settings → General.";
        ErrorLog.Add("Safe start: " + LoadProblem + $" ({why.Message})");
        var fresh = new AppConfig { SetupDone = true };   // don't pop the first-run guide over the warning
        try { Save(fresh); } catch { }
        return fresh;
    }

    public static void Save(AppConfig cfg)
    {
        Directory.CreateDirectory(Dir);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, Json));
        File.Move(tmp, FilePath, overwrite: true);
        // keep a known-good copy for safe start
        try { File.Copy(FilePath, LastGoodPath, overwrite: true); } catch { }
    }
}
