using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DubDeck.Core;

// Exit codes (robocopy-style bit mask): 0 nothing to do, 1 files copied, 2 extras removed (mirror),
// 8 some files failed, 16 fatal error / bad arguments, 32 stopped by user.
ThreadPool.SetMinThreads(64, 64);
Console.OutputEncoding = Encoding.UTF8;

if (args.Length == 0 || args.Contains("-h") || args.Contains("--help") || args.Contains("/?"))
{
    PrintHelp();
    return args.Length == 0 ? 16 : 0;
}
if (args[0] is "presets")
{
    foreach (var p in Presets.All) Console.WriteLine($"  {p.Id,-10} {p.Description}{(p.Id == Presets.DefaultId ? "  (default)" : "")}");
    return 0;
}

CliArgs a;
try { a = CliArgs.Parse(args); }
catch (Exception ex)
{
    Console.Error.WriteLine("dubdeck-cli: " + ex.Message);
    Console.Error.WriteLine("Run 'dubdeck-cli --help' for usage.");
    return 16;
}

if (a.Options.Priority != PriorityMode.Normal)
{
    try { Process.GetCurrentProcess().PriorityClass = a.Options.Priority == PriorityMode.Background ? ProcessPriorityClass.Idle : ProcessPriorityClass.BelowNormal; }
    catch { }
}

var stateDir = Path.Combine(Environment.GetEnvironmentVariable("DUBDECK_DATADIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DubDeck"), "cli");
var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(a.Source) + "|" + Path.GetFullPath(a.Destination))))[..16];
var journal = a.NoJournal ? null : a.Journal ?? Path.Combine(stateDir, key + ".journal");

// A report that ends in .xlsx is made from the plain table when the run is over.
bool book = a.Report?.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) == true;
var table = book ? Path.Combine(Path.GetTempPath(), $"dubdeck-{Guid.NewGuid():N}.csv") : a.Report;

var job = new CopyJob(new JobDefinition
{
    Name = "cli", Source = a.Source, Destination = a.Destination, Preset = a.PresetId, Options = a.Options,
}, new JobPaths(journal, a.LogFile, table));

int ctrlC = 0;
Console.CancelKeyPress += (_, e) =>
{
    if (Interlocked.Increment(ref ctrlC) == 1)
    {
        e.Cancel = true;
        Console.Error.WriteLine("\nStopping… (journal kept, run the same command to resume; Ctrl+C again to abort)");
        job.Stop();
    }
};

var run = job.RunAsync();
bool interactive = !Console.IsOutputRedirected && !a.Quiet && !a.Json;
bool keys = interactive && !Console.IsInputRedirected;
if (interactive) Console.WriteLine($"DubDeck  {a.Source} → {a.Destination}   [P] pause/resume  [+/-] threads  [Q] stop");

int lastLen = 0;
var lastPrint = Stopwatch.StartNew();
while (!run.IsCompleted)
{
    await Task.WhenAny(run, Task.Delay(250));
    if (keys)
    {
        while (Console.KeyAvailable)
        {
            var k = Console.ReadKey(intercept: true).Key;
            var s = job.GetSnapshot();
            if (k == ConsoleKey.P) { if (job.State == JobState.Paused) job.Resume(); else job.Pause(); }
            else if (k == ConsoleKey.Q) job.Stop();
            else if (k is ConsoleKey.OemPlus or ConsoleKey.Add) job.SetThreads(s.Threads + 1);
            else if (k is ConsoleKey.OemMinus or ConsoleKey.Subtract) job.SetThreads(s.Threads - 1);
        }
    }
    if (interactive && lastPrint.ElapsedMilliseconds >= 500)
    {
        lastPrint.Restart();
        var line = ProgressLine(job.GetSnapshot(), Math.Max(40, SafeWidth() - 1));
        Console.Write("\r" + line + new string(' ', Math.Max(0, lastLen - line.Length)));
        lastLen = line.Length;
    }
}
await run;
if (interactive) Console.WriteLine();

var snap = job.GetSnapshot();
if (book && File.Exists(table))
    try { ReportBook.Write(table!, a.Report!, snap); File.Delete(table!); }
    catch (Exception ex) { Console.Error.WriteLine($"No Excel report: {ex.Message} The plain table is {table}"); }
