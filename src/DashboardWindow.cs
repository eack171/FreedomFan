using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace FanPilot;

/// <summary>
/// Freedom Fan's desktop side: the control-panel window (WebView2, no browser) plus a taskbar tray icon
/// that shows a live temperature of your choice.
///  • Left-click the tray icon: open the window.  Right-click: pick the temperature, open, exit.
///  • Closing the window leaves Freedom Fan in the tray (if "Minimize to tray" is on). The window is
///    fully closed then, so only the tiny tray icon stays in memory.
/// </summary>
public static class DashboardWindow
{
    public const string ShowEventName = @"Local\FreedomFan.ShowWindow";

    /// <param name="startHidden">Start in the tray only (used at Windows login).</param>
    /// <param name="ownsEngine">This process runs the fan loop, so exiting hands fans back to BIOS/Kraken.</param>
    public static void Run(string url, bool startHidden = false, bool ownsEngine = false)
    {
        var ui = new Thread(() =>
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using var shell = new Shell(url, startHidden, ownsEngine);
            Application.Run(shell);
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
    }

    public static void Message(string text, bool error = false) =>
        MessageBox.Show(text, "Freedom Fan", MessageBoxButtons.OK, error ? MessageBoxIcon.Error : MessageBoxIcon.Information);

    sealed class Shell : ApplicationContext
    {
        static readonly Color Bg = Color.FromArgb(15, 17, 21);
        static readonly HttpClient Http = CreateHttp(TimeSpan.FromSeconds(3));

        /// <summary>HTTP client that carries the secret key, so the service accepts our changes.</summary>
        static HttpClient CreateHttp(TimeSpan timeout)
        {
            var h = new HttpClient { Timeout = timeout };
            if (ApiToken.TryRead() is { } t) h.DefaultRequestHeaders.Add(ApiToken.Header, t);
            return h;
        }

        readonly string _url;
        readonly bool _ownsEngine;
        readonly NotifyIcon _tray;
        readonly System.Windows.Forms.Control _marshal = new();
        readonly System.Windows.Forms.Timer _timer = new() { Interval = 2000 };
        readonly Icon? _appIcon;
        Form? _form;
        IntPtr _lastHicon;
        bool _balloonShown, _refreshing;

        List<(string Id, string Name, string Kind, float? Value)> _sensors = new();
        string? _traySensor;
        bool _minimizeToTray = true;
        string _trayStyle = "Flag";
        bool _goldTheme;
        readonly Dictionary<string, (float Idle, float Max)> _setpoints = new();
        DateTime _cfgAt = DateTime.MinValue, _updAt = DateTime.MinValue;
        string _profile = "Auto";
        bool _hotkeysWanted;
        long _lastNotice = -1;
        HotkeyWindow? _hotkeys;
        string? _updateTag, _notifiedTag;

        public Shell(string url, bool startHidden, bool ownsEngine)
        {
            _url = url;
            _ownsEngine = ownsEngine;
            // problems in the tray icon / window go to errors.log too, so Copy diagnostics can show them
            ErrorLog.StartWindow();
            Application.ThreadException += (_, e) => ErrorLog.Crash("the tray icon / window", e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception ex) ErrorLog.Crash("the tray icon / window", ex); };
            _marshal.CreateControl();
            try { _appIcon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }

            _tray = new NotifyIcon { Icon = _appIcon ?? SystemIcons.Application, Text = "Freedom Fan", Visible = true };
            _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };
            _tray.BalloonTipClicked += (_, _) => ShowWindow();
            _tray.ContextMenuStrip = new ContextMenuStrip();
            _tray.ContextMenuStrip.Opening += (_, _) => BuildMenu();

            _timer.Tick += async (_, _) => await RefreshAsync();
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => _marshal.BeginInvoke(UpdateTray);
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, _) => _marshal.BeginInvoke(UpdateTray);
            _timer.Start();
            _ = RefreshAsync();

            // A second launch (double-click while we're running) asks us to show the window.
            var listener = new Thread(() =>
            {
                using var ev = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
                while (true) { ev.WaitOne(); _marshal.BeginInvoke(ShowWindow); }
            }) { IsBackground = true };
            listener.Start();

