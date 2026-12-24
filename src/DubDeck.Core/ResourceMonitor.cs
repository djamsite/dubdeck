using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DubDeck.Core;

public sealed record SystemSnapshot(
    double CpuPercent, double ProcessCpuPercent, long MemoryTotalMB, long MemoryAvailableMB,
    long ProcessWorkingSetMB, int LogicalCpus, DateTime TimestampUtc);

/// <summary>
/// Samples system CPU / memory once per second. One instance is shared by every job so
/// jobs can back off together when the device is busy.
/// </summary>
public sealed class ResourceMonitor : IDisposable
{
    private readonly Timer _timer;
    private readonly Process _proc = Process.GetCurrentProcess();
    private long _lastIdle, _lastKernel, _lastUser;
    private TimeSpan _lastProcCpu;
    private long _lastStamp = Stopwatch.GetTimestamp();
    private volatile SystemSnapshot _current;
    private readonly Queue<SystemSnapshot> _history = new();

    public static ResourceMonitor Shared { get; } = new();

    public ResourceMonitor()
    {
        SampleCpuTimes(out _lastIdle, out _lastKernel, out _lastUser);
        _lastProcCpu = _proc.TotalProcessorTime;
        var (tot, avail) = ReadMemory();
        _current = new SystemSnapshot(0, 0, tot, avail, _proc.WorkingSet64 >> 20, Environment.ProcessorCount, DateTime.UtcNow);
        _timer = new Timer(_ => Sample(), null, 1000, 1000);
    }

    public SystemSnapshot Current => _current;

    public SystemSnapshot[] History { get { lock (_history) return _history.ToArray(); } }

    private void Sample()
    {
        try
        {
            SampleCpuTimes(out var idle, out var kernel, out var user);
            long dIdle = idle - _lastIdle, dTotal = (kernel - _lastKernel) + (user - _lastUser);
            double cpu = dTotal > 0 ? Math.Clamp(100.0 * (dTotal - dIdle) / dTotal, 0, 100) : 0;
            _lastIdle = idle; _lastKernel = kernel; _lastUser = user;

            _proc.Refresh();
            var procCpu = _proc.TotalProcessorTime;
            long now = Stopwatch.GetTimestamp();
            double wall = (now - _lastStamp) / (double)Stopwatch.Frequency;
            double pcpu = wall > 0 ? Math.Clamp(100.0 * (procCpu - _lastProcCpu).TotalSeconds / wall / Environment.ProcessorCount, 0, 100) : 0;
            _lastProcCpu = procCpu; _lastStamp = now;

            var (tot, avail) = ReadMemory();
            var snap = new SystemSnapshot(Math.Round(cpu, 1), Math.Round(pcpu, 1), tot, avail, _proc.WorkingSet64 >> 20,
                Environment.ProcessorCount, DateTime.UtcNow);
            _current = snap;
            lock (_history)
            {
                _history.Enqueue(snap);
                while (_history.Count > 120) _history.Dequeue();
            }
        }
        catch { /* sampling must never crash the host */ }
    }

    // ---------------- platform plumbing ----------------

    private static void SampleCpuTimes(out long idle, out long kernel, out long user)
    {
        idle = kernel = user = 0;
        if (OperatingSystem.IsWindows())
        {
            if (GetSystemTimes(out var i, out var k, out var u)) { idle = i; kernel = k; user = u; }
            return;
        }
        if (OperatingSystem.IsLinux())
        {
            try
            {
                var parts = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                long[] v = parts.Skip(1).Select(long.Parse).ToArray();
                idle = v[3] + (v.Length > 4 ? v[4] : 0);
                user = v.Sum() - idle; // kernel folded into user; total = user + idle
                kernel = idle;          // GetSystemTimes semantics: kernel includes idle
            }
            catch { }
        }
    }

    private static (long totalMB, long availMB) ReadMemory()
    {
        if (OperatingSystem.IsWindows())
        {
            var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref ms)) return ((long)(ms.ullTotalPhys >> 20), (long)(ms.ullAvailPhys >> 20));
        }
        else if (OperatingSystem.IsLinux())
        {
            try
            {
                long tot = 0, avail = 0;
                foreach (var l in File.ReadLines("/proc/meminfo"))
                {
                    if (l.StartsWith("MemTotal:")) tot = ParseKb(l);
                    else if (l.StartsWith("MemAvailable:")) avail = ParseKb(l);
                }
                return (tot >> 10, avail >> 10);
            }
            catch { }
        }
        var gc = GC.GetGCMemoryInfo();
        return (gc.TotalAvailableMemoryBytes >> 20, (gc.TotalAvailableMemoryBytes - gc.MemoryLoadBytes) >> 20);
    }

    private static long ParseKb(string line) =>
        long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

    public void Dispose() { _timer.Dispose(); _proc.Dispose(); }
}
