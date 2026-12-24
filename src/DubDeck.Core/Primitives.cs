using System.Buffers;
using System.IO.Hashing;
using System.Security.Cryptography;

namespace DubDeck.Core;

/// <summary>Cheap async gate: open = run, closed = every waiter parks until Resume.</summary>
public sealed class PauseGate
{
    private TaskCompletionSource? _tcs;
    private readonly object _lock = new();

    public bool IsPaused { get { lock (_lock) return _tcs != null; } }

    public void Pause()
    {
        lock (_lock) _tcs ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Resume()
    {
        TaskCompletionSource? t;
        lock (_lock) { t = _tcs; _tcs = null; }
        t?.TrySetResult();
    }

    public Task WaitAsync(CancellationToken ct)
    {
        TaskCompletionSource? t;
        lock (_lock) t = _tcs;
        return t == null ? Task.CompletedTask : t.Task.WaitAsync(ct);
    }
}

/// <summary>Token-bucket bandwidth limiter. Rate can change while a job runs. 0 = unlimited.</summary>
public sealed class Throttle
{
    private readonly object _lock = new();
    private double _bytesPerSec;
    private double _tokens;
    private long _lastTicks = Environment.TickCount64;

    public Throttle(double mbPerSec) => SetRate(mbPerSec);

    public double RateMBps => _bytesPerSec / (1024 * 1024);

    public void SetRate(double mbPerSec)
    {
        lock (_lock)
        {
            _bytesPerSec = Math.Max(0, mbPerSec) * 1024 * 1024;
            _tokens = Math.Min(_tokens, _bytesPerSec);
        }
    }

    public ValueTask WaitAsync(int bytes, CancellationToken ct)
    {
        double delayMs;
        lock (_lock)
        {
            if (_bytesPerSec <= 0) return ValueTask.CompletedTask;
            long now = Environment.TickCount64;
            _tokens = Math.Min(_bytesPerSec, _tokens + (now - _lastTicks) / 1000.0 * _bytesPerSec);
            _lastTicks = now;
            _tokens -= bytes; // go into debt; caller sleeps it off
            if (_tokens >= 0) return ValueTask.CompletedTask;
            delayMs = -_tokens / _bytesPerSec * 1000.0;
        }
        return new ValueTask(Task.Delay(TimeSpan.FromMilliseconds(Math.Min(delayMs, 10_000)), ct));
    }
}

/// <summary>Semaphore whose permit count can grow or shrink at run time (adaptive concurrency).</summary>
public sealed class DynamicLimiter
{
    private readonly object _lock = new();
    private readonly LinkedList<TaskCompletionSource> _waiters = new();
    private int _limit;
    private int _active;

    public DynamicLimiter(int limit) => _limit = Math.Max(1, limit);

    public int Limit
    {
        get { lock (_lock) return _limit; }
        set
        {
            lock (_lock)
            {
                _limit = Math.Max(1, value);
                WakeLocked();
            }
        }
    }

    public int Active { get { lock (_lock) return _active; } }

