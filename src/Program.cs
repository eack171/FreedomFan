using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FanPilot;
using FanPilot.Control;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting.WindowsServices;

// Freedom Fan: the fan loop plus a local-only control panel (127.0.0.1 = this PC, never the internet).
//   FreedomFan.exe               run now; the control panel opens in Freedom Fan's own window
//   FreedomFan.exe --install     install as a Windows service that starts with Windows
//   FreedomFan.exe --uninstall   remove the service
//   FreedomFan.exe --tray        start in the taskbar tray only (used at Windows login)

const int Port = 8737;
var url = $"http://127.0.0.1:{Port}";

if (args.Contains("--install", StringComparer.OrdinalIgnoreCase) ||
    args.Contains("--uninstall", StringComparer.OrdinalIgnoreCase))
{
    Environment.Exit(ServiceInstaller.Run(args));
}

// Started by the updater: wait for the old copy to exit and free the port.
var fromIdx = Array.FindIndex(args, a => a.Equals("--updated-from", StringComparison.OrdinalIgnoreCase));
if (fromIdx >= 0 && fromIdx + 1 < args.Length && int.TryParse(args[fromIdx + 1], out var oldPid))
{
    try { Process.GetProcessById(oldPid).WaitForExit(20000); } catch { }
}
Updater.CleanUp();

// Only one copy of Freedom Fan should ever be in use: the installed one in Program Files, which the service runs.
// Started from anywhere else (Downloads, the Desktop, an old shortcut)? If this copy is newer, it upgrades the
// installed one first; either way it hands over to the installed copy, so an old download can never take over
// or leave the service behind on an old version.
if (!WindowsServiceHelpers.IsWindowsService() && !args.Contains("--uninstall", StringComparer.OrdinalIgnoreCase))
{
    try
    {
        var self = Path.GetFullPath(Environment.ProcessPath!);
        var installed = ServiceInstaller.InstalledExePath;
        if (ServiceInstaller.ServiceExists() && !self.Equals(Path.GetFullPath(installed), StringComparison.OrdinalIgnoreCase))
        {
            int mine = ServiceInstaller.BuildOf(self), theirs = ServiceInstaller.BuildOf(installed);
            if (mine > theirs)
            {
                ErrorLog.StartWindow();   // save problems from here on to errors.log
                ServiceInstaller.UpgradeInstalledFrom(self);
                ErrorLog.Add($"Upgraded the installed copy from build-{theirs} to build-{mine} (started from {self}).");
            }
            if (File.Exists(installed))
            {
                var pass = args.Where((a, i) => !a.Equals("--updated-from", StringComparison.OrdinalIgnoreCase)
                                                && !(i > 0 && args[i - 1].Equals("--updated-from", StringComparison.OrdinalIgnoreCase)))
                               .Select(a => a.Contains(' ') ? $"\"{a}\"" : a);
                Process.Start(new ProcessStartInfo(installed, string.Join(" ", pass)) { UseShellExecute = true });
                return;
            }
        }
    }
    catch (Exception ex) { ErrorLog.Add("Handing over to the installed copy", ex); }
}

bool trayOnly = args.Contains("--tray", StringComparer.OrdinalIgnoreCase);
Mutex? uiMutex = null;
if (!WindowsServiceHelpers.IsWindowsService())
{
    // One window/tray per user session: a second launch just brings the existing window up.
    uiMutex = new Mutex(true, @"Local\FreedomFan.UI", out bool first);
    if (!first)
    {
        if (!trayOnly)
            try { EventWaitHandle.OpenExisting(DashboardWindow.ShowEventName).Set(); } catch { }
        return;
    }

    static bool ServiceAnswers()
    {
        try
        {
            using var probe = new System.Net.Sockets.TcpClient();
            return probe.ConnectAsync("127.0.0.1", Port).Wait(300) && probe.Connected;
        }
        catch { return false; }
    }

    // The background service is already running the fans: be its window + tray icon.
    if (ServiceAnswers())
    {
        DashboardWindow.Run(url, startHidden: trayOnly, ownsEngine: false);
        GC.KeepAlive(uiMutex);
        return;
    }

    // The service is installed but not answering yet (starting up, restarting after an update, or stopped).
    // Never run a second copy of the fan engine here: two copies fight over the fans and the Kraken, and the
    // service can't start while this one holds its port. Wait for it (starting it if it's stopped), then be
    // its window. If it still isn't up, the window shows "service isn't running" with a Start it button.
    bool installed;
    try { installed = ServiceInstaller.ServiceExists(); } catch { installed = false; }
    if (installed)
    {
        bool askedToStart = false;
        var until = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < until && !ServiceAnswers())
        {
            if (!askedToStart && DateTime.UtcNow > until.AddSeconds(-27))
            {
                askedToStart = true;
                try
                {
                    using var sc = Process.Start(new ProcessStartInfo("sc.exe", "start FreedomFan") { CreateNoWindow = true, UseShellExecute = false });
                    sc?.WaitForExit(5000);
                }
                catch { }
            }
            Thread.Sleep(500);
        }
        DashboardWindow.Run(url, startHidden: trayOnly, ownsEngine: false);
        GC.KeepAlive(uiMutex);
        return;
    }
}

