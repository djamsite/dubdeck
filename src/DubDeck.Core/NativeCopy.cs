using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DubDeck.Core;

/// <summary>
/// Windows kernel copy (CopyFileExW): the same path robocopy/Explorer use. Benefits over a managed
/// stream loop: data moves in the kernel, attributes + last-write time come for free, and on SMB the
/// server can copy without the bytes crossing the network (copy offload). The progress callback gives
/// us live progress, pause, bandwidth limiting and cancellation.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class NativeCopy
{
    private const uint ProgressContinue = 0, ProgressCancel = 1, ProgressStop = 2;
    private const uint CopyFileNoBuffering = 0x1000;
    private const int ErrorRequestAborted = 1235, ErrorAccessDenied = 5;

    private delegate uint ProgressRoutine(long totalSize, long transferred, long streamSize, long streamTransferred,
        uint streamNumber, uint reason, IntPtr src, IntPtr dst, IntPtr data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CopyFileExW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CopyFileEx(string src, string dst, ProgressRoutine? progress, IntPtr data, IntPtr cancel, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushFileBuffers(IntPtr file);

    /// <summary>Windows may still have blocks on their way when it reports progress; only what lies this far behind counts as written.</summary>
    private const long InFlight = 64L * 1024 * 1024;

    /// <param name="onProgress">Called with the byte delta; may block (pause/throttle). Throwing cancels the copy.</param>
    /// <param name="onSafe">Called now and then, and when the copy is cancelled, with the number of bytes that are
    /// flushed to the disk. If given, a cancelled copy leaves its file so it can be continued.</param>
    public static void Copy(string src, string dst, bool unbuffered, Action<long> onProgress, Action<long>? onSafe, CancellationToken ct)
    {
        long last = 0, safe = 0, safeAt = Environment.TickCount64;
        bool Checkpoint(IntPtr file, long transferred)
        {
            long now = transferred - InFlight;
            if (onSafe == null || now <= safe) return safe > 0;
            safeAt = Environment.TickCount64;
            if (!FlushFileBuffers(file)) return safe > 0;
            onSafe(safe = now);
            return true;
        }
        Exception? callbackError = null;
        ProgressRoutine cb = (_, transferred, _, streamTransferred, streamNumber, _, _, file, _) =>
        {
            long inFile = streamNumber == 1 ? streamTransferred : 0; // stream 1 is the file itself
            uint GiveUp()
            {
                try { return Checkpoint(file, inFile) ? ProgressStop : ProgressCancel; } // Stop keeps the file, Cancel deletes it
                catch { return ProgressCancel; }
            }
            try
            {
                if (ct.IsCancellationRequested) return GiveUp();
                long delta = transferred - last;
                last = transferred;
                if (delta > 0) onProgress(delta);
                if (ct.IsCancellationRequested) return GiveUp();
                if (onSafe != null && Environment.TickCount64 - safeAt > 5000) Checkpoint(file, inFile);
                return ProgressContinue;
            }
            catch (Exception ex) { callbackError = ex; return GiveUp(); } // never let an exception cross into native code
        };

        bool ok = CopyFileEx(Places.Long(src), Places.Long(dst), cb, IntPtr.Zero, IntPtr.Zero, unbuffered ? CopyFileNoBuffering : 0);
        int err = ok ? 0 : Marshal.GetLastWin32Error();
        GC.KeepAlive(cb);
        if (ok) return;

        if (callbackError is OperationCanceledException || ct.IsCancellationRequested) throw new OperationCanceledException(ct);
        if (callbackError != null) throw callbackError;
        var msg = new Win32Exception(err).Message;
        if (err == ErrorAccessDenied) throw new UnauthorizedAccessException(msg);
        if (err == ErrorRequestAborted) throw new OperationCanceledException(msg);
        throw new IOException(msg, unchecked((int)(0x80070000u | (uint)err)));
    }
}
