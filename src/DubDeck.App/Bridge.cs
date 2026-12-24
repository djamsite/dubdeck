using System.Text.Json;
using System.Windows.Threading;
using DubDeck.Core;
using DubDeck.Service;
using Microsoft.Web.WebView2.Core;

namespace DubDeck.App;

/// <summary>
/// The in-process bridge between the web UI (running in WebView2) and the engine. No HTTP, no
/// localhost: the UI posts a JSON request string, we run it against <see cref="JobManager"/> and post a
/// JSON reply back. One timer, shared by all windows, pushes a live snapshot of every job + system load
/// (the desktop equivalent of the server's SSE stream), so all windows always show the same numbers.
/// </summary>
public sealed class Bridge : IDisposable
{
    private readonly CoreWebView2 _web;
    private readonly JobManager _jobs;
    private readonly IDetachHost? _host;
    private readonly Dispatcher _ui;

    public Bridge(CoreWebView2 web, JobManager jobs, IDetachHost? host = null)
    {
        _web = web;
        _jobs = jobs;
        _host = host;
        _ui = Dispatcher.CurrentDispatcher;
        _web.WebMessageReceived += OnMessage;
        _web.NavigationStarting += StayHome;
        Open.Add(this);
        // 400 ms keeps the UI feeling instant (button → state) without meaningful cost for a few jobs.
        if (_clock == null)
        {
            _clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _clock.Tick += (_, _) => PushLive(_jobs);
            _clock.Start();
        }
        PushLive(_jobs);
    }

    /// <summary>Only DubDeck's own pages may be shown and may give orders: whoever talks to the bridge can copy and delete files.</summary>
    private const string Home = "https://app.dubdeck/";
    private static bool Own(string? uri) => uri != null && uri.StartsWith(Home, StringComparison.OrdinalIgnoreCase);
    // A link dropped on the window would otherwise open here, with the bridge attached.
    private static void StayHome(object? sender, CoreWebView2NavigationStartingEventArgs e) { if (!Own(e.Uri)) e.Cancel = true; }

    // Only touched on the UI thread.
    private static readonly List<Bridge> Open = new();
    private static DispatcherTimer? _clock;
    private static bool _building;