// Before anything reads or writes there: only SYSTEM and administrators may change the settings folder.
DataFolder.Secure();
if (WindowsServiceHelpers.IsWindowsService()) ErrorLog.StartService();   // before anything can log

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});
builder.Host.UseWindowsService(o => o.ServiceName = "FreedomFan");
// A problem in one background job (screen, update checks) must not shut down fan control:
// log it and keep the rest running. The control loop handles its own errors.
builder.Services.Configure<HostOptions>(o => o.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);
builder.WebHost.UseUrls($"http://127.0.0.1:{Port}");
// Local-only server: allow big uploads (update exe ≈ 85 MB, GIFs).
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 300L * 1024 * 1024);
// Only answer requests addressed to this machine by name (blocks DNS-rebinding tricks from web pages).
builder.Configuration["AllowedHosts"] = "127.0.0.1;localhost";
builder.Logging.AddEventLog(o => o.SourceName = "Freedom Fan");

builder.Services.AddSingleton(ConfigStore.Load());
builder.Services.AddSingleton<Updater>();
builder.Services.AddSingleton<ScreenController>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ScreenController>());
builder.Services.AddHostedService<UpdateChecker>();
builder.Services.AddSingleton<HealthTracker>();
builder.Services.AddSingleton<FanManager>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<FanManager>());
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    o.SerializerOptions.Converters.Add(new SafeFloat());
    o.SerializerOptions.Converters.Add(new SafeDouble());
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
});

var app = builder.Build();

// Every change must carry the secret key (see ApiToken): only Freedom Fan's own window can read it.
// It's also a custom header, which other websites can't send without a CORS preflight we never approve.
var apiToken = ApiToken.LoadOrCreate();
// Any request that fails inside Freedom Fan is written to errors.log with its address, so a "500" can be traced.
app.Use(async (ctx, next) =>
{
    try { await next(); }
    catch (Exception ex)
    {
        ErrorLog.Crash($"{ctx.Request.Method} {ctx.Request.Path}", ex);
        throw;
    }
});
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/api") && !HttpMethods.IsGet(ctx.Request.Method) &&
        !ApiToken.Matches(ctx.Request.Headers[ApiToken.Header], apiToken))
    {
        ctx.Response.StatusCode = 403;
        await ctx.Response.WriteAsync("Not allowed: changes can only be made from Freedom Fan's own window.");
        return;
    }
    await next();
});

var dashboard = new ManifestEmbeddedFileProvider(typeof(FanManager).Assembly, "wwwroot");
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = dashboard });
app.UseStaticFiles(new StaticFileOptions { FileProvider = dashboard });

app.UseWebSockets();

var api = app.MapGroup("/api");

api.MapGet("/state", (FanManager m) => m.State is { } s ? Results.Ok(s) : Results.StatusCode(503));
api.MapGet("/history", (FanManager m, int? range) => Results.Ok(m.History.Query(Math.Clamp(range ?? 600, 60, 86400))));
api.MapGet("/config", (FanManager m) => Results.Ok(m.GetConfig()));
api.MapPut("/settings", (FanManager m, AppConfig s) => { m.UpdateSettings(s); return Results.NoContent(); });
api.MapPost("/settings/patch", async (HttpContext ctx, FanManager m) =>
{
    try
    {
        using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
        var err = m.PatchSettings(doc.RootElement);
        return err == null ? Results.Ok(m.GetConfig()) : Fail("Save setting", err);
    }
    catch (Exception ex) { return Fail("Save setting", ex); }
});
api.MapPut("/channel", (FanManager m, ChannelPatch p) => m.PatchChannel(p) ? Results.NoContent() : Results.NotFound());
api.MapPost("/calibrate", (FanManager m, string? id) => Results.Ok(new { queued = m.StartCalibration(string.IsNullOrEmpty(id) ? null : id) }));
api.MapPost("/identify", (FanManager m, string id) => m.Identify(id) ? Results.NoContent() : Results.NotFound());
api.MapPost("/calibrate/cancel", (FanManager m) => { m.CancelCalibration(); return Results.NoContent(); });
api.MapGet("/diagnostics", (FanManager m) => Results.Text(m.Diagnostics()));
api.MapPut("/sensor", (FanManager m, SensorRename r) => { m.RenameSensor(r.Id, r.Name); return Results.NoContent(); });
api.MapPut("/tray", (FanManager m, TrayChoice r) => { m.SetTraySensor(r.SensorId); return Results.NoContent(); });

