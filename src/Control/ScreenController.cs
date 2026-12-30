using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using FanPilot.Hardware;

namespace FanPilot.Control;

/// <summary>
/// Drives the Kraken screen: brightness, rotation, and what's shown.
///  • Liquid: the Kraken's own built-in temperature screen.
///  • Logo:   the Freedom Fan logo, drawn live; the blades spin faster as the radiator fans speed up.
///  • Image:  your picture or GIF. GIFs (and anything with a temperature on top) are streamed frame by
///            frame, because the Kraken's own GIF mode doesn't work on firmware 2.x.
/// </summary>
public sealed class ScreenController(FanManager fans, ILogger<ScreenController> log) : BackgroundService
{
    static readonly string Dir = Path.Combine(ConfigStore.Dir, "screen");
    static readonly string UploadPath = Path.Combine(Dir, "upload.bin");

    readonly object _lock = new();
    List<(Bitmap Frame, int DelayMs)> _upload = new();
    byte[]? _uploadBytes;
    string _fitKey = "";       // the fit/zoom/offset the frames were drawn with
    Bitmap? _preview;
    int _generation;           // bumps whenever settings or the upload change
    WinUsbBulk? _bulk;
    bool _sentOnce;
    double _angle;

    public string? Error { get; private set; }
    public double Fps { get; private set; }
    public bool HasUpload { get { lock (_lock) return _upload.Count > 0; } }
    public int UploadFrames { get { lock (_lock) return _upload.Count; } }

    public void Changed() => Interlocked.Increment(ref _generation);

    /// <summary>Accepts a picture or GIF (raw file bytes). Returns an error message, or null when OK.</summary>
    public string? SetUpload(byte[] bytes)
    {
        try
        {
            var cfg = fans.GetScreenConfig();
            var frames = Decode(bytes, cfg);
            Directory.CreateDirectory(Dir);
            File.WriteAllBytes(UploadPath, bytes);
            lock (_lock)
            {
                foreach (var f in _upload) f.Frame.Dispose();
                _upload = frames;
                _uploadBytes = bytes;
                _fitKey = FitKey(cfg);
            }
            Changed();
            return null;
        }
        catch (Exception ex) { ErrorLog.Add("Screen picture", ex); return "That file couldn't be used: " + ex.Message; }
    }

    public byte[]? PreviewPng()
    {
        lock (_lock)
        {
            if (_preview == null) return null;
            using var ms = new MemoryStream();
            _preview.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }
    }

    static string FitKey(ScreenConfig c) => $"{c.ImageFit}|{c.ImageZoom}|{c.ImageOffsetX}|{c.ImageOffsetY}";

    /// <summary>Re-draws the uploaded frames when the fit, zoom or position settings change.</summary>
    void RefitIfNeeded(ScreenConfig cfg)
    {
        byte[]? bytes;
        lock (_lock) { if (_uploadBytes == null || _fitKey == FitKey(cfg)) return; bytes = _uploadBytes; }
        var frames = Decode(bytes, cfg);
        lock (_lock)
        {
            foreach (var f in _upload) f.Frame.Dispose();
            _upload = frames;
            _fitKey = FitKey(cfg);
        }
    }

    static List<(Bitmap, int)> Decode(byte[] bytes, ScreenConfig cfg)
    {
        using var ms = new MemoryStream(bytes);
        using var img = Image.FromStream(ms);
        var list = new List<(Bitmap, int)>();
        int count = 1;
        try { count = img.GetFrameCount(FrameDimension.Time); } catch { }
        int[]? delays = null;
        try
        {
            var p = img.GetPropertyItem(0x5100);   // GIF frame delays, 1/100 s each
            if (p?.Value != null) delays = Enumerable.Range(0, p.Value.Length / 4).Select(i => BitConverter.ToInt32(p.Value, i * 4) * 10).ToArray();
        }
        catch { }
        count = Math.Min(count, 300);
        for (int i = 0; i < count; i++)
        {
            if (count > 1) img.SelectActiveFrame(FrameDimension.Time, i);
            var frame = Place(img, 240, cfg);
            int d = delays != null && i < delays.Length && delays[i] >= 20 ? delays[i] : 100;
            list.Add((frame, d));
        }
        if (list.Count == 0) throw new InvalidOperationException("no pictures in the file.");
        return list;
    }

