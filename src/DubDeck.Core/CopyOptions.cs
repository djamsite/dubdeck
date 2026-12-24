using System.Text.Json.Serialization;

namespace DubDeck.Core;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum OverwriteMode
{
    /// <summary>Copy when size or last-write time differ (default, like robocopy).</summary>
    IfDifferent,
    /// <summary>Copy only when the source is newer than the destination.</summary>
    IfNewer,
    /// <summary>Always overwrite the destination.</summary>
    Always,
    /// <summary>Never overwrite an existing destination file.</summary>
    Never,
    /// <summary>Compare content hashes when sizes match (slow, exact).</summary>
    Checksum,
    /// <summary>Never touch an existing file: a different file with the same name arrives as "name (2)".</summary>
    KeepBoth,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum VerifyMode
{
    None,
    /// <summary>Check destination size and timestamp after copy.</summary>
    Quick,
    /// <summary>Re-read the destination (bypassing the OS cache where possible) and compare hashes.</summary>
    Full,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum HashAlgorithmKind { XxHash128, Sha256 }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CacheMode
{
    /// <summary>Buffered for small files, write-through (no cache pollution) for large files.</summary>
    Auto,
    /// <summary>Always use the OS file cache.</summary>
    Buffered,
    /// <summary>Always write-through; slower for small files, steady for huge ones.</summary>
    WriteThrough,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PriorityMode { Normal, Low, Background }

/// <summary>
/// Every knob of a copy job. Defaults equal the "Balanced" preset.
/// All values are validated/clamped by <see cref="Normalize"/> before a job runs.
/// </summary>
public sealed record CopyOptions
{
    // ---- Performance ----
    public int Threads { get; init; } = Math.Clamp(Environment.ProcessorCount, 4, 16);
    public int DirectoryThreads { get; init; } = 4;
    public int ChunkSizeKB { get; init; } = 1024;
    public int PipelineDepth { get; init; } = 4;
    public int LargeFileThresholdMB { get; init; } = 256;
    public CacheMode Cache { get; init; } = CacheMode.Auto;
    public double BandwidthLimitMBps { get; init; } = 0;
    public PriorityMode Priority { get; init; } = PriorityMode.Normal;

    // ---- Resource awareness ----
    public bool AdaptiveConcurrency { get; init; } = true;
    public int CpuCeilingPercent { get; init; } = 85;
    public int MinFreeMemoryMB { get; init; } = 1024;
    public int MemoryBudgetMB { get; init; } = 512;

    // ---- Comparison / verification ----
    public OverwriteMode Overwrite { get; init; } = OverwriteMode.IfDifferent;
    public int TimestampToleranceSeconds { get; init; } = 2;
    public VerifyMode Verify { get; init; } = VerifyMode.None;
    public HashAlgorithmKind Hash { get; init; } = HashAlgorithmKind.XxHash128;

    // ---- Reliability ----
    public int Retries { get; init; } = 5;
    public int RetryDelayMs { get; init; } = 500;
    public bool AtomicWrite { get; init; } = true;
    public bool ResumePartial { get; init; } = true;
    public bool DetectSourceChanges { get; init; } = true;
    public bool OverwriteReadOnly { get; init; } = true;
    /// <summary>Read files that other programs hold open from a shadow copy. Works only as administrator, and for disks in this PC.</summary>
    public bool CopyOpenFiles { get; init; } = true;

    // ---- Metadata ----
    public bool CopyTimestamps { get; init; } = true;
    public bool CopyAttributes { get; init; } = true;
    public bool CopyAcls { get; init; } = false;
    /// <summary>With CopyAcls: also owner, group and audit rules. Needs administrator rights.</summary>
    public bool CopyOwner { get; init; } = false;
    public bool CopyEmptyDirectories { get; init; } = true;
    public bool CopyDirectoryTimestamps { get; init; } = true;

    // ---- Behaviour ----
    public bool Mirror { get; init; } = false;
    public bool MoveFiles { get; init; } = false;
    public bool DryRun { get; init; } = false;
    /// <summary>Copy nothing: read both sides and report every file that is missing or different.</summary>
    public bool CheckOnly { get; init; } = false;
    /// <summary>Leave a list of checksums in the destination folder, in the format sha256sum and xxhsum read.</summary>
    public bool ChecksumFile { get; init; } = false;
    public bool FollowJunctions { get; init; } = false;

    // ---- Filters ----
    public List<string> Include { get; init; } = new();
    public List<string> Exclude { get; init; } = new();
    public List<string> ExcludeDirectories { get; init; } = new() { "System Volume Information", "$RECYCLE.BIN" };
    public long? MinSizeBytes { get; init; }
    public long? MaxSizeBytes { get; init; }
    public DateTime? ModifiedAfterUtc { get; init; }
    public DateTime? ModifiedBeforeUtc { get; init; }
    /// <summary>Counted back from the start of each run, so a scheduled job does not drift away from "the last 30 days".</summary>
    public int? ModifiedWithinDays { get; init; }
    public int? ModifiedOverDays { get; init; }
    public bool ExcludeHidden { get; init; } = false;
    public bool ExcludeSystem { get; init; } = false;

    public const int ResumeMinMB = 32;

    public CopyOptions Normalize() => this with
    {
        Threads = Math.Clamp(Threads, 1, 128),
        DirectoryThreads = Math.Clamp(DirectoryThreads, 1, 32),
        ChunkSizeKB = RoundChunk(Math.Clamp(ChunkSizeKB, 64, 64 * 1024)),
        PipelineDepth = Math.Clamp(PipelineDepth, 2, 16),
        LargeFileThresholdMB = Math.Clamp(LargeFileThresholdMB, 1, 1024 * 1024),
        BandwidthLimitMBps = Math.Max(0, BandwidthLimitMBps),
        CpuCeilingPercent = Math.Clamp(CpuCeilingPercent, 10, 100),
        MinFreeMemoryMB = Math.Clamp(MinFreeMemoryMB, 0, 1024 * 1024),
        MemoryBudgetMB = Math.Clamp(MemoryBudgetMB, 16, 64 * 1024),
        TimestampToleranceSeconds = Math.Clamp(TimestampToleranceSeconds, 0, 3600),
        Retries = Math.Clamp(Retries, 0, 100),
        RetryDelayMs = Math.Clamp(RetryDelayMs, 0, 600_000),
        Include = Include ?? new(),
        Exclude = Exclude ?? new(),
        ExcludeDirectories = ExcludeDirectories ?? new(),
        // Move implies we must never leave partially verified data behind.
        AtomicWrite = AtomicWrite || MoveFiles,
        Mirror = Mirror && !CheckOnly,
        MoveFiles = MoveFiles && !CheckOnly,
        DryRun = DryRun && !CheckOnly,
        ChecksumFile = ChecksumFile && !CheckOnly && !DryRun,
        ModifiedWithinDays = ModifiedWithinDays is { } md ? Math.Clamp(md, 1, 36_500) : null,
        ModifiedOverDays = ModifiedOverDays is { } od ? Math.Clamp(od, 1, 36_500) : null,
    };

    // Unbuffered verify needs sector-aligned sizes: keep chunks a multiple of 64 KB.
    private static int RoundChunk(int kb) => Math.Max(64, kb / 64 * 64);
}

public sealed record Preset(string Id, string Name, string Description, string Icon, CopyOptions Options);

public static class Presets
{
    private static readonly int Cores = Environment.ProcessorCount;

    /// <summary>Preset the UI and CLI select when the user picks nothing.</summary>
    public const string DefaultId = "nas";

    /// <summary>Synology / NAS housekeeping folders that are never user data.</summary>
    public static readonly string[] NasJunkDirs =
        { "@eaDir", "#recycle", "#snapshot", "@tmp", ".SynologyWorkingDirectory", "@sharesnap" };

    public static readonly IReadOnlyList<Preset> All = new List<Preset>
    {
        // Mirrors the rclone settings that moved a large, slow NAS cleanly:
        // 4 files at a time, 4 scanners, skip unchanged by size+time, size check after copy,
        // NAS metadata folders skipped, very patient retries for a slow/flaky NAS.
        new("nas", "NAS", "For copying to or from a NAS. 4 files at a time, skips unchanged files, ignores NAS junk folders, retries patiently. Nothing is deleted.", "drive",
            new CopyOptions
            {
                Threads = 4, DirectoryThreads = 4, AdaptiveConcurrency = false,
                Overwrite = OverwriteMode.IfDifferent, Verify = VerifyMode.Quick,
                Retries = 20, RetryDelayMs = 2000,
                ExcludeDirectories = new[] { "System Volume Information", "$RECYCLE.BIN" }.Concat(NasJunkDirs).ToList(),
            }),
        new("balanced", "Balanced", "Smart defaults. Adapts threads to CPU and memory, copies only what changed.", "gauge",
            new CopyOptions()),
        new("fast", "Fast", "Maximum throughput. More threads, bigger buffers, no read-back verification.", "zap",
            new CopyOptions { Threads = Math.Clamp(Cores * 2, 8, 32), ChunkSizeKB = 4096, PipelineDepth = 6, CpuCeilingPercent = 95, MemoryBudgetMB = 1024, Retries = 3 }),
        new("verified", "Verified", "Every file is hashed on read and re-read from disk to prove the copy is identical.", "shield-check",
            new CopyOptions { Verify = VerifyMode.Full, Hash = HashAlgorithmKind.XxHash128, Retries = 8 }),
        new("gentle", "Gentle", "Runs in the background with few threads and a bandwidth cap so the device stays responsive.", "feather",
            new CopyOptions { Threads = 2, DirectoryThreads = 1, ChunkSizeKB = 256, PipelineDepth = 2, CpuCeilingPercent = 40, MemoryBudgetMB = 128, Priority = PriorityMode.Background, BandwidthLimitMBps = 20 }),
        new("mirror", "Mirror", "Make the destination an exact copy: copies changes and removes files that no longer exist in the source.", "refresh",
            new CopyOptions { Mirror = true, Verify = VerifyMode.Quick }),
        new("move", "Move", "Copy, verify, then delete the source. Source is only removed after the copy is proven.", "move",
            new CopyOptions { MoveFiles = true, Verify = VerifyMode.Full }),
        new("backup", "Backup", "Full fidelity: timestamps, attributes and NTFS permissions, verified, newer-only.", "archive",
            new CopyOptions { CopyAcls = true, Verify = VerifyMode.Full, Overwrite = OverwriteMode.IfNewer, Retries = 10 }),
    };

    public static Preset? Find(string? id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
}
