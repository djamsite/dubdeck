using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DubDeck.Core;
using DubDeck.Service;

ThreadPool.SetMinThreads(64, 64);

// Content root = the exe's own folder, so wwwroot is found no matter the working directory
// (double-clicked, run from another folder, or hosted as a Windows Service).
// DubDeck's own switches come out first: a switch without a value would otherwise swallow the argument behind it.
bool requireKey = Guard.TakeSwitch(ref args, "--require-key"), noBrowser = Guard.TakeSwitch(ref args, "--no-browser");
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Host.UseWindowsService(o => o.ServiceName = "DubDeck");
// A service has more rights than the people who use the PC, and all of them can reach 127.0.0.1. So there everybody
// needs the key, and only administrators can read it. "--require-key" does the same for a server started by hand.
bool service = Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService(), everybodyNeedsKey = service || requireKey, wasOpen = false;
if (service && OperatingSystem.IsWindows()) Guard.CheckProgramFolder(AppContext.BaseDirectory);
if (everybodyNeedsKey && OperatingSystem.IsWindows()) wasOpen = Guard.LockFolder(JobManager.FolderFor(builder.Configuration));
if (string.IsNullOrEmpty(builder.Configuration["urls"]) && Environment.GetEnvironmentVariable("ASPNETCORE_URLS") == null)
    builder.WebHost.UseUrls("http://127.0.0.1:8640");
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
});
builder.Services.AddSingleton<JobManager>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<JobManager>());
builder.Services.AddProblemDetails();

var app = builder.Build();
var jobs = app.Services.GetRequiredService<JobManager>();
if (wasOpen) jobs.NewKey(); // others could have read the old one

// ---------------------------------------------------------------- security
app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["X-Frame-Options"] = "DENY";
    h["Referrer-Policy"] = "no-referrer";
    h["Content-Security-Policy"] = "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'";

    // Loopback callers are trusted (desktop use). Any remote caller needs the API key, and so does a web page of
    // someone else that is open in the browser of this PC: it also calls from loopback, but under its own name.
    if (ctx.Request.Path.StartsWithSegments("/api") && !(!everybodyNeedsKey && IsLoopback(ctx.Connection.RemoteIpAddress) && !Forwarded(ctx.Request) && OwnPage(ctx.Request)))
    {
        string? key = ctx.Request.Headers["X-Api-Key"].FirstOrDefault() ?? ctx.Request.Query["key"].FirstOrDefault();
        if (key == null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(jobs.Settings.ApiKey)))
        {
            ctx.Response.StatusCode = 401;
            await ctx.Response.WriteAsJsonAsync(new { error = "API key required" });
            return;
        }
    }
    await next();
});

app.UseExceptionHandler(b => b.Run(async ctx =>
{
    var ex = ctx.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
    ctx.Response.StatusCode = ex switch
    {
        KeyNotFoundException => 404,
        ArgumentException => 400,
        InvalidOperationException => 409,
        _ => 500,
    };
    await ctx.Response.WriteAsJsonAsync(new { error = ex?.Message ?? "Unexpected error" });
}));

app.UseDefaultFiles();
// Files under assets/ carry a hash in their name. Everything else is checked for a newer version each time,
// so an update never shows a stale page.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = c => { if (!c.Context.Request.Path.StartsWithSegments("/assets")) c.Context.Response.Headers.CacheControl = "no-cache"; },
});

// ---------------------------------------------------------------- API
var api = app.MapGroup("/api");

api.MapGet("/health", () => new { status = "ok", version = typeof(CopyJob).Assembly.GetName().Version?.ToString(3), time = DateTime.UtcNow });

api.MapGet("/presets", () => jobs.AllPresets());
api.MapPost("/presets", (Preset p) => jobs.SavePreset(p));
api.MapDelete("/presets/{id}", (string id) => jobs.DeletePreset(id) ? Results.NoContent() : Results.NotFound());

api.MapGet("/settings", () => new { jobs.Settings.MaxParallelJobs, jobs.Settings.AutoResumeOnStartup, jobs.Settings.Notify, jobs.DataDir, Version = typeof(CopyJob).Assembly.GetName().Version?.ToString(3), ApiKey = jobs.Settings.ApiKey });
api.MapPut("/settings", (SettingsUpdate u) => { jobs.UpdateSettings(u.MaxParallelJobs, u.AutoResumeOnStartup, u.Notify); return Results.NoContent(); });

api.MapGet("/system", () => Facade.SystemInfo(jobs));

api.MapGet("/fs", (string? path) => Facade.BrowseFs(path));
api.MapGet("/fs/size", (string path) => Facade.DirSize(path));

api.MapPost("/jobs/clear", () => new { cleared = jobs.ClearFinished() });
api.MapPost("/system/shutdown-when-done", (ShutdownToggle t) => { jobs.SetShutdownWhenDone(t.Enabled); return Results.Accepted(); });

