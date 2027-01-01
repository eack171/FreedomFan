using LibreHardwareMonitor.Hardware;

namespace FanPilot.Hardware;

/// <summary>
/// Motherboard fan headers (Super I/O chip) plus CPU/GPU/board temperatures, via LibreHardwareMonitorLib.
/// The NZXT controller support in LHM is deliberately left OFF so it doesn't fight our own Kraken driver.
/// </summary>
public sealed class MotherboardBackend : IHardwareBackend
{
    readonly Computer _computer = new()
    {
        IsMotherboardEnabled = true,
        IsCpuEnabled = true,
        IsGpuEnabled = true,
        IsControllerEnabled = false, // keep LHM's own NZXT support off; KrakenBackend owns the Kraken
    };

    readonly List<IFanChannel> _channels = new();
    readonly List<ITempSensor> _sensors = new();

    ISensor? _cpuLoad, _cpuPower;
    /// <summary>Total CPU load (%), used by Auto to know how hard the PC is working.</summary>
    public float? CpuLoad => _cpuLoad?.Value is float v && float.IsFinite(v) ? v : null;
    /// <summary>CPU package power (W), when the CPU reports it.</summary>
    public float? CpuPower => _cpuPower?.Value is float v && float.IsFinite(v) ? v : null;

    /// <summary>The graphics card's name, if there is one.</summary>
    public string? GpuName { get; private set; }

    public string Name => "Motherboard";
    public IReadOnlyList<IFanChannel> Channels => _channels;
    public IReadOnlyList<ITempSensor> Sensors => _sensors;

    public void Open()
    {
        _computer.Open();
        Update();

        foreach (var hw in AllHardware(_computer.Hardware))
        {
            foreach (var s in hw.Sensors)
            {
                if (s.SensorType == SensorType.Temperature)
                    _sensors.Add(new LhmTemp(s, Classify(hw, s)));
                if (hw.HardwareType == HardwareType.Cpu)
                {
                    if (s.SensorType == SensorType.Load && s.Name.Contains("Total", StringComparison.OrdinalIgnoreCase)) _cpuLoad ??= s;
                    if (s.SensorType == SensorType.Power && s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase)) _cpuPower ??= s;
                }
            }

            // Only Super I/O fan headers. GPU fans stay with the GPU driver for now.
            bool gpu = hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel;
            if (gpu) GpuName ??= hw.Name;
            if (hw.HardwareType != HardwareType.SuperIO && !gpu) continue;
            foreach (var ctl in hw.Sensors.Where(x => x.SensorType == SensorType.Control && x.Control != null))
            {
                var rpm = hw.Sensors.FirstOrDefault(x => x.SensorType == SensorType.Fan && x.Index == ctl.Index)
                          ?? (gpu ? hw.Sensors.FirstOrDefault(x => x.SensorType == SensorType.Fan) : null);
                _channels.Add(new SuperIoFan(hw, ctl, rpm, gpu));
            }
        }
    }

    public void Update()
    {
        foreach (var hw in _computer.Hardware) UpdateRecursive(hw);
    }

    static void UpdateRecursive(IHardware hw)
    {
        hw.Update();
        foreach (var sub in hw.SubHardware) UpdateRecursive(sub);
    }

    static IEnumerable<IHardware> AllHardware(IEnumerable<IHardware> roots)
    {
        foreach (var h in roots)
        {
            yield return h;
            foreach (var s in AllHardware(h.SubHardware)) yield return s;
        }
    }

    static SensorKind Classify(IHardware hw, ISensor s)
    {
        var n = s.Name.ToLowerInvariant();
        if (hw.HardwareType == HardwareType.Cpu &&
            (n.Contains("package") || n.Contains("tctl") || n.Contains("tdie") || n == "core (tctl/tdie)"))
            return SensorKind.Cpu;
        if ((hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel) &&
            (n == "gpu core" || n.Contains("edge")))
            return SensorKind.Gpu;
        return SensorKind.Other;
    }

    public void Dispose()
    {
        foreach (var c in _channels) { try { c.ReleaseToSystem(); } catch { } }
        _computer.Close();
    }

    sealed class LhmTemp(ISensor s, SensorKind kind) : ITempSensor
    {
        public string Id => s.Identifier.ToString();
        public string Name => $"{s.Hardware.Name} · {s.Name}";
        public SensorKind Kind => kind;
        public float? ValueC => s.Value is float v && !float.IsNaN(v) && v > -50 && v < 150 ? v : null;
    }

    /// <summary>A fan LibreHardwareMonitor can drive: a motherboard header, or (optionally) a graphics-card fan.</summary>
    sealed class SuperIoFan(IHardware hw, ISensor control, ISensor? rpm, bool isGpu) : IFanChannel
    {
        float? _lastSet;
        bool _released;
        bool _touched;   // GPU fans are only ever handed back if Freedom Fan actually changed them

        public string Id => control.Identifier.ToString();
        public string DefaultName => $"{hw.Name} · {control.Name}";
        public bool IsPump => false;
        public bool IsGpu => isGpu;
        public bool Controllable => true;
        public int? Rpm => rpm?.Value is float v && float.IsFinite(v) ? (int)v : null;
        public float? DutyPercent => control.Value is float v && float.IsFinite(v) ? v : null;

        public void SetDuty(float percent)
        {
            percent = Math.Clamp(percent, 0, 100);
            if (_lastSet is float last && Math.Abs(last - percent) < 0.5f) return;
            control.Control!.SetSoftware(percent);
            _lastSet = percent;
            _released = false;
            _touched = true;
        }

        public void ReleaseToSystem()
        {
            if (_released) return;
            // Never touch a GPU fan we haven't driven: that could reset a curve set in AMD/NVIDIA software.
            if (isGpu && !_touched) { _released = true; return; }
            control.Control!.SetDefault();
            _lastSet = null;
            _released = true;
        }
    }
}