var errors = job.GetErrors();
if (a.Json)
{
    Console.WriteLine(JsonSerializer.Serialize(new { snapshot = snap with { Workers = Array.Empty<WorkerInfo>(), RateHistory = Array.Empty<double>() }, errors },
        new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
}
else if (!a.Quiet)
{
    var st = snap.Stats;
    Console.WriteLine();
    Console.WriteLine($"  Result     {snap.State}  {snap.Message}");
    Console.WriteLine($"  Files      {st.FilesCopied:N0} copied · {st.FilesSkipped:N0} skipped · {st.FilesFailed:N0} failed · {st.FilesVerified:N0} verified · {st.FilesDeleted:N0} removed");
    Console.WriteLine($"  Data       {Format.Bytes(st.BytesCopied)} in {TimeSpan.FromSeconds(snap.ElapsedSeconds):hh\\:mm\\:ss}  avg {Format.Bytes(snap.AvgRateBps)}/s  retries {st.Retries:N0}");
    foreach (var e in errors.Take(20)) Console.WriteLine($"  ! {e.Kind,-13} {e.Path}  {e.Message}");
    if (errors.Count > 20) Console.WriteLine($"  … {errors.Count - 20:N0} more (use --log or --json)");
}

int code = 0;
if (snap.State == JobState.Failed) code |= 16;
if (snap.State == JobState.Stopped) code |= 32;
if (snap.Stats.FilesCopied > 0) code |= 1;
if (snap.Stats.FilesDeleted > 0) code |= 2;
if (snap.Stats.FilesFailed > 0 || snap.State == JobState.CompletedWithErrors) code |= 8;
return code;

static int SafeWidth() { try { return Console.WindowWidth; } catch { return 120; } }

static string ProgressLine(JobSnapshot s, int width)
{
    var st = s.Stats;
    string eta = s.EtaSeconds is { } e ? TimeSpan.FromSeconds(Math.Min(e, 359999)).ToString(@"hh\:mm\:ss") : st.EnumerationDone ? "--:--:--" : "scanning";
    string state = s.State == JobState.Paused ? " PAUSED" : "";
    string tail = $" {s.Percent,5:0.0}%  {Format.Bytes(st.BytesProcessed)}/{Format.Bytes(st.BytesFound)}  {Format.Bytes(s.RateBps)}/s  ETA {eta}  " +
                  $"files {st.FilesCopied + st.FilesSkipped:N0}/{st.FilesFound:N0}  thr {s.ActiveLimit}/{s.Threads}" +
                  (st.FilesFailed > 0 ? $"  fail {st.FilesFailed}" : "") + state;
    int barW = Math.Clamp(width - tail.Length - 2, 10, 40);
    int filled = (int)(barW * s.Percent / 100);
    var line = "[" + new string('█', filled) + new string('░', barW - filled) + "]" + tail;
    return line.Length > width ? line[..width] : line;
}

static void PrintHelp()
{
    Console.WriteLine("""
    DubDeck: fast, verified, resumable file copy.

    Usage:  dubdeck-cli <source> <destination> [options]
            dubdeck-cli presets

    Presets:  -p, --preset <nas|balanced|fast|verified|gentle|mirror|move|backup>   (default nas)

    Performance
      -t, --threads <n>          parallel file workers
          --dir-threads <n>      parallel folder scanners
          --chunk <KB>           I/O block size (64..65536)
          --depth <n>            read-ahead buffers per large file
          --bw <MB/s>            bandwidth limit (0 = none)
          --cache <auto|buffered|writethrough>
          --no-adaptive          fixed thread count (ignore CPU/RAM load)
          --cpu-max <percent>    adaptive CPU ceiling
          --priority <normal|low|background>
    Compare & verify
          --overwrite <ifdifferent|ifnewer|always|never|checksum|keepboth>
          --verify <none|quick|full>
          --hash <xxhash|sha256>
    Behaviour
          --mirror               remove destination files that are not in the source
          --move                 delete each source file after its copy has arrived
          --check                copy nothing; read both sides and report what is missing or different
          --checksums            leave a checksum list in the destination
          --dry-run              show what would happen, write nothing
          --acls                 copy NTFS permissions
          --no-timestamps  --no-attributes  --no-empty-dirs
          --retries <n>  --retry-delay <ms>
          --no-atomic            write in place (no .dubpart temp + rename)
    Filters (repeatable)
          --include <glob>  --exclude <glob>  --exclude-dir <glob>
          --min-size <bytes>  --max-size <bytes>  --newer-than <date>  --older-than <date>
          --skip-hidden  --skip-system
    Output
          --log <file>   --report <file.xlsx or .csv>   --journal <file>   --no-journal   --json   -q, --quiet

    Keys while running:  P pause/resume · + / - threads · Q stop (resumable)
    Exit code bits: 1 copied · 2 removed · 8 failures · 16 fatal · 32 stopped
    """);
}

sealed class CliArgs
{
    public string Source = "", Destination = "";
    public string? PresetId = Presets.DefaultId, Journal, LogFile, Report;
    public bool Json, Quiet, NoJournal;
    public CopyOptions Options = new();

    public static CliArgs Parse(string[] args)
    {
        var a = new CliArgs();
        var positional = new List<string>();
        // Preset first so explicit flags override it regardless of order.
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] is "-p" or "--preset") a.PresetId = args[i + 1];
        var preset = Presets.Find(a.PresetId) ?? throw new ArgumentException($"Unknown preset '{a.PresetId}'");
        var o = preset.Options;
        var inc = new List<string>(); var exc = new List<string>(); var excDir = new List<string>(o.ExcludeDirectories);

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{arg} needs a value");
            int Int() => int.TryParse(Next(), out var v) ? v : throw new ArgumentException($"{arg} needs a number");
            switch (arg)
            {
                case "-p" or "--preset": Next(); break;
                case "-t" or "--threads": o = o with { Threads = Int() }; break;
                case "--dir-threads": o = o with { DirectoryThreads = Int() }; break;
                case "--chunk": o = o with { ChunkSizeKB = Int() }; break;
                case "--depth": o = o with { PipelineDepth = Int() }; break;
                case "--bw": o = o with { BandwidthLimitMBps = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture) }; break;
                case "--cache": o = o with { Cache = Enum.Parse<CacheMode>(Next(), true) }; break;
                case "--no-adaptive": o = o with { AdaptiveConcurrency = false }; break;
                case "--cpu-max": o = o with { CpuCeilingPercent = Int() }; break;
                case "--priority": o = o with { Priority = Enum.Parse<PriorityMode>(Next(), true) }; break;
                case "--overwrite": o = o with { Overwrite = Enum.Parse<OverwriteMode>(Next(), true) }; break;
                case "--verify": o = o with { Verify = Enum.Parse<VerifyMode>(Next(), true) }; break;
                case "--hash": o = o with { Hash = Next().ToLowerInvariant() is "sha256" or "sha-256" ? HashAlgorithmKind.Sha256 : HashAlgorithmKind.XxHash128 }; break;
                case "--mirror": o = o with { Mirror = true }; break;
                case "--move": o = o with { MoveFiles = true }; break;
                case "--dry-run" or "-n": o = o with { DryRun = true }; break;
                case "--check": o = o with { CheckOnly = true }; break;
                case "--checksums": o = o with { ChecksumFile = true }; break;
                case "--report": a.Report = Next(); break;
                case "--acls": o = o with { CopyAcls = true }; break;
                case "--owner": o = o with { CopyAcls = true, CopyOwner = true }; break;
                case "--no-timestamps": o = o with { CopyTimestamps = false, CopyDirectoryTimestamps = false }; break;
                case "--no-attributes": o = o with { CopyAttributes = false }; break;
                case "--no-empty-dirs": o = o with { CopyEmptyDirectories = false }; break;
                case "--no-atomic": o = o with { AtomicWrite = false }; break;
                case "--retries": o = o with { Retries = Int() }; break;
                case "--retry-delay": o = o with { RetryDelayMs = Int() }; break;
                case "--include": inc.Add(Next()); break;
                case "--exclude": exc.Add(Next()); break;
                case "--exclude-dir": excDir.Add(Next()); break;
                case "--min-size": o = o with { MinSizeBytes = long.Parse(Next()) }; break;
                case "--max-size": o = o with { MaxSizeBytes = long.Parse(Next()) }; break;
                case "--newer-than": o = o with { ModifiedAfterUtc = DateTime.Parse(Next()).ToUniversalTime() }; break;
                case "--older-than": o = o with { ModifiedBeforeUtc = DateTime.Parse(Next()).ToUniversalTime() }; break;
                case "--skip-hidden": o = o with { ExcludeHidden = true }; break;
                case "--skip-system": o = o with { ExcludeSystem = true }; break;
                case "--log": a.LogFile = Next(); break;
                case "--journal": a.Journal = Next(); break;
                case "--no-journal": a.NoJournal = true; break;
                case "--json": a.Json = true; break;
                case "-q" or "--quiet": a.Quiet = true; break;
                default:
                    if (arg.StartsWith('-') && arg.Length > 1 && !Path.IsPathRooted(arg)) throw new ArgumentException($"Unknown option {arg}");
                    positional.Add(arg);
                    break;
            }
        }
        if (positional.Count != 2) throw new ArgumentException("Need exactly <source> and <destination>.");
        a.Source = positional[0];
        a.Destination = positional[1];
        a.Options = o with { Include = inc, Exclude = exc, ExcludeDirectories = excDir };
        return a;
    }
}
