using System.Text.Json.Serialization;

namespace DubDeck.Core;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum JobState { Idle, Queued, Running, Paused, Stopping, Stopped, Completed, CompletedWithErrors, Failed, Interrupted }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum LogLevel { Debug, Info, Warn, Error }

public sealed record LogEntry(DateTime TimeUtc, LogLevel Level, string Message, string? Path = null);

public sealed record FileError(DateTime TimeUtc, string Path, ErrorKind Kind, string Message, int Attempts);

/// <summary>Live counters. All mutation via Interlocked; snapshot is lock-free.</summary>
public sealed class JobCounters
{
    public long FilesFound, BytesFound, DirsFound;
    public long FilesCopied, FilesSkipped, FilesFailed, FilesVerified, FilesDeleted, DirsCreated, BytesDeleted;
    public long BytesCopied;      // payload bytes written this run
    public long BytesProcessed;   // copied + skipped + failed (drives % progress)
    public long Retries;
    public long LeftOut;          // links and unfinished .dubpart files that were not copied
    public long Filtered;         // files the filter rules left out
    public long CloudFiles;       // online-only files that Windows has to download first
    public int EnumerationDone;   // 0/1
}

public sealed record WorkerInfo(int Id, string File, long Size, long Done, string Phase);

public sealed record JobStatsSnapshot(
    long FilesFound, long BytesFound, long DirsFound,
    long FilesCopied, long FilesSkipped, long FilesFailed, long FilesVerified, long FilesDeleted, long DirsCreated,
    long BytesCopied, long BytesProcessed, long Retries, bool EnumerationDone,
    long LeftOut = 0, long Filtered = 0, long CloudFiles = 0, long BytesDeleted = 0);

public sealed record JobSnapshot(
    string Id,
    string Name,
    JobState State,
    string? Message,
    string Source,
    string Destination,
    string? Preset,
    JobStatsSnapshot Stats,
    double Percent,
    double RateBps,
    double AvgRateBps,
    double? EtaSeconds,
    double ElapsedSeconds,
    int Threads,
    int ActiveLimit,
    double BandwidthLimitMBps,
    bool DryRun,
    IReadOnlyList<WorkerInfo> Workers,
    IReadOnlyList<double> RateHistory,
    long ErrorCount,
    bool IsRetry,
    DateTime? StartedUtc,
    DateTime? FinishedUtc);
