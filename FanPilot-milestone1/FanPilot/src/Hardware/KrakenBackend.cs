using HidSharp;

namespace FanPilot.Hardware;

/// <summary>
/// Direct USB HID driver for NZXT Kraken Z3 / 2023 / 2024-family coolers (pump + the fan header on the pump).
///
/// Protocol ported from liquidctl's kraken3 driver and the Linux nzxt-kraken3 hwmon driver:
///   init:            70 02 01 B8 01   then   70 01
///   status request:  74 01            -> reply starts 75 01
///       [15] liquid °C (int)  [16] tenths
///       [17..18] pump rpm (LE)  [19] pump duty %
///       [23..24] fan rpm (LE)   [25] fan duty %
///   set curve:       72 CH 00 00 + 40 duty bytes for liquid temps 20..59 °C   (CH: 01 pump, 02 fan)
///
/// The Kraken only understands liquid-temperature curves, so a "fixed" duty is sent as a curve.
/// FanPilot uses that on purpose: every curve it sends is flat at the requested duty but ramps to
/// 100% near the critical liquid temperature. If FanPilot crashes or is killed, the cooler's own
/// firmware still enforces that safety ramp.
///
/// IMPORTANT: NZXT CAM must be closed. CAM holds the device and blocks other software.
/// </summary>
public sealed class KrakenBackend : IHardwareBackend
{
    const int NzxtVid = 0x1E71;

    // Product ids with this protocol. "Verified" = known to liquidctl/Linux driver.
    static readonly Dictionary<int, string> KnownPids = new()
    {
        [0x3008] = "Kraken Z3",
        [0x300E] = "Kraken (2023)",
        [0x300C] = "Kraken Elite (2023)",
        [0x3012] = "Kraken Elite RGB (2024)",
    };

    readonly Func<AppConfig> _cfg;
    readonly ILogger _log;
    readonly List<IFanChannel> _channels = new();
    readonly List<ITempSensor> _sensors = new();
    HidStream? _stream;
    int _outLen = 64;
    readonly object _io = new();

    public string Name => DeviceName ?? "NZXT Kraken";
    public string? DeviceName { get; private set; }
    public int? ProductId { get; private set; }
    public string? Firmware { get; private set; }
    public bool Verified { get; private set; }
    public string? Error { get; private set; }

    public IReadOnlyList<IFanChannel> Channels => _channels;
    public IReadOnlyList<ITempSensor> Sensors => _sensors;

    internal float? LiquidC;
    internal int? PumpRpm, FanRpm;
    internal float? PumpDuty, FanDuty;

    public KrakenBackend(Func<AppConfig> cfg, ILogger log) { _cfg = cfg; _log = log; }

    public void Open()
    {
        var dev = DeviceList.Local.GetHidDevices(NzxtVid)
            .Where(d => SafeName(d).Contains("Kraken", StringComparison.OrdinalIgnoreCase) || KnownPids.ContainsKey(d.ProductID))
            .OrderByDescending(d => KnownPids.ContainsKey(d.ProductID))
            .FirstOrDefault();
        if (dev == null) { Error = "No NZXT Kraken found on USB."; return; }

        ProductId = dev.ProductID;
        Verified = KnownPids.TryGetValue(dev.ProductID, out var known);
        DeviceName = known ?? SafeName(dev);

        var cfg = new OpenConfiguration();
        cfg.SetOption(OpenOption.Exclusive, false);
        if (!dev.TryOpen(cfg, out _stream))
        {
            Error = "Couldn't open the Kraken. Close NZXT CAM (including its tray icon) and restart FanPilot.";
            return;
        }
        _stream.ReadTimeout = 500;
        _stream.WriteTimeout = 500;
        _outLen = Math.Max(64, dev.GetMaxOutputReportLength());

        Write(0x70, 0x02, 0x01, 0xB8, 0x01);
        Write(0x70, 0x01);
        Write(0x10, 0x01);
        var fw = ReadUntil(0x11, 0x01, out var o);
        if (fw != null) Firmware = $"{fw[o + 17]}.{fw[o + 18]}.{fw[o + 19]}";

        bool canControl = Verified || _cfg().AllowUnknownKraken;
        if (!canControl)
            Error = $"Unrecognised Kraken (USB id 0x{dev.ProductID:X4}). Showing readings only. " +
                    "Turn on 'Allow unknown Kraken' in Settings to try controlling it.";

        _sensors.Add(new LiquidSensor(this));
        _channels.Add(new KrakenChannel(this, channel: 0x01, isPump: true, canControl));
        _channels.Add(new KrakenChannel(this, channel: 0x02, isPump: false, canControl));
        _log.LogInformation("Kraken: {Name} pid=0x{Pid:X4} fw={Fw} verified={V}", DeviceName, ProductId, Firmware, Verified);
        Update();
    }