    /// <summary>
    /// Places the picture on the round size×size screen.
    /// Fill: covers the whole screen, cropping the overflow. Fit: the whole picture fits inside the circle.
    /// Stretch: squashed to the screen. Then zoomed, and moved by the offsets.
    /// </summary>
    static Bitmap Place(Image src, int size, ScreenConfig cfg)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(bmp);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Black);
        float sw = src.Width, sh = src.Height, sx, sy;
        switch (cfg.ImageFit)
        {
            case "Fit": sx = sy = size / MathF.Sqrt(sw * sw + sh * sh); break;   // the picture's corners touch the circle
            case "Stretch": sx = size / sw; sy = size / sh; break;
            default: sx = sy = Math.Max(size / sw, size / sh); break;
        }
        float z = Math.Clamp(cfg.ImageZoom, 50, 300) / 100f;
        float w = sw * sx * z, h = sh * sy * z;
        // offsets move the picture by up to its spare room (or, when it's smaller, the empty space) either way
        float roomX = Math.Max(Math.Abs(size - w) / 2, size * 0.25f), roomY = Math.Max(Math.Abs(size - h) / 2, size * 0.25f);
        float x = (size - w) / 2 + cfg.ImageOffsetX / 100f * roomX;
        float y = (size - h) / 2 + cfg.ImageOffsetY / 100f * roomY;
        using var attrs = new ImageAttributes();
        attrs.SetWrapMode(WrapMode.TileFlipXY);   // no grey fringe on the edges
        g.DrawImage(src, new Rectangle((int)MathF.Round(x), (int)MathF.Round(y), (int)MathF.Round(w), (int)MathF.Round(h)),
            0, 0, src.Width, src.Height, GraphicsUnit.Pixel, attrs);
        return bmp;
    }

    // ---------- loop ----------

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Yield();
        try
        {
            if (File.Exists(UploadPath))
            {
                var bytes = File.ReadAllBytes(UploadPath);
                var cfg0 = fans.GetScreenConfig();
                var frames = Decode(bytes, cfg0);
                lock (_lock) { _upload = frames; _uploadBytes = bytes; _fitKey = FitKey(cfg0); }
            }
        }
        catch (Exception ex) { log.LogWarning(ex, "Couldn't load the saved screen picture"); }

        int appliedGen = -1;
        int frameIndex = 0;
        var fpsWatch = System.Diagnostics.Stopwatch.StartNew();
        int fpsFrames = 0;
        bool wasSupported = false;

        while (!ct.IsCancellationRequested)
        {
            // after sleep the Kraken was re-opened: start the screen connection over too
            if (fans.ResumeCount != _seenResume)
            {
                _seenResume = fans.ResumeCount;
                _bulk?.Dispose(); _bulk = null; _sentOnce = false; appliedGen = -1; _appliedBrightness = -1;
            }
            var k = fans.Kraken;
            if (k == null || !k.ScreenSupported)
            {
                Error = k?.ScreenUnsupportedReason ?? "The Kraken isn't connected.";
                if (wasSupported) { _bulk?.Dispose(); _bulk = null; _sentOnce = false; appliedGen = -1; }
                wasSupported = false;
                await Delay(2000, ct);
                continue;
            }
            wasSupported = true;

            var cfg = fans.GetScreenConfig();
            int gen = Volatile.Read(ref _generation);
            try
            {
                int brightness = fans.ActiveSchedule?.ScreenBrightness ?? cfg.Brightness;   // a schedule can dim the screen
                if (gen == appliedGen && brightness != _appliedBrightness)
                {
                    k.LcdSetBrightnessRotation(brightness, cfg.Rotation / 90);
                    _appliedBrightness = brightness;
                }
                if (gen != appliedGen)
                {
                    k.LcdSetBrightnessRotation(brightness, cfg.Rotation / 90);
                    _appliedBrightness = brightness;
                    if (cfg.Mode == ScreenMode.Liquid) k.LcdLiquidMode();
                    appliedGen = gen;
                    frameIndex = 0;
                    RefitIfNeeded(cfg);
                    _lastStaticSent = DateTime.MinValue;
                }

                if (cfg.Mode == ScreenMode.Liquid || (cfg.Mode == ScreenMode.Image && !HasUpload))
                {
                    Error = cfg.Mode == ScreenMode.Image ? "Upload a picture or GIF to show it." : null;
                    lock (_lock) { _preview?.Dispose(); _preview = null; }
                    Fps = 0;
                    await Delay(1000, ct);
                    continue;
                }

                // What to draw this frame, and how long to wait before the next one.
                int delay;
                Bitmap frame;
                bool animated;
                var info = BuildInfo(cfg);
                if (cfg.Mode == ScreenMode.Info)
                {
                    frame = DrawInfoScreen(info, OverlayKindOf(cfg), cfg.TextScale / 100f);
                    delay = 2000;
                    animated = false;
                }
                else if (cfg.Mode == ScreenMode.Logo)
                {
                    float duty = fans.State?.Channels.FirstOrDefault(c => c.Id == "kraken/fan")?.Duty ?? 40;
                    _angle = (_angle + 2 + duty / 100 * 10) % 360;
                    frame = DrawLogo(_angle);
                    delay = 1000 / Math.Max(1, cfg.MaxFps);
                    animated = true;
                }
                else
                {
                    lock (_lock)
                    {
                        frameIndex %= _upload.Count;
                        frame = new Bitmap(_upload[frameIndex].Frame);
                        delay = _upload[frameIndex].DelayMs;
                        animated = _upload.Count > 1;
                        frameIndex++;
                    }
                    delay = Math.Max(delay, 1000 / Math.Max(1, cfg.MaxFps));
                }

                if (cfg.Mode != ScreenMode.Info && info.Count > 0) DrawOverlay(frame, info, OverlayKindOf(cfg), cfg.OverlayPosition, cfg.OverlayBackground, cfg.TextScale / 100f);
                string? overlay = info.Count == 0 ? null : string.Join("|", info.Select(i => i.Label + "=" + i.Value)) + "|" + cfg.OverlayPosition + cfg.OverlayBackground + cfg.TextScale + string.Join(",", _valueColors.Select(c => c.ToArgb()));

                // A still picture is only re-sent when its temperature text changes (checked every 2 s).
                bool needSend = animated || overlay != _lastOverlay || DateTime.UtcNow - _lastStaticSent > TimeSpan.FromMinutes(10);
                lock (_lock) { _preview?.Dispose(); _preview = new Bitmap(frame); }

                if (needSend)
                {
                    var t0 = DateTime.UtcNow;
                    var data = ToRgb565(frame, cfg.Rotation / 90);
                    _bulk ??= WinUsbBulk.Open(0x1E71, k.ProductId ?? 0x300E);
                    k.LcdSendFrame(_bulk, data, twice: !_sentOnce);
                    _sentOnce = true;
                    _lastOverlay = overlay;
                    _lastStaticSent = DateTime.UtcNow;
                    fpsFrames++;
                    if (fpsWatch.ElapsedMilliseconds > 2000) { Fps = fpsFrames * 1000.0 / fpsWatch.ElapsedMilliseconds; fpsFrames = 0; fpsWatch.Restart(); }
                    Error = null;
                    int spent = (int)(DateTime.UtcNow - t0).TotalMilliseconds;
                    delay = Math.Max(5, delay - spent);
                }
                frame.Dispose();
                if (!animated) { Fps = 0; delay = 2000; }
                await Delay(delay, ct);
            }
            catch (Exception ex)
            {
                Error = ex.Message;
                if (_lastLoggedError != ex.Message) { ErrorLog.Add("Kraken screen", ex); _lastLoggedError = ex.Message; }
                log.LogWarning(ex, "Screen update failed");
                _bulk?.Dispose(); _bulk = null; _sentOnce = false;
                await Delay(3000, ct);
            }
        }

        // Leaving: put the Kraken back on its own liquid-temperature screen instead of a frozen frame.
        try { if (fans.Kraken is { ScreenSupported: true } kk && fans.GetScreenConfig().Mode != ScreenMode.Liquid) kk.LcdLiquidMode(); } catch { }
        _bulk?.Dispose();
    }

    string? _lastOverlay, _lastLoggedError;
    int _appliedBrightness = -1;
    long _seenResume;
    DateTime _lastStaticSent = DateTime.MinValue;

    static async Task Delay(int ms, CancellationToken ct)
    {
        try { await Task.Delay(ms, ct); } catch (OperationCanceledException) { }
    }

    static string OverlayKindOf(ScreenConfig cfg) => cfg.OverlayKind ?? (cfg.OverlaySensorId != null ? "Temp" : "None");

    /// <summary>The label/value pairs to show, e.g. ("CPU", "45°"), ("", "10:42 PM").</summary>
    // Colour of each readout's value (same order as BuildInfo's items); white unless it's a warm or hot temperature.
    static Color[] _valueColors = Array.Empty<Color>();
    static readonly Color Amber = Color.FromArgb(255, 196, 64), Hot = Color.FromArgb(255, 82, 82);
    static readonly Dictionary<Color, SolidBrush> BrushCache = new();
    static Brush ValueBrush(int i)
    {
        var c = i < _valueColors.Length ? _valueColors[i] : Color.White;
        if (c.ToArgb() == Color.White.ToArgb()) return Brushes.White;
        if (!BrushCache.TryGetValue(c, out var b)) BrushCache[c] = b = new SolidBrush(c);
        return b;
    }

    List<(string Label, string Value)> BuildInfo(ScreenConfig cfg, bool setColors = true)
    {
        var st = fans.State;
        var colors = new List<Color>();
        (string, string) Temp(string? id)
        {
            var s = id == null ? null : st?.Sensors.FirstOrDefault(x => x.Id == id);
            var col = Color.White;
            if (cfg.ColorReadouts && s?.Value is float t)
            {
                var (idle, max) = fans.SetpointOf(s.Kind);
                col = t >= max - 3 ? Hot : t > idle ? Amber : Color.White;
            }
            colors.Add(col);
            return s == null ? ("–", "--°") : (ShortLabel(s.Name), s.Value is float v ? $"{v:0}°" : "--°");
        }
        var items = new List<(string, string)>();
        void Plain() => colors.Add(Color.White);
        switch (OverlayKindOf(cfg))
        {
            case "Temp":
                items.Add(Temp(cfg.OverlaySensorId ?? st?.Sensors.FirstOrDefault(x => x.Kind == "Cpu")?.Id));
                break;
            case "TwoTemps":
                items.Add(Temp(cfg.OverlaySensorId ?? st?.Sensors.FirstOrDefault(x => x.Kind == "Cpu")?.Id));
                items.Add(Temp(cfg.OverlaySensorId2 ?? st?.Sensors.FirstOrDefault(x => x.Kind is "Liquid" or "Gpu")?.Id));
                break;
            case "Clock":
                var now = DateTime.Now;
                items.Add(("", now.ToString(cfg.Clock24h ? "HH:mm" : "h:mm"))); Plain();
                items.Add(("", cfg.Clock24h ? now.ToString("ddd d MMM") : now.ToString("tt · ddd MMM d"))); Plain();
                if (cfg.OverlaySensorId != null) items.Add(Temp(cfg.OverlaySensorId));
                break;
            case "Fans":
                var chans = st?.Channels ?? new();
                var pick = chans.Where(c => c.Id is "kraken/fan" or "kraken/pump").ToList();
                if (pick.Count == 0) pick = chans.Where(c => c.Rpm > 0).Take(2).ToList();
                foreach (var c in pick.Take(3)) { items.Add((ShortLabel(c.Name), c.Rpm is int r ? $"{r} rpm" : "–")); Plain(); }
                break;
        }
        // Your own label text, or no labels at all. Clock lines have no label and are left alone.
        int n = 0;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].Item1 == "" && OverlayKindOf(cfg) == "Clock" && i < 2) continue;
            var custom = n == 0 ? cfg.Label1 : n == 1 ? cfg.Label2 : null;
            n++;
            if (!cfg.ShowLabels) items[i] = ("", items[i].Item2);
            else if (!string.IsNullOrWhiteSpace(custom)) items[i] = (custom, items[i].Item2);
        }
        if (setColors) _valueColors = colors.ToArray();
        return items;
    }

    /// <summary>The automatic text for the first/second label (shown as a hint in the control panel).</summary>
    public string? AutoLabel(int index)
    {
        var cfg = fans.GetScreenConfig();
        var plain = new ScreenConfig { OverlayKind = OverlayKindOf(cfg), OverlaySensorId = cfg.OverlaySensorId, OverlaySensorId2 = cfg.OverlaySensorId2, Clock24h = cfg.Clock24h };
        var items = BuildInfo(plain, setColors: false).Where((it, i) => !(plain.OverlayKind == "Clock" && i < 2)).ToList();
        return index < items.Count ? items[index].Label : null;
    }

    static string ShortLabel(string name)
    {
        var i = name.LastIndexOf('·');
        var n = (i >= 0 ? name[(i + 1)..] : name).Trim();
        return n.Length > 14 ? n[..14] : n;
    }

    // ---------- drawing ----------

    static readonly Color Navy = Color.FromArgb(60, 59, 110), NavyDark = Color.FromArgb(29, 28, 58), Red = Color.FromArgb(178, 34, 52);

    /// <summary>The Freedom Fan case fan, drawn at 240×240 with its blades turned by angle°.</summary>
    static Bitmap DrawLogo(double angle)
    {
        const int S = 240;
        var bmp = new Bitmap(S, S, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(NavyDark);
        float c = S / 2f;

        // stars in the corners
        using (var star = Star(0, 0, 7, 2.8f))
            foreach (var (x, y) in new[] { (22f, 22f), (218f, 22f), (22f, 218f), (218f, 218f) })
            {
                using var m = new Matrix(); m.Translate(x, y);
                using var p = (GraphicsPath)star.Clone(); p.Transform(m);
                g.FillPath(Brushes.White, p);
            }

        // ring: red, white, then the light tunnel
        g.FillEllipse(new SolidBrush(Red), c - 112, c - 112, 224, 224);
        g.FillEllipse(Brushes.White, c - 104, c - 104, 208, 208);
        using (var tunnelPath = new GraphicsPath())
        {
            tunnelPath.AddEllipse(c - 99, c - 99, 198, 198);
            using var tunnel = new PathGradientBrush(tunnelPath)
            {
                CenterColor = Color.FromArgb(243, 243, 247),
                SurroundColors = new[] { Color.FromArgb(160, 162, 182) },
                FocusScales = new PointF(0.6f, 0.6f),
            };
            g.FillPath(tunnel, tunnelPath);
        }

        // blades
        using var blade = new GraphicsPath();
        // same swept blade as the app icon, in 256-unit space around (128,128)
        blade.AddBezier(136, 102, 144, 84, 160, 62, 186, 48);
        blade.AddBezier(186, 48, 200, 42, 210, 54, 202, 68);
        blade.AddBezier(202, 68, 190, 88, 170, 102, 154, 114);
        blade.CloseFigure();
        using (var toScreen = new Matrix())
        {
            toScreen.Translate(c, c);
            toScreen.Scale(0.84f, 0.84f);
            toScreen.Translate(-128, -128);
            blade.Transform(toScreen);
        }
        using var bladeBrush = new LinearGradientBrush(new RectangleF(0, 0, S, S), Color.FromArgb(226, 71, 90), Color.FromArgb(122, 16, 32), 45f);
        using var bladeEdge = new Pen(Color.FromArgb(106, 13, 27), 1.2f);
        for (int i = 0; i < 7; i++)
        {
            using var p = (GraphicsPath)blade.Clone();
            using var m = new Matrix();
            m.RotateAt((float)(angle + i * 360.0 / 7), new PointF(c, c));
            p.Transform(m);
            g.FillPath(bladeBrush, p);
            g.DrawPath(bladeEdge, p);
        }

        // hub with star
        g.FillEllipse(new SolidBrush(Color.FromArgb(200, 200, 210)), c - 32, c - 32, 64, 64);
        g.FillEllipse(new SolidBrush(Navy), c - 28, c - 28, 56, 56);
        using (var hubStar = Star(c, c, 19, 7.6f)) g.FillPath(Brushes.White, hubStar);
        return bmp;
    }

    static GraphicsPath Star(float cx, float cy, float ro, float ri)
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

    static GraphicsPath Pill(RectangleF r)
    {
        var p = new GraphicsPath();
        float d = r.Height;
        p.AddArc(r.X, r.Y, d, d, 90, 180);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 180);
        p.CloseFigure();
        return p;
    }

    /// <summary>Readouts along the bottom of the logo or picture: one big pill, or two side by side.</summary>
    static void DrawOverlay(Bitmap bmp, List<(string Label, string Value)> items, string kind, string position, bool background, float scale = 1)
    {
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var bg = new SolidBrush(Color.FromArgb(205, 20, 20, 40));
        using var labelBrush = new SolidBrush(Color.FromArgb(200, 210, 220));
        using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        scale = Math.Clamp(scale, 0.6f, 2f);

        // the clock shows just the time on top of a picture
        var show = kind == "Clock" ? items.Take(1).ToList() : items.Take(2).ToList();
        if (show.Count == 1)
        {
            var (label, value) = show[0];
            // one pill: as big as asked, but never wider than the screen
            float maxW = 224;
            using var labelFont = FitFont(g, label.ToUpperInvariant(), 12 * scale, maxW * 0.35f);
            var ls = label == "" ? SizeF.Empty : g.MeasureString(label.ToUpperInvariant(), labelFont);
            using var big = FitFont(g, value, 32 * scale, maxW - 22 - (ls.Width > 0 ? ls.Width + 6 : 0));
            var vs = g.MeasureString(value, big);
            float w = vs.Width + (ls.Width > 0 ? ls.Width + 6 : 0) + 22, h = Math.Max(vs.Height, ls.Height) + 10;
            float py = position == "Top" ? 18 : position == "Middle" ? (240 - h) / 2 : 240 - 16 - h;
            var r = new RectangleF((240 - w) / 2, py, w, h);
            if (background) using (var pill = Pill(r)) g.FillPath(bg, pill);
            float x = r.X + 11;
            if (ls.Width > 0)
            {
                ShadowText(g, label.ToUpperInvariant(), labelFont, labelBrush, new PointF(x, r.Y + (r.Height - ls.Height) / 2 + 1), !background);
                x += ls.Width + 6;
            }
            ShadowText(g, value, big, ValueBrush(0), new PointF(x, r.Y + (r.Height - vs.Height) / 2), !background);
        }
        else
        {
            // two pills side by side, each up to half the screen
            float pw = Math.Min(110, 104 * scale), labelH = show.Any(i => i.Label != "") ? 16 * scale : 0;
            using var labelFont = new Font("Segoe UI", 12 * scale, FontStyle.Bold, GraphicsUnit.Pixel);
            using var mid = FitFont(g, show.OrderByDescending(i => i.Value.Length).First().Value, 20 * scale, pw - 8);
            float valueH = g.MeasureString("0", mid).Height;
            float ph = labelH + valueH + 8;
            float py = position == "Top" ? 14 : position == "Middle" ? (240 - ph) / 2 : 240 - 14 - ph;
            float gap = 8, x0 = (240 - (pw * 2 + gap)) / 2;
            for (int i = 0; i < show.Count; i++)
            {
                var r = new RectangleF(x0 + i * (pw + gap), py, pw, ph);
                if (background) using (var pill = Pill(new RectangleF(r.X, r.Y, r.Width, r.Height))) g.FillPath(bg, pill);
                if (show[i].Label == "")
                    ShadowText(g, show[i].Value, mid, ValueBrush(i), r, !background, center);
                else
                {
                    using var lf = FitFont(g, show[i].Label.ToUpperInvariant(), 12 * scale, pw - 8);
                    ShadowText(g, show[i].Label.ToUpperInvariant(), lf, labelBrush, new RectangleF(r.X, r.Y + 4, r.Width, labelH), !background, center);
                    ShadowText(g, show[i].Value, mid, ValueBrush(i), new RectangleF(r.X, r.Y + 4 + labelH, r.Width, valueH), !background, center);
                }
            }
        }
    }

    /// <summary>A bold font at the asked size, made smaller if needed so the text fits maxWidth.</summary>
    static Font FitFont(Graphics g, string text, float sizePx, float maxWidth)
    {
        float size = Math.Max(6, sizePx);
        while (true)
        {
            var f = new Font("Segoe UI", size, FontStyle.Bold, GraphicsUnit.Pixel);
            if (size <= 8 || string.IsNullOrEmpty(text) || g.MeasureString(text, f).Width <= maxWidth) return f;
            f.Dispose();
            size *= 0.92f;
        }
    }

    /// <summary>Draws text, with a dark shadow when there's no pill behind it so it stays readable on any picture.</summary>
    static void ShadowText(Graphics g, string s, Font f, Brush b, PointF at, bool shadow)
    {
        if (shadow)
            using (var sh = new SolidBrush(Color.FromArgb(200, 0, 0, 0)))
                foreach (var (dx, dy) in new[] { (1.5f, 1.5f), (-1f, 1f), (1f, -1f), (0f, 2f) }) g.DrawString(s, f, sh, at.X + dx, at.Y + dy);
        g.DrawString(s, f, b, at);
    }
    static void ShadowText(Graphics g, string s, Font f, Brush b, RectangleF r, bool shadow, StringFormat fmt)
    {
        if (shadow)
            using (var sh = new SolidBrush(Color.FromArgb(200, 0, 0, 0)))
                foreach (var (dx, dy) in new[] { (1.5f, 1.5f), (-1f, 1f), (1f, -1f), (0f, 2f) }) g.DrawString(s, f, sh, new RectangleF(r.X + dx, r.Y + dy, r.Width, r.Height), fmt);
        g.DrawString(s, f, b, r, fmt);
    }

    /// <summary>The info screen: navy with a band of stars and stripes, and big readouts.</summary>
    static Bitmap DrawInfoScreen(List<(string Label, string Value)> items, string kind, float scale = 1)
    {
        const int S = 240;
        var bmp = new Bitmap(S, S, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(NavyDark);

        // stars across the top, stripes across the bottom
        for (int i = 0; i < 7; i++)
            using (var st = Star(30 + i * 30, 16, 5, 2)) g.FillPath(Brushes.White, st);
        for (int i = 0; i < 5; i++)
            using (var b = new SolidBrush(i % 2 == 0 ? Red : Color.White)) g.FillRectangle(b, 0, 215 + i * 5, S, 5);

        using var labelBrush = new SolidBrush(Color.FromArgb(180, 190, 215));
        using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        if (items.Count == 0)
        {
            using var f = new Font("Segoe UI", 30, FontStyle.Bold, GraphicsUnit.Pixel);
            g.DrawString("FREEDOM\nFAN", f, Brushes.White, new RectangleF(0, 30, S, 180), center);
            return bmp;
        }

        bool clock = kind == "Clock" && items.Count >= 2;
        float top = 34, height = 176;
        if (clock)
        {
            scale = Math.Clamp(scale, 0.6f, 1.4f);   // the clock already fills the screen
            using var timeFont = FitFont(g, items[0].Value, 64 * scale, 216);
            using var dateFont = FitFont(g, items[1].Value.ToUpperInvariant(), 18 * scale, 200);
            g.DrawString(items[0].Value, timeFont, Brushes.White, new RectangleF(0, top, S, 80), center);
            g.DrawString(items[1].Value.ToUpperInvariant(), dateFont, labelBrush, new RectangleF(0, top + 78, S, 24), center);
            if (items.Count > 2)
            {
                var line = items[2].Label == "" ? items[2].Value : $"{items[2].Label.ToUpperInvariant()}  {items[2].Value}";
                using var tf = FitFont(g, line, 28 * scale, 200);
                g.DrawString(line, tf, ValueBrush(2), new RectangleF(0, top + 108, S, 50), center);
            }
            return bmp;
        }

        float row = height / items.Count;
        scale = Math.Clamp(scale, 0.6f, 2f);
        float labelSize = (items.Count == 1 ? 20 : 15) * Math.Min(scale, 1.5f);
        // the value grows with the text size but always fits its row and the screen's width
        float valueSize = Math.Min((items.Count == 1 ? 84 : items.Count == 2 ? 50 : 34) * scale, (row - labelSize - 4) * 0.8f);
        using var vf = FitFont(g, items.OrderByDescending(i => i.Value.Length).First().Value, valueSize, 212);
        using var lf = new Font("Segoe UI", labelSize, FontStyle.Bold, GraphicsUnit.Pixel);
        for (int i = 0; i < items.Count; i++)
        {
            float y = top + i * row;
            if (items[i].Label == "")
                g.DrawString(items[i].Value, vf, ValueBrush(i), new RectangleF(0, y, S, row), center);
            else
            {
                g.DrawString(items[i].Label.ToUpperInvariant(), lf, labelBrush, new RectangleF(0, y, S, labelSize + 6), center);
                g.DrawString(items[i].Value, vf, ValueBrush(i), new RectangleF(0, y + labelSize + 2, S, row - labelSize - 2), center);
            }
        }
        return bmp;
    }

    /// <summary>Rotates to match the screen's orientation and packs into the Kraken's 16-bit colour format.</summary>
    static byte[] ToRgb565(Bitmap src, int quarterTurns)
    {
        using var bmp = new Bitmap(src);
        bmp.RotateFlip(quarterTurns switch
        {
            1 => RotateFlipType.Rotate90FlipNone,
            2 => RotateFlipType.Rotate180FlipNone,
            3 => RotateFlipType.Rotate270FlipNone,
            _ => RotateFlipType.RotateNoneFlipNone,
        });
        int w = bmp.Width, h = bmp.Height;
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var row = new byte[data.Stride];
            var outBuf = new byte[w * h * 2];
            int o = 0;
            for (int y = 0; y < h; y++)
            {
                System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, data.Stride);
                for (int x = 0; x < w; x++)
                {
                    int b = row[x * 3] >> 3, gch = row[x * 3 + 1] >> 2, r = row[x * 3 + 2] >> 3;
                    outBuf[o++] = (byte)((r << 3) | (gch >> 3));
                    outBuf[o++] = (byte)(((gch & 0x7) << 5) | b);
                }
            }
            return outBuf;
        }
        finally { bmp.UnlockBits(data); }
    }
}
