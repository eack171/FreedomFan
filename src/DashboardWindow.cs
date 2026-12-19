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
        static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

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
        readonly Dictionary<string, (float Idle, float Max)> _setpoints = new();
        DateTime _cfgAt = DateTime.MinValue;

        public Shell(string url, bool startHidden, bool ownsEngine)
        {
            _url = url;
            _ownsEngine = ownsEngine;
            _marshal.CreateControl();
            try { _appIcon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }

            _tray = new NotifyIcon { Icon = _appIcon ?? SystemIcons.Application, Text = "Freedom Fan", Visible = true };
            _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };
            _tray.ContextMenuStrip = new ContextMenuStrip();
            _tray.ContextMenuStrip.Opening += (_, _) => BuildMenu();

            _timer.Tick += async (_, _) => await RefreshAsync();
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

        async Task ChooseSensor(string id)
        {
            _traySensor = id;
            try
            {
                var req = new HttpRequestMessage(HttpMethod.Put, _url + "/api/tray")
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { sensorId = id }), System.Text.Encoding.UTF8, "application/json")
                };
                req.Headers.Add("X-FanPilot", "1");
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
                    _setpoints.Clear();
                    foreach (var k in new[] { "Cpu", "Gpu", "Liquid", "Other" })
                        if (Has(r, k, out var sp)) _setpoints[k] = (Num(sp, "idleC"), Num(sp, "maxC"));
                    _cfgAt = DateTime.UtcNow;
                }

                using var doc = JsonDocument.Parse(await Http.GetStringAsync(_url + "/api/state"));
                _sensors = doc.RootElement.GetProperty("sensors").EnumerateArray()
                    .Select(e => (e.GetProperty("id").GetString()!, e.GetProperty("name").GetString()!,
                                  e.GetProperty("kind").GetString()!,
                                  e.GetProperty("value").ValueKind == JsonValueKind.Number ? (float?)e.GetProperty("value").GetSingle() : null))
                    .ToList();
            }
            catch
            {
                _sensors = new();
            }
            finally { _refreshing = false; }
            UpdateTray();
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

        /// <summary>Draws the temperature as the tray icon: navy when fine, amber above Idle, red at Max.</summary>
        void DrawIcon(float? value, string kind)
        {
            const int S = 32;
            using var bmp = new Bitmap(S, S);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                var sp = _setpoints.TryGetValue(kind, out var x) ? x : (Idle: 50f, Max: 80f);
                Color bg = value is not float v ? Color.FromArgb(90, 90, 100)
                         : v >= sp.Max ? Color.FromArgb(198, 40, 40)
                         : v > sp.Idle ? Color.FromArgb(214, 140, 20)
                         : Color.FromArgb(60, 59, 110);
                using (var path = Rounded(new Rectangle(0, 0, S - 1, S - 1), 8))
                using (var b = new SolidBrush(bg))
                    g.FillPath(b, path);

                string txt = value is float t ? (t >= 99.5f ? "99" : Math.Round(t).ToString("0")) : "--";
                using var font = new Font("Segoe UI", txt.Length >= 2 ? 19f : 22f, FontStyle.Bold, GraphicsUnit.Pixel);
                using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString(txt, font, Brushes.White, new RectangleF(0, 1, S, S), sf);
            }
            var h = bmp.GetHicon();
            _tray.Icon = Icon.FromHandle(h);
            if (_lastHicon != IntPtr.Zero) DestroyIcon(_lastHicon);
            _lastHicon = h;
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
            var web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Bg };
            form.Controls.Add(web);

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
                    web.CoreWebView2.DocumentTitleChanged += (_, _) => form.Text = web.CoreWebView2.DocumentTitle;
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
                if (type == "autostart") TrayTask.Set(r.GetProperty("enabled").GetBoolean());
                if (type == "settingsChanged") { _cfgAt = DateTime.MinValue; _ = RefreshAsync(); }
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
            if (kind == "backup") { await SaveBackup(web); return; }
            (string title, string filter, string endpoint, string type) = kind switch
            {
                "update" => ("Choose the new FreedomFan.exe", "Freedom Fan (*.exe)|*.exe", "/api/update/upload", "application/octet-stream"),
                "restore" => ("Choose a Freedom Fan settings backup", "Settings backup (*.json)|*.json|All files|*.*", "/api/config/import", "application/json"),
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
                var bytes = await File.ReadAllBytesAsync(file);
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
                using var req = new HttpRequestMessage(HttpMethod.Post, _url + endpoint) { Content = new ByteArrayContent(bytes) };
                req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type);
                req.Headers.Add("X-FanPilot", "1");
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

        async Task SaveBackup(WebView2 web)
        {
            using var dlg = new SaveFileDialog
            {
                Title = "Save Freedom Fan settings",
                Filter = "Settings backup (*.json)|*.json",
                FileName = $"FreedomFan-settings-{DateTime.Now:yyyy-MM-dd}.json",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            };
            if (dlg.ShowDialog(_form) != DialogResult.OK) return;
            string? error = null;
            try
            {
                var bytes = await Http.GetByteArrayAsync(_url + "/api/config/export");
                await File.WriteAllBytesAsync(dlg.FileName, bytes);
            }
            catch (Exception ex) { error = ex.Message; }
            Reply(web, "backup", Path.GetFileName(dlg.FileName), error, cancelled: false);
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