    public void Update()
    {
        if (_stream == null) return;
        try
        {
            Write(0x74, 0x01);
            var r = ReadUntil(0x75, 0x01, out var o);
            if (r == null) { LiquidC = null; return; }
            LiquidC = r[o + 15] + r[o + 16] / 10f;
            PumpRpm = r[o + 17] | (r[o + 18] << 8);
            PumpDuty = r[o + 19];
            FanRpm = r[o + 23] | (r[o + 24] << 8);
            FanDuty = r[o + 25];
            Error = Error?.StartsWith("Lost") == true ? null : Error;
        }
        catch (Exception ex)
        {
            LiquidC = null; PumpRpm = null; FanRpm = null;
            Error = "Lost contact with the Kraken: " + ex.Message;
        }
    }

    /// <summary>40-point liquid-temp curve: flat at duty, then ramps to 100% over the last 7 °C before critical.</summary>
    internal void SendSafetyCurve(byte channel, float duty)
    {
        float crit = _cfg().LiquidCriticalC;
        var msg = new byte[4 + 40];
        msg[0] = 0x72; msg[1] = channel;
        for (int i = 0; i < 40; i++)
        {
            float t = 20 + i;
            float ramp = t >= crit ? 100 : t <= crit - 7 ? 0 : (t - (crit - 7)) / 7f * 100f;
            msg[4 + i] = (byte)Math.Clamp(MathF.Round(Math.Max(duty, ramp)), 0, 100);
        }
        Write(msg);
    }

    /// <summary>What "System" means for the Kraken: a sensible curve the cooler runs on its own.</summary>
    internal void SendSystemCurve(byte channel, bool isPump)
    {
        var msg = new byte[4 + 40];
        msg[0] = 0x72; msg[1] = channel;
        for (int i = 0; i < 40; i++)
        {
            float t = 20 + i;
            // Pump: 60% up to 35 °C, 100% by 45 °C. Fans: 30% up to 30 °C, 100% by 45 °C.
            float lo = isPump ? 60 : 30, start = isPump ? 35 : 30, end = 45;
            float d = t <= start ? lo : t >= end ? 100 : lo + (t - start) / (end - start) * (100 - lo);
            msg[4 + i] = (byte)MathF.Round(d);
        }
        Write(msg);
    }

    void Write(params byte[] data)
    {
        lock (_io)
        {
            var buf = new byte[_outLen];
            Array.Copy(data, buf, Math.Min(data.Length, buf.Length));
            _stream!.Write(buf);
        }
    }

    /// <summary>Reads reports until one starts with (a, b). Handles HidSharp's leading report-id byte.</summary>
    byte[]? ReadUntil(byte a, byte b, out int offset)
    {
        offset = 0;
        lock (_io)
        {
            for (int tries = 0; tries < 8; tries++)
            {
                byte[] r;
                try { r = _stream!.Read(); } catch (TimeoutException) { return null; }
                if (r.Length > 1 && r[0] == a && r[1] == b) { offset = 0; return r.Length >= 40 ? r : null; }
                if (r.Length > 2 && r[0] == 0 && r[1] == a && r[2] == b) { offset = 1; return r.Length >= 41 ? r : null; }
            }
        }
        return null;
    }

    static string SafeName(HidDevice d)
    {
        try { return d.GetProductName() ?? ""; } catch { return ""; }
    }

    public void Dispose()
    {
        if (_stream != null)
        {
            foreach (var c in _channels) { try { c.ReleaseToSystem(); } catch { } }
            _stream.Dispose();
        }
    }

    sealed class LiquidSensor(KrakenBackend k) : ITempSensor
    {
        public string Id => "kraken/liquid";
        public string Name => "Kraken · Liquid";
        public SensorKind Kind => SensorKind.Liquid;
        public float? ValueC => k.LiquidC;
    }

    sealed class KrakenChannel(KrakenBackend k, byte channel, bool isPump, bool canControl) : IFanChannel
    {
        // The Kraken can lock up if curves are sent too often, so throttle writes.
        static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(2);
        DateTime _lastWrite = DateTime.MinValue;
        int _lastDuty = -1;
        bool _system;

        public string Id => isPump ? "kraken/pump" : "kraken/fan";
        public string DefaultName => isPump ? "Kraken pump" : "Radiator fans";
        public bool IsPump => isPump;
        public bool Controllable => canControl;
        public int? Rpm => isPump ? k.PumpRpm : k.FanRpm;
        public float? DutyPercent => isPump ? k.PumpDuty : k.FanDuty;

        public void SetDuty(float percent)
        {
            if (!canControl) return;
            int d = (int)MathF.Round(Math.Clamp(percent, 0, 100));
            var now = DateTime.UtcNow;
            bool bigJumpUp = d - _lastDuty >= 10;
            if (!_system && d == _lastDuty) return;
            if (!_system && !bigJumpUp && now - _lastWrite < MinInterval) return;
            k.SendSafetyCurve(channel, d);
            _lastDuty = d; _lastWrite = now; _system = false;
        }

        public void ReleaseToSystem()
        {
            if (!canControl || _system) return;
            k.SendSystemCurve(channel, isPump);
            _system = true; _lastDuty = -1; _lastWrite = DateTime.UtcNow;
        }
    }
}