            if (!startHidden) ShowWindow();
        }

        // ---------- tray ----------

        void BuildMenu()
        {
            var m = _tray.ContextMenuStrip!;
            m.Items.Clear();
            m.Items.Add(new ToolStripMenuItem("Open Freedom Fan", null, (_, _) => ShowWindow()) { Font = new Font(m.Font, FontStyle.Bold) });
            if (_updateTag != null)
                m.Items.Add(new ToolStripMenuItem($"Update available: {_updateTag} (open to install)", null, (_, _) => ShowWindow()));

            var prof = new ToolStripMenuItem("Profile");
            foreach (var (p, label, key) in new[] { ("Auto", "Auto (let Auto do all the work)", 0), ("Quiet", "Quiet", 1), ("Balanced", "Balanced", 2), ("Cool", "Cool", 3) })
            {
                var name = p;
                prof.DropDownItems.Add(new ToolStripMenuItem(label + (_hotkeysWanted ? $"\tCtrl+Alt+{key}" : ""),
                    null, async (_, _) => await SetProfile(name)) { Checked = _profile == name });
            }
            m.Items.Add(prof);

            var pick = new ToolStripMenuItem("Tray shows");
            var current = CurrentTraySensor();
            foreach (var s in _sensors.OrderBy(s => s.Kind == "Other").ThenBy(s => s.Name))
            {
                var id = s.Id;
                pick.DropDownItems.Add(new ToolStripMenuItem($"{s.Name}  ({Fmt(s.Value)})", null, async (_, _) => await ChooseSensor(id))
                {
                    Checked = id == current
                });
            }
            if (pick.DropDownItems.Count == 0) pick.DropDownItems.Add(new ToolStripMenuItem("(waiting for readings…)") { Enabled = false });
            m.Items.Add(pick);
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(new ToolStripMenuItem(
                _ownsEngine ? "Exit (fans go back to BIOS / Kraken control)" : "Close tray icon (fans stay controlled)",
                null, (_, _) => ExitAll()));
        }

        /// <summary>Diagnostics → Open log folder: File Explorer at the settings folder, with errors.log selected.</summary>
        static void OpenLogFolder()
        {
            try
            {
                var dir = ConfigStore.Dir;
                var log = Path.Combine(dir, "errors.log");
                var args = File.Exists(log) ? $"/select,\"{log}\"" : $"\"{dir}\"";
                Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
            }
            catch (Exception ex) { MessageBox.Show("Couldn't open the folder: " + ex.Message, "Freedom Fan"); }
        }

        /// <summary>The "Start it" button when the background service is down.</summary>
        async Task StartServiceAsync(WebView2 web)
        {
            string result;
            try
            {
                using var p = Process.Start(new ProcessStartInfo("sc.exe", "start FreedomFan")
                    { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
                var output = await p.StandardOutput.ReadToEndAsync();
                await p.WaitForExitAsync();
                // 1056 = already running: fine too
                result = p.ExitCode is 0 or 1056 ? "ok" : $"Windows said: {output.Trim().Split('\n').LastOrDefault()?.Trim()}";
            }
            catch (Exception ex) { result = ex.Message; }
            try { web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "serviceStart", result })); } catch { }
        }

        async Task SetProfile(string name)
        {
            try
            {
                var req = new HttpRequestMessage(HttpMethod.Post, _url + "/api/settings/patch")
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { profile = name }), System.Text.Encoding.UTF8, "application/json")
                };
                (await Http.SendAsync(req)).EnsureSuccessStatusCode();
                _profile = name;
                _cfgAt = DateTime.MinValue;
                _tray.ShowBalloonTip(2500, $"Profile: {name}",
                    name == "Quiet" ? "Fans run quieter; temperatures can sit a little higher."
                    : name == "Cool" ? "Fans keep everything as cool as they can."
                    : name == "Balanced" ? "A middle ground between quiet and cool."
                    : "Auto does all the work: your normal setting, and schedules apply.", ToolTipIcon.None);
            }
            catch (Exception ex) { _tray.ShowBalloonTip(3000, "Couldn't change the profile", ex.Message, ToolTipIcon.Warning); }
        }

        void ApplyHotkeys()
        {
            if (_hotkeysWanted && _hotkeys == null)
            {
                _hotkeys = new HotkeyWindow(id => _ = SetProfile(id switch { 1 => "Quiet", 2 => "Balanced", 3 => "Cool", _ => "Auto" }));
                // ids 1–3 = Ctrl+Alt+1–3; id 10 = Ctrl+Alt+0 (hotkey ids must be non-zero)
                var failed = new[] { 1, 2, 3 }.Where(i => !_hotkeys.Register(i, 0x30 + i)).ToList();
                if (!_hotkeys.Register(10, 0x30)) failed.Insert(0, 0);
                if (failed.Count > 0)
                    _tray.ShowBalloonTip(4000, "Some profile hotkeys are taken",
                        "Another program already uses " + string.Join(", ", failed.Select(i => $"Ctrl+Alt+{i}")) + ".", ToolTipIcon.Warning);
            }
            else if (!_hotkeysWanted && _hotkeys != null) { _hotkeys.Dispose(); _hotkeys = null; }
        }

        /// <summary>Shows new notifications from the engine (only made when notifications are on in Settings).</summary>
        void ShowNotices(JsonElement state)
        {
            if (!Has(state, "notices", out var n) || n.ValueKind != JsonValueKind.Array) return;
            var list = n.EnumerateArray().Select(e => (Id: Has(e, "id", out var i) ? i.GetInt64() : 0, Title: Str(e, "title") ?? "", Text: Str(e, "text") ?? "")).ToList();
            if (_lastNotice < 0) { _lastNotice = list.Count > 0 ? list.Max(x => x.Id) : 0; return; }   // don't replay old ones at start
            var fresh = list.Where(x => x.Id > _lastNotice).ToList();
            if (fresh.Count == 0) return;
            _lastNotice = fresh.Max(x => x.Id);
            var show = fresh[^1];
            _tray.ShowBalloonTip(8000, show.Title, fresh.Count > 1 ? show.Text + $" (+{fresh.Count - 1} more: open Freedom Fan)" : show.Text, ToolTipIcon.Warning);
        }

        async Task ChooseSensor(string id)
        {
            _traySensor = id;
            try
            {
                var req = new HttpRequestMessage(HttpMethod.Put, _url + "/api/tray")
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { sensorId = id }), System.Text.Encoding.UTF8, "application/json")
                };
                await Http.SendAsync(req);
            }
            catch { }
            UpdateTray();
        }

        string? CurrentTraySensor()
        {
            if (_traySensor != null && _sensors.Any(s => s.Id == _traySensor)) return _traySensor;
            var cpu = _sensors.FirstOrDefault(s => s.Kind == "Cpu");
            return cpu.Id ?? (_sensors.Count > 0 ? _sensors[0].Id : null);
        }

        async Task RefreshAsync()
        {
            if (_refreshing) return;
            _refreshing = true;
            try
            {
                if (DateTime.UtcNow - _cfgAt > TimeSpan.FromSeconds(30))
                {
                    using var cfg = JsonDocument.Parse(await Http.GetStringAsync(_url + "/api/config"));
                    var r = cfg.RootElement;
                    _traySensor = Str(r, "traySensorId");
                    _minimizeToTray = !Has(r, "minimizeToTray", out var mt) || mt.ValueKind != JsonValueKind.False;
                    _trayStyle = Str(r, "trayStyle") ?? "Flag";
                    _goldTheme = Has(r, "theme", out var th) && Str(th, "preset") == "gold";
                    _profile = Str(r, "profile") ?? "Auto";
                    _hotkeysWanted = Has(r, "profileHotkeys", out var hk) && hk.ValueKind == JsonValueKind.True;
                    ApplyHotkeys();
                    _setpoints.Clear();
                    foreach (var k in new[] { "Cpu", "Gpu", "Liquid", "Other" })
                        if (Has(r, k, out var sp)) _setpoints[k] = (Num(sp, "idleC"), Num(sp, "maxC"));
                    _cfgAt = DateTime.UtcNow;
                }

                if (DateTime.UtcNow - _updAt > TimeSpan.FromSeconds(30))
                {
                    _updAt = DateTime.UtcNow;
                    try
                    {
                        using var u = JsonDocument.Parse(await Http.GetStringAsync(_url + "/api/update"));
                        var ur = u.RootElement;
                        bool avail = Has(ur, "available", out var av) && av.ValueKind == JsonValueKind.True;
                        bool busy = Has(ur, "busy", out var bz) && bz.ValueKind == JsonValueKind.True;
                        _updateTag = avail && !busy ? Str(ur, "latest") : null;
                        _serviceDown = false;
                        RestartIfServiceIsNewer(Str(ur, "current"));
                        // Pop a notification once per new version, unless the window is already showing it.
                        if (_updateTag != null && _updateTag != _notifiedTag && _form == null)
                        {
                            _notifiedTag = _updateTag;
                            _tray.ShowBalloonTip(8000, $"Freedom Fan {_updateTag} is available",
                                $"You have {Str(ur, "current")}. Click here to open Freedom Fan and update with one click.", ToolTipIcon.Info);
                        }
                    }
                    catch { }
                }

                using var doc = JsonDocument.Parse(await Http.GetStringAsync(_url + "/api/state"));
                ShowNotices(doc.RootElement);
                _sensors = doc.RootElement.GetProperty("sensors").EnumerateArray()
                    .Select(e => (e.GetProperty("id").GetString()!, e.GetProperty("name").GetString()!,
                                  e.GetProperty("kind").GetString()!,
                                  e.GetProperty("value").ValueKind == JsonValueKind.Number ? (float?)e.GetProperty("value").GetSingle() : null))
                    .ToList();
                _serviceDown = false;
            }
            catch (Exception ex)
            {
                _sensors = new();
                _serviceDown = true;
                _updAt = DateTime.MinValue;   // when it's back (e.g. after an update), check its version straight away
                NoteFailure(ex);
            }
            finally { _refreshing = false; }
            if (!_serviceDown && _failingSince is DateTime fs)
            {
                ErrorLog.Add($"Tray: reading from the service works again after {(DateTime.UtcNow - fs).TotalSeconds:0} s.");
                _failingSince = null; _lastFailure = null;
            }
            UpdateTray();
        }

        DateTime? _failingSince;
        string? _lastFailure;
        DateTime _lastFailureLog;

        /// <summary>
        /// The tray shows "--" when it can't read temperatures from the service. Log why (once per kind of problem),
        /// and if it lasts a minute while the service still answers, restart the tray itself: a fresh start clears
        /// anything stuck on this side.
        /// </summary>
        void NoteFailure(Exception ex)
        {
            _failingSince ??= DateTime.UtcNow;
            var what = $"{ex.GetType().Name}: {ex.Message}";
            if (what != _lastFailure || DateTime.UtcNow - _lastFailureLog > TimeSpan.FromMinutes(5))
            {
                ErrorLog.Add("Tray couldn't read temperatures from the service", ex);
                _lastFailure = what; _lastFailureLog = DateTime.UtcNow;
            }
            if (_ownsEngine || _restartingSelf || DateTime.UtcNow - _failingSince.Value < TimeSpan.FromSeconds(60)) return;
            bool serviceAnswers;
            try
            {
                using var probe = new System.Net.Sockets.TcpClient();
                serviceAnswers = probe.ConnectAsync("127.0.0.1", new Uri(_url).Port).Wait(500) && probe.Connected;
            }
            catch { serviceAnswers = false; }
            if (!serviceAnswers) return;   // the service itself is down: the window offers to start it
            var exe = ServiceInstaller.InstalledExePath;
            if (!File.Exists(exe)) return;
            _restartingSelf = true;
            ErrorLog.Add("Tray: no temperatures for a minute although the service is running; restarting the tray.");
            try
            {
                bool windowOpen = _form != null && _form.Visible;
                Process.Start(new ProcessStartInfo(exe, $"{(windowOpen ? "" : "--tray ")}--updated-from {Environment.ProcessId}") { UseShellExecute = true });
                ExitAll();
            }
            catch (Exception e2) { _restartingSelf = false; ErrorLog.Add("Tray restart", e2); }
        }

        bool _serviceDown, _restartingSelf;
        static readonly int OwnBuild = typeof(Shell).Assembly.GetName().Version?.Build ?? 0;

        /// <summary>
        /// After an update the service restarts on the new version, but this tray icon (and the window) would keep
        /// running the old one. Start the new version and step aside, so they match.
        /// </summary>
        void RestartIfServiceIsNewer(string? serviceCurrent)
        {
            if (_ownsEngine || _restartingSelf || OwnBuild == 0) return;
            if (serviceCurrent is not string c || !c.StartsWith("build-") || !int.TryParse(c[6..], out var svc) || svc <= OwnBuild) return;
            var exe = ServiceInstaller.InstalledExePath;
            if (!File.Exists(exe)) return;
            _restartingSelf = true;
            ErrorLog.Add($"Tray: service is on build-{svc}, this window is build-{OwnBuild}; restarting it on the new version.");
            try
            {
                bool windowOpen = _form != null && _form.Visible;
                Process.Start(new ProcessStartInfo(exe, $"{(windowOpen ? "" : "--tray ")}--updated-from {Environment.ProcessId}") { UseShellExecute = true });
                ExitAll();
            }
            catch (Exception ex) { _restartingSelf = false; ErrorLog.Add("Tray restart after update", ex); }
        }

        // /api/config uses the default (PascalCase) names; accept either spelling.
        static bool Has(JsonElement e, string name, out JsonElement v)
        {
            foreach (var p in e.EnumerateObject())
                if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) { v = p.Value; return true; }
            v = default;
            return false;
        }
        static string? Str(JsonElement e, string p) => Has(e, p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static float Num(JsonElement e, string p) => Has(e, p, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : 0;
        static string Fmt(float? v) => v is float f ? $"{f:0.#}°" : "–";

        void UpdateTray()
        {
            var id = CurrentTraySensor();
            var s = _sensors.FirstOrDefault(x => x.Id == id);
            DrawIcon(s.Id == null ? null : s.Value, s.Kind ?? "Cpu");

            // Tooltip (Windows caps it at 127 characters): the chosen sensor, then CPU / GPU / liquid.
            var lines = new List<string> { "Freedom Fan" };
            if (s.Id != null) lines.Add($"{Short(s.Name)}: {Fmt(s.Value)}");
            foreach (var kind in new[] { "Cpu", "Gpu", "Liquid" })
            {
                var k = _sensors.FirstOrDefault(x => x.Kind == kind);
                if (k.Id != null && k.Id != s.Id) lines.Add($"{Short(k.Name)}: {Fmt(k.Value)}");
            }
            if (_sensors.Count == 0) lines.Add("Not connected");
            var text = string.Join("\n", lines);
            _tray.Text = text.Length > 127 ? text[..127] : text;
        }

        static string Short(string name)
        {
            var i = name.LastIndexOf('·');
            var n = i >= 0 ? name[(i + 1)..].Trim() : name;
            return n.Length > 28 ? n[..28] : n;
        }

        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        [DllImport("user32.dll")] static extern int GetSystemMetricsForDpi(int index, uint dpi);
        [DllImport("user32.dll")] static extern uint GetDpiForSystem();

        /// <summary>The tray's real icon size right now (follows Windows display scaling).</summary>
        static int TrayIconSize()
        {
            try { return Math.Clamp(GetSystemMetricsForDpi(49 /* SM_CXSMICON */, GetDpiForSystem()), 16, 64); }
            catch { return Math.Max(16, SystemInformation.SmallIconSize.Width); }
        }

        void DrawIcon(float? value, string kind)
        {
            int S = TrayIconSize();          // drawn at the exact pixel size, so it's sharp at any scaling
            var sp = _setpoints.TryGetValue(kind, out var x) ? x : (Idle: 50f, Max: 80f);
            bool hot = value is float hv && hv >= sp.Max;
            bool warm = value is float wv && wv > sp.Idle && !hot;
            string txt = value is float t ? (t >= 99.5f ? "99" : Math.Round(t).ToString("0")) : "--";

            using var bmp = new Bitmap(S, S);
            using (var g = Graphics.FromImage(bmp))
            {
                if (_trayStyle == "Flag") DrawFlagStyle(g, S, txt, value == null, warm, hot);
                else DrawClearStyle(g, S, txt, value == null, warm, hot, _goldTheme);
            }
            var h = bmp.GetHicon();
            _tray.Icon = Icon.FromHandle(h);
            if (_lastHicon != IntPtr.Zero) DestroyIcon(_lastHicon);
            _lastHicon = h;
        }

        static (FontFamily Family, FontStyle Style)? _digitFont;

        /// <summary>A tall, narrow font so two digits can be as big as possible: Bahnschrift (built into Windows 10/11).</summary>
        static (FontFamily, FontStyle) DigitFont()
        {
            if (_digitFont is { } f) return f;
            foreach (var (name, style) in new[] { ("Bahnschrift SemiBold SemiCondensed", FontStyle.Regular), ("Bahnschrift", FontStyle.Bold), ("Segoe UI", FontStyle.Bold) })
            {
                try { var fam = new FontFamily(name); _digitFont = (fam, style); return (fam, style); } catch { }
            }
            _digitFont = (FontFamily.GenericSansSerif, FontStyle.Bold);
            return _digitFont.Value;
        }

        /// <summary>
        /// "Clear" (default): the number as big as the icon allows, drawn as real pixel-aligned text so it's crisp,
        /// on a background whose colour is the status: navy = fine, amber = above Idle, red = at Max.
        /// A thin red-white stripe along the bottom keeps the flag theme where there's room for it.
        /// </summary>
        static void DrawClearStyle(Graphics g, int S, string txt, bool noData, bool warm, bool hot, bool gold = false)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color normalBg = gold ? Color.FromArgb(11, 10, 7) : Color.FromArgb(43, 42, 92);
            Color bg = noData ? Color.FromArgb(95, 95, 105) : hot ? Color.FromArgb(211, 47, 47) : warm ? Color.FromArgb(245, 183, 0) : normalBg;
            Color fg = warm ? Color.FromArgb(29, 28, 58) : gold && !hot ? Color.FromArgb(232, 199, 90) : Color.White;
            using var shape = Rounded(new Rectangle(0, 0, S - 1, S - 1), Math.Max(2, S / 8));
            g.SetClip(shape);
            using (var b = new SolidBrush(bg)) g.FillRectangle(b, 0, 0, S, S);

            int strip = 0;
            if (S >= 20)
            {
                strip = Math.Max(2, S / 10);
                int half = Math.Max(1, strip / 2);
                using var top = new SolidBrush(hot ? Color.White : gold ? Color.FromArgb(212, 175, 55) : Color.FromArgb(178, 34, 52));
                using var bottom = new SolidBrush(hot ? Color.FromArgb(153, 20, 26) : gold ? Color.FromArgb(249, 231, 159) : Color.White);
                g.FillRectangle(top, 0, S - strip, S, half);
                g.FillRectangle(bottom, 0, S - strip + half, S, strip - half);
            }

            // Find the biggest size whose actual ink fits, then draw it as hinted text centred on that ink.
            var (fam, style) = DigitFont();
            float availW = S - 1, availH = S - strip - 2;
            float em = S * 1.4f;
            RectangleF ink = RectangleF.Empty;
            for (; em > 5; em -= 0.5f)
            {
                using var p = new GraphicsPath();
                p.AddString(txt, fam, (int)style, em, new PointF(0, 0), StringFormat.GenericTypographic);
                ink = p.GetBounds();
                if (ink.Width <= availW && ink.Height <= availH) break;
            }
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var font = new Font(fam, em, style, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(fg);
            float x0 = (S - ink.Width) / 2f - ink.X, y0 = ((S - strip) - ink.Height) / 2f - ink.Y;
            g.DrawString(txt, font, brush, (float)Math.Round(x0), (float)Math.Round(y0), StringFormat.GenericTypographic);
        }

        /// <summary>"Flag": navy with two stars and red-white stripes along the bottom.</summary>
        static void DrawFlagStyle(Graphics g, int S, string txt, bool noData, bool warm, bool hot)
        {
            Color navy = Color.FromArgb(60, 59, 110), red = Color.FromArgb(178, 34, 52), alarm = Color.FromArgb(198, 40, 40);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.ScaleTransform(S / 32f, S / 32f);   // designed in a 32×32 grid, rendered at the real size
            using var shape = Rounded(new Rectangle(0, 0, 31, 31), 7);
            g.SetClip(shape);
            using (var b = new SolidBrush(noData ? Color.FromArgb(90, 90, 100) : hot ? alarm : navy))
                g.FillRectangle(b, 0, 0, 32, 32);
            Color s1 = hot ? Color.White : red, s2 = hot ? Color.FromArgb(153, 20, 26) : Color.White;
            for (int i = 0; i < 3; i++)
                using (var b = new SolidBrush(i % 2 == 0 ? s1 : s2))
                    g.FillRectangle(b, 0, 23 + i * 3, 32, 3);
            foreach (var cx in new[] { 4.5f, 27.5f })
                using (var st = StarPath(cx, 4.5f, 2.8f, 1.1f)) g.FillPath(Brushes.White, st);

            var (fam, style) = DigitFont();
            using var text = new GraphicsPath();
            text.AddString(txt, fam, (int)style, 20f, new PointF(0, 0), StringFormat.GenericTypographic);
            var area = new RectangleF(3f, 8f, 26f, 14f);
            var b0 = text.GetBounds();
            if (b0.Width > 0 && b0.Height > 0)
            {
                float k = Math.Min(area.Width / b0.Width, area.Height / b0.Height);
                using var fit = new Matrix();
                fit.Translate(area.X + area.Width / 2, area.Y + area.Height / 2);
                fit.Scale(k, k);
                fit.Translate(-(b0.X + b0.Width / 2), -(b0.Y + b0.Height / 2));
                text.Transform(fit);
            }
            using (var fill = new SolidBrush(warm ? Color.FromArgb(255, 209, 102) : Color.White))
                g.FillPath(fill, text);
        }

        static GraphicsPath StarPath(float cx, float cy, float ro, float ri)
        {
            var pts = new PointF[10];
            for (int k = 0; k < 10; k++)
            {
                double a = (-90 + k * 36) * Math.PI / 180;
                float r = k % 2 == 0 ? ro : ri;
                pts[k] = new PointF(cx + r * (float)Math.Cos(a), cy + r * (float)Math.Sin(a));
            }
            var p = new GraphicsPath();
            p.AddPolygon(pts);
            return p;
        }

        static GraphicsPath Rounded(Rectangle r, int rad)
        {
            var p = new GraphicsPath();
            int d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // ---------- window ----------

        void ShowWindow()
        {
            if (_form is { IsDisposed: false })
            {
                if (_form.WindowState == FormWindowState.Minimized) _form.WindowState = FormWindowState.Normal;
                _form.Show();
                _form.Activate();
                return;
            }
            _form = CreateForm();
            _form.Show();
        }

        Form CreateForm()
        {
            var form = new Form
            {
                Text = "Freedom Fan",
                Width = 1320,
                Height = 920,
                MinimumSize = new Size(720, 520),
                StartPosition = FormStartPosition.CenterScreen,
                BackColor = Bg,
            };
            if (_appIcon != null) form.Icon = _appIcon;
            // Title bar follows Windows' light/dark app mode, and changes when you switch it.
            form.HandleCreated += (_, _) => TitleBar.Apply(form);
            Microsoft.Win32.UserPreferenceChangedEventHandler onPref = (_, e) =>
            {
                if (e.Category is Microsoft.Win32.UserPreferenceCategory.General or Microsoft.Win32.UserPreferenceCategory.Color && !form.IsDisposed)
                    form.BeginInvoke(() => TitleBar.Apply(form));
            };
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += onPref;
            form.FormClosed += (_, _) => Microsoft.Win32.SystemEvents.UserPreferenceChanged -= onPref;
            var web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Bg };
            form.Controls.Add(web);
            var down = new ServiceDownPanel(_url, async () =>
            {
                // The key may not have existed when the window opened.
                if (web.CoreWebView2 is not { } core) return;
                if (ApiToken.TryRead() is { } k)
                    await core.AddScriptToExecuteOnDocumentCreatedAsync($"window.__ffToken = {JsonSerializer.Serialize(k)};");
                core.Navigate(_url);
            }) { Dock = DockStyle.Fill, Visible = false };
            form.Controls.Add(down);

            form.FormClosing += (_, e) =>
            {
                if (e.CloseReason == CloseReason.UserClosing && _minimizeToTray && !_balloonShown)
                {
                    _balloonShown = true;
                    _tray.ShowBalloonTip(4000, "Freedom Fan is still running",
                        "It's in the taskbar tray. Click the temperature icon to reopen, right-click for options.", ToolTipIcon.Info);
                }
            };
            form.FormClosed += (_, _) =>
            {
                _form = null;
                if (!_minimizeToTray) ExitAll();
            };

            form.Load += async (_, _) =>
            {
                try
                {
                    var dataDir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FreedomFan", "WebView2");
                    var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
                    await web.EnsureCoreWebView2Async(env);
                    // The page needs the key to make changes; only this window gets it.
                    var key = ApiToken.TryRead();
                    if (key != null)
                        await web.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                            $"window.__ffToken = {JsonSerializer.Serialize(key)};");

                    var s = web.CoreWebView2.Settings;
                    s.AreDevToolsEnabled = false;
                    s.AreDefaultContextMenusEnabled = false;
                    s.IsStatusBarEnabled = false;
                    s.IsZoomControlEnabled = false;
                    s.AreBrowserAcceleratorKeysEnabled = false;

                    web.CoreWebView2.NewWindowRequested += (_, e) => e.Handled = true;
                    web.CoreWebView2.NavigationStarting += (_, e) =>
                    {
                        if (!e.Uri.StartsWith(_url, StringComparison.OrdinalIgnoreCase)) e.Cancel = true;
                    };
                    web.CoreWebView2.DocumentTitleChanged += (_, _) => { if (!down.Visible) form.Text = web.CoreWebView2.DocumentTitle; };
                    // The page comes from the service. If the service is down, show our own panel, not a browser error.
                    web.CoreWebView2.NavigationCompleted += (_, e) =>
                    {
                        if (e.IsSuccess) { down.Visible = false; form.Text = "Freedom Fan"; }
                        else if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                        {
                            form.Text = "Freedom Fan";
                            down.Visible = true;
                            down.BringToFront();
                        }
                    };
                    web.CoreWebView2.WebMessageReceived += (_, e) => OnPageMessage(e.WebMessageAsJson, web);

                    web.Source = new Uri(_url);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(form,
                        "Freedom Fan couldn't open its window (" + ex.Message + ").\n\nThe control panel will open in your browser instead. " +
                        "Installing Microsoft's \"WebView2 Runtime\" fixes this.",
                        "Freedom Fan", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    try { Process.Start(new ProcessStartInfo(_url) { UseShellExecute = true }); } catch { }
                    form.Close();
                }
            };
            return form;
        }

        /// <summary>Messages from the control panel page that need to run in your user session.</summary>
        void OnPageMessage(string json, WebView2 web)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var r = doc.RootElement;
                var type = r.GetProperty("type").GetString();
                if (type == "pickFile") { _ = PickAndSend(web, r.GetProperty("kind").GetString()!); return; }
                if (type == "openLink")
                {
                    // Only Freedom Fan's own GitHub pages, opened in your normal browser.
                    var link = r.GetProperty("url").GetString() ?? "";
                    const string Home = "https://github.com/eack171/FreedomFan";
                    if (link.Equals(Home, StringComparison.OrdinalIgnoreCase) || link.StartsWith(Home + "/", StringComparison.OrdinalIgnoreCase))
                        Process.Start(new ProcessStartInfo(link) { UseShellExecute = true });
                    return;
                }
                if (type == "autostart") TrayTask.Set(r.GetProperty("enabled").GetBoolean());
                if (type == "settingsChanged") { _cfgAt = DateTime.MinValue; _ = RefreshAsync(); }
                if (type == "startService") _ = StartServiceAsync(web);
                if (type == "openLogs") OpenLogFolder();
                if (type == "uninstall") _ = UninstallAsync(web, r.GetProperty("backup").GetBoolean(), r.GetProperty("keepSettings").GetBoolean());
            }
            catch (Exception ex)
            {
                MessageBox.Show("Couldn't update the tray-at-login setting: " + ex.Message, "Freedom Fan",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>
        /// File uploads go through Windows' own Open dialog: this process reads the file and hands it to the
        /// fan service directly, then tells the page how it went.
        /// </summary>
        async Task PickAndSend(WebView2 web, string kind)
        {
            if (kind == "backup") { await SaveBackupAsync(web); return; }
            (string title, string filter, string endpoint, string type) = kind switch
            {
                "update" => ("Choose the new FreedomFan.exe", "Freedom Fan (*.exe)|*.exe", "/api/update/upload", "application/octet-stream"),
                "restore" => ("Choose a Freedom Fan settings backup", "Settings backup (*.json)|*.json|All files|*.*", "/api/config/import", "application/json"),
                "egg" => ("Choose a picture for the easter egg", "Pictures|*.png;*.jpg;*.jpeg;*.gif;*.bmp|All files|*.*", "/api/egg/upload", "application/octet-stream"),
                "screen" => ("Choose a picture or GIF for the Kraken screen",
                             "Pictures and GIFs|*.png;*.jpg;*.jpeg;*.gif;*.bmp|All files|*.*", "/api/screen/upload", "application/octet-stream"),
                _ => ("", "", "", ""),
            };
            if (endpoint == "") return;

            string? file = null, error = null;
            using (var dlg = new OpenFileDialog { Title = title, Filter = filter, RestoreDirectory = true })
            {
                if (dlg.ShowDialog(_form) != DialogResult.OK) { Reply(web, kind, null, null, cancelled: true); return; }
                file = dlg.FileName;
            }
            var name = Path.GetFileName(file);
            if (kind == "update" && MessageBox.Show(_form, $"Install {name}?\n\nFreedom Fan restarts and keeps your settings.",
                    "Freedom Fan", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            { Reply(web, kind, null, null, cancelled: true); return; }
            if (kind == "restore" && MessageBox.Show(_form, $"Restore settings from {name}?\n\nThis replaces your current settings.",
                    "Freedom Fan", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            { Reply(web, kind, null, null, cancelled: true); return; }

            Post(web, new { type = "fileStarted", kind, file = name });
            try
            {
                using var http = CreateHttp(TimeSpan.FromMinutes(5));
                HttpRequestMessage req;
                if (kind == "update")
                {
                    // The service copies the file itself: much faster than sending 85 MB over the local connection.
                    req = new HttpRequestMessage(HttpMethod.Post, _url + "/api/update/frompath")
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new { path = file }), System.Text.Encoding.UTF8, "application/json")
                    };
                }
                else
                {
                    var bytes = await File.ReadAllBytesAsync(file);
                    req = new HttpRequestMessage(HttpMethod.Post, _url + endpoint) { Content = new ByteArrayContent(bytes) };
                    req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type);
                }
                using var _r = req;
                using var resp = await http.SendAsync(req);
                if (!resp.IsSuccessStatusCode)
                {
                    var text = await resp.Content.ReadAsStringAsync();
                    error = string.IsNullOrWhiteSpace(text) ? $"Freedom Fan answered with error {(int)resp.StatusCode}." : text.Trim('"');
                }
            }
            catch (HttpRequestException) when (kind == "update") { /* the service is restarting into the new version */ }
            catch (Exception ex) { error = ex.Message; }
            Reply(web, kind, name, error, cancelled: false);
        }

        static bool IsInside(string file, string dir) =>
            Path.GetFullPath(file).StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        /// <summary>Settings → Uninstall. If a backup was asked for, nothing is removed until it's safely saved.</summary>
        async Task UninstallAsync(WebView2 web, bool backup, bool keepSettings)
        {
            if (backup && !await SaveBackupAsync(web, quietIfSaved: true))
            {
                Post(web, new { type = "uninstallCancelled", reason = "No backup was saved, so nothing was removed." });
                return;
            }
            try
            {
                var exe = File.Exists(ServiceInstaller.InstalledExePath) ? ServiceInstaller.InstalledExePath : Environment.ProcessPath!;
                Process.Start(new ProcessStartInfo(exe, "--uninstall" + (keepSettings ? "" : " --delete-settings")) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Post(web, new { type = "uninstallCancelled", reason = "Couldn't start the uninstaller: " + ex.Message });
                return;
            }
            ExitAll();
        }

        /// <summary>True only if the backup was really written.</summary>
        async Task<bool> SaveBackupAsync(WebView2 web, bool quietIfSaved = false)
        {
            using var dlg = new SaveFileDialog
            {
                Title = "Save Freedom Fan settings",
                Filter = "Settings backup (*.json)|*.json",
                FileName = $"FreedomFan-settings-{DateTime.Now:yyyy-MM-dd}.json",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            };
            if (dlg.ShowDialog(_form) != DialogResult.OK) return false;
            string? error = null;
            try
            {
                // Uninstalling can delete these folders, and the backup with them.
                if (IsInside(dlg.FileName, ConfigStore.Dir) || IsInside(dlg.FileName, Path.GetDirectoryName(ServiceInstaller.InstalledExePath)!))
                    throw new InvalidOperationException("choose a folder outside Freedom Fan's own, such as Documents.");
                var bytes = await Http.GetByteArrayAsync(_url + "/api/config/export");
                await File.WriteAllBytesAsync(dlg.FileName, bytes);
            }
            catch (Exception ex) { error = ex.Message; }
            if (error != null || !quietIfSaved) Reply(web, "backup", Path.GetFileName(dlg.FileName), error, cancelled: false);
            return error == null;
        }

        static void Reply(WebView2 web, string kind, string? file, string? error, bool cancelled) =>
            Post(web, new { type = "fileResult", kind, file, error, cancelled });

        static void Post(WebView2 web, object msg)
        {
            try { web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(msg)); } catch { }
        }

        void ExitAll()
        {
            _timer.Stop();
            _tray.Visible = false;
            _form?.Close();
            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hotkeys?.Dispose();
                _tray.Dispose();
                _timer.Dispose();
                if (_lastHicon != IntPtr.Zero) DestroyIcon(_lastHicon);
            }
            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// Shows the tray icon at Windows login (a scheduled task, so it can start with admin rights without
/// a prompt). Created from your user session so the icon appears on your taskbar.
/// </summary>
public static class TrayTask
{
    const string TaskName = "Freedom Fan tray";

    public static void Set(bool on)
    {
        var exe = File.Exists(ServiceInstaller.InstalledExePath) ? ServiceInstaller.InstalledExePath : Environment.ProcessPath!;
        var args = on
            ? $"/Create /F /TN \"{TaskName}\" /TR \"\\\"{exe}\\\" --tray\" /SC ONLOGON /RL HIGHEST"
            : $"/Delete /F /TN \"{TaskName}\"";
        using var p = Process.Start(new ProcessStartInfo("schtasks.exe", args)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        p.WaitForExit();
        if (p.ExitCode != 0 && on) throw new InvalidOperationException(p.StandardError.ReadToEnd().Trim());
    }

    public static void Remove() { try { Set(false); } catch { } }
}

/// <summary>A hidden window that receives global hotkeys (Ctrl+Alt+key).</summary>
sealed class HotkeyWindow : NativeWindow, IDisposable
{
    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    const int WM_HOTKEY = 0x0312;
    const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_NOREPEAT = 0x4000;
    readonly Action<int> _pressed;
    readonly List<int> _ids = new();

    public HotkeyWindow(Action<int> pressed) { _pressed = pressed; CreateHandle(new CreateParams()); }

    public bool Register(int id, int vk)
    {
        if (!RegisterHotKey(Handle, id, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)vk)) return false;
        _ids.Add(id);
        return true;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY) _pressed((int)m.WParam);
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        foreach (var id in _ids) UnregisterHotKey(Handle, id);
        _ids.Clear();
        DestroyHandle();
    }
}

/// <summary>Makes a window's title bar dark when Windows' app mode is dark (Windows 10 1809+ / 11).</summary>
static class TitleBar
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19;

    public static bool WindowsUsesDarkApps()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch { return false; }
    }

    public static void Apply(Form form)
    {
        int dark = WindowsUsesDarkApps() ? 1 : 0;
        // the attribute's number changed in Windows 10 20H1; try the current one, then the old one
        if (DwmSetWindowAttribute(form.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int)) != 0)
            DwmSetWindowAttribute(form.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, ref dark, sizeof(int));
        // Windows only repaints the frame when the window's state changes: nudge it if it's already showing
        if (form.Visible && form.WindowState == FormWindowState.Normal)
        {
            var w = form.Width;
            form.Width = w + 1; form.Width = w;
        }
    }
}