    public Task AcquireAsync(CancellationToken ct)
    {
        TaskCompletionSource tcs;
        lock (_lock)
        {
            if (_active < _limit && _waiters.Count == 0) { _active++; return Task.CompletedTask; }
            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var node = _waiters.AddLast(tcs);
            if (ct.CanBeCanceled)
            {
                var reg = ct.Register(() =>
                {
                    lock (_lock)
                    {
                        if (node.List != null) _waiters.Remove(node);
                    }
                    tcs.TrySetCanceled(ct);
                });
                // Millions of files would otherwise leave millions of these behind.
                _ = tcs.Task.ContinueWith(_ => reg.Unregister(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }
        }
        return tcs.Task;
    }

    public void Release()
    {
        lock (_lock)
        {
            _active--;
            WakeLocked();
        }
    }

    private void WakeLocked()
    {
        while (_active < _limit && _waiters.First is { } first)
        {
            _waiters.RemoveFirst();
            if (first.Value.TrySetResult()) _active++;
        }
    }
}

/// <summary>Streaming hash used for verification and checksum comparison.</summary>
public interface IFileHasher : IDisposable
{
    void Append(ReadOnlySpan<byte> data);
    byte[] Finish();
}

public static class Hashers
{
    public static IFileHasher Create(HashAlgorithmKind kind) => kind switch
    {
        HashAlgorithmKind.Sha256 => new Sha(),
        _ => new Xx(),
    };

    private sealed class Xx : IFileHasher
    {
        private readonly XxHash128 _h = new();
        public void Append(ReadOnlySpan<byte> data) => _h.Append(data);
        public byte[] Finish() { var r = _h.GetCurrentHash(); _h.Reset(); return r; }
        public void Dispose() { }
    }

    private sealed class Sha : IFileHasher
    {
        private readonly IncrementalHash _h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public void Append(ReadOnlySpan<byte> data) => _h.AppendData(data);
        public byte[] Finish() => _h.GetHashAndReset();
        public void Dispose() => _h.Dispose();
    }

    /// <summary>Hash a whole file with a pooled buffer (used for Checksum compare).</summary>
    public static async Task<byte[]> HashFileAsync(string path, HashAlgorithmKind kind, PauseGate? gate, CancellationToken ct, Func<int, ValueTask>? onRead = null)
    {
        using var h = Create(kind);
        var buf = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try
        {
            await using var fs = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.ReadWrite | FileShare.Delete,
                BufferSize = 0, Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            });
            int n;
            while ((n = await fs.ReadAsync(buf.AsMemory(0, 1024 * 1024), ct)) > 0)
            {
                if (gate != null) await gate.WaitAsync(ct);
                h.Append(buf.AsSpan(0, n));
                if (onRead != null) await onRead(n);
            }
            return h.Finish();
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }
}

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))]
public enum ErrorKind { Transient, Permanent, SourceMissing, DiskFull, Verify, Cancelled }

public sealed class VerifyFailedException(string message) : IOException(message);
public sealed class SourceChangedException(string message) : IOException(message);

public static class ErrorClassifier
{
    // Win32 error codes surfaced through HResult (0x8007xxxx)
    private const int ErrorSharingViolation = 32, ErrorLockViolation = 33, ErrorHandleDiskFull = 39,
        ErrorBadNetPath = 53, ErrorNetworkBusy = 54, ErrorUnexpNetErr = 59, ErrorNetNameDeleted = 64,
        ErrorNetworkAccessDenied = 65, ErrorDiskFull = 112, ErrorSemTimeout = 121, ErrorNoSystemResources = 1450,
        ErrorWorkingSetQuota = 1453, ErrorConnectionAborted = 1236, ErrorIoDevice = 1117, ErrorNotReady = 21,
        ErrorFileNotFound = 2, ErrorPathNotFound = 3;

    public static bool IsInUse(Exception ex) => ex is IOException && (ex.HResult & 0xFFFF) is ErrorSharingViolation or ErrorLockViolation;

    public static ErrorKind Classify(Exception ex)
    {
        switch (ex)
        {
            case OperationCanceledException: return ErrorKind.Cancelled;
            case VerifyFailedException: return ErrorKind.Verify;
            case SourceChangedException: return ErrorKind.Transient;
            case FileNotFoundException or DirectoryNotFoundException: return ErrorKind.SourceMissing;
            case UnauthorizedAccessException: return ErrorKind.Permanent;
            case PathTooLongException: return ErrorKind.Permanent;
        }
        if (ex is IOException io)
        {
            int code = io.HResult & 0xFFFF;
            if ((io.HResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000))
            {
                switch (code)
                {
                    case ErrorDiskFull or ErrorHandleDiskFull: return ErrorKind.DiskFull;
                    case ErrorSharingViolation or ErrorLockViolation or ErrorBadNetPath or ErrorNetworkBusy or ErrorUnexpNetErr
                        or ErrorNetNameDeleted or ErrorSemTimeout or ErrorNoSystemResources or ErrorWorkingSetQuota
                        or ErrorConnectionAborted or ErrorIoDevice or ErrorNotReady or ErrorNetworkAccessDenied:
                        return ErrorKind.Transient;
                    case ErrorFileNotFound or ErrorPathNotFound: return ErrorKind.SourceMissing;
                }
            }
            // ENOSPC on Unix
            if (io.HResult == 28 || io.Message.Contains("No space left", StringComparison.OrdinalIgnoreCase)) return ErrorKind.DiskFull;
            return ErrorKind.Transient; // unknown IO errors get the benefit of a retry
        }
        return ErrorKind.Permanent;
    }
}
