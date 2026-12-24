using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace DubDeck.Core;

public sealed record JobDefinition
{
    public string Id { get; init; } = Guid.NewGuid().ToString("n")[..12];
    public string Name { get; init; } = "";
    public string Source { get; init; } = "";
    public string Destination { get; init; } = "";
    public string? Preset { get; init; }
    public CopyOptions Options { get; init; } = new();
}

/// <summary>Where a job keeps its checkpoint journal, log and list of what happened to each file. Null = not kept.</summary>
public sealed record JobPaths(string? JournalFile, string? LogFile, string? ReportFile = null);

internal sealed class FileWork
{
    public required string FullPath;
    /// <summary>Set when the file is read from a shadow copy because another program holds it open.</summary>
    public string? Frozen;
    /// <summary>A file that is already at the destination may be replaced.</summary>
    public bool MayReplace;
    public string From => Frozen ?? FullPath;
    public required string Rel;
    public long Length;
    public DateTime LastWriteUtc;
    public DateTime CreationUtc;
    public FileAttributes Attributes;
    /// <summary>Running time of the job, in seconds, when a worker took this file.</summary>
    public double TakenAt = -1;
}

internal sealed record DirMeta(string Rel, string SourcePath, DateTime CreationUtc, DateTime LastWriteUtc, FileAttributes Attributes);

internal sealed class WorkerSlot
{
    public volatile string? File;
    public long Size, Done, CreditedProcessed, CreditedCopied;
    public volatile string Phase = "idle";

    public void Begin(FileWork w) { Size = w.Length; Done = 0; CreditedProcessed = CreditedCopied = 0; Phase = "copy"; File = w.Rel; }
    public void Clear() { File = null; Phase = "idle"; }
}

/// <summary>
/// One copy run. Pipeline:
///   N directory scanners → bounded file channel → M workers (adaptive permit count)
///   each worker: compare → copy (read-ahead pipeline, hash on the fly, throttle, pause) →
///   flush → verify → atomic rename → metadata → journal.
/// Mirror purge and directory metadata run after all files finish.
/// </summary>
public sealed class CopyJob
{
    public const string PartSuffix = ".dubpart";
    private const long MB = 1024 * 1024;
    private const int MaxLog = 2000, MaxErrors = 5000, MaxWorkers = 128, MaxReport = 250_000;
    private const string ChecksumPrefix = "DubDeck checksums ";
    private const FileAttributes CopyableAttrs = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System |
                                                 FileAttributes.Archive | FileAttributes.NotContentIndexed;

    private static readonly ArrayPool<byte> Pool = ArrayPool<byte>.Create(64 * 1024 * 1024, 256);
    private static readonly EnumerationOptions EnumOpts = new()
    {
        RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0, ReturnSpecialDirectories = false,
    };

    private readonly CopyOptions _o;
    private readonly PathFilter _filter;
    private readonly ResourceMonitor _monitor;
    private readonly JobPaths _paths;
    private readonly JobCounters _c = new();
    private readonly PauseGate _gate = new();
    private readonly Throttle _throttle;
    private readonly DynamicLimiter _limiter;
    private readonly CancellationTokenSource _cts = new();
    private readonly WorkerSlot[] _slots;
    private readonly int _workerCount;
    private int _maxThreads;
    private readonly Stopwatch _sw = new();

    private readonly Queue<LogEntry> _log = new();
    private readonly List<FileError> _errors = new();
    private long _errorCount;
    private readonly Channel<LogEntry>? _logFile;
    private Task _logWriter = Task.CompletedTask;

    private readonly ConcurrentDictionary<string, Lazy<bool>> _createdDirs = new(PathFilter.PathComparer);
    private readonly ConcurrentBag<DirMeta> _dirMeta = new();
    private readonly ConcurrentDictionary<string, byte> _srcFiles = new(PathFilter.PathComparer);
    private readonly ConcurrentDictionary<string, byte> _srcDirs = new(PathFilter.PathComparer);
    // Folders that exist in the source but were not looked into (links, filter rules, unreadable): Mirror leaves them alone.
    private readonly ConcurrentDictionary<string, byte> _notSeenDirs = new(PathFilter.PathComparer);
    private readonly ConcurrentDictionary<string, byte> _claimed = new(PathFilter.PathComparer);   // names given out by "keep both"
    private readonly ConcurrentQueue<(string rel, byte[] hash)> _sums = new();
    private int _pendingDirs;

    private JobJournal _journal = new(null);
    internal Snapshots Shadows { get; private set; }
    /// <summary>False in the Store version: then messages do not advise to start as administrator.</summary>
    public static bool CanBeAdministrator { get; set; } = true;
    private bool _owner;
    private string _srcRoot = "", _dstRoot = "";
    private string? _srcFinal, _dstFinal; // where the two really are, links followed
    /// <summary>With more rights than other people on this PC, a link that one of them put in the destination must not lead DubDeck elsewhere.</summary>
    internal bool Strict = Environment.IsPrivilegedProcess;
    private int _streamsDiffer;
    private string? _singleFile;
    private volatile JobState _state = JobState.Idle;
    private volatile string? _message;
    private volatile bool _stopRequested;
    private volatile Exception? _fatal;
    private bool _viaNetwork, _oneServer, _purgeHeldBack;
    private readonly SemaphoreSlim _outage = new(1, 1);
    private StreamWriter? _report;
    private long _reportLines;
    private double _reportFrom;    // a second try carries on in the same report; its times start where the first run ended
    private int _started;

    // rate sampling
    private readonly object _rateLock = new();
    private double _rate, _procRate;
    private long _lastBytes, _lastProc, _lastMs, _tick;
    private readonly Queue<double> _history = new();

    // When set, this run processes ONLY these relative paths (a "retry failed" pass).
    private readonly HashSet<string>? _retryOnly;
    private bool IsRetry => _retryOnly != null;

    public CopyJob(JobDefinition def, JobPaths? paths = null, ResourceMonitor? monitor = null, IEnumerable<string>? retryOnly = null)
    {
        Definition = def with { Options = def.Options.Normalize() };
        _o = Definition.Options;
        _retryOnly = retryOnly == null ? null : new HashSet<string>(retryOnly, PathFilter.PathComparer);
        _filter = new PathFilter(_o);
        _monitor = monitor ?? ResourceMonitor.Shared;
        _paths = paths ?? new JobPaths(null, null);
        _throttle = new Throttle(_o.BandwidthLimitMBps);
        Shadows = new Snapshots(_paths.JournalFile == null ? null : _paths.JournalFile + ".shadows", m => Log(LogLevel.Info, m));
        _maxThreads = _o.Threads;
        _workerCount = Math.Clamp(Math.Max(_o.Threads, 32), 1, MaxWorkers);
        _slots = Enumerable.Range(0, _workerCount).Select(_ => new WorkerSlot()).ToArray();
        _limiter = new DynamicLimiter(InitialLimit());
        if (_paths.LogFile != null)
        {
            _logFile = Channel.CreateUnbounded<LogEntry>(new UnboundedChannelOptions { SingleReader = true });
            _logWriter = Task.Run(LogWriteLoop);
        }
    }

    public JobDefinition Definition { get; }
    public string Id => Definition.Id;
    public JobState State => _state;
    public string? Message => _message;
    public DateTime? StartedUtc { get; private set; }
    public DateTime? FinishedUtc { get; private set; }
    public event Action<CopyJob>? StateChanged;

    // ------------------------------------------------------------------ control

    public void Pause(string? reason = null)
    {
        if (_state != JobState.Running) return;
        _gate.Pause();
        _sw.Stop();
        SetState(JobState.Paused, reason ?? "Paused");
        Log(LogLevel.Info, reason ?? "Paused by user");
    }

    public void Resume()
    {
        if (_state != JobState.Paused) return;
        SetState(JobState.Running, null);
        _sw.Start();
        _gate.Resume();
        Log(LogLevel.Info, "Resumed");
    }

    /// <summary>Graceful stop. In-flight large files keep their .dubpart so a later run resumes them.</summary>
    public void Stop()
    {
        if (_state is JobState.Completed or JobState.CompletedWithErrors or JobState.Failed or JobState.Stopped) return;
        _stopRequested = true;
        if (_state is JobState.Running or JobState.Paused) SetState(JobState.Stopping, "Stopping…");
        _cts.Cancel();
        _gate.Resume();
    }

    public void SetThreads(int threads)
    {
        _maxThreads = Math.Clamp(threads, 1, _workerCount);
        // Adaptive mode: cap now, governor climbs toward the new max on its own.
        _limiter.Limit = _o.AdaptiveConcurrency ? Math.Min(_limiter.Limit, _maxThreads) : _maxThreads;
        Log(LogLevel.Info, $"Threads set to {_maxThreads}");
    }

    public void SetBandwidth(double mbps)
    {
        _throttle.SetRate(mbps);
        Log(LogLevel.Info, mbps > 0 ? $"Bandwidth limit {mbps:0.#} MB/s" : "Bandwidth limit removed");
    }

    // ------------------------------------------------------------------ run

