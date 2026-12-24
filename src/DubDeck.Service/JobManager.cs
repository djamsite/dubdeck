using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DubDeck.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DubDeck.Service;

public sealed record JobSchedule(bool Enabled, DateTime? StartAtUtc, int? RepeatMinutes);

public sealed record RunSummary(DateTime StartedUtc, DateTime? FinishedUtc, JobState State, string? Message,
    long FilesCopied, long FilesSkipped, long FilesFailed, long FilesDeleted, long BytesCopied, double AvgRateBps, double Seconds);

public sealed class JobRecord
{
    public required JobDefinition Definition { get; set; }
    public JobSchedule? Schedule { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public JobSnapshot? LastSnapshot { get; set; }
    public List<RunSummary> History { get; set; } = new();
    /// <summary>Set while the job is waiting or running, so a crash or power cut cannot lose that it was.</summary>
    public bool ResumeOnStartup { get; set; }
    /// <summary>Cleared from the list, but kept in the history until it is deleted there.</summary>
    public DateTime? ArchivedUtc { get; set; }

    // Transient (not persisted): the failed paths a pending run should retry, and whether we already
    // auto-retried this run so we don't loop.
    [System.Text.Json.Serialization.JsonIgnore] public HashSet<string>? PendingRetry { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public bool AutoRetried { get; set; }
    /// <summary>Start was pressed while the last run was still closing its files.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool StartAgain { get; set; }
}

public sealed class ServerSettings
{
    public int MaxParallelJobs { get; set; } = 3;
    public bool AutoResumeOnStartup { get; set; } = true;
    /// <summary>Tell the user in a Windows notification when a job ends or needs them.</summary>
    public bool Notify { get; set; } = true;
    public string ApiKey { get; set; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
}

public sealed record JobView(JobDefinition Definition, JobSchedule? Schedule, JobSnapshot Snapshot, DateTime CreatedUtc, IReadOnlyList<RunSummary> History, DateTime? ArchivedUtc = null);

/// <summary>
/// Owns every job: persistence, a FIFO queue with a parallel-job cap, scheduling,
/// graceful shutdown (jobs stop with their journal and resume on next start).
/// </summary>
public sealed class JobManager : BackgroundService
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _dataDir;
    private readonly ILogger<JobManager> _log;
    private readonly ConcurrentDictionary<string, JobRecord> _records = new();
    private readonly ConcurrentDictionary<string, CopyJob> _running = new();
    private readonly LinkedList<string> _queue = new();
    private readonly object _lock = new();
    private readonly object _saveLock = new();
    private List<Preset> _customPresets = new();
    private volatile bool _shuttingDown;
    private FileStream? _only;

    /// <summary>A job is over (after its automatic second try, if there was one).</summary>
    public event Action<JobSnapshot>? JobEnded;
    /// <summary>A job stopped by itself and waits for the user, for example because the disk is full.</summary>
    public event Action<JobSnapshot>? JobNeedsYou;

    public ServerSettings Settings { get; private set; } = new();
    public ResourceMonitor Monitor { get; } = ResourceMonitor.Shared;
    public string DataDir => _dataDir;

    // Per-session opt-in: shut the PC down once every job is finished and all succeeded.
    public bool ShutdownWhenDone { get; private set; }
    private bool _shutdownScheduled;

    public void SetShutdownWhenDone(bool enabled)
    {
        ShutdownWhenDone = enabled;
        if (!enabled && _shutdownScheduled)
        {
            _shutdownScheduled = false;
            RunShutdown("/a");   // abort a pending shutdown
        }
    }

    private void CheckShutdown()
    {
        if (!ShutdownWhenDone || _shuttingDown) return;
        lock (_lock) if (_running.Count > 0 || _queue.Count > 0) return;   // still work to do
        var states = _records.Values.Where(r => r.ArchivedUtc == null).Select(r => r.LastSnapshot?.State).ToList();
        if (!states.Any(s => s == JobState.Completed)) return;             // nothing actually ran to success
        ShutdownWhenDone = false;
        if (states.Any(s => s is JobState.Failed or JobState.CompletedWithErrors or JobState.Stopped or JobState.Interrupted))
        {
            _log.LogWarning("Shutdown-when-done cancelled: not every job succeeded");
            return;
        }
        _log.LogInformation("All transfers complete, scheduling shutdown in 60s");
        _shutdownScheduled = true;
        RunShutdown("/s /t 60 /c \"DubDeck: all transfers complete. Run 'shutdown /a' to cancel.\"");
    }

    private void RunShutdown(string args)
    {
        if (!OperatingSystem.IsWindows()) return;
        // The full path: a bare name is also looked for in the working folder, which can be any folder the user opened.
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), args) { UseShellExecute = false, CreateNoWindow = true }); }
        catch (Exception ex) { _log.LogError(ex, "shutdown command failed"); }
    }

    public JobManager(IConfiguration cfg, ILogger<JobManager> log)
    {
        _log = log;
        _dataDir = FolderFor(cfg);
        Directory.CreateDirectory(_dataDir);
        ClaimFolder();
        Load();
    }

    public static string FolderFor(IConfiguration cfg) =>
        cfg["DubDeck:DataDir"] ?? Environment.GetEnvironmentVariable("DUBDECK_DATADIR")
            ?? Path.Combine(Environment.GetFolderPath(
                OperatingSystem.IsWindows() && Environment.UserInteractive
                    ? Environment.SpecialFolder.LocalApplicationData
                    : Environment.SpecialFolder.CommonApplicationData), "DubDeck");

    /// <summary>The app and the server must not both write this job list: the last one to save would undo the other.</summary>
    private void ClaimFolder()
    {
        var file = P(Path.Combine("run", "in-use"));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        for (int i = 0; ; i++)
            try { _only = new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); return; }
            catch (IOException ex) when (ex is not DirectoryNotFoundException)
            {
                if (i == 20) throw new InvalidOperationException($"DubDeck is already running with this data folder: {_dataDir}", ex);
                Thread.Sleep(100); // the last one may be just closing
            }
    }

    public override void Dispose()
    {
        _only?.Dispose();
        base.Dispose();
    }

    // ------------------------------------------------------------------ persistence

    private string P(string name) => Path.Combine(_dataDir, name);

    private void Load()
    {
        Settings = ReadJson<ServerSettings>("settings.json") ?? new ServerSettings();
        if (string.IsNullOrWhiteSpace(Settings.ApiKey)) Settings.ApiKey = new ServerSettings().ApiKey; // an empty key would let everybody in
        WriteJson("settings.json", Settings); // persist generated API key
        _customPresets = ReadJson<List<Preset>>("presets.json") ?? new();
        foreach (var r in ReadJobs())
        {
            var s = r.LastSnapshot;
            if (s is { State: JobState.Running or JobState.Paused or JobState.Stopping or JobState.Queued })
            {
                // The app or the PC went down in the middle of this run: record it, and continue from the journal.
                r.LastSnapshot = s = s with { State = JobState.Interrupted, Message = "The app or the PC stopped during this copy", RateBps = 0, EtaSeconds = null };
                AddRun(r, s);
                r.ResumeOnStartup = true;
            }
            else if (r.ResumeOnStartup && s?.State is not (JobState.Interrupted or JobState.Stopped))
                r.LastSnapshot = (s ?? EmptySnapshot(r.Definition)) with { State = JobState.Interrupted, Message = "It was waiting for its turn when the app or the PC stopped" };
            _records[r.Definition.Id] = r;
        }
        _log.LogInformation("Loaded {Count} jobs from {Dir}", _records.Count, _dataDir);
    }

    /// <summary>One by one: a single job that cannot be read must not take the whole list with it.</summary>
    private List<JobRecord> ReadJobs()
    {
        var list = new List<JobRecord>();
        foreach (var e in ReadJson<List<JsonElement>>("jobs.json") ?? new())
            try { if (e.Deserialize<JobRecord>(Json) is { Definition: { Id: { } id, Options: not null } } r && GoodId(id)) { r.History ??= new(); list.Add(r); } }
            catch (Exception ex)
            {
                _log.LogError(ex, "One job could not be read; it is kept in jobs-unreadable.json");
                try { File.AppendAllText(P("jobs-unreadable.json"), e.GetRawText() + Environment.NewLine); } catch { }
            }
        return list;
    }

    // An id is also a file name.
    private static bool GoodId(string id) => id.Length is > 0 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>A fresh key for the web server; the old one stops working.</summary>
    public void NewKey() { Settings.ApiKey = new ServerSettings().ApiKey; WriteJson("settings.json", Settings); }

    /// <summary>False: waiting and scheduled jobs do not start by themselves in this session.</summary>
    public bool StartsByItself { get; set; } = true;
    public IReadOnlyList<string> WouldStartByItself => _records.Values.Where(r => r.ArchivedUtc == null
        && ((Settings.AutoResumeOnStartup && r.ResumeOnStartup) || r.Schedule is { Enabled: true, StartAtUtc: not null })).OrderBy(r => r.CreatedUtc).Select(r => $"{r.Definition.Source} → {r.Definition.Destination}").ToList();

    private T? ReadJson<T>(string name)
    {
        // The previous version is kept as .bak: a power cut can damage the file that was just written.
        foreach (var f in new[] { P(name), P(name + ".bak") })
        {
            if (!File.Exists(f)) continue;
            try { if (JsonSerializer.Deserialize<T>(File.ReadAllText(f), Json) is { } v) return v; }
            catch (Exception ex)
            {
                _log.LogError(ex, "Could not read {File}; keeping a copy", f);
                try { File.Copy(f, f + ".corrupt", true); } catch { }
            }
        }
        return default;
    }

    private void WriteJson<T>(string name, T value)
    {
        lock (_saveLock)
        {
            string tmp = P(name + ".tmp"), file = P(name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(fs, value, Json);
                fs.Flush(flushToDisk: true); // on the disk itself, not only in the Windows cache
            }
            if (File.Exists(file)) File.Move(file, file + ".bak", overwrite: true);
            File.Move(tmp, file, overwrite: true); // a stop between the two moves leaves .bak, which ReadJson falls back to
        }
    }

    private void Save() => WriteJson("jobs.json", _records.Values.OrderBy(r => r.CreatedUtc).ToList());

    private void TrySave() { try { Save(); } catch (Exception ex) { _log.LogError(ex, "Save failed"); } }

    // A new list each time: the old one may be on its way to the disk or the window right now.
    private static void AddRun(JobRecord r, JobSnapshot s) => r.History = r.History.Prepend(new RunSummary(s.StartedUtc ?? DateTime.UtcNow,
        s.FinishedUtc, s.State, s.Message, s.Stats.FilesCopied, s.Stats.FilesSkipped, s.Stats.FilesFailed, s.Stats.FilesDeleted,
        s.Stats.BytesCopied, s.AvgRateBps, s.ElapsedSeconds)).Take(50).ToList();

    /// <summary>Write down how far every running job is, so its state survives a crash.</summary>
    private void Checkpoint()
    {
        if (_running.IsEmpty) return;
        lock (_lock) // OnFinished holds it too, so a finished job is never put back to running
            foreach (var (id, job) in _running)
                if (_records.TryGetValue(id, out var r)) r.LastSnapshot = job.GetSnapshot() with { Workers = Array.Empty<WorkerInfo>() };
        TrySave();
    }

    public void UpdateSettings(int? maxParallel, bool? autoResume, bool? notify = null)
    {
        if (maxParallel is { } m) Settings.MaxParallelJobs = Math.Clamp(m, 1, 32);
        if (autoResume is { } a) Settings.AutoResumeOnStartup = a;
        if (notify is { } n) Settings.Notify = n;
        WriteJson("settings.json", Settings);
        Pump();
    }

    // ------------------------------------------------------------------ presets

    public IEnumerable<Preset> AllPresets() => Presets.All.Concat(_customPresets);

    public Preset SavePreset(Preset p)
    {
        var id = string.IsNullOrWhiteSpace(p.Id) || Presets.Find(p.Id) != null ? "custom-" + Guid.NewGuid().ToString("n")[..8] : p.Id;
        var preset = p with { Id = id, Options = p.Options.Normalize(), Icon = string.IsNullOrEmpty(p.Icon) ? "sliders" : p.Icon };
        lock (_lock)
        {
            _customPresets.RemoveAll(x => x.Id == id);
            _customPresets.Add(preset);
            WriteJson("presets.json", _customPresets);
        }
        return preset;
    }

    public bool DeletePreset(string id)
    {
        lock (_lock)
        {
            if (_customPresets.RemoveAll(x => x.Id == id) == 0) return false;
            WriteJson("presets.json", _customPresets);
            return true;
        }
    }

    // ------------------------------------------------------------------ CRUD

    public IEnumerable<JobView> All() => _records.Values.Where(r => r.ArchivedUtc == null).OrderByDescending(r => r.CreatedUtc).Select(View);

    /// <summary>Jobs that were cleared from the list, latest first.</summary>
    public IEnumerable<JobView> Archived() => _records.Values.Where(r => r.ArchivedUtc != null).OrderByDescending(r => r.ArchivedUtc).Select(View);

    public JobView? Get(string id) => _records.TryGetValue(id, out var r) ? View(r) : null;

    private JobView View(JobRecord r) => new(r.Definition, r.Schedule, Snapshot(r), r.CreatedUtc, r.History, r.ArchivedUtc);

    public JobSnapshot Snapshot(JobRecord r)
    {
        var id = r.Definition.Id;
        if (_running.TryGetValue(id, out var job)) return job.GetSnapshot();
        bool queued;
        lock (_lock) queued = _queue.Contains(id);
        var baseSnap = r.LastSnapshot ?? EmptySnapshot(r.Definition);
        return queued ? baseSnap with { State = JobState.Queued, Message = "Waiting for a free slot" } : baseSnap;
    }

    private static JobSnapshot EmptySnapshot(JobDefinition d) => new(d.Id, d.Name, JobState.Idle, null, d.Source, d.Destination,
        d.Preset, new JobStatsSnapshot(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, false), 0, 0, 0, null, 0,
        d.Options.Threads, d.Options.Threads, d.Options.BandwidthLimitMBps, d.Options.DryRun,
        Array.Empty<WorkerInfo>(), Array.Empty<double>(), 0, false, null, null);

    public JobView Create(JobDefinition def, JobSchedule? schedule, bool start)
    {
        def = Sanitize(def with { Id = Guid.NewGuid().ToString("n")[..12] });
        var r = new JobRecord { Definition = def, Schedule = schedule };
        _records[def.Id] = r;
        Save();
        if (start) Start(def.Id);
        return View(r);
    }

    public JobView Update(string id, JobDefinition def, JobSchedule? schedule)
    {
        if (!_records.TryGetValue(id, out var r)) throw new KeyNotFoundException(id);
        if (IsActive(id)) throw new InvalidOperationException("Stop the job before editing it.");
        var old = r.Definition;
        r.Definition = Sanitize(def with { Id = id });
        // The notes of an unfinished run belong to the old places and rules.
        var (a, b) = (old.Options, r.Definition.Options);
        if (old.Source != r.Definition.Source || old.Destination != r.Definition.Destination || a.Overwrite != b.Overwrite || a.Verify != b.Verify || a.ChecksumFile != b.ChecksumFile)
            try { File.Delete(JournalPath(id)); } catch { }
        r.Schedule = schedule;
        r.LastSnapshot = null;
        Save();
        return View(r);
    }

    public JobView Clone(string id)
    {
        if (!_records.TryGetValue(id, out var r)) throw new KeyNotFoundException(id);
        return Create(r.Definition with { Name = r.Definition.Name + " (copy)" }, null, false);
    }

    /// <summary>Move every job that is done to the history. Saved, scheduled, failed and unfinished jobs stay. Returns the count.</summary>
    public int ClearFinished()
    {
        int n = 0;
        foreach (var r in _records.Values)
            if (r.ArchivedUtc == null && r.LastSnapshot?.State == JobState.Completed && r.Schedule is not { Enabled: true } && !IsActive(r.Definition.Id))
            { r.ArchivedUtc = DateTime.UtcNow; n++; }
        if (n > 0) Save();
        return n;
    }

    /// <summary>Take a job off the list but keep its settings, status, runs, log and problems.</summary>
    public void Archive(string id)
    {
        if (!_records.TryGetValue(id, out var r)) throw new KeyNotFoundException(id);
        if (IsActive(id)) throw new InvalidOperationException("Stop the job before removing it.");
        r.ArchivedUtc = DateTime.UtcNow;
        r.ResumeOnStartup = false;
        if (r.Schedule != null) r.Schedule = r.Schedule with { Enabled = false }; // it must not start by itself from the history
        Save();
    }

    public JobView Restore(string id)
    {
        if (!_records.TryGetValue(id, out var r)) throw new KeyNotFoundException(id);
        r.ArchivedUtc = null;
        Save();
        return View(r);
    }

    public void Delete(string id)
    {
        if (IsActive(id)) throw new InvalidOperationException("Stop the job before deleting it.");
        if (!_records.TryRemove(id, out _)) throw new KeyNotFoundException(id);
        foreach (var f in new[] { JournalPath(id), LogPath(id), LogPath(id) + ".prev", P(ErrorsName(id)), P(ErrorsName(id)) + ".bak", ReportPath(id) }) try { File.Delete(f); } catch { }
        Save();
    }

    private static JobDefinition Sanitize(JobDefinition d)
    {
        if (string.IsNullOrWhiteSpace(d.Source)) throw new ArgumentException("Source is required.");
        if (string.IsNullOrWhiteSpace(d.Destination)) throw new ArgumentException("Destination is required.");
        var leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(d.Source.Trim()));
        var name = string.IsNullOrWhiteSpace(d.Name)
            ? $"{(leaf.Length > 0 ? leaf : d.Source.Trim())} → {d.Destination.Trim()}"
            : d.Name.Trim();
        return d with
        {
            Name = name.Length > 120 ? name[..120] : name,
            Source = d.Source.Trim(),
            Destination = d.Destination.Trim(),
            Options = (d.Options ?? new CopyOptions()).Normalize(),
        };
    }

    // ------------------------------------------------------------------ control

    public bool HasActiveJobs { get { lock (_lock) return !_running.IsEmpty || _queue.Count > 0; } }

    public bool IsActive(string id)
    {
        if (_running.ContainsKey(id)) return true;
        lock (_lock) return _queue.Contains(id);
    }

    public void Start(string id)
    {
        if (!_records.TryGetValue(id, out var r)) throw new KeyNotFoundException(id);
        r.PendingRetry = null;        // a normal start is a full run…
        r.AutoRetried = false;        // …and may auto-retry its own failures afterwards
        lock (_lock)
        {
            if (_running.TryGetValue(id, out var now))
            {
                r.StartAgain = now.State is not (JobState.Running or JobState.Paused or JobState.Idle);
                return;
            }
            if (_queue.Contains(id)) return;
            Enqueue(r);
        }
        Pump();
        TrySave();
    }

    private void Enqueue(JobRecord r)
    {
        r.ArchivedUtc = null;
        r.ResumeOnStartup = true;
        _queue.AddLast(r.Definition.Id);
    }

    /// <summary>Re-run only the files that failed last time (manual "Retry failed").</summary>
    public void Retry(string id)
    {
        if (!_records.TryGetValue(id, out var r)) throw new KeyNotFoundException(id);
        var failed = FailedPaths(id, all: true);
        if (failed.Count == 0) { Start(id); return; }
        r.PendingRetry = failed;
        lock (_lock)
        {
            if (_running.ContainsKey(id) || _queue.Contains(id)) return;
            Enqueue(r);
        }
        Pump();
        TrySave();
    }

    /// <summary>
    /// Files worth another try. By itself DubDeck only repeats what may pass (busy files, network errors); when the
    /// user asks, everything that is still there. Empty if there were more problems than the list holds: then only a full run finds them all.
    /// </summary>
    private HashSet<string> FailedPaths(string id, bool all = false)
    {
        var set = new HashSet<string>(PathFilter.PathComparer);
        if (!_records.TryGetValue(id, out var r)) return set;
        var errors = GetErrors(id);
        if (r.LastSnapshot?.ErrorCount > errors.Count) return set;
        var root = File.Exists(r.Definition.Source) ? Path.GetDirectoryName(r.Definition.Source)! : r.Definition.Source;
        foreach (var e in errors)
            if (!string.IsNullOrEmpty(e.Path) && (all ? File.Exists(Path.Combine(root, e.Path)) : e.Kind != ErrorKind.Permanent && e.Kind != ErrorKind.SourceMissing)) set.Add(e.Path);
        return set;
    }

    public void Pause(string id) { if (_running.TryGetValue(id, out var j)) j.Pause(); }
    public void Resume(string id) { if (_running.TryGetValue(id, out var j)) j.Resume(); }

    public void Stop(string id)
    {
        if (_records.TryGetValue(id, out var rec)) rec.StartAgain = false;
        if (_running.TryGetValue(id, out var j)) { j.Stop(); return; }
        lock (_lock) { if (!_queue.Remove(id)) return; }
        if (_records.TryGetValue(id, out var r)) { r.ResumeOnStartup = false; TrySave(); }
    }

    public void Tune(string id, int? threads, double? bandwidth)
    {
        if (!_running.TryGetValue(id, out var j)) throw new InvalidOperationException("Job is not running.");
        if (threads is { } t) j.SetThreads(t);
        if (bandwidth is { } b) j.SetBandwidth(b);
    }

    public IReadOnlyList<LogEntry> GetLog(string id, int max, Core.LogLevel min)
    {
        if (_running.TryGetValue(id, out var j)) return j.GetLog(max, min);
        if (!_records.ContainsKey(id)) throw new KeyNotFoundException(id);
        // finished job: tail the on-disk log
        var path = LogPath(id);
        if (!File.Exists(path)) return Array.Empty<LogEntry>();
        var list = new List<LogEntry>();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs);
        var tail = new Queue<string>();
        while (sr.ReadLine() is { } line) { tail.Enqueue(line); if (tail.Count > max * 4) tail.Dequeue(); }
        foreach (var l in tail)
        {
            var p = l.Split('\t');
            if (p.Length < 3 || !DateTime.TryParse(p[0], null, System.Globalization.DateTimeStyles.RoundtripKind, out var t)) continue;
            if (!Enum.TryParse<Core.LogLevel>(p[1], out var lvl) || lvl < min) continue;
            list.Add(new LogEntry(t, lvl, p[2], p.Length > 3 ? p[3] : null));
        }
        return list.TakeLast(max).ToList();
    }

    private readonly ConcurrentDictionary<string, IReadOnlyList<FileError>> _lastErrors = new();

    public IReadOnlyList<FileError> GetErrors(string id) =>
        _running.TryGetValue(id, out var j) ? j.GetErrors() : !_records.ContainsKey(id) ? throw new KeyNotFoundException(id) : _lastErrors.GetOrAdd(id, x => ReadJson<List<FileError>>(ErrorsName(x)) ?? new List<FileError>());

    private static string ErrorsName(string id) => Path.Combine("errors", id + ".json");

    private string JournalPath(string id) => P(Path.Combine("journals", id + ".journal"));
    private string LogPath(string id) => P(Path.Combine("logs", id + ".log"));
    private string ReportPath(string id) => P(Path.Combine("reports", id + ".csv"));

    /// <summary>The list of what happened to each file in the last run, or null.</summary>
    public string? ReportFile(string id) => _records.ContainsKey(id) && !IsActive(id) && File.Exists(ReportPath(id)) ? ReportPath(id) : null;

    /// <summary>The same as an Excel workbook with charts. False if there is no report yet.</summary>
    public bool WriteReportBook(string id, string xlsx)
    {
        if (ReportFile(id) is not { } csv || !_records.TryGetValue(id, out var r)) return false;
        ReportBook.Write(csv, xlsx, r.LastSnapshot ?? EmptySnapshot(r.Definition));
        return true;
    }

    private void Pump()
    {
        if (_shuttingDown) return;
        lock (_lock)
        {
            while (_running.Count < Settings.MaxParallelJobs && _queue.First is { } node)
            {
                _queue.RemoveFirst();
                Launch(node.Value);
            }
        }
    }

    private void Launch(string id)
    {
        if (!_records.TryGetValue(id, out var r)) return;
        // Rotate log so each run has a clean file (keep previous one).
        var log = LogPath(id);
        try { if (File.Exists(log)) File.Move(log, log + ".prev", true); } catch { }
        var retry = r.PendingRetry;
        r.PendingRetry = null;
        var before = retry != null ? GetErrors(id) : Array.Empty<FileError>();
        var job = new CopyJob(r.Definition, new JobPaths(JournalPath(id), log, ReportPath(id)), Monitor, retry);
        job.StateChanged += j =>
        {
            if (j.State != JobState.Paused || j.Message == "Paused") return;
            var s = j.GetSnapshot();
            _ = Task.Run(() => { try { JobNeedsYou?.Invoke(s); } catch (Exception ex) { _log.LogError(ex, "Notification failed"); } });
        };
        r.LastSnapshot = EmptySnapshot(r.Definition) with { State = JobState.Running, StartedUtc = DateTime.UtcNow };
        _running[id] = job;
        _log.LogInformation("Starting job {Id} {Name}", id, r.Definition.Name);
        _ = Task.Run(async () =>
        {
            try { await job.RunAsync(); }
            catch (Exception ex) { _log.LogError(ex, "Job {Id} crashed", id); }
            finally { OnFinished(r, job, retry, before); }
        });
    }

    private void OnFinished(JobRecord r, CopyJob job, HashSet<string>? retried, IReadOnlyList<FileError> before)
    {
        var snap = job.GetSnapshot();
        var errors = job.GetErrors();
        if (retried != null)
        {
            // A second try looks at some files only. What it did not look at is still a problem.
            bool ran = snap.State is JobState.Completed or JobState.CompletedWithErrors;
            var now = errors.Select(e => e.Path).ToHashSet(PathFilter.PathComparer);
            var kept = before.Where(e => ran ? !retried.Contains(e.Path) : !now.Contains(e.Path)).ToList();
            if (kept.Count > 0)
            {
                errors = kept.Concat(errors).ToList();
                snap = snap with { ErrorCount = errors.Count };
                if (ran) snap = snap with { State = JobState.CompletedWithErrors, Message = $"{snap.Message} · {kept.Count:N0} earlier problem(s) remain" };
            }
        }
        _lastErrors[r.Definition.Id] = errors;
        try { WriteJson(ErrorsName(r.Definition.Id), errors); } catch (Exception ex) { _log.LogError(ex, "Could not save the problems of {Id}", r.Definition.Id); }
        AddRun(r, snap);
        lock (_lock)
        {
            r.LastSnapshot = snap with { Workers = Array.Empty<WorkerInfo>() };
            r.ResumeOnStartup = _shuttingDown && snap.State == JobState.Stopped;
            _running.TryRemove(r.Definition.Id, out _);
            if (r.StartAgain && !_shuttingDown) { r.AutoRetried = false; Enqueue(r); }
            r.StartAgain = false;
        }
        _log.LogInformation("Job {Id} finished: {State} {Message}", r.Definition.Id, snap.State, snap.Message);
        try { Save(); } catch (Exception ex) { _log.LogError(ex, "Save failed"); }

        // Automatically make one retry pass over just the failed files (catches transient failures).
        bool again = false;
        if (!_shuttingDown && !snap.IsRetry && !r.AutoRetried && !r.Definition.Options.CheckOnly && !r.Definition.Options.DryRun &&
            snap.State == JobState.CompletedWithErrors && snap.Stats.FilesFailed > 0)
        {
            var failed = FailedPaths(r.Definition.Id);
            if (failed.Count > 0)
            {
                again = r.AutoRetried = true;
                r.PendingRetry = failed;
                _log.LogInformation("Auto-retrying {Count} failed file(s) for {Id}", failed.Count, r.Definition.Id);
                lock (_lock) { if (!_running.ContainsKey(r.Definition.Id) && !_queue.Contains(r.Definition.Id)) Enqueue(r); }
            }
        }
        Pump();
        if (!again && !_shuttingDown && snap.State != JobState.Stopped)
            try { JobEnded?.Invoke(snap); } catch (Exception ex) { _log.LogError(ex, "Notification failed"); }
        CheckShutdown();
    }

    // ------------------------------------------------------------------ hosted service: scheduler + lifecycle

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Settings.AutoResumeOnStartup && StartsByItself)
            foreach (var r in _records.Values.Where(r => r.ResumeOnStartup && r.ArchivedUtc == null).OrderBy(r => r.CreatedUtc).ToList())
            {
                _log.LogInformation("Auto-resuming {Id}", r.Definition.Id);
                Start(r.Definition.Id);
            }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Checkpoint();
                var now = DateTime.UtcNow;
                foreach (var r in _records.Values)
                {
                    if (r.ArchivedUtc != null || !StartsByItself) continue;
                    if (r.Schedule is not { Enabled: true, StartAtUtc: { } at } s || at > now) continue;
                    if (!IsActive(r.Definition.Id)) Start(r.Definition.Id);
                    r.Schedule = s.RepeatMinutes is int rep && rep > 0
                        ? s with { StartAtUtc = NextAfter(at, rep, now) }
                        : s with { Enabled = false };
                    Save();
                }
            }
            catch (Exception ex) { _log.LogError(ex, "Scheduler tick failed"); }
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ContinueWith(_ => { });
        }
    }

    /// <summary>
    /// The next time on the same grid, however late this run was: a 04:00 job that had to wait until 09:00 is due at
    /// 04:00 again. Whole days keep the clock time also when summer time starts or ends.
    /// </summary>
    public static DateTime NextAfter(DateTime at, int minutes, DateTime now, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        at = DateTime.SpecifyKind(at, DateTimeKind.Utc);
        if (minutes % 1440 != 0)
            return at + TimeSpan.FromMinutes((double)minutes * (now < at ? 1 : Math.Floor((now - at).TotalMinutes / minutes) + 1));

        var local = TimeZoneInfo.ConvertTimeFromUtc(at, zone);
        int days = minutes / 1440;
        for (long n = Math.Max(1, (long)((now - at).TotalDays / days) - 1); ; n++)
        {
            var t = DateTime.SpecifyKind(local.AddDays(n * days), DateTimeKind.Unspecified);
            if (zone.IsInvalidTime(t)) t = t.AddHours(1); // the hour that summer time skips
            var next = TimeZoneInfo.ConvertTimeToUtc(t, zone);
            if (next > now) return next;
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _shuttingDown = true;
        var jobs = _running.Values.ToList();
        foreach (var j in jobs) j.Stop();
        var deadline = Task.Delay(TimeSpan.FromSeconds(20), cancellationToken);
        while (!_running.IsEmpty && !deadline.IsCompleted) await Task.Delay(100, CancellationToken.None);
        Save();
        await base.StopAsync(cancellationToken);
    }
}