/// <summary>
/// Shown in the window when the background service can't be reached. It doesn't depend on the service: it
/// starts it on request, says why it isn't running, and reloads the control panel once it answers.
/// </summary>
sealed class ServiceDownPanel : Panel
{
    readonly string _url;
    readonly Func<Task> _reload;
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 2000 };
    readonly Button _start = new() { Text = "Start it", AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
    readonly Button _copy = new() { Text = "Copy details", AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
    readonly TextBox _details = new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill,
        BackColor = Color.FromArgb(23, 26, 33), ForeColor = Color.Gainsboro, BorderStyle = BorderStyle.FixedSingle,
        Font = new Font("Consolas", 9.5f),
    };
    bool _busy;

    public ServiceDownPanel(string url, Func<Task> reload)
    {
        _url = url; _reload = reload;
        BackColor = Color.FromArgb(15, 17, 21);
        ForeColor = Color.White;
        Padding = new Padding(32);
        var title = new Label { Text = "The Freedom Fan service isn't running", AutoSize = true, Font = new Font("Segoe UI", 16, FontStyle.Bold) };
        var text = new Label
        {
            Text = "Your fans aren't being adjusted until it's running again. This window reconnects by itself as soon as it is.",
            AutoSize = true, MaximumSize = new Size(900, 0), Font = new Font("Segoe UI", 10.5f), Margin = new Padding(3, 8, 3, 12),
        };
        var buttons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 0, 0, 12) };
        foreach (var b in new[] { _start, _copy })
        {
            b.FlatStyle = FlatStyle.Flat; b.BackColor = Color.FromArgb(40, 46, 58); b.ForeColor = Color.White;
            buttons.Controls.Add(b);
        }
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        for (int i = 0; i < 3; i++) grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        grid.Controls.Add(title); grid.Controls.Add(text); grid.Controls.Add(buttons); grid.Controls.Add(_details);
        Controls.Add(grid);

        _start.Click += async (_, _) =>
        {
            _start.Enabled = false;
            _details.Text = "Starting the service…";
            string result = await Task.Run(() =>
            {
                try { ServiceInstaller.StartService(); return "Asked Windows to start it."; }
                catch (Exception ex) { return "Windows couldn't start it: " + (ex.InnerException ?? ex).Message; }
            });
            if (IsDisposed) return;
            _details.Text = result + Environment.NewLine + Environment.NewLine + await Task.Run(ServiceInstaller.Describe);
            _start.Enabled = true;
        };
        _copy.Click += (_, _) => { try { Clipboard.SetText(_details.Text); _copy.Text = "Copied"; } catch { } };
        _timer.Tick += async (_, _) =>
        {
            if (_busy) return;
            _busy = true;
            try
            {
                using var probe = new System.Net.Sockets.TcpClient();
                using var limit = new CancellationTokenSource(800);
                await probe.ConnectAsync("127.0.0.1", new Uri(_url).Port, limit.Token);
                if (!IsDisposed) await _reload();
            }
            catch { }   // still down: try again on the next tick
            finally { _busy = false; }
        };
        VisibleChanged += async (_, _) =>
        {
            _timer.Enabled = Visible;
            if (!Visible || _details.TextLength > 0) return;
            var d = await Task.Run(ServiceInstaller.Describe);
            if (!IsDisposed && _details.TextLength == 0) _details.Text = d;
        };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}