    public async Task RunAsync(CancellationToken external = default)
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) throw new InvalidOperationException("A CopyJob instance runs once.");
        using var reg = external.Register(Stop);
        var ct = _cts.Token;
        StartedUtc = DateTime.UtcNow;
        _sw.Start();
        SetState(JobState.Running, _o.DryRun ? "Dry run: nothing will be written" : null);
        using var govCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var sampler = new Timer(_ => SampleRate(), null, 500, 500);
        try
        {
            // A dry run or a check copies nothing, so it must not use up the notes of a real run.
            if (!_o.DryRun && !_o.CheckOnly)
                try { _journal = new JobJournal(_paths.JournalFile); }
                catch (Exception ex) { Log(LogLevel.Warn, "The notes of the last run cannot be read, so every file is compared again: " + ex.Message); }
            OpenReport();
            Validate();
            Shadows.CleanUp();
            PrepareOwner();
            Log(LogLevel.Info, $"Start: {_srcRoot} → {_dstRoot} ({Definition.Preset ?? "custom"}, {_o.Threads} threads, verify {_o.Verify}, overwrite {_o.Overwrite})");
            if (_journal.LoadedCount > 0) Log(LogLevel.Info, $"Resuming: {_journal.LoadedCount:N0} files were finished in an earlier run");

            var files = Channel.CreateBounded<FileWork>(new BoundedChannelOptions(50_000) { FullMode = BoundedChannelFullMode.Wait });
            var enumTask = Task.Run(() => EnumerateAsync(files.Writer, ct));
            var workers = Enumerable.Range(0, _workerCount).Select(i => Task.Run(() => WorkerLoop(i, files.Reader, ct))).ToArray();
            var governor = _o.AdaptiveConcurrency ? Task.Run(() => GovernLoop(govCts.Token)) : Task.CompletedTask;

            await enumTask;
            await Task.WhenAll(workers);
            ct.ThrowIfCancellationRequested();

            var c = _c;
            if (c.LeftOut > 0) Log(LogLevel.Warn, $"Left out {c.LeftOut:N0} links or unfinished {PartSuffix} files (they are listed above)");
            if (c.CloudFiles > 0) Log(LogLevel.Warn, $"{c.CloudFiles:N0} files were online-only (OneDrive or similar). Windows had to download them to copy them");
            if (_o.Mirror && !IsRetry) await PurgeExtrasAsync(ct);     // a retry pass never purges
            ApplyDirectoryMetadata();
            if (_o.MoveFiles && !_o.DryRun) RemoveEmptySourceDirs();
            if (_o.ChecksumFile) WriteChecksumFile();

            govCts.Cancel();
            try { await governor; } catch (OperationCanceledException) { }

            await _journal.CompleteAsync();
            Finish(_errorCount > 0 ? JobState.CompletedWithErrors : JobState.Completed, Verdict());
        }
        catch (OperationCanceledException) when (_fatal != null)
        {
            Log(LogLevel.Error, "Job failed: " + _fatal.Message);
            Finish(JobState.Failed, _fatal.Message);
        }
        catch (OperationCanceledException) when (_stopRequested)
        {
            Finish(JobState.Stopped, _o.CheckOnly || _o.DryRun ? "Stopped" : "Stopped. Start again to resume where it left off");
        }
        catch (Exception ex)
        {
            _cts.Cancel(); // release any worker still running
            Log(LogLevel.Error, "Job failed: " + ex.Message);
            Finish(JobState.Failed, Places.Show(ex.Message));
        }
        finally
        {
            govCts.Cancel();
            await _journal.DisposeAsync();
            Shadows.Dispose();
            lock (_sums) { try { _report?.Dispose(); } catch { } _report = null; }
            _logFile?.Writer.TryComplete();
            try { await _logWriter; } catch { }
        }
    }

    private string Verdict()
    {
        long failed = _c.FilesFailed, other = Math.Max(0, _errorCount - failed);
        var parts = new List<string>();
        if (_o.CheckOnly)
            parts.Add(failed > 0 ? $"{failed:N0} of {_c.FilesFound:N0} files are missing or different" : $"All {_c.FilesFound:N0} files are the same");
        else if (IsRetry)
        {
            long retried = _retryOnly!.Count, recovered = Math.Max(0, retried - failed);
            parts.Add(failed > 0 ? $"Retry: {recovered:N0}/{retried:N0} recovered · {failed:N0} still failing" : $"Retry succeeded: all {retried:N0} recovered");
            if (_o.Mirror) parts.Add("extra files are removed on the next full run");
        }
        else if (failed > 0) parts.Add($"{failed:N0} file(s) failed");
        if (other > 0) parts.Add($"{other:N0} other problem(s)");
        if (_purgeHeldBack) parts.Add("Mirror removed nothing");
        if (_streamsDiffer > 0) parts.Add($"{_streamsDiffer:N0} differ only in extra file data (alternate streams)");
        if (_c.LeftOut > 0) parts.Add($"{_c.LeftOut:N0} links or unfinished files left out");
        return parts.Count == 0 ? "Done" : string.Join(" · ", parts);
    }

    private void Finish(JobState state, string message)
    {
        _sw.Stop();
        FinishedUtc = DateTime.UtcNow;
        Log(state == JobState.Failed ? LogLevel.Error : LogLevel.Info,
            $"{state}: {message}. Copied {_c.FilesCopied:N0}, skipped {_c.FilesSkipped:N0}, failed {_c.FilesFailed:N0}, " +
            $"{Format.Bytes(_c.BytesCopied)} in {_sw.Elapsed:hh\\:mm\\:ss} ({Format.Bytes((long)AvgRate())}/s)");
        SetState(state, message);
    }

    private void Validate()
    {
        if (string.IsNullOrWhiteSpace(Definition.Source)) throw new ArgumentException("Source is required");
        if (string.IsNullOrWhiteSpace(Definition.Destination)) throw new ArgumentException("Destination is required");
        if (_o.Mirror && _o.MoveFiles) throw new InvalidOperationException("Mirror and Move cannot be used together: Move empties the source, and Mirror would then empty the destination.");
        if (_o.Mirror && _o.Overwrite == OverwriteMode.KeepBoth) throw new InvalidOperationException("Mirror and Keep both cannot be used together: Mirror would remove the extra copies again.");
        // From here on every path has the \\?\ form, so Windows takes each name exactly as it is.
        var src = Places.Long(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Definition.Source)));
        _dstRoot = Places.Long(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Definition.Destination)));
        if (File.Exists(src))
        {
            _singleFile = src;
            _srcRoot = Path.GetDirectoryName(src)!;
            if (Places.Same(_srcRoot, _dstRoot)) throw new InvalidOperationException("The file is already in the destination folder: source and destination are the same place.");
        }
        else if (Directory.Exists(src))
        {
            _srcRoot = src;
            if (Places.Same(_srcRoot, _dstRoot)) throw new InvalidOperationException("Source and destination are the same folder.");
            if (Places.Inside(_dstRoot, _srcRoot)) throw new InvalidOperationException("Destination is inside the source folder. That would copy forever.");
            if (_o.Mirror && Places.Inside(_srcRoot, _dstRoot)) throw new InvalidOperationException("The source is inside the destination folder. Mirror would delete the source itself.");
        }
        else throw new DirectoryNotFoundException($"Source not found: {src}");
        if (_singleFile == null && !_o.CheckOnly && Places.Inside(_srcRoot, _dstRoot))
        {
            // D:\photos to D:\ is fine, unless there is a D:\photos\photos: its files would land on the originals.
            string? under = IsUnder(_srcRoot, _dstRoot) ? Places.Below(_dstRoot, _srcRoot)
                : Nodes.Final(_srcRoot) is { } a && Nodes.Final(_dstRoot) is { } b && a.StartsWith(b.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) ? Places.Below(b.TrimEnd('\\'), a) : null;
            var first = under?.Split('\\', '/')[0];
            if (string.IsNullOrEmpty(first) || Path.Exists(Path.Combine(_srcRoot, first)))
                throw new InvalidOperationException($"The source is inside the destination and holds something called \"{first}\" itself. Its copies would land on the originals. Choose another destination.");
        }

        if (_o.CheckOnly && !Directory.Exists(_dstRoot)) throw new DirectoryNotFoundException($"Destination not found: {_dstRoot}");
        if (!_o.DryRun && !_o.CheckOnly) Directory.CreateDirectory(_dstRoot);
        _srcFinal = Nodes.Final(_srcRoot); _dstFinal = Nodes.Final(_dstRoot);
        string? from = Places.Server(_srcRoot), to = Places.Server(_dstRoot);
        _oneServer = from != null && from == to;
        _viaNetwork = from != null || to != null;
    }

    internal static bool IsUnder(string child, string parent)
    {
        var rel = Path.GetRelativePath(parent, child);
        if (rel == ".") return true;
        if (Path.IsPathRooted(rel)) return false;
        return rel != ".." && !rel.StartsWith(".." + Path.DirectorySeparatorChar);
    }

    private int InitialLimit()
    {
        if (!_o.AdaptiveConcurrency) return _o.Threads;
        long perSlot = (long)_o.ChunkSizeKB * 1024 * _o.PipelineDepth;
        long budget = Math.Max(perSlot, (long)_o.MemoryBudgetMB * MB);
        return (int)Math.Clamp(budget / perSlot, 1, _o.Threads);
    }

    private int EffectiveCpuCeiling => _o.Priority switch
    {
        PriorityMode.Background => Math.Min(_o.CpuCeilingPercent, 35),
        PriorityMode.Low => Math.Min(_o.CpuCeilingPercent, 60),
        _ => _o.CpuCeilingPercent,
    };

    // ------------------------------------------------------------------ enumeration

    private async Task EnumerateAsync(ChannelWriter<FileWork> output, CancellationToken ct)
    {
        try
        {
            // Retry pass: only re-attempt the specific files that failed last time.
            if (_retryOnly != null)
            {
                foreach (var rel in _retryOnly)
                {
                    ct.ThrowIfCancellationRequested();
                    var full = _singleFile != null && PathFilter.PathComparer.Equals(rel, Path.GetFileName(_singleFile))
                        ? _singleFile : Path.Combine(_srcRoot, rel);
                    var fi = new FileInfo(full);
                    if (!fi.Exists) await WaitForPlacesAsync(ct);
                    fi.Refresh();
                    if (!fi.Exists) { Log(LogLevel.Warn, "Retry: source no longer exists, skipped", rel); continue; }
                    Interlocked.Increment(ref _c.FilesFound);
                    if (_singleFile == null && HasTwin(rel)) { TwinFailed(rel); continue; }
                    Interlocked.Add(ref _c.BytesFound, fi.Length);
                    await output.WriteAsync(ToWork(fi, rel), ct);
                }
                Log(LogLevel.Info, $"Retry: re-attempting {_c.FilesFound:N0} previously-failed file(s)");
                return;
            }

            if (_singleFile != null)
            {
                var fi = new FileInfo(_singleFile);
                Interlocked.Increment(ref _c.FilesFound);
                Interlocked.Add(ref _c.BytesFound, fi.Length);
                await output.WriteAsync(ToWork(fi, fi.Name), ct);
                return;
            }

            var dirs = Channel.CreateUnbounded<string>();
            _pendingDirs = 1;
            dirs.Writer.TryWrite(_srcRoot);
            var scanners = Enumerable.Range(0, _o.DirectoryThreads).Select(_ => Task.Run(async () =>
            {
                await foreach (var dir in dirs.Reader.ReadAllAsync(ct))
                    await ScanDirectoryAsync(dir, dirs.Writer, output, ct);
            }, ct)).ToArray();
            try { await Task.WhenAll(scanners); }
            catch { dirs.Writer.TryComplete(); throw; }
            Log(LogLevel.Info, $"Scan complete: {_c.FilesFound:N0} files, {_c.DirsFound:N0} folders, {Format.Bytes(_c.BytesFound)}");
        }
        finally
        {
            Interlocked.Exchange(ref _c.EnumerationDone, 1);
            output.TryComplete();
        }
    }

    private async Task ScanDirectoryAsync(string dir, ChannelWriter<string> dirs, ChannelWriter<FileWork> output, CancellationToken ct)
    {
        string dirRel = Places.Below(_srcRoot, dir);
        try
        {
            // The whole list first: if the network drops half-way, the folder is read again and nothing is copied twice or missed.
            var list = await ListAsync(dir, dirRel, ct);
            var twins = Twins(list);
            foreach (var e in list)
            {
                ct.ThrowIfCancellationRequested();
                await _gate.WaitAsync(ct);
                var rel = dirRel.Length == 0 ? e.Name : Path.Combine(dirRel, e.Name);
                var attrs = e.Attributes;
                if (twins != null && twins.Contains(e.Name))
                {
                    _notSeenDirs.TryAdd(rel, 0); _srcFiles.TryAdd(rel, 0); _srcDirs.TryAdd(rel, 0);
                    if (e is FileInfo) { Interlocked.Increment(ref _c.FilesFound); TwinFailed(rel); }
                    else RecordError(rel, ErrorKind.Permanent, TwinText, 1);
                    continue;
                }
                try
                {
                if (e is DirectoryInfo sub)
                {
                    if (_o.Mirror) _srcDirs.TryAdd(rel, 0);
                    if (IsLink(sub) && (!_o.FollowJunctions || LeadsBack(sub, dir)))
                    {
                        LeaveOut(rel, _o.FollowJunctions ? "this link leads back into the same folders" : "junction / symbolic link");
                        _notSeenDirs.TryAdd(rel, 0);
                        continue;
                    }
                    if (_filter.IsDirectoryExcluded(sub.Name, rel, attrs)) { _notSeenDirs.TryAdd(rel, 0); continue; }
                    Interlocked.Increment(ref _c.DirsFound);
                    _dirMeta.Add(new DirMeta(rel, sub.FullName, sub.CreationTimeUtc, sub.LastWriteTimeUtc, attrs));
                    if (_o.CopyEmptyDirectories && !_o.DryRun) EnsureDir(Path.Combine(_dstRoot, rel));
                    Interlocked.Increment(ref _pendingDirs);
                    dirs.TryWrite(sub.FullName);
                }
                else if (e is FileInfo f)
                {
                    // Mirror must know every source file, even filtered ones, so it never deletes them.
                    if (_o.Mirror) _srcFiles.TryAdd(rel, 0);
                    if (f.Name.EndsWith(PartSuffix, StringComparison.OrdinalIgnoreCase)) { LeaveOut(rel, "unfinished copy"); continue; }
                    if (IsLink(f) && !_o.FollowJunctions) { LeaveOut(rel, "symbolic link"); continue; }
                    if (_filter.IsFileExcluded(f.Name, rel, f.Length, f.LastWriteTimeUtc, attrs)) { Interlocked.Increment(ref _c.Filtered); continue; }
                    if (((int)attrs & RecallOnDataAccess) != 0) Interlocked.Increment(ref _c.CloudFiles);
                    var work = ToWork(f, rel);
                    Interlocked.Increment(ref _c.FilesFound);
                    Interlocked.Add(ref _c.BytesFound, f.Length);
                    await output.WriteAsync(work, ct);
                }
                }
                catch (Exception ex) when (ex is RefusedException or ArgumentOutOfRangeException)
                {
                    // Only this one: a single odd entry must not take its whole folder with it.
                    _notSeenDirs.TryAdd(rel, 0);
                    if (e is FileInfo) { Interlocked.Increment(ref _c.FilesFound); Interlocked.Increment(ref _c.FilesFailed); }
                    RecordError(rel, ErrorKind.Permanent, ex is RefusedException ? ex.Message : "It has a date that Windows itself cannot read. Give it a new date, then try again", 1);
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            if (dirRel.Length == 0) throw new IOException($"Cannot read source folder: {ex.Message}", ex);
            _notSeenDirs.TryAdd(dirRel, 0);
            RecordError(dirRel, ErrorClassifier.Classify(ex), "Cannot list folder: " + ex.Message, 1);
        }
        finally
        {
            if (Interlocked.Decrement(ref _pendingDirs) == 0) dirs.TryComplete();
        }
    }

    private const string TwinText = "Not copied: another one here has the same name except for capitals, and the destination can hold only one of them. Rename one";

    /// <summary>Linux, WSL and some Windows folders can hold "Photo.jpg" and "photo.jpg" together. The first of them is copied.</summary>
    private static HashSet<string>? Twins(List<FileSystemInfo> list)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (list.All(e => seen.Add(e.Name))) return null;
        return list.GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase).SelectMany(g => g.Select(e => e.Name).Order(StringComparer.Ordinal).Skip(1)).ToHashSet(StringComparer.Ordinal);
    }

    private bool HasTwin(string rel)
    {
        var dir = _srcRoot;
        foreach (var name in rel.Split('\\', '/'))
        {
            try { if (new DirectoryInfo(dir).EnumerateFileSystemInfos("*", EnumOpts).Any(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && string.CompareOrdinal(e.Name, name) < 0)) return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; } // the copy itself reports it
            dir = Path.Combine(dir, name);
        }
        return false;
    }

    private void TwinFailed(string rel) { Interlocked.Increment(ref _c.FilesFailed); RecordError(rel, ErrorKind.Permanent, TwinText, 1); }

    /// <summary>
    /// Windows also finds files by a short second name: "IMPORT~1.TXT" opens "Important document.txt". True if the path
    /// leads to something that is really called differently.
    /// </summary>
    private bool OtherName(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        for (var p = path; p.Length > _dstRoot.Length; p = Path.GetDirectoryName(p)!)
        {
            var name = Path.GetFileName(p);
            if (name.Contains('~') && Path.Exists(p) && !Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(p)!, name, EnumOpts).Any()) return true;
        }
        return false;
    }
    private static RefusedException OtherNameError() => new("Not copied: Windows uses this name as the short name of another file or folder in the destination, which would be overwritten. Rename one of them");

    /// <summary>With special rights: is this folder really where it seems to be?</summary>
    private void CheckPlace(string dir, string root, string? final)
    {
        if (Strict && OperatingSystem.IsWindows() && !Nodes.Is(Nodes.Final(dir), Nodes.Join(final, Places.Below(root, dir))))
            throw new RefusedException($"{Places.Show(dir)} is a link to another place. As administrator DubDeck does not follow links inside the source or destination. Choose the real folder instead.");
    }

    private const int RecallOnDataAccess = 0x400000;

    /// <summary>A real link. OneDrive, deduplicated and compressed files are "reparse points" too, but hold real data.</summary>
    private static bool IsLink(FileSystemInfo e)
    {
        if (!e.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        try { return e.LinkTarget != null; } catch { return true; }
    }

    private bool LeadsBack(DirectoryInfo link, string dir) => Places.Inside(dir, link.FullName) || Places.Inside(_dstRoot, link.FullName);

    private void LeaveOut(string rel, string why)
    {
        Interlocked.Increment(ref _c.LeftOut);
        if (_c.LeftOut <= 500) Log(LogLevel.Warn, "Left out: " + why, rel);
        Report("Left out", rel, 0, default, null, why, from: Path.Combine(_srcRoot, rel));
    }

    private async Task<List<FileSystemInfo>> ListAsync(string dir, string rel, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                var all = new DirectoryInfo(dir).EnumerateFileSystemInfos("*", EnumOpts).ToList();
                // A damaged disk or a hostile server could send a name that is really a path to somewhere else.
                if (OperatingSystem.IsWindows() && all.RemoveAll(e => e.Name is "." or ".." || e.Name.AsSpan().IndexOfAny('\\', '/', ':') >= 0) is > 0 and var bad)
                    RecordError(rel, ErrorKind.Permanent, $"{bad:N0} entries in this folder have impossible names and were left out", 1);
                return all;
            }
            catch (Exception ex) when (ex is IOException && attempt <= _o.Retries)
            {
                if (await WaitForPlacesAsync(ct)) attempt = 0;
                else if (ErrorClassifier.Classify(ex) == ErrorKind.SourceMissing) throw; // the folder itself is gone
                Log(LogLevel.Warn, "Reading the folder again: " + ex.Message, rel);
                await Task.Delay(Backoff(Math.Max(1, attempt)), ct);
            }
        }
    }

    private static bool Reachable(string root)
    {
        try { return Directory.Exists(root) || Directory.Exists(Path.GetPathRoot(root)); } catch { return false; }
    }

    /// <summary>
    /// If the disk or share itself is gone (network drop, NAS restart, unplugged drive), wait for it instead of
    /// failing thousands of files one by one. Returns true if it had to wait.
    /// </summary>
    private async Task<bool> WaitForPlacesAsync(CancellationToken ct)
    {
        string? Gone() => !Reachable(_srcRoot) ? _srcRoot : !Reachable(_dstRoot) ? _dstRoot : null;
        if (Gone() is null) return false;
        await _outage.WaitAsync(ct); // one worker watches, the others wait here
        try
        {
            if (Gone() is not { } gone) return true;
            var since = Stopwatch.StartNew();
            var text = $"{Places.Show(gone)} cannot be reached, waiting for it to come back";
            Log(LogLevel.Warn, text);
            if (_state == JobState.Running) SetState(JobState.Running, text);
            while (Gone() is { } still)
            {
                if (since.Elapsed > OutageLimit)
                {
                    _fatal = new IOException($"{Places.Show(still)} could not be reached for {OutageLimit.TotalMinutes:0} minutes. Start again when it is back; the job carries on where it was.");
                    _cts.Cancel();
                    ct.ThrowIfCancellationRequested();
                }
                await Task.Delay(OutagePoll, ct);
            }
            Log(LogLevel.Info, $"Back after {since.Elapsed:hh\\:mm\\:ss}, carrying on");
            if (_state == JobState.Running) SetState(JobState.Running, null);
            return true;
        }
        finally { _outage.Release(); }
    }

    internal static TimeSpan OutageLimit = TimeSpan.FromMinutes(30), OutagePoll = TimeSpan.FromSeconds(3);

    private static FileWork ToWork(FileInfo f, string rel) => new()
    {
        FullPath = f.FullName, Rel = rel, Length = f.Length, LastWriteUtc = f.LastWriteTimeUtc,
        CreationUtc = f.CreationTimeUtc, Attributes = f.Attributes,
    };

    // ------------------------------------------------------------------ workers

    private async Task WorkerLoop(int id, ChannelReader<FileWork> input, CancellationToken ct)
    {
        var slot = _slots[id];
        try
        {
            while (true)
            {
                await _limiter.AcquireAsync(ct);
                try
                {
                    if (!await input.WaitToReadAsync(ct)) return;
                    if (!input.TryRead(out var w)) continue;
                    await _gate.WaitAsync(ct);
                    slot.Begin(w);
                    w.TakenAt = _sw.Elapsed.TotalSeconds;
                    try { await ProcessFileAsync(w, slot, ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        Failed(w, ErrorClassifier.Classify(ex), ex.Message, 1);
                        Interlocked.Add(ref _c.BytesProcessed, w.Length - slot.CreditedProcessed);
                    }
                    finally { slot.Clear(); }
                }
                finally { _limiter.Release(); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task ProcessFileAsync(FileWork w, WorkerSlot slot, CancellationToken ct)
    {
        var dst = Path.Combine(_dstRoot, w.Rel);

        if (_o.CheckOnly) { await CheckAsync(w, dst, slot, ct); return; }

        bool hurt = await HurtByCrashAsync(w, dst, ct);
        if (!hurt && _journal.IsDone(w.Rel, w.Length, w.LastWriteUtc.Ticks) && StillThere(w, dst))
        {
            Skipped(w, "finished in an earlier run");
            if (_o.MoveFiles && !OtherName(dst)) await MoveSkippedAsync(w, dst, ct);
            else await SumOfSkippedAsync(w, dst, ct);
            return;
        }

        slot.Phase = "compare";
        w.MayReplace = hurt || _o.Overwrite is not (OverwriteMode.Never or OverwriteMode.KeepBoth);
        if (OtherName(dst)) throw OtherNameError();
        if (!hurt && _o.Overwrite == OverwriteMode.KeepBoth) dst = await FreeNameAsync(w, dst, ct);
        if (!hurt && !await ShouldCopyAsync(w, dst, ct))
        {
            Skipped(w, "already there");
            if (_o.MoveFiles && !_o.DryRun) await MoveSkippedAsync(w, dst, ct);
            else await SumOfSkippedAsync(w, dst, ct);
            return;
        }

        if (_o.DryRun)
        {
            Log(LogLevel.Info, $"Would copy ({Format.Bytes(w.Length)})", w.Rel);
            Report("Would copy", w, dst, null, null);
            Interlocked.Increment(ref _c.FilesCopied);
            Interlocked.Add(ref _c.BytesProcessed, w.Length);
            return;
        }

        byte[]? hash;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                slot.Phase = "copy";
                hash = await CopyOneAsync(w, dst, slot, attempt, ct);
                break;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                Interlocked.Add(ref _c.BytesProcessed, -slot.CreditedProcessed);
                Interlocked.Add(ref _c.BytesCopied, -slot.CreditedCopied);
                slot.CreditedProcessed = slot.CreditedCopied = slot.Done = 0;

                var kind = ErrorClassifier.Classify(ex);
                if (kind == ErrorKind.DiskFull)
                {
                    Pause($"Destination is full. Free some space, then press Resume. ({ex.Message})");
                    await _gate.WaitAsync(ct);
                    attempt--;
                    continue;
                }
                _createdDirs.TryRemove(Path.GetDirectoryName(dst)!, out _); // it may have gone meanwhile
                if (kind is ErrorKind.Transient or ErrorKind.SourceMissing or ErrorKind.Permanent)
                {
                    slot.Phase = "waiting";
                    if (await WaitForPlacesAsync(ct)) { attempt = Math.Max(0, attempt - 1); continue; } // an outage does not use up the tries
                }
                if (kind == ErrorKind.SourceMissing && !File.Exists(w.FullPath) && Directory.Exists(_srcRoot))
                {
                    Log(LogLevel.Warn, "Source file disappeared before it could be copied, skipped", w.Rel);
                    Skipped(w, "disappeared before it was copied");
                    return;
                }
                // A file another program holds open rarely frees up within minutes. A few tries here, and one more pass at
                // the end; otherwise a handful of them keeps every worker waiting.
                if (_o.CopyOpenFiles && w.Frozen == null && ErrorClassifier.IsInUse(ex) && IsHeld(w.FullPath) && Shadows.PathOf(w.FullPath) is { } frozen && File.Exists(frozen))
                {
                    var f = new FileInfo(frozen);
                    Interlocked.Add(ref _c.BytesFound, f.Length - w.Length);
                    w.Frozen = frozen; w.Length = f.Length; w.LastWriteUtc = f.LastWriteTimeUtc;
                    Log(LogLevel.Info, "Open in another program, copied from a shadow copy of the disk", w.Rel);
                    attempt--;
                    continue;
                }
                int tries = ErrorClassifier.IsInUse(ex) ? Math.Min(_o.Retries, 5) : _o.Retries;
                if (kind == ErrorKind.Permanent || attempt > tries)
                {
                    Failed(w, kind, ex.Message + (ErrorClassifier.IsInUse(ex) && !Shadows.Allowed && OperatingSystem.IsWindows() ? CanBeAdministrator ? " Close that program, or start DubDeck as administrator to copy it anyway." : " Close that program, then press Retry failed." : ""), attempt);
                    Interlocked.Add(ref _c.BytesProcessed, w.Length);
                    return;
                }
                Interlocked.Increment(ref _c.Retries);
                int delay = Backoff(attempt);
                slot.Phase = "retry";
                Log(LogLevel.Warn, $"Retry {attempt}/{tries} in {delay} ms: {ex.Message}", w.Rel);
                await Task.Delay(delay, ct);
            }
        }

        // Make progress exact even if the source size moved slightly.
        Interlocked.Add(ref _c.BytesProcessed, w.Length - slot.CreditedProcessed);
        Interlocked.Increment(ref _c.FilesCopied);
        _journal.MarkDone(w.Rel, w.Length, w.LastWriteUtc.Ticks);
        var arrived = Places.Below(_dstRoot, dst);
        if (hash != null && _o.ChecksumFile) _sums.Enqueue((arrived, hash));
        Report("Copied", w, dst, hash, arrived == w.Rel ? null : "as " + arrived);

        if (_o.MoveFiles) await DeleteSourceAsync(w, dst, ct);
    }

    private void Failed(FileWork w, ErrorKind kind, string message, int attempts)
    {
        RecordError(w.Rel, kind, message, attempts);
        Interlocked.Increment(ref _c.FilesFailed);
        Report("Failed", w, Path.Combine(_dstRoot, w.Rel), null, message);
    }

    /// <summary>True if another program does not let us read the file, so it is not the destination that is in use.</summary>
    private static bool IsHeld(string path)
    {
        try { using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); RandomAccess.Read(h, new byte[1], 0); return false; }
        catch (IOException ex) { return ErrorClassifier.IsInUse(ex); }
        catch { return false; }
    }

    /// <summary>
    /// After a crash or a power cut: a copy written in its last minutes can have the right size and date and still be
    /// empty inside. Those few are compared byte by byte; older ones have long been written out.
    /// </summary>
    private async Task<bool> HurtByCrashAsync(FileWork w, string dst, CancellationToken ct)
    {
        if (_journal.CutOffUtc is not { } cut || w.Length == 0 || _o.DryRun || !StillThere(w, dst)) return false;
        if (!_o.CopyTimestamps && !_journal.IsDone(w.Rel, w.Length, w.LastWriteUtc.Ticks)) return false; // may be a file of the user
        if (Places.ChangedUtc(dst) is not { } changed || changed < cut - TimeSpan.FromMinutes(3)) return false;
        try
        {
            var a = await Hashers.HashFileAsync(w.FullPath, _o.Hash, _gate, ct);
            var b = await Hashers.HashFileAsync(dst, _o.Hash, _gate, ct);
            if (a.AsSpan().SequenceEqual(b)) return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; } // the normal way reports it
        Log(LogLevel.Warn, "The last run was cut off and this copy is damaged, so it was copied again", w.Rel);
        return true;
    }

    private int _noRights;
    /// <summary>Every file goes to the log; the list of problems gets the first one, or a disk without permissions would fill it.</summary>
    private void NoRights(Exception ex, string rel)
    {
        Log(LogLevel.Warn, "Permissions not copied: " + ex.Message, rel);
        if (Interlocked.Increment(ref _noRights) == 1) RecordError(rel, ErrorKind.Permanent, "Copied, but not its permissions: " + ex.Message + " The log names every file this happened to.", 1);
    }

    private void PrepareOwner()
    {
        if (!_o.CopyOwner || !_o.CopyAcls || _o.DryRun || _o.CheckOnly || !OperatingSystem.IsWindows()) return;
        _owner = Environment.IsPrivilegedProcess && Privileges.Enable("SeBackupPrivilege", "SeRestorePrivilege", "SeSecurityPrivilege", "SeTakeOwnershipPrivilege");
        if (!_owner) RecordError("", ErrorKind.Permanent, "Owner and audit rules were left out: that needs DubDeck started as administrator", 1);
    }

    /// <summary>The notes say this file was finished. Believe them only if the copy is still there and still looks the same.</summary>
    private bool StillThere(FileWork w, string dst)
    {
        var d = new FileInfo(dst);
        return d.Exists && d.Length == w.Length &&
            (!_o.CopyTimestamps || (d.LastWriteTimeUtc - w.LastWriteUtc).Duration() <= TimeSpan.FromSeconds(Math.Max(2, _o.TimestampToleranceSeconds)));
    }

    private async Task<bool> SameFileAsync(FileWork w, string there, CancellationToken ct)
    {
        if (!File.Exists(there) || !StillThere(w, there)) return false;
        if (_o.CopyTimestamps) return true;
        var a = await Hashers.HashFileAsync(w.FullPath, _o.Hash, _gate, ct); // size alone proves nothing
        var b = await Hashers.HashFileAsync(there, _o.Hash, _gate, ct);
        return a.AsSpan().SequenceEqual(b);
    }

    /// <summary>"Keep both": the first free name, or the copy that is already there from an earlier run.</summary>
    private async Task<string> FreeNameAsync(FileWork w, string dst, CancellationToken ct)
    {
        string dir = Path.GetDirectoryName(dst)!, name = Path.GetFileNameWithoutExtension(dst), ext = Path.GetExtension(dst);
        for (int n = 1; ; n++)
        {
            var t = n == 1 ? dst : Path.Combine(dir, $"{name} ({n}){ext}");
            if (!Path.Exists(t)) { if (_claimed.TryAdd(t, 0)) return t; }
            else if (await SameFileAsync(w, t, ct)) return t;
        }
    }

    /// <summary>Check mode: read both sides and compare. Writes nothing.</summary>
    private async Task CheckAsync(FileWork w, string dst, WorkerSlot slot, CancellationToken ct)
    {
        slot.Phase = "verify";
        string? wrong = null;
        byte[]? hash = null;
        var d = new FileInfo(dst);
        if (!d.Exists)
        {
            await WaitForPlacesAsync(ct);
            d.Refresh();
        }
        if (!d.Exists) wrong = "Missing in the destination";
        else if (d.Length != w.Length) wrong = $"Different size: {Format.Bytes(d.Length)} instead of {Format.Bytes(w.Length)}";
        else
        {
            var there = Task.Run(() => HashUnbuffered(dst, _o.Hash, _o.ChunkSizeKB * 1024, ct), ct);
            hash = await Hashers.HashFileAsync(w.FullPath, _o.Hash, _gate, ct, n => { Credit(slot, n, copied: false); return _throttle.WaitAsync(n, ct); });
            var other = await there;
            if (!hash.AsSpan().SequenceEqual(other)) wrong = "Different content";
        }
        Interlocked.Add(ref _c.BytesProcessed, w.Length - slot.CreditedProcessed);
        if (wrong != null) { Failed(w, ErrorKind.Verify, wrong, 1); return; }
        Interlocked.Increment(ref _c.FilesVerified);
        string? extra = null;
        try { extra = await MissingStreamAsync(w.FullPath, dst, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { extra = "?"; }
        if (extra != null && Interlocked.Increment(ref _streamsDiffer) <= 500) Log(LogLevel.Warn, $"Same content, but extra file data ({extra}) is missing or different in the destination", w.Rel);
        Report("Same", w, dst, hash, extra == null ? null : "extra file data differs");
    }

    private async Task SumOfSkippedAsync(FileWork w, string dst, CancellationToken ct)
    {
        if (!_o.ChecksumFile) return;
        try { _sums.Enqueue((Places.Below(_dstRoot, dst), await Hashers.HashFileAsync(dst, _o.Hash, _gate, ct))); }
        catch (Exception ex) when (ex is not OperationCanceledException) { RecordError(w.Rel, ErrorKind.Transient, "Could not read the copy for the checksum list: " + ex.Message, 1); }
    }

    private void WriteChecksumFile()
    {
        if (_sums.IsEmpty) return;
        var ext = _o.Hash == HashAlgorithmKind.Sha256 ? "sha256" : "xxh128";
        var file = Path.Combine(_dstRoot, $"{ChecksumPrefix}{DateTime.Now:yyyy-MM-dd HHmmss}.{ext}");
        try
        {
            using var w = new StreamWriter(file, false, new System.Text.UTF8Encoding(false)) { NewLine = "\n" };
            foreach (var (rel, hash) in _sums.OrderBy(s => s.rel, StringComparer.OrdinalIgnoreCase))
                w.WriteLine($"{Convert.ToHexString(hash).ToLowerInvariant()}  {rel.Replace('\\', '/')}");
            Log(LogLevel.Info, $"Checksums of {_sums.Count:N0} files are in {Path.GetFileName(file)}");
        }
        catch (Exception ex) { RecordError("", ErrorKind.Permanent, "Could not write the checksum list: " + ex.Message, 1); }
    }

    private void OpenReport()
    {
        if (_paths.ReportFile == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_paths.ReportFile)!);
            // A second try looks at the failed files only. It adds to the report of the whole run; the last line of a file counts.
            bool add = IsRetry && ReportTable.CanAdd(_paths.ReportFile, out _reportLines, out _reportFrom);
            _report = new StreamWriter(_paths.ReportFile, add, new System.Text.UTF8Encoding(true));
            if (!add) _report.WriteLine(ReportTable.Header);
        }
        catch (Exception ex) { Log(LogLevel.Warn, "No report for this run: " + ex.Message); }
    }

    /// <summary>One line for each file: what happened to it.</summary>
    private void Report(string result, FileWork w, string dst, byte[]? hash, string? note) =>
        Report(result, w.Rel, w.Length, w.LastWriteUtc, hash, note, w.FullPath, dst, w.TakenAt);

    private void Report(string result, string rel, long bytes, DateTime modified, byte[]? hash, string? note, string? from = null, string? to = null, double at = -1)
    {
        if (_report == null) return;
        static string Q(string? s) => string.IsNullOrEmpty(s) ? "" : "\"" + ReportTable.Guard(Places.Show(s)).Replace("\"", "\"\"") + "\"";
        var line = $"{result},{Q(rel)},{bytes},{(modified == default ? "" : modified.ToString("yyyy-MM-ddTHH:mm:ssZ"))},{(hash == null ? "" : Convert.ToHexString(hash).ToLowerInvariant())},{Q(note)}," +
            (at < 0 ? "," : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{_reportFrom + at:0.###},{Math.Max(0, _sw.Elapsed.TotalSeconds - at):0.###}")) + $",{Q(from)},{Q(to)}";
        lock (_sums)
        {
            if (_report == null) return;
            try
            {
                if (++_reportLines <= MaxReport) _report.WriteLine(line);
                else if (_reportLines == MaxReport + 1) _report.WriteLine($"{ReportTable.CutOff},,,,,\"Only the first {MaxReport:N0} files are listed\",,,,");
            }
            catch (IOException) { _report = null; }
        }
    }

    private int Backoff(int attempt)
    {
        double ms = _o.RetryDelayMs * Math.Pow(2, Math.Min(attempt - 1, 10));
        ms = Math.Min(ms, 30_000);
        return (int)(ms * (0.8 + Random.Shared.NextDouble() * 0.4));
    }

    private void Skipped(FileWork w, string why)
    {
        Report("Skipped", w, Path.Combine(_dstRoot, w.Rel), null, why);
        Interlocked.Increment(ref _c.FilesSkipped);
        Interlocked.Add(ref _c.BytesProcessed, w.Length);
    }

    private async Task<bool> ShouldCopyAsync(FileWork w, string dst, CancellationToken ct)
    {
        var fi = new FileInfo(dst);
        if (!fi.Exists) return true;
        var tol = TimeSpan.FromSeconds(_o.TimestampToleranceSeconds);
        switch (_o.Overwrite)
        {
            case OverwriteMode.Always: return true;
            case OverwriteMode.Never: return false;
            case OverwriteMode.KeepBoth: return false; // the name was free, or this very file is there already
            case OverwriteMode.IfNewer: return w.LastWriteUtc > fi.LastWriteTimeUtc + tol;
            case OverwriteMode.Checksum:
                if (fi.Length != w.Length) return true;
                var a = await Hashers.HashFileAsync(w.FullPath, _o.Hash, _gate, ct);
                var b = await Hashers.HashFileAsync(dst, _o.Hash, _gate, ct);
                return !a.AsSpan().SequenceEqual(b);
            default:
                return fi.Length != w.Length || (w.LastWriteUtc - fi.LastWriteTimeUtc).Duration() > tol;
        }
    }

    /// <summary>Move mode, destination already identical: delete the source only after proving content is equal.</summary>
    private async Task MoveSkippedAsync(FileWork w, string dst, CancellationToken ct)
    {
        try
        {
            var fi = new FileInfo(dst);
            bool equal = fi.Exists && fi.Length == w.Length;
            if (equal)
            {
                var a = await Hashers.HashFileAsync(w.FullPath, _o.Hash, _gate, ct);
                var b = await Hashers.HashFileAsync(dst, _o.Hash, _gate, ct);
                equal = a.AsSpan().SequenceEqual(b);
                if (equal && _o.ChecksumFile) _sums.Enqueue((Places.Below(_dstRoot, dst), b));
            }
            if (equal) await DeleteSourceAsync(w, dst, ct);
            else RecordError(w.Rel, ErrorKind.Permanent, "Not moved: a different file with this name is in the destination, and the overwrite rule keeps it", 1);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RecordError(w.Rel, ErrorKind.Permanent, "Not moved: could not compare it with the destination: " + ex.Message, 1);
        }
    }

    /// <summary>The last step of a move. The source goes only if it is still the file that was copied, is not the copy itself,
    /// and everything in it has arrived.</summary>
    private async Task DeleteSourceAsync(FileWork w, string dst, CancellationToken ct)
    {
        try
        {
            if (Places.Same(w.FullPath, dst)) { RecordError(w.Rel, ErrorKind.Permanent, "Not deleted: source and destination are the same file on the disk", 1); return; }
            if (await MissingStreamAsync(w.FullPath, dst, ct) is { } lost)
            {
                RecordError(w.Rel, ErrorKind.Permanent, $"Copied, but the source was kept: its extra data \"{lost}\" did not arrive. The destination may not be able to hold it", 1);
                return;
            }
            bool same = true;
            // Nobody can write to it while this handle is open, so nothing can be saved between the look and the delete.
            bool Look(Microsoft.Win32.SafeHandles.SafeFileHandle h, FileAttributes marks)
            {
                if (marks.HasFlag(FileAttributes.ReparsePoint)) { var f = new FileInfo(w.FullPath); same = f.Length == w.Length && f.LastWriteTimeUtc == w.LastWriteUtc; }
                else same = RandomAccess.GetLength(h) == w.Length && File.GetLastWriteTimeUtc(h) == w.LastWriteUtc;
                return same;
            }
            if (OperatingSystem.IsWindows()) Nodes.Delete(w.FullPath, Nodes.Join(_srcFinal, Places.Below(_srcRoot, w.FullPath)), Strict, Nodes.NoWriters, Look);
            else { var f = new FileInfo(w.FullPath); if (same = f.Length == w.Length && f.LastWriteTimeUtc == w.LastWriteUtc) f.Delete(); }
            if (!same) RecordError(w.Rel, ErrorKind.Permanent, "Copied, but the source was changed right after. It was kept. Run the job again to move the new version", 1);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { RecordError(w.Rel, ErrorKind.Permanent, "Copied, but the source could not be deleted: " + ex.Message, 1); }
    }

    /// <summary>The first extra data stream that is not the same at the destination, or null. The "downloaded from the internet"
    /// mark does not count: Windows makes it, and FAT disks cannot hold it.</summary>
    private async Task<string?> MissingStreamAsync(string from, string to, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return null;
        foreach (var name in Streams.List(from))
        {
            if (name.Equals(":Zone.Identifier", StringComparison.OrdinalIgnoreCase)) continue;
            if (!File.Exists(to + name)) return name[1..];
            var a = await Hashers.HashFileAsync(from + name, _o.Hash, _gate, ct);
            var b = await Hashers.HashFileAsync(to + name, _o.Hash, _gate, ct);
            if (!a.AsSpan().SequenceEqual(b)) return name[1..];
        }
        return null;
    }

    // ------------------------------------------------------------------ the copy itself

    /// <returns>The checksum of the content, if one was needed.</returns>
    private async Task<byte[]?> CopyOneAsync(FileWork w, string dst, WorkerSlot slot, int attempt, CancellationToken ct)
    {
        EnsureDir(Path.GetDirectoryName(dst)!);
        CheckPlace(Path.GetDirectoryName(dst)!, _dstRoot, _dstFinal);
        if (!_o.FollowJunctions && w.Frozen == null) CheckPlace(Path.GetDirectoryName(w.FullPath)!, _srcRoot, _srcFinal);
        // A small new file goes straight to its name, which is almost twice as fast. If the PC stops in the middle, its date is
        // not set yet, so the next run copies it again; that only works with rules that look at the date.
        bool direct = w.Length < MB && _o.CopyTimestamps && !_o.MoveFiles && _o.Verify != VerifyMode.Full &&
            _o.Overwrite is OverwriteMode.IfDifferent or OverwriteMode.Always or OverwriteMode.Checksum && !dst.Contains('~') && !Path.Exists(dst);
        bool atomic = _o.AtomicWrite && !direct;
        string target = atomic ? dst + PartSuffix : dst;
        int chunk = _o.ChunkSizeKB * 1024;
        bool large = w.Length >= _o.LargeFileThresholdMB * MB;
        bool writeThrough = _o.Cache == CacheMode.WriteThrough || (_o.Cache == CacheMode.Auto && large);
        bool fullVerify = _o.Verify == VerifyMode.Full, needHash = fullVerify || _o.ChecksumFile;
        bool resumable = _o.ResumePartial && _o.AtomicWrite && w.Length >= CopyOptions.ResumeMinMB * MB;
        long ticks = w.LastWriteUtc.Ticks, offset = 0;

        if (resumable && File.Exists(target) && !IsLink(new FileInfo(target)))
        {
            offset = Math.Min(_journal.PartialOffset(w.Rel, w.Length, ticks), new FileInfo(target).Length);
            offset -= offset % chunk;
            if (offset >= w.Length) offset = 0;
            // A move deletes the original afterwards, so there every byte of the old part is compared.
            if (offset > 0 && !await (_o.MoveFiles && !fullVerify ? PartMatchesAsync(w.From, target, offset, slot, ct) : SamplesMatchAsync(w.From, target, offset, ct)))
            {
                Log(LogLevel.Warn, "The unfinished copy does not match the source, starting this file again", w.Rel);
                offset = 0;
            }
            if (offset > 0) Log(LogLevel.Info, $"Resuming partial file at {Format.Bytes(offset)}", w.Rel);
        }
        Action<long>? safe = resumable ? at => _journal.MarkPartial(w.Rel, w.Length, ticks, at) : null;

        // Away with what lies under the name of the unfinished file: it could be a link to a file somewhere else.
        if (atomic && offset == 0 && Path.Exists(target)) TryDelete(target); else MakeWritable(target);
        using var hasher = needHash ? Hashers.Create(_o.Hash) : null;
        byte[]? expected = null;
        // Kernel copy (CopyFileEx) is the fastest path and matches robocopy on local disks and SMB
        // offload. It can't hash on the fly, so the managed pipeline still runs for full verify and
        // for large files: on Stop or a lost connection Windows throws its half file away, ours is kept (and it is
        // as fast). Exception: both sides on one server, which can then copy without sending the data through this PC.
        bool useNative = OperatingSystem.IsWindows() && !needHash && offset == 0 && (!resumable || (_oneServer && attempt == 1));
        bool success = false, keep = resumable;
        try
        {
            if (useNative) NativeCopyInline(w, target, writeThrough, slot, safe, ct);
            else
            await using (var src = new FileStream(w.From, new FileStreamOptions
            {
                Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.ReadWrite | FileShare.Delete,
                BufferSize = 0, Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            }))
            await using (var dstS = new FileStream(target, new FileStreamOptions
            {
                Mode = offset > 0 ? FileMode.Open : atomic ? FileMode.CreateNew : FileMode.Create, Access = FileAccess.Write, Share = FileShare.None,
                BufferSize = 0,
                Options = FileOptions.Asynchronous | (writeThrough ? FileOptions.WriteThrough : FileOptions.None),
                PreallocationSize = offset == 0 && w.Length > MB ? w.Length : 0,
            }))
            {
                if (Strict && OperatingSystem.IsWindows() && !Nodes.Is(Nodes.Final(dstS.SafeFileHandle), Nodes.Join(_dstFinal, Places.Below(_dstRoot, target))))
                    throw new RefusedException("The folder in the destination was swapped for a link while copying");
                if (offset > 0)
                {
                    if (hasher != null)
                    {
                        slot.Phase = "rehash";
                        await HashPrefixAsync(src, hasher, offset, chunk, ct);
                    }
                    src.Position = offset;
                    dstS.SetLength(offset);
                    dstS.Position = offset;
                    Credit(slot, offset, copied: false);
                }
                slot.Phase = "copy";
                await PumpAsync(src, dstS, hasher, chunk, slot, offset, safe, ct);
                slot.Phase = "flush";
                await dstS.FlushAsync(ct);
                // Verify reads past the Windows cache, which writes the file out first. An extra flush costs a lot on small
                // files, so only large ones get it, and those whose source is about to be deleted.
                if (writeThrough || (fullVerify && (_o.MoveFiles || w.Length >= MB))) dstS.Flush(flushToDisk: true);
            }
            if (!useNative && OperatingSystem.IsWindows()) await CopyStreamsAsync(w, target, fullVerify, ct);

            if (_o.DetectSourceChanges)
            {
                var now = new FileInfo(w.From);
                if (!now.Exists) throw new FileNotFoundException("Source vanished during copy", w.From);
                if (now.Length != w.Length || now.LastWriteTimeUtc != w.LastWriteUtc)
                {
                    Interlocked.Add(ref _c.BytesFound, now.Length - w.Length);
                    w.Length = now.Length; w.LastWriteUtc = now.LastWriteTimeUtc; w.Attributes = now.Attributes;
                    throw new SourceChangedException("Source changed while it was being copied");
                }
            }

            expected = hasher?.Finish();
            if (fullVerify)
            {
                slot.Phase = "verify";
                var actual = await Task.Run(() => HashUnbuffered(target, _o.Hash, chunk, ct), ct);
                if (!expected.AsSpan().SequenceEqual(actual))
                    throw new VerifyFailedException("Verification failed: destination content differs from source");
                Interlocked.Increment(ref _c.FilesVerified);
            }

            // A move deletes the original next, so the copy must be on the disk itself by then, not only in the memory of Windows.
            if (_o.MoveFiles && !writeThrough && !fullVerify)
            {
                var marks = File.GetAttributes(target);
                MakeWritable(target);
                using (var h = File.OpenHandle(target, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) RandomAccess.FlushToDisk(h);
                if (marks.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(target, marks);
            }

            if (atomic)
            {
                CheckPlace(Path.GetDirectoryName(dst)!, _dstRoot, _dstFinal);
                bool there = Path.Exists(dst);
                if (there && OtherName(dst)) throw OtherNameError();
                if (there && !w.MayReplace) throw new RefusedException("Not copied: a file with this name appeared in the destination during the copy, and it was left alone. Run the job again");
                if (there && _o.OverwriteReadOnly) MakeWritable(dst);
                File.Move(target, dst, overwrite: there);
                w.MayReplace = true; // from here on it is ours
            }

            ApplyMetadata(w, dst, nativeDidBasics: useNative);

            if (_o.Verify == VerifyMode.Quick)
            {
                var d = new FileInfo(dst);
                if (d.Length != w.Length) throw new VerifyFailedException($"Verification failed: size {d.Length} ≠ {w.Length}");
                if (_o.CopyTimestamps && (d.LastWriteTimeUtc - w.LastWriteUtc).Duration() > TimeSpan.FromSeconds(2))
                    throw new VerifyFailedException("Verification failed: timestamp not applied");
                Interlocked.Increment(ref _c.FilesVerified);
            }
            success = true;
            return expected;
        }
        catch (Exception ex)
        {
            // Bad content must not be continued, and a refusal will not go away by trying again.
            if (ex is VerifyFailedException or SourceChangedException or UnauthorizedAccessException) keep = false;
            throw;
        }
        finally
        {
            // Keep a part that can be continued; otherwise never leave half-written temp files behind.
            if (!success && (atomic || direct))
            {
                keep = keep && _journal.PartialOffset(w.Rel, w.Length, ticks) > 0;
                if (!keep)
                {
                    TryDelete(target);
                    if (_journal.PartialOffset(w.Rel, w.Length, ticks) > 0) _journal.MarkPartial(w.Rel, w.Length, ticks, 0);
                }
            }
        }
    }

    /// <summary>Spot checks before an unfinished copy is continued: pieces spread over it, and more near its end.</summary>
    private static async Task<bool> SamplesMatchAsync(string source, string part, long offset, CancellationToken ct)
    {
        const int size = 64 * 1024;
        var opt = new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.ReadWrite | FileShare.Delete, BufferSize = 0, Options = FileOptions.Asynchronous | FileOptions.RandomAccess };
        await using var a = new FileStream(source, opt);
        await using var b = new FileStream(part, opt);
        byte[] x = new byte[size], y = new byte[size];
        var spots = new SortedSet<long>();
        for (int i = 0; i < 16; i++) spots.Add(Math.Max(0, offset - size) * i / 15);
        for (int i = 1; i <= 32; i++) spots.Add(Math.Max(0, offset - (long)size * i * i / 4 - size));
        foreach (var at in spots)
        {
            ct.ThrowIfCancellationRequested();
            a.Position = b.Position = at;
            int want = (int)Math.Min(size, offset - at);
            if (await ReadFullAsync(a, x, want, ct) != want || await ReadFullAsync(b, y, want, ct) != want) return false;
            if (!x.AsSpan(0, want).SequenceEqual(y.AsSpan(0, want))) return false;
        }
        return true;
    }

    private async Task<bool> PartMatchesAsync(string source, string part, long length, WorkerSlot slot, CancellationToken ct)
    {
        slot.Phase = "rehash";
        var opt = new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.ReadWrite | FileShare.Delete, BufferSize = 0, Options = FileOptions.Asynchronous | FileOptions.SequentialScan };
        await using var a = new FileStream(source, opt);
        await using var b = new FileStream(part, opt);
        byte[] x = Pool.Rent(1 << 20), y = Pool.Rent(1 << 20);
        try
        {
            for (long at = 0; at < length;)
            {
                await _gate.WaitAsync(ct);
                int want = (int)Math.Min(1 << 20, length - at);
                if (await ReadFullAsync(a, x, want, ct) != want || await ReadFullAsync(b, y, want, ct) != want || !x.AsSpan(0, want).SequenceEqual(y.AsSpan(0, want))) return false;
                at += want;
            }
            return true;
        }
        finally { Pool.Return(x); Pool.Return(y); }
    }

    /// <summary>The kernel copy takes extra data streams along by itself; the managed one has to do it here.</summary>
    [SupportedOSPlatform("windows")]
    private async Task CopyStreamsAsync(FileWork w, string target, bool verify, CancellationToken ct)
    {
        foreach (var name in Streams.List(w.From))
        {
            try
            {
                await using (var a = new FileStream(w.From + name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, true))
                await using (var b = new FileStream(target + name, FileMode.Create, FileAccess.Write, FileShare.None, 1, true))
                    await a.CopyToAsync(b, 1 << 20, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // FAT and some network disks cannot hold them. The file itself is fine.
                if (ErrorClassifier.Classify(ex) == ErrorKind.DiskFull) throw;
                if (Interlocked.Exchange(ref _streamNote, 1) == 0)
                    Log(LogLevel.Warn, $"Extra file data (alternate stream {name}) could not be copied: {ex.Message} Later files are not named here", w.Rel);
                continue;
            }
            if (verify)
            {
                var x = await Hashers.HashFileAsync(w.From + name, _o.Hash, _gate, ct);
                var y = await Hashers.HashFileAsync(target + name, _o.Hash, _gate, ct);
                if (!x.AsSpan().SequenceEqual(y)) throw new VerifyFailedException("Verification failed: an extra data stream differs from the source");
            }
        }
    }
    private int _streamNote;

    private async Task PumpAsync(FileStream src, FileStream dst, IFileHasher? hasher, int chunk, WorkerSlot slot, long start, Action<long>? safe, CancellationToken ct)
    {
        long remaining = Math.Max(0, src.Length - src.Position);
        if (remaining <= chunk)
        {
            // Small file: one buffer, no pipeline overhead.
            var buf = Pool.Rent((int)Math.Clamp(remaining, 4096, chunk));
            try
            {
                int n;
                while ((n = await src.ReadAsync(buf.AsMemory(), ct)) > 0)
                {
                    hasher?.Append(buf.AsSpan(0, n));
                    await _throttle.WaitAsync(n, ct);
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    Credit(slot, n, copied: true);
                }
            }
            finally { Pool.Return(buf); }
            return;
        }

        // Large file: reader and writer overlap through a bounded ring of buffers.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ring = Channel.CreateBounded<(byte[] buf, int n)>(new BoundedChannelOptions(_o.PipelineDepth)
        { SingleReader = true, SingleWriter = true });

        var reader = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await _gate.WaitAsync(linked.Token);
                    var buf = Pool.Rent(chunk);
                    int n;
                    try { n = await ReadFullAsync(src, buf, chunk, linked.Token); }
                    catch { Pool.Return(buf); throw; }
                    if (n == 0) { Pool.Return(buf); break; }
                    hasher?.Append(buf.AsSpan(0, n));
                    try { await ring.Writer.WriteAsync((buf, n), linked.Token); }
                    catch { Pool.Return(buf); throw; }
                    if (n < chunk) break;
                }
                ring.Writer.TryComplete();
            }
            catch (Exception ex) { ring.Writer.TryComplete(ex); }
        });

        long written = start, noted = start;
        var since = Stopwatch.StartNew();
        // Flush first, then write it down: the notes must never promise bytes that are not on the disk.
        void Note()
        {
            if (safe == null || written <= noted) return;
            dst.Flush(flushToDisk: true);
            safe(noted = written);
            since.Restart();
        }
        try
        {
            await foreach (var (buf, n) in ring.Reader.ReadAllAsync(linked.Token))
            {
                try
                {
                    await _throttle.WaitAsync(n, linked.Token);
                    await dst.WriteAsync(buf.AsMemory(0, n), linked.Token);
                    written += n;
                    Credit(slot, n, copied: true);
                }
                finally { Pool.Return(buf); }
                if (since.ElapsedMilliseconds > (_viaNetwork ? 15_000 : 5_000)) Note();
            }
        }
        catch
        {
            linked.Cancel();
            try { Note(); } catch { } // the disk or the network may be gone; the last note still counts
            throw;
        }
        finally
        {
            try { await reader; } catch { }
            while (ring.Reader.TryRead(out var left)) Pool.Return(left.buf);
        }
    }

    /// <summary>
    /// Kernel copy, run inline on the worker (no extra thread hop, which matters across many small files).
    /// The progress callback drives pause, throttle and cancel; CopyFileEx blocks the worker meanwhile,
    /// which is why the service and CLI raise the minimum thread-pool size.
    /// </summary>
    private void NativeCopyInline(FileWork w, string target, bool unbuffered, WorkerSlot slot, Action<long>? safe, CancellationToken ct) =>
        NativeCopy.Copy(w.From, target, unbuffered, delta =>
        {
            if (_gate.IsPaused) _gate.WaitAsync(ct).GetAwaiter().GetResult();
            var wait = _throttle.WaitAsync((int)Math.Min(delta, int.MaxValue), ct);
            if (!wait.IsCompleted) wait.AsTask().GetAwaiter().GetResult();
            Credit(slot, delta, copied: true);
        }, safe, ct);

    private static async Task<int> ReadFullAsync(Stream s, byte[] buf, int count, CancellationToken ct)
    {
        int total = 0;
        while (total < count)
        {
            int n = await s.ReadAsync(buf.AsMemory(total, count - total), ct);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    private static async Task HashPrefixAsync(FileStream src, IFileHasher h, long length, int chunk, CancellationToken ct)
    {
        var buf = Pool.Rent(chunk);
        try
        {
            src.Position = 0;
            long left = length;
            while (left > 0)
            {
                int n = await src.ReadAsync(buf.AsMemory(0, (int)Math.Min(chunk, left)), ct);
                if (n == 0) throw new SourceChangedException("Source shorter than partial copy");
                h.Append(buf.AsSpan(0, n));
                left -= n;
            }
        }
        finally { Pool.Return(buf); }
    }

    /// <summary>
    /// Re-read the destination for verification. On Windows this bypasses the file cache
    /// (FILE_FLAG_NO_BUFFERING, sector-aligned native buffer) so we verify what is on disk,
    /// not what is still in RAM. Falls back to a normal read where unbuffered I/O isn't supported.
    /// </summary>
    internal static unsafe byte[] HashUnbuffered(string path, HashAlgorithmKind kind, int chunk, CancellationToken ct)
    {
        const FileOptions NoBuffering = (FileOptions)0x20000000;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var h = Hashers.Create(kind);
                using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    NoBuffering | FileOptions.SequentialScan);
                void* mem = NativeMemory.AlignedAlloc((nuint)chunk, 4096);
                try
                {
                    long off = 0;
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        var span = new Span<byte>(mem, chunk);
                        int n = RandomAccess.Read(handle, span, off);
                        if (n <= 0) break;
                        h.Append(span[..n]);
                        off += n;
                        if (n < chunk) break;
                    }
                }
                finally { NativeMemory.AlignedFree(mem); }
                return h.Finish();
            }
            // Only where the disk does not know this way of reading. A read error must stay an error.
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 1 or 50 or 87) { }
        }
        return Hashers.HashFileAsync(path, kind, null, ct).GetAwaiter().GetResult();
    }

    private void Credit(WorkerSlot slot, long n, bool copied)
    {
        Interlocked.Add(ref _c.BytesProcessed, n);
        slot.CreditedProcessed += n;
        slot.Done += n;
        if (copied)
        {
            Interlocked.Add(ref _c.BytesCopied, n);
            slot.CreditedCopied += n;
        }
    }

    private void EnsureDir(string dir)
    {
        // One worker makes and checks it, the others wait for that.
        try { _ = _createdDirs.GetOrAdd(dir, d => new Lazy<bool>(() => MakeDir(d))).Value; }
        catch { _createdDirs.TryRemove(dir, out _); throw; }
    }

    private bool MakeDir(string dir)
    {
        if (dir.Length > _dstRoot.Length && Path.GetDirectoryName(dir) is { } parent && parent.Length >= _dstRoot.Length) EnsureDir(parent);
        var d = new DirectoryInfo(dir);
        if (d.Exists)
        {
            if (OtherName(dir)) throw OtherNameError();
            CheckPlace(dir, _dstRoot, _dstFinal);
            if (dir.Length > _dstRoot.Length && IsLink(d)) Log(LogLevel.Warn, $"This folder in the destination is a link to {d.LinkTarget}. The copies go there", Places.Below(_dstRoot, dir));
            return true;
        }
        Directory.CreateDirectory(dir);
        Interlocked.Increment(ref _c.DirsCreated);
        CheckPlace(dir, _dstRoot, _dstFinal);
        if (_o.CopyAcls && _singleFile == null && dir.Length > _dstRoot.Length && OperatingSystem.IsWindows())
        {
            // Closed before the first file goes in. This account keeps access until the end, when the exact rights are set.
            var rel = Places.Below(_dstRoot, dir);
            try { FirstAcl(Path.Combine(_srcRoot, rel), dir); } catch (Exception ex) { NoRights(ex, rel); }
        }
        return true;
    }

    [SupportedOSPlatform("windows")]
    private static void FirstAcl(string src, string dst)
    {
        var sec = new DirectorySecurity();
        sec.SetSecurityDescriptorBinaryForm(new DirectoryInfo(src).GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
        using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
        sec.AddAccessRule(new FileSystemAccessRule(me.User!, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(dst).SetAccessControl(sec);
    }

    private static void MakeWritable(string path)
    {
        // Path.Exists never throws, which avoids an exception per new file (the common first-copy case).
        if (!Path.Exists(path)) return;
        try
        {
            var a = File.GetAttributes(path);
            if (a.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(path, a & ~FileAttributes.ReadOnly);
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static void TryDelete(string path)
    {
        try { MakeWritable(path); File.Delete(path); } catch { }
    }

    /// <param name="nativeDidBasics">
    /// True after a CopyFileEx copy, which already carried over timestamps and attributes, so we skip
    /// re-applying them (saves three syscalls per file) and only step in where the user opted out.
    /// </param>
    private void ApplyMetadata(FileWork w, string dst, bool nativeDidBasics)
    {
        if (_o.CopyAcls && OperatingSystem.IsWindows())
        {
            try { CopyFileAcl(w.From, dst, _owner); }
            catch (Exception ex) { NoRights(ex, w.Rel); }
        }

        if (_o.CopyTimestamps && !nativeDidBasics)
        {
            File.SetCreationTimeUtc(dst, w.CreationUtc);
            File.SetLastWriteTimeUtc(dst, w.LastWriteUtc);
        }
        else if (!_o.CopyTimestamps && nativeDidBasics)
        {
            // User asked NOT to copy times, but CopyFileEx did. Stamp them to "now" instead.
            var now = DateTime.UtcNow;
            File.SetCreationTimeUtc(dst, now);
            File.SetLastWriteTimeUtc(dst, now);
        }

        if (_o.CopyAttributes && !nativeDidBasics)
        {
            var a = w.Attributes & CopyableAttrs;
            File.SetAttributes(dst, a == 0 ? FileAttributes.Normal : a);
        }
        else if (!_o.CopyAttributes && nativeDidBasics)
        {
            File.SetAttributes(dst, FileAttributes.Normal);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void CopyFileAcl(string src, string dst, bool owner)
    {
        // Handing over what was read does nothing: Windows writes only what is marked as changed. Setting it anew marks it.
        var parts = owner ? AccessControlSections.All : AccessControlSections.Access;
        var sec = new FileSecurity();
        sec.SetSecurityDescriptorBinaryForm(new FileInfo(src).GetAccessControl(parts).GetSecurityDescriptorBinaryForm(), parts);
        new FileInfo(dst).SetAccessControl(sec);
    }

    [SupportedOSPlatform("windows")]
    private static void CopyDirAcl(string src, string dst, bool owner)
    {
        // Handing over what was read does nothing: Windows writes only what is marked as changed. Setting it anew marks it.
        var parts = owner ? AccessControlSections.All : AccessControlSections.Access;
        var sec = new DirectorySecurity();
        sec.SetSecurityDescriptorBinaryForm(new DirectoryInfo(src).GetAccessControl(parts).GetSecurityDescriptorBinaryForm(), parts);
        new DirectoryInfo(dst).SetAccessControl(sec);
    }

    // ------------------------------------------------------------------ post-processing

    private void ApplyDirectoryMetadata()
    {
        if (_o.DryRun) return;
        if (!_o.CopyDirectoryTimestamps && !_o.CopyAttributes && !_o.CopyAcls) return;
        // Deepest first: writing a child changes its parent's timestamp.
        foreach (var d in _dirMeta.OrderByDescending(d => d.Rel.Count(c => c == Path.DirectorySeparatorChar)))
        {
            var path = Path.Combine(_dstRoot, d.Rel);
            if (!Directory.Exists(path)) continue;
            try
            {
                CheckPlace(path, _dstRoot, _dstFinal);
                if (_o.CopyAcls && OperatingSystem.IsWindows())
                    try { CopyDirAcl(d.SourcePath, path, _owner); } catch (Exception ex) { NoRights(ex, d.Rel); }
                if (_o.CopyDirectoryTimestamps)
                {
                    Directory.SetCreationTimeUtc(path, d.CreationUtc);
                    Directory.SetLastWriteTimeUtc(path, d.LastWriteUtc);
                }
                if (_o.CopyAttributes)
                {
                    var a = d.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReadOnly);
                    if (a != 0) File.SetAttributes(path, FileAttributes.Directory | a);
                }
            }
            catch (Exception ex) { Log(LogLevel.Warn, "Folder metadata not applied: " + ex.Message, d.Rel); }
        }
    }

    private async Task PurgeExtrasAsync(CancellationToken ct)
    {
        if (_singleFile != null || !Directory.Exists(_dstRoot)) return;

        // Look first, delete later: the whole list is known before the first file goes.
        var files = new List<(FileInfo file, string rel)>();
        var dirs = new List<string>();
        var stack = new Stack<string>();
        stack.Push(_dstRoot);
        while (stack.Count > 0)
        {
            await _gate.WaitAsync(ct);
            var dir = stack.Pop();
            List<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos("*", EnumOpts).ToList(); }
            catch (Exception ex) { Log(LogLevel.Warn, "Mirror: cannot list destination folder: " + ex.Message, Places.Below(_dstRoot, dir)); continue; }
            foreach (var e in entries)
            {
                ct.ThrowIfCancellationRequested();
                var rel = Places.Below(_dstRoot, e.FullName);
                if (e is DirectoryInfo d)
                {
                    if (_notSeenDirs.ContainsKey(rel)) continue;   // in the source, but not looked into: nothing is known about its files
                    if (d.Attributes.HasFlag(FileAttributes.ReparsePoint) && IsLink(d)) continue;
                    if (_filter.IsDirectoryExcluded(d.Name, rel, d.Attributes)) continue;
                    stack.Push(d.FullName);
                    if (!_srcDirs.ContainsKey(rel)) dirs.Add(d.FullName);
                }
                else if (e is FileInfo f)
                {
                    if (_srcFiles.ContainsKey(rel) || _filter.IsFileExcludedByPattern(f.Name, rel)) continue;
                    if (rel == f.Name && f.Name.StartsWith(ChecksumPrefix, StringComparison.Ordinal)) continue;
                    files.Add((f, rel));
                }
            }
        }
        if (files.Count == 0 && dirs.Count == 0) return;

        if (_c.FilesFound == 0)
        {
            _purgeHeldBack = true;
            RecordError("", ErrorKind.Permanent, $"Mirror found nothing to copy in the source, so it did not delete the {files.Count:N0} files in the destination. Check the source folder and the filter rules", 1);
            return;
        }
        if (_errorCount > 0)
        {
            _purgeHeldBack = true;
            Log(LogLevel.Warn, $"Mirror: {files.Count:N0} extra files stay for now, because not everything could be copied. They are removed on the next run without problems");
            return;
        }

        Log(LogLevel.Info, _o.DryRun ? $"Mirror: {files.Count:N0} files would be deleted, because they are not in the source" : $"Mirror: deleting {files.Count:N0} files that are not in the source");
        foreach (var (f, rel) in files)
        {
            ct.ThrowIfCancellationRequested();
            await _gate.WaitAsync(ct);
            long size = 0;
            try
            {
                size = f.Length;
                if (!_o.DryRun)
                {
                    if (OperatingSystem.IsWindows()) Nodes.Delete(f.FullName, Nodes.Join(_dstFinal, rel), Strict, Nodes.ShareAll);
                    else f.Delete();
                }
                Interlocked.Increment(ref _c.FilesDeleted);
                Interlocked.Add(ref _c.BytesDeleted, size);
                Log(LogLevel.Info, _o.DryRun ? "Would delete (not in source)" : "Deleted (not in source)", rel);
                Report(_o.DryRun ? "Would delete" : "Deleted", rel, size, default, null, "not in the source", to: Path.Combine(_dstRoot, rel));
            }
            catch (Exception ex) { RecordError(rel, ErrorKind.Permanent, "Mirror delete failed: " + ex.Message, 1); }
        }
        foreach (var d in dirs.OrderByDescending(p => p.Length))
        {
            ct.ThrowIfCancellationRequested();
            await _gate.WaitAsync(ct);
            var rel = Places.Below(_dstRoot, d);
            if (_o.DryRun) { Log(LogLevel.Info, "Would remove folder (not in source)", rel); continue; }
            try { if (OperatingSystem.IsWindows()) Nodes.Delete(d, Nodes.Join(_dstFinal, rel), Strict, Nodes.ShareAll); else if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); }
            catch (Exception ex) when (Nodes.IsNotEmpty(ex)) { }
            catch (Exception ex) { Log(LogLevel.Warn, "Mirror: folder not removed: " + ex.Message, rel); }
        }
    }

    private void RemoveEmptySourceDirs()
    {
        if (_singleFile != null) return;
        foreach (var d in _dirMeta.OrderByDescending(d => d.Rel.Length))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(d.SourcePath).Any()) continue;
                if (OperatingSystem.IsWindows()) Nodes.Delete(d.SourcePath, Nodes.Join(_srcFinal, Places.Below(_srcRoot, d.SourcePath)), Strict, Nodes.ShareAll, (_, marks) => !marks.HasFlag(FileAttributes.ReparsePoint));
                else Directory.Delete(d.SourcePath);
            }
            catch { /* best effort */ }
        }
    }

    // ------------------------------------------------------------------ adaptive concurrency

    private async Task GovernLoop(CancellationToken ct)
    {
        double lastRate = 0;
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(2000, ct);
            if (_gate.IsPaused) continue;
            var s = _monitor.Current;
            int limit = _limiter.Limit, max = _maxThreads;
            long perSlot = (long)_o.ChunkSizeKB * 1024 * _o.PipelineDepth;
            long freeForUs = Math.Max(0, s.MemoryAvailableMB - _o.MinFreeMemoryMB) * MB / 2;
            long budget = Math.Max(perSlot, Math.Min((long)_o.MemoryBudgetMB * MB, freeForUs));
            int memCap = (int)Math.Clamp(budget / perSlot, 1, max);

            int target = limit;
            if (s.MemoryAvailableMB > 0 && s.MemoryAvailableMB < _o.MinFreeMemoryMB) target = Math.Max(1, limit / 2);
            else if (s.CpuPercent > EffectiveCpuCeiling) target = Math.Max(1, (int)(limit * 0.75));
            else if (limit < max && s.CpuPercent < EffectiveCpuCeiling - 10 && _rate >= lastRate * 0.9) target = limit + 1;
            target = Math.Clamp(Math.Min(target, memCap), 1, max);

            if (target != limit)
            {
                _limiter.Limit = target;
                Log(LogLevel.Debug, $"Adaptive threads {limit} → {target} (CPU {s.CpuPercent:0}%, free RAM {s.MemoryAvailableMB:N0} MB)");
            }
            lastRate = _rate;
        }
    }

    // ------------------------------------------------------------------ telemetry

    private void SampleRate()
    {
        lock (_rateLock)
        {
            long ms = _sw.ElapsedMilliseconds;
            long bytes = Interlocked.Read(ref _c.BytesCopied), proc = Interlocked.Read(ref _c.BytesProcessed);
            double dt = (ms - _lastMs) / 1000.0;
            if (_state != JobState.Running) { _rate = _procRate = 0; }
            else if (dt > 0.05)
            {
                double inst = Math.Max(0, (bytes - _lastBytes) / dt), instP = Math.Max(0, (proc - _lastProc) / dt);
                _rate = _rate == 0 ? inst : _rate * 0.65 + inst * 0.35;
                _procRate = _procRate == 0 ? instP : _procRate * 0.8 + instP * 0.2;
            }
            _lastBytes = bytes; _lastProc = proc; _lastMs = ms;
            if (++_tick % 2 == 0 && _state is JobState.Running or JobState.Paused)
            {
                _history.Enqueue(_rate);
                while (_history.Count > 120) _history.Dequeue();
            }
        }
    }

    private double AvgRate()
    {
        var s = _sw.Elapsed.TotalSeconds;
        return s > 0 ? Interlocked.Read(ref _c.BytesCopied) / s : 0;
    }

    public JobSnapshot GetSnapshot()
    {
        var st = new JobStatsSnapshot(_c.FilesFound, _c.BytesFound, _c.DirsFound, _c.FilesCopied, _c.FilesSkipped, _c.FilesFailed,
            _c.FilesVerified, _c.FilesDeleted, _c.DirsCreated, _c.BytesCopied, _c.BytesProcessed, _c.Retries, _c.EnumerationDone == 1,
            _c.LeftOut, _c.Filtered, _c.CloudFiles, _c.BytesDeleted);
        bool done = _state is JobState.Completed or JobState.CompletedWithErrors;
        // While the scan is still finding files, the denominator is incomplete, so the ratio can race
        // to ~100% before the job is actually done. Cap it below full until enumeration finishes, so the
        // bar never claims to be finished while it's still discovering (and copying) more work.
        double ceiling = done ? 100 : st.EnumerationDone ? 99.9 : 90;
        double pct = done ? 100
            : st.BytesFound > 0 ? Math.Min(ceiling, 100.0 * st.BytesProcessed / st.BytesFound)
            : st.FilesFound > 0 ? Math.Min(ceiling, 100.0 * (st.FilesCopied + st.FilesSkipped + st.FilesFailed) / st.FilesFound) : 0;
        double rate, procRate; double[] hist;
        lock (_rateLock) { rate = _rate; procRate = _procRate; hist = _history.ToArray(); }
        double? eta = st.EnumerationDone && procRate > 1 && _state == JobState.Running
            ? Math.Max(0, (st.BytesFound - st.BytesProcessed) / procRate) : null;
        var workers = new List<WorkerInfo>();
        for (int i = 0; i < _slots.Length; i++)
        {
            var s = _slots[i];
            var f = s.File;
            if (f != null) workers.Add(new WorkerInfo(i, f, s.Size, Math.Min(s.Done, s.Size), s.Phase));
        }
        return new JobSnapshot(Id, Definition.Name, _state, _message, Definition.Source, Definition.Destination, Definition.Preset,
            st, Math.Round(pct, 2), rate, AvgRate(), eta, _sw.Elapsed.TotalSeconds, _maxThreads, _limiter.Limit,
            _throttle.RateMBps, _o.DryRun, workers, hist, Interlocked.Read(ref _errorCount), IsRetry, StartedUtc, FinishedUtc);
    }

    public IReadOnlyList<LogEntry> GetLog(int max = 500, LogLevel min = LogLevel.Info)
    {
        lock (_log) return _log.Where(e => e.Level >= min).TakeLast(max).ToList();
    }

    public IReadOnlyList<FileError> GetErrors()
    {
        lock (_errors) return _errors.ToList();
    }

    private void RecordError(string rel, ErrorKind kind, string message, int attempts)
    {
        message = Places.Show(message);
        Interlocked.Increment(ref _errorCount);
        lock (_errors) if (_errors.Count < MaxErrors) _errors.Add(new FileError(DateTime.UtcNow, rel, kind, message, attempts));
        Log(LogLevel.Error, $"{kind}: {message}", rel);
    }

    public void Log(LogLevel level, string message, string? path = null)
    {
        var e = new LogEntry(DateTime.UtcNow, level, Places.Show(message), path == null ? null : Places.Show(path));
        lock (_log)
        {
            _log.Enqueue(e);
            while (_log.Count > MaxLog) _log.Dequeue();
        }
        _logFile?.Writer.TryWrite(e);
    }

    private async Task LogWriteLoop()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.LogFile!)!);
        await using var w = new StreamWriter(_paths.LogFile!, append: true);
        var r = _logFile!.Reader;
        while (await r.WaitToReadAsync())
        {
            while (r.TryRead(out var e))
                await w.WriteLineAsync($"{e.TimeUtc:O}\t{e.Level}\t{e.Message}{(e.Path != null ? "\t" + e.Path : "")}");
            await w.FlushAsync();
        }
    }

    private void SetState(JobState s, string? message)
    {
        _state = s;
        _message = message;
        try { StateChanged?.Invoke(this); } catch { }
    }
}

public static class Format
{
    private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB", "PB" };
    public static string Bytes(long b) => Bytes((double)b);
    public static string Bytes(double b)
    {
        int u = 0;
        while (Math.Abs(b) >= 1024 && u < Units.Length - 1) { b /= 1024; u++; }
        return u == 0 ? $"{b:0} {Units[u]}" : $"{b:0.##} {Units[u]}";
    }
}