api.MapGet("/jobs", () => jobs.All());
api.MapGet("/jobs/history", () => jobs.Archived());
api.MapPost("/jobs/{id}/archive", (string id) => { jobs.Archive(id); return Results.Accepted(); });
api.MapPost("/jobs/{id}/restore", (string id) => jobs.Restore(id));
api.MapGet("/jobs/{id}", (string id) => jobs.Get(id) is { } v ? Results.Ok(v) : Results.NotFound());
api.MapPost("/jobs", (CreateJob req) => jobs.Create(req.Definition, req.Schedule, req.Start));
api.MapPut("/jobs/{id}", (string id, CreateJob req) => jobs.Update(id, req.Definition, req.Schedule));
api.MapDelete("/jobs/{id}", (string id) => { jobs.Delete(id); return Results.NoContent(); });
api.MapPost("/jobs/{id}/clone", (string id) => jobs.Clone(id));
api.MapPost("/jobs/{id}/start", (string id) => { jobs.Start(id); return Results.Accepted(); });
api.MapPost("/jobs/{id}/pause", (string id) => { jobs.Pause(id); return Results.Accepted(); });
api.MapPost("/jobs/{id}/resume", (string id) => { jobs.Resume(id); return Results.Accepted(); });
api.MapPost("/jobs/{id}/stop", (string id) => { jobs.Stop(id); return Results.Accepted(); });
api.MapPost("/jobs/{id}/retry", (string id) => { jobs.Retry(id); return Results.Accepted(); });
api.MapPost("/jobs/{id}/tune", (string id, TuneRequest t) => { jobs.Tune(id, t.Threads, t.BandwidthMBps); return Results.Accepted(); });
api.MapGet("/jobs/{id}/log", (string id, int? max, DubDeck.Core.LogLevel? level) =>
    jobs.GetLog(id, Math.Clamp(max ?? 500, 1, 5000), level ?? DubDeck.Core.LogLevel.Info));
api.MapGet("/jobs/{id}/errors", (string id) => jobs.GetErrors(id));
api.MapGet("/jobs/{id}/errors.csv", (string id) =>
{
    var csv = Facade.ErrorsCsv(jobs.GetErrors(id));
    return Results.File(Encoding.UTF8.GetBytes(csv), "text/csv", $"dubdeck-{id}-errors.csv");
});

api.MapGet("/jobs/{id}/report.xlsx", (string id) =>
{
    var temp = Path.Combine(Path.GetTempPath(), $"dubdeck-{Guid.NewGuid():N}.xlsx");
    try
    {
        return jobs.WriteReportBook(id, temp)
            ? Results.File(new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.None, 65536, FileOptions.DeleteOnClose), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"dubdeck-{id}-report.xlsx")
            : Results.NotFound(new { error = "There is no report for this job yet." });
    }
    catch { File.Delete(temp); throw; }
});
api.MapGet("/jobs/{id}/report.csv", (string id) =>
    jobs.ReportFile(id) is { } f ? Results.File(f, "text/csv", $"dubdeck-{id}-report.csv") : Results.NotFound(new { error = "There is no report for this job yet." }));

// Server-sent events: one push per second with every job + system load. Cheap and proxy-friendly.
api.MapGet("/events", async (HttpContext ctx, CancellationToken ct) =>
{
    ctx.Response.Headers.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.Headers["X-Accel-Buffering"] = "no";
    var opts = ctx.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
    while (!ct.IsCancellationRequested)
    {
        var payload = new
        {
            jobs = jobs.All().Select(v => v.Snapshot),
            system = jobs.Monitor.Current,
            shutdownWhenDone = jobs.ShutdownWhenDone,
        };
        await ctx.Response.WriteAsync("data: " + JsonSerializer.Serialize(payload, opts) + "\n\n", ct);
        await ctx.Response.Body.FlushAsync(ct);
        try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { break; }
    }
});

app.MapFallbackToFile("index.html");

app.Logger.LogInformation("DubDeck data folder: {Dir}", jobs.DataDir);

// When launched interactively (double-click / console, not a Windows Service), pop the UI open.
app.Lifetime.ApplicationStarted.Register(() =>
{
    if (!Environment.UserInteractive || noBrowser) return;
    var addr = (app.Urls.FirstOrDefault() ?? "http://127.0.0.1:8640")
        .Replace("0.0.0.0", "127.0.0.1").Replace("[::]", "127.0.0.1").Replace("+", "127.0.0.1");
    Console.WriteLine($"\n  DubDeck is running. Open {addr}\n  Press Ctrl+C to stop.\n");
    try { Process.Start(new ProcessStartInfo(addr) { UseShellExecute = true }); } catch { }
});

app.Run();

// ---------------------------------------------------------------- helpers
// A proxy on this PC also calls from loopback, for somebody who can be anywhere.
static bool Forwarded(HttpRequest r) => r.Headers.Keys.Any(k => k.StartsWith("X-Forwarded", StringComparison.OrdinalIgnoreCase)
    || k.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) || k.Equals("X-Real-IP", StringComparison.OrdinalIgnoreCase) || k.Equals("Via", StringComparison.OrdinalIgnoreCase));

static bool OwnPage(HttpRequest r)
{
    if (r.Host.Host.Trim('[', ']') is not ("localhost" or "127.0.0.1" or "::1")) return false; // a foreign name that points here
    if (r.Headers.Origin.FirstOrDefault() is { } o && !string.Equals(o, $"{r.Scheme}://{r.Host}", StringComparison.OrdinalIgnoreCase)) return false;
    return r.Headers["Sec-Fetch-Site"].FirstOrDefault() is null or "same-origin" or "none";
}

static bool IsLoopback(IPAddress? ip) => ip == null || IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.IPv6Loopback);

record CreateJob(JobDefinition Definition, JobSchedule? Schedule, bool Start);
record TuneRequest(int? Threads, double? BandwidthMBps);
record SettingsUpdate(int? MaxParallelJobs, bool? AutoResumeOnStartup, bool? Notify);
record ShutdownToggle(bool Enabled);
