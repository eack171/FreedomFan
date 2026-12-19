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
    /// <summary>Lowest duty the app will ever command (except System). Pumps are clamped to at least 30.</summary>
    public float? MinPercent { get; set; }
    /// <summary>Auto curve used until the learning controller lands.</summary>
    public List<CurvePoint>? Curve { get; set; }
}

public sealed class AppConfig
{
    public int PollMs { get; set; } = 1000;

    public float CpuCriticalC { get; set; } = 90;
    public float GpuCriticalC { get; set; } = 87;
    public float LiquidCriticalC { get; set; } = 55;

    /// <summary>Max change in duty per second, up and down. Slow-down is gentler so fans don't hunt.</summary>
    public float RampUpPerSec { get; set; } = 10;
    public float RampDownPerSec { get; set; } = 2;
    /// <summary>Auto won't lower a fan until the source is this many degrees below where it raised it.</summary>
    public float HysteresisC { get; set; } = 2;

    /// <summary>Kraken models we haven't verified are read-only unless this is turned on.</summary>
    public bool AllowUnknownKraken { get; set; } = false;

    public Dictionary<string, ChannelConfig> Channels { get; set; } = new();
}

public static class ConfigStore
{
    public static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FanPilot");
    public static readonly string FilePath = Path.Combine(Dir, "config.json");

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(FilePath), Json) ?? new AppConfig();
        }
        catch
        {
            // Corrupt config: keep a copy and start fresh (all fans in System mode = safe).
            try { File.Copy(FilePath, FilePath + ".bad", overwrite: true); } catch { }
        }
        return new AppConfig();
    }

    public static void Save(AppConfig cfg)
    {
        Directory.CreateDirectory(Dir);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, Json));
        File.Move(tmp, FilePath, overwrite: true);
    }
}