// Easter egg (click "Fan" in the title). A custom picture is kept on this PC only, never in the app.
var eggPath = Path.Combine(ConfigStore.Dir, "easter-egg.png");
api.MapGet("/egg", () => Results.Ok(new { custom = File.Exists(eggPath) }));
api.MapGet("/egg/image", () => File.Exists(eggPath) ? Results.File(File.ReadAllBytes(eggPath), "image/png") : Results.NotFound());
api.MapPost("/egg/upload", async (HttpContext ctx) =>
{
    try
    {
        using var ms = new MemoryStream();
        await ctx.Request.Body.CopyToAsync(ms);
        ms.Position = 0;
        // Re-save as a modest PNG (also drops any metadata in the original file).
        using var img = System.Drawing.Image.FromStream(ms);
        float k = Math.Min(1f, 600f / Math.Max(img.Width, img.Height));
        using var bmp = new System.Drawing.Bitmap(img, Math.Max(1, (int)(img.Width * k)), Math.Max(1, (int)(img.Height * k)));
        Directory.CreateDirectory(ConfigStore.Dir);
        bmp.Save(eggPath, System.Drawing.Imaging.ImageFormat.Png);
        return Results.NoContent();
    }
    catch (Exception ex) { return Fail("Easter egg picture", ex.Message.Contains("Parameter") ? "That file isn't a picture Freedom Fan can read." : ex.Message); }
});
api.MapPost("/egg/reset", () => { try { File.Delete(eggPath); } catch { } return Results.NoContent(); });

// Learning Auto.
api.MapGet("/learning", (FanManager m) => Results.Ok(m.LearningInfo()));
api.MapPost("/learning/reset", (FanManager m, string? id) => { m.ResetLearning(id); return Results.NoContent(); });

// Kraken screen.
api.MapGet("/screen", (FanManager m, ScreenController sc) =>
{
    var c = m.GetScreenConfig();
    var k = m.Kraken;
    return Results.Ok(new
    {
        supported = k?.ScreenSupported == true,
        error = sc.Error,
        mode = c.Mode, brightness = c.Brightness, rotation = c.Rotation,
        overlaySensorId = c.OverlaySensorId, overlaySensorId2 = c.OverlaySensorId2,
        overlayKind = c.OverlayKind ?? (c.OverlaySensorId != null ? "Temp" : "None"), clock24h = c.Clock24h,
        maxFps = c.MaxFps,
        textScale = c.TextScale, colorReadouts = c.ColorReadouts, showLabels = c.ShowLabels, label1 = c.Label1, label2 = c.Label2,
        overlayPosition = c.OverlayPosition, overlayBackground = c.OverlayBackground,
        imageFit = c.ImageFit, imageZoom = c.ImageZoom, imageOffsetX = c.ImageOffsetX, imageOffsetY = c.ImageOffsetY,
        autoLabel1 = sc.AutoLabel(0), autoLabel2 = sc.AutoLabel(1),
        hasUpload = sc.HasUpload, uploadFrames = sc.UploadFrames, fps = Math.Round(sc.Fps, 1),
    });
});
api.MapPut("/screen", (FanManager m, ScreenController sc, ScreenConfig c) =>
{
    m.UpdateScreenConfig(c);
    sc.Changed();
    return Results.NoContent();
});
api.MapPost("/screen/upload", async (HttpContext ctx, FanManager m, ScreenController sc) =>
{
    try
    {
        using var ms = new MemoryStream();
        await ctx.Request.Body.CopyToAsync(ms);
        if (ms.Length == 0) return Fail("Screen upload", "The file arrived empty.");
        var err = sc.SetUpload(ms.ToArray());
        if (err != null) return Fail("Screen upload", err);
        var c = m.GetScreenConfig();
        c.Mode = ScreenMode.Image;
        m.UpdateScreenConfig(c);
        sc.Changed();
        return Results.NoContent();
    }
    catch (Exception ex) { return Fail("Screen upload", ex); }
});
api.MapGet("/screen/preview.png", (ScreenController sc) =>
    sc.PreviewPng() is { } png ? Results.File(png, "image/png") : Results.NoContent());