    /// <summary>The message is put together on another thread, so a long job list does not make the window stutter.</summary>
    private static async void PushLive(JobManager jobs)
    {
        if (_building) return;
        _building = true;
        try
        {
            var payload = new { @event = "live", data = new { jobs = jobs.All().Select(v => v.Snapshot), system = jobs.Monitor.Current, shutdownWhenDone = jobs.ShutdownWhenDone, inbox = Inbox.Waiting } };
            var text = await Task.Run(() => JsonSerializer.Serialize(payload, Facade.Json));
            foreach (var b in Open.ToArray()) try { b._web.PostWebMessageAsString(text); } catch { /* that window is closing */ }
        }
        catch { /* the next tick tries again */ }
        finally { _building = false; }
    }

    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!Own(e.Source)) return;
        string raw;
        try { raw = e.TryGetWebMessageAsString(); }
        catch { return; }
        if (string.IsNullOrEmpty(raw)) return;
        if (raw is "drop:from" or "drop:to")
        {
            // Files dropped on the page. Only WebView2 itself can say where they are.
            var paths = e.AdditionalObjects.OfType<CoreWebView2File>().Select(f => f.Path).Where(p => !string.IsNullOrEmpty(p)).ToArray();
            _web.PostWebMessageAsString(JsonSerializer.Serialize(new { @event = "bring", data = new[] { new Inbox.Item(raw == "drop:to", paths) } }, Facade.Json));
            return;
        }
        // Run off the UI thread so a slow call (e.g. a recursive folder-size scan) never freezes the
        // window; the reply is marshalled back for PostWebMessageAsString, which must run on the UI thread.
        _ = Task.Run(() => Handle(raw));
    }

    private void Handle(string raw)
    {
        long id = 0;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            id = root.TryGetProperty("id", out var idEl) ? idEl.GetInt64() : 0;
            var method = root.GetProperty("method").GetString() ?? "";
            var p = root.TryGetProperty("params", out var pp) ? pp : default;
            var result = Dispatch(method, p);
            Reply(id, true, result, null);
            if (method.StartsWith("jobs.") && method is not ("jobs.log" or "jobs.errors" or "jobs.list" or "jobs.get" or "jobs.history")) _ = _ui.BeginInvoke(() => PushLive(_jobs)); // the other windows see it at once
        }
        catch (Exception ex)
        {
            Reply(id, false, null, ex.Message);
        }
    }

    private void Reply(long id, bool ok, object? result, string? error)
    {
        string msg;
        try { msg = JsonSerializer.Serialize(new { id, ok, result, error }, Facade.Json); }
        catch { return; }
        try { _ui.BeginInvoke(() => { try { _web.PostWebMessageAsString(msg); } catch { } }); }
        catch { }
    }

    private object? Dispatch(string method, JsonElement p)
    {
        switch (method)
        {
            case "presets.list": return _jobs.AllPresets();
            case "presets.save": return _jobs.SavePreset(Req<Preset>(p));
            case "presets.delete": return new { ok = _jobs.DeletePreset(Str(p, "id")) };

            case "jobs.list": return _jobs.All();
            case "jobs.get": return _jobs.Get(Str(p, "id")) ?? throw new KeyNotFoundException("Job not found");
            case "jobs.create": { var a = Req<CreateArgs>(p); return _jobs.Create(a.Definition, a.Schedule, a.Start); }
            case "jobs.update": { var a = Req<UpdateArgs>(p); return _jobs.Update(a.Id, a.Definition, a.Schedule); }
            case "jobs.remove": _jobs.Delete(Str(p, "id")); return null;
            case "jobs.history": return _jobs.Archived();
            case "jobs.archive": _jobs.Archive(Str(p, "id")); return null;
            case "jobs.restore": return _jobs.Restore(Str(p, "id"));
            case "jobs.clone": return _jobs.Clone(Str(p, "id"));
            case "jobs.clear": return new { cleared = _jobs.ClearFinished() };
            case "jobs.start": _jobs.Start(Str(p, "id")); return null;
            case "jobs.pause": _jobs.Pause(Str(p, "id")); return null;
            case "jobs.resume": _jobs.Resume(Str(p, "id")); return null;
            case "jobs.stop": _jobs.Stop(Str(p, "id")); return null;
            case "jobs.retry": _jobs.Retry(Str(p, "id")); return null;
            case "jobs.tune": { var a = Req<TuneArgs>(p); _jobs.Tune(a.Id, a.Threads, a.BandwidthMBps); return null; }
            case "jobs.log":
            {
                var a = Req<LogArgs>(p);
                var level = Enum.TryParse<LogLevel>(a.Level, true, out var lv) ? lv : LogLevel.Info;
                return _jobs.GetLog(a.Id, a.Max is > 0 ? a.Max.Value : 500, level);
            }
            case "jobs.errors": return _jobs.GetErrors(Str(p, "id"));
            case "jobs.errorsCsv":
            {
                var jid = Str(p, "id");
                return new { filename = $"dubdeck-{jid}-errors.csv", text = Facade.ErrorsCsv(_jobs.GetErrors(jid)) };
            }

            case "jobs.report":
            {
                var name = string.Join("_", (_jobs.Get(Str(p, "id"))?.Definition.Name ?? "job").Split(System.IO.Path.GetInvalidFileNameChars()));
                var copy = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"DubDeck report {name[..Math.Min(name.Length, 60)]} {DateTime.Now:yyyy-MM-dd HHmmss}.xlsx");
                if (!_jobs.WriteReportBook(Str(p, "id"), copy)) throw new KeyNotFoundException("There is no report for this job yet. Run it once.");
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(copy) { UseShellExecute = true }); return new { opened = true }; }
                catch (System.ComponentModel.Win32Exception) // nothing here opens .xlsx: show where the file is
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"/select,\"{copy}\"") { UseShellExecute = true });
                    return new { opened = false };
                }
            }
            case "jobs.folder":
            {
                var dir = _jobs.Get(Str(p, "id"))?.Definition.Destination ?? throw new KeyNotFoundException("Job not found");
                if (!System.IO.Directory.Exists(dir)) throw new System.IO.DirectoryNotFoundException("The destination folder cannot be reached now."); // also: never start a file
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(System.IO.Path.TrimEndingDirectorySeparator(dir) + "\\") { UseShellExecute = true });
                return null;
            }
            case "app.elevate":
                if (_jobs.HasActiveJobs) throw new InvalidOperationException("Jobs are still running. Wait for them or stop them first.");
                return _ui.Invoke(() => _host?.RestartAsAdmin() ?? false);
            case "inbox.take": return Inbox.Take();

            case "system": return Facade.SystemInfo(_jobs);
            case "fs": return Facade.BrowseFs(p.ValueKind == JsonValueKind.Object && p.TryGetProperty("path", out var pe) ? pe.GetString() : null);
            case "fs.size": return Facade.DirSize(Str(p, "path"));

            case "settings.get":
                return new { _jobs.Settings.MaxParallelJobs, _jobs.Settings.AutoResumeOnStartup, _jobs.Settings.Notify, _jobs.DataDir, apiKey = "", version = typeof(CopyJob).Assembly.GetName().Version?.ToString(3), admin = Environment.IsPrivilegedProcess };
            case "settings.save":
            {
                var a = Req<SettingsArgs>(p);
                _jobs.UpdateSettings(a.MaxParallelJobs, a.AutoResumeOnStartup, a.Notify);
                return null;
            }
            case "system.shutdownWhenDone":
                _jobs.SetShutdownWhenDone(p.ValueKind == JsonValueKind.Object && p.TryGetProperty("enabled", out var en) && en.GetBoolean());
                return null;

            // Show a job in its own taskbar window. Window work must run on the UI thread.
            case "window.detach": { var jid = Str(p, "id"); _ui.Invoke(() => _host?.Detach(jid)); return null; }
            case "window.mini":
            {
                bool? on = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("on", out var o) ? o.GetBoolean() : null;
                _ui.BeginInvoke(() => _host?.Mini(on)); // not Invoke: closing disposes the bridge this call came through
                return null;
            }
            case "window.miniAuto": { var on = p.GetProperty("enabled").GetBoolean(); _ui.BeginInvoke(() => _host?.MiniAuto(on)); return null; }
            case "window.miniHeight": { var tall = p.GetProperty("height").GetDouble(); _ui.BeginInvoke(() => _host?.MiniHeight(tall)); return null; }
            case "window.miniHome": _ui.BeginInvoke(() => _host?.MiniHome()); return null;
            case "window.miniDone": _ui.BeginInvoke(() => _host?.MiniDone()); return null;
            case "window.miniHop": _ui.BeginInvoke(() => _host?.MiniHop()); return null;
            case "window.main": { var jid = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("id", out var i) ? i.GetString() : null; _ui.BeginInvoke(() => _host?.ShowMain(jid)); return null; }

            default: throw new InvalidOperationException($"Unknown method '{method}'");
        }
    }

    private static T Req<T>(JsonElement p) =>
        p.Deserialize<T>(Facade.Json) ?? throw new ArgumentException("Missing request body");

    private static string Str(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) ? v.GetString() ?? "" : "";

    public void Dispose()
    {
        Open.Remove(this);
        if (Open.Count == 0) { _clock?.Stop(); _clock = null; }
        _web.WebMessageReceived -= OnMessage;
        _web.NavigationStarting -= StayHome;
    }

    private sealed record CreateArgs(JobDefinition Definition, JobSchedule? Schedule, bool Start);
    private sealed record UpdateArgs(string Id, JobDefinition Definition, JobSchedule? Schedule);
    private sealed record TuneArgs(string Id, int? Threads, double? BandwidthMBps);
    private sealed record LogArgs(string Id, string Level, int? Max);
    private sealed record SettingsArgs(int? MaxParallelJobs, bool? AutoResumeOnStartup, bool? Notify);
}
