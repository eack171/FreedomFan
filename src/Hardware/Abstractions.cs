namespace FanPilot.Hardware;

public enum SensorKind { Cpu, Gpu, Liquid, Other }

public interface ITempSensor
{
    string Id { get; }
    string Name { get; }
    SensorKind Kind { get; }
    float? ValueC { get; }
}

public interface IFanChannel
{
    string Id { get; }
    string DefaultName { get; }
    bool IsPump { get; }
    /// <summary>A graphics-card fan (only used when GPU fan control is turned on in Settings).</summary>
    bool IsGpu => false;
    /// <summary>False when we can see the fan but aren't allowed to drive it (e.g. unverified device).</summary>
    bool Controllable { get; }
    int? Rpm { get; }
    float? DutyPercent { get; }
    /// <summary>Set a duty. Called at most once per tick; implementations may skip unchanged values.</summary>
    void SetDuty(float percent);
    /// <summary>Hand the fan back to the BIOS / device firmware.</summary>
    void ReleaseToSystem();
}

public interface IHardwareBackend : IDisposable
{
    string Name { get; }
    void Open();
    void Update();
    IReadOnlyList<IFanChannel> Channels { get; }
    IReadOnlyList<ITempSensor> Sensors { get; }
}