// In-app updates.
api.MapGet("/update", (Updater u) => Results.Ok(u.Info()));

// Linked fans.
api.MapPost("/group", (FanManager m, GroupRequest g) => m.SetGroup(g.Name, g.Ids ?? new()) is string err ? Results.BadRequest(err) : Results.NoContent());

// Fan health (optional).
api.MapGet("/health", (FanManager m) =>
{
    var st = m.State;
    var fans = (st?.Channels ?? new()).Where(c => !c.Hidden)
        .Select(c => new { c.Id, c.Name, c.IsPump, health = m.Health.Report(c.Id, c.IsPump) }).ToList();
    return Results.Ok(new { enabled = st?.HealthEnabled ?? false, fans });
});
api.MapPost("/health/reset", (FanManager m, string id) => { m.Health.ResetBaseline(id); return Results.NoContent(); });
api.MapPost("/health/ack", (FanManager m, string id) =>
{
    var ch = m.State?.Channels.FirstOrDefault(c => c.Id == id);
    m.Health.Acknowledge(id, ch?.IsPump ?? false);
    return Results.NoContent();
});
api.MapPost("/health/unack", (FanManager m, string id) => { m.Health.Unacknowledge(id); return Results.NoContent(); });
api.MapPost("/health/clear", (FanManager m) => { m.Health.Clear(); return Results.NoContent(); });
// The control panel calls this when it opens, so a new version shows up right away.
api.MapPost("/update/nudge", () => { UpdateChecker.Nudge(); return Results.NoContent(); });
api.MapPost("/update/whatsnew/seen", (Updater u) => { u.WhatsNewSeen(); return Results.NoContent(); });
api.MapPost("/update/check", async (Updater u) => { await u.CheckAsync(); return Results.Ok(u.Info()); });
api.MapPost("/update/apply", (Updater u) =>
{
    _ = Task.Run(() => u.ApplyAsync(() => app.StopAsync()));
    return Results.Accepted();
});

// Install a FreedomFan.exe the user picked, copied straight from where it's saved (fast).
api.MapPost("/update/frompath", async (HttpContext ctx, Updater u) =>
{
    try
    {
        using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
        var path = doc.RootElement.GetProperty("path").GetString();
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return Fail("Update from file", "Couldn't find that file.");
        File.Copy(path, Updater.IncomingPath, overwrite: true);
    }
    catch (Exception ex) { return Fail("Update from file", ex); }
    _ = Task.Run(() => u.InstallUploadedAsync(() => app.StopAsync()));
    return Results.Accepted();
});

// Install a FreedomFan.exe the user picked (raw file bytes in the request body).
api.MapPost("/update/upload", async (HttpContext ctx, Updater u) =>
{
    try
    {
        await using (var f = File.Create(Updater.IncomingPath))
            await ctx.Request.Body.CopyToAsync(f);
        if (new FileInfo(Updater.IncomingPath).Length < 1024 * 1024) return Fail("Update from file", "The file arrived incomplete.");
    }
    catch (Exception ex) { return Fail("Update from file", ex); }
    _ = Task.Run(() => u.InstallUploadedAsync(() => app.StopAsync()));
    return Results.Accepted();
});

// Settings backup / restore.
api.MapGet("/errors", () => Results.Text(ErrorLog.Recent()));
api.MapGet("/config/export", (FanManager m) =>
{
    var json = JsonSerializer.SerializeToUtf8Bytes(m.ExportConfig(), new JsonSerializerOptions { WriteIndented = true });
    return Results.File(json, "application/json", $"FreedomFan-settings-{DateTime.Now:yyyy-MM-dd}.json");
});
api.MapPost("/config/import", async (HttpContext ctx, FanManager m) =>
{
    try
    {
        var cfg = await JsonSerializer.DeserializeAsync<AppConfig>(ctx.Request.Body,
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } });
        if (cfg == null) return Fail("Restore settings", "The file is empty.");
        m.ImportConfig(cfg);
        return Results.NoContent();
    }
    catch (JsonException) { return Fail("Restore settings", "That isn't a Freedom Fan settings file."); }
    catch (Exception ex) { return Fail("Restore settings", ex); }
});

