using System.Runtime.InteropServices;
using HidSharp;
using Microsoft.Win32.SafeHandles;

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
/// Freedom Fan uses that on purpose: every curve it sends is flat at the requested duty but ramps to
/// 100% near the emergency liquid temperature (liquid Max + margin). If Freedom Fan crashes or is killed, the cooler's own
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
    bool _zeroPrefix;          // some Windows HID stacks want a 0x00 report-id byte in front
    bool _useControl;          // send commands as HID SET_REPORT on the control pipe instead of WriteFile
    bool _writeOk = true;      // false = monitor-only (we can hear the Kraken but it won't take commands)
    SafeFileHandle? _ctrl;
    public string? LastProbe { get; private set; }

    [DllImport("hid.dll", SetLastError = true)]
    static extern bool HidD_SetOutputReport(SafeFileHandle h, byte[] buf, int len);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
    int _failures;
    readonly object _io = new();

    public string Name => DeviceName ?? "NZXT Kraken";
    public string? DeviceName { get; private set; }
    public int? ProductId { get; private set; }
    public string? Firmware { get; private set; }
    public bool Verified { get; private set; }
    public bool Connected => _stream != null;
    public string? Error { get; private set; }

    public IReadOnlyList<IFanChannel> Channels => _channels;
    public IReadOnlyList<ITempSensor> Sensors => _sensors;

    internal float? LiquidC;
    internal int? PumpRpm, FanRpm;
    internal float? PumpDuty, FanDuty;

    public KrakenBackend(Func<AppConfig> cfg, ILogger log) { _cfg = cfg; _log = log; }

    public void Open() => TryConnect();

    /// <summary>
    /// Windows can list one Kraken as several HID interfaces. Try each one (and both report framings)
    /// until one answers a status request. Safe to call again later, e.g. after NZXT CAM is closed.
    /// </summary>
    public bool TryConnect()
    {
        if (_stream != null) return true;

        var candidates = DeviceList.Local.GetHidDevices(NzxtVid)
            .Where(d => KnownPids.ContainsKey(d.ProductID) || SafeName(d).Contains("Kraken", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(d => KnownPids.ContainsKey(d.ProductID))
            .ThenByDescending(d => SafeLen(d.GetMaxOutputReportLength))
            .ToList();
        if (candidates.Count == 0) { Error = "No NZXT Kraken found on USB. Check the pump's USB cable to the motherboard."; return false; }

        var tried = new List<string>();
        foreach (var dev in candidates)
        {
            int outLen = SafeLen(dev.GetMaxOutputReportLength), inLen = SafeLen(dev.GetMaxInputReportLength);
            string desc = $"0x{dev.ProductID:X4} in={inLen} out={outLen}";
            if (outLen <= 0 || inLen <= 0) { tried.Add(desc + ": not a control interface"); continue; }

            var oc = new OpenConfiguration();
            oc.SetOption(OpenOption.Exclusive, false);
            if (!dev.TryOpen(oc, out var stream)) { tried.Add(desc + ": in use by another program"); continue; }
            stream.ReadTimeout = 1000;
            stream.WriteTimeout = 2000;

            _stream = stream; _outLen = outLen; _zeroPrefix = false;

            // 1) Just listen: many Krakens stream status reports on their own.
            var heard = Listen(1500);
            bool hearsStatus = heard.Any(r => r.Length > 1 && r[0] == 0x75 && r[1] == 0x01);
            LastProbe = "heard: " + (heard.Count == 0 ? "nothing" :
                string.Join(", ", heard.Take(6).Select(r => BitConverter.ToString(r, 0, Math.Min(6, r.Length)))));

            // 2) Commands over the interrupt pipe (WriteFile), then 3) over the control pipe (SET_REPORT).
            foreach (bool control in new[] { false, true })
            {
                _useControl = control;
                string how = control ? "control pipe" : "interrupt pipe";
                try
                {
                    if (control) OpenControlHandle(dev.DevicePath);
                    Write(0x70, 0x02, 0x01, 0xB8, 0x01);
                    Write(0x70, 0x01);
                    Write(0x74, 0x01);
                    if (ReadUntil(0x75, 0x01, out _) != null)
                    {
                        _writeOk = true;
                        OnConnected(dev);
                        return true;
                    }
                    tried.Add($"{desc} {how}: sent, no reply");
                }
                catch (Exception ex)
                {
                    tried.Add($"{desc} {how}: {ex.Message}");
                }
            }

            // 4) Couldn't command it, but it talks: connect read-only so you at least get liquid temp and pump RPM.
            if (hearsStatus)
            {
                _writeOk = false; _useControl = false;
                OnConnected(dev);
                Error = "The Kraken is sending readings, but it isn't accepting speed commands yet, so it's shown read-only. " +
                        "Please send the diagnostics again. Details: " + string.Join(" | ", tried) + " | " + LastProbe;
                return true;
            }
            tried.Add(LastProbe);
            _stream = null;
            try { stream.Dispose(); } catch { }
            _ctrl?.Dispose(); _ctrl = null; _useControl = false;
        }

        var nzxt = NzxtProcesses();
        Error = "Found the Kraken but it didn't answer. " +
                (nzxt.Count > 0 ? $"NZXT software is still running ({string.Join(", ", nzxt)}): quit it from the tray or Task Manager. " : "") +
                "Freedom Fan keeps retrying every 10 s. Details: " + string.Join(" | ", tried);
        _log.LogWarning("Kraken connect failed: {Err}", Error);
        return false;
    }

    void OpenControlHandle(string path)
    {
        _ctrl?.Dispose();
        _ctrl = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (_ctrl.IsInvalid) throw new IOException($"couldn't open control handle (error {Marshal.GetLastWin32Error()})");
    }

    /// <summary>Collect whatever input reports arrive within the given time, without sending anything.</summary>
    List<byte[]> Listen(int ms)
    {
        var got = new List<byte[]>();
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        int old = _stream!.ReadTimeout;
        _stream.ReadTimeout = 300;
        try
        {
            while (DateTime.UtcNow < until && got.Count < 20)
            {
                try { got.Add(_stream.Read()); } catch (TimeoutException) { }
            }
        }
        catch { }
        finally { _stream.ReadTimeout = old; }
        return got;
    }

    void OnConnected(HidDevice dev)
    {
        ProductId = dev.ProductID;
        Verified = KnownPids.TryGetValue(dev.ProductID, out var known);
        DeviceName = known ?? SafeName(dev);
        _failures = 0;
        Error = null;

        if (_writeOk) try
        {
            Write(0x10, 0x01);
            var fw = ReadUntil(0x11, 0x01, out var o);
            if (fw != null) Firmware = $"{fw[o + 17]}.{fw[o + 18]}.{fw[o + 19]}";
        }
        catch { }

        bool canControl = Verified || _cfg().AllowUnknownKraken;
        if (!canControl)
            Error = $"Unrecognised Kraken (USB id 0x{dev.ProductID:X4}). Showing readings only. " +
                    "Turn on 'Allow unknown Kraken' in Settings to try controlling it.";

        if (_channels.Count == 0)
        {
            _sensors.Add(new LiquidSensor(this));
            _channels.Add(new KrakenChannel(this, channel: 0x01, isPump: true, canControl && _writeOk));
            _channels.Add(new KrakenChannel(this, channel: 0x02, isPump: false, canControl && _writeOk));
        }
        foreach (var c in _channels.OfType<KrakenChannel>()) c.ResetWriteState();
        _log.LogInformation("Kraken: {Name} pid=0x{Pid:X4} fw={Fw} verified={V} zeroPrefix={Z}",
            DeviceName, ProductId, Firmware, Verified, _zeroPrefix);
        Update();
    }

    public static List<string> NzxtProcesses()
    {
        try
        {
            return System.Diagnostics.Process.GetProcesses()
                .Select(p => p.ProcessName)
                .Where(n => n.Contains("NZXT", StringComparison.OrdinalIgnoreCase) || n.Equals("CAM", StringComparison.OrdinalIgnoreCase))
                .Distinct().ToList();
        }
        catch { return new(); }
    }

    /// <summary>Every NZXT HID interface Windows reports, for the "Copy diagnostics" button.</summary>
    public static string HidReport()
    {
        try
        {
            var all = DeviceList.Local.GetHidDevices(NzxtVid).ToList();
            if (all.Count == 0) return "NZXT HID devices: none";
            return "NZXT HID devices:\n" + string.Join("\n", all.Select(d =>
                $"  pid=0x{d.ProductID:X4} rel={d.ReleaseNumberBcd:X4} name='{SafeName(d)}' " +
                $"in={SafeLen(d.GetMaxInputReportLength)} out={SafeLen(d.GetMaxOutputReportLength)} " +
                $"feat={SafeLen(d.GetMaxFeatureReportLength)} path={d.DevicePath}"));
        }
        catch (Exception ex) { return "NZXT HID devices: error " + ex.Message; }
    }

    // ---------- LCD screen (Kraken 2023, firmware 2.x) ----------
    // Protocol from liquidctl's kraken3 driver:
    //   brightness + rotation:  30 02 01 <brightness 0-100> 00 00 01 <rotation 0-3>
    //   built-in liquid screen: 38 01 02 00
    //   picture:  36 01 00 01 06 (HID)  →  bulk: 12-byte magic + 06 00 00 00 + length (LE)  →  bulk: RGB565 pixels
    //             →  36 02 (HID).  The very first picture after start-up has to be sent twice.

    public int ScreenSize => 240;
    public bool ScreenSupported => Connected && _writeOk && ProductId == 0x300E && Firmware?.StartsWith("2.") == true;
    public string? ScreenUnsupportedReason =>
        !Connected ? "The Kraken isn't connected."
        : !_writeOk ? "The Kraken is read-only right now."
        : ProductId != 0x300E ? "Screen control currently supports the Kraken (2023) only."
        : Firmware?.StartsWith("2.") != true ? $"Screen control needs Kraken firmware 2.x (yours: {Firmware ?? "unknown"})."
        : null;

    static readonly byte[] BulkMagic = { 0x12, 0xFA, 0x01, 0xE8, 0xAB, 0xCD, 0xEF, 0x98, 0x76, 0x54, 0x32, 0x10 };

    internal void LcdSetBrightnessRotation(int brightness, int rotationQuarterTurns)
    {
        lock (_io) Write(0x30, 0x02, 0x01, (byte)Math.Clamp(brightness, 0, 100), 0x00, 0x00, 0x01, (byte)(rotationQuarterTurns & 3));
    }

    internal void LcdLiquidMode()
    {
        lock (_io) { Write(0x38, 0x01, 0x02, 0x00); ReadReply(); }
    }

    internal void LcdSendFrame(WinUsbBulk bulk, byte[] rgb565, bool twice)
    {
        var header = new byte[20];
        BulkMagic.CopyTo(header, 0);
        header[12] = 0x06;
        BitConverter.GetBytes(rgb565.Length).CopyTo(header, 16);
        lock (_io)
        {
            for (int n = 0; n < (twice ? 2 : 1); n++)
            {
                Write(0x36, 0x01, 0x00, 0x01, 0x06);
                ReadReply();
                bulk.Write(header);
                bulk.Write(rgb565);
                Write(0x36, 0x02);
                ReadReply();
            }
        }
    }

    /// <summary>Reads the device's answer to a command, skipping status reports. Gives up quickly.</summary>
    void ReadReply()
    {
        int old = _stream!.ReadTimeout;
        _stream.ReadTimeout = 150;
        var until = DateTime.UtcNow.AddMilliseconds(400);
        try
        {
            while (DateTime.UtcNow < until)
            {
                byte[] r;
                try { r = _stream.Read(); } catch (TimeoutException) { return; }
                int o = r.Length > 1 && r[0] == 0 ? 1 : 0;
                if (r.Length > o && r[o] != 0x75) return;
            }
        }
        finally { _stream.ReadTimeout = old; }
    }

    static int SafeLen(Func<int> f) { try { return f(); } catch { return 0; } }

    public void Update()
    {
        if (_stream == null) return;
        try
        {
            byte[]? r; int o;
            lock (_io)
            {
                if (_writeOk) Write(0x74, 0x01);
                r = ReadUntil(0x75, 0x01, out o);
            }
            if (r == null) throw new TimeoutException("no status reply");
            LiquidC = r[o + 15] + r[o + 16] / 10f;
            PumpRpm = r[o + 17] | (r[o + 18] << 8);
            PumpDuty = r[o + 19];
            FanRpm = r[o + 23] | (r[o + 24] << 8);
            FanDuty = r[o + 25];
            _failures = 0;
            if (Error?.StartsWith("Lost") == true) Error = null;
        }
        catch (Exception ex)
        {
            LiquidC = null; PumpRpm = null; FanRpm = null; PumpDuty = null; FanDuty = null;
            Error = "Lost contact with the Kraken: " + ex.Message;
            // After a few misses, drop the connection so the retry loop reconnects cleanly.
            if (++_failures >= 5)
            {
                try { _stream.Dispose(); } catch { }
                _stream = null;
            }
        }
    }

    /// <summary>40-point liquid-temp curve: flat at duty, then ramps to 100% over the last 7 °C before critical.</summary>
    internal void SendSafetyCurve(byte channel, float duty)
    {
        var c = _cfg();
        float crit = Math.Clamp(c.Liquid.MaxC + c.EmergencyMarginC, 40, 60);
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
            int at = _zeroPrefix ? 1 : 0;
            Array.Copy(data, 0, buf, at, Math.Min(data.Length, buf.Length - at));
            if (_useControl)
            {
                if (_ctrl == null || !HidD_SetOutputReport(_ctrl, buf, buf.Length))
                    throw new IOException($"SET_REPORT failed (error {Marshal.GetLastWin32Error()})");
            }
            else _stream!.Write(buf);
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
        _ctrl?.Dispose();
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

        public void ResetWriteState() { _lastDuty = -1; _system = false; _lastWrite = DateTime.MinValue; }

        public void SetDuty(float percent)
        {
            if (!canControl || !k.Connected) return;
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
            if (!canControl || _system || !k.Connected) return;
            k.SendSystemCurve(channel, isPump);
            _system = true; _lastDuty = -1; _lastWrite = DateTime.UtcNow;
        }
    }
}