// "Start with Windows": installs / enables the background service.
api.MapGet("/autostart", () => Results.Ok(new { enabled = ServiceInstaller.IsAutoStart() }));
api.MapPut("/autostart", (AutoStartRequest r) =>
{
    try
    {
        if (!r.Enabled) { ServiceInstaller.DisableAutoStart(); return Results.Ok(new { enabled = false, handover = false }); }
        ServiceInstaller.EnableAutoStart();
        bool handover = !WindowsServiceHelpers.IsWindowsService();
        if (handover)
        {
            // Running from a double-click: hand the fans over to the background service right away.
            // The window stays open and reconnects to the service by itself.
            _ = Task.Run(async () =>
            {
                await Task.Delay(500);
                await app.StopAsync();
                try { ServiceInstaller.StartService(); }
                catch (Exception ex) { DashboardWindow.Message("Couldn't start the background service: " + ex.Message, error: true); }
            });
        }
        return Results.Ok(new { enabled = true, handover });
    }
    catch (Exception ex) { return Results.Problem(ex.Message); }
});
api.MapPost("/all/{mode}", (FanManager m, FanMode mode) => { m.SetAllModes(mode); return Results.NoContent(); });

// Live updates: pushes the current state once per poll interval.
app.Map("/ws", async (HttpContext ctx, FanManager m) =>
{
    var origin = ctx.Request.Headers.Origin.ToString();
    if (!ctx.WebSockets.IsWebSocketRequest ||
        (origin != "" && origin != $"http://127.0.0.1:{Port}" && origin != $"http://localhost:{Port}"))
    {
        ctx.Response.StatusCode = 400;
        return;
    }
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    var json = ctx.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
    long lastSent = 0;
    while (ws.State == WebSocketState.Open && !ctx.RequestAborted.IsCancellationRequested)
    {
        var s = m.State;
        if (s != null && s.Time != lastSent)
        {
            lastSent = s.Time;
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(s, json));
            try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ctx.RequestAborted); }
            catch { break; }
        }
        try { await Task.Delay(250, ctx.RequestAborted); } catch (OperationCanceledException) { break; }
    }
});

if (WindowsServiceHelpers.IsWindowsService())
{
    AppDomain.CurrentDomain.UnhandledException += (_, e) =>
    {
        if (e.ExceptionObject is Exception ex) ErrorLog.Crash("the service", ex);
    };
    TaskScheduler.UnobservedTaskException += (_, e) => { ErrorLog.Crash("a background task", e.Exception); e.SetObserved(); };
    var life = app.Services.GetRequiredService<IHostApplicationLifetime>();
    life.ApplicationStopping.Register(() => ErrorLog.CleanStop("Windows asked it to stop (shutdown, restart or update)."));
    try { app.Run(); }
    catch (Exception ex)
    {
        ErrorLog.Crash("startup", ex);
        Environment.ExitCode = 1;   // non-zero: Windows' restart-on-failure applies
        throw;
    }
}
else
{
    // Double-clicked: run the fan loop in this process while the window is open.
    // Closing the window stops Freedom Fan and hands every fan back to BIOS / Kraken control.
    // (Install the service to keep Freedom Fan running with the window closed.)
    try { app.Start(); }
    catch (Exception ex)
    {
        DashboardWindow.Message("Freedom Fan couldn't start: " + ex.Message, error: true);
        return;
    }
    DashboardWindow.Run(url, startHidden: trayOnly, ownsEngine: true);
    app.StopAsync().GetAwaiter().GetResult();
    GC.KeepAlive(uiMutex);
}

// Readable failure for the control panel (plain text), also kept for "Copy diagnostics".
static IResult Fail(string where, object problem)
{
    var msg = problem is Exception ex ? ex.Message : problem.ToString()!;
    if (problem is Exception e) ErrorLog.Add(where, e); else ErrorLog.Add($"{where}: {msg}");
    return Results.Text(msg, "text/plain", statusCode: 400);
}

record AutoStartRequest(bool Enabled);
record SensorRename(string Id, string? Name);
record TrayChoice(string? SensorId);

sealed record GroupRequest(string? Name, List<string>? Ids);
