using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DubDeck.Core;

/// <summary>DubDeck will not do this, however often it is tried.</summary>
public sealed class RefusedException(string message) : UnauthorizedAccessException(message);

/// <summary>
/// Deletes by handle. A path can lead somewhere else a moment after it was checked, when somebody swaps a folder for a
/// link. A handle cannot: what was looked at is what is deleted.
/// </summary>
internal static class Nodes
{
    public const uint ShareAll = 7, NoWriters = 5;

    /// <summary>Where the path really ends up, links followed. Null where Windows cannot tell.</summary>
    public static string? Final(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var h = CreateFile(Places.Long(path), 0x80, ShareAll, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        return h.IsInvalid ? null : Final(h);
    }

    public static string? Final(SafeFileHandle h)
    {
        var buf = new char[1024];
        uint n = GetFinalPathNameByHandle(h, buf, (uint)buf.Length, 0);
        if (n > buf.Length) { buf = new char[n]; n = GetFinalPathNameByHandle(h, buf, n, 0); }
        return n > 0 && n <= buf.Length ? new string(buf, 0, (int)n) : null;
    }

    public static string? Join(string? root, string rel) => root == null ? null : rel.Length == 0 ? root : root.TrimEnd('\\') + "\\" + rel;

    public static bool Is(string? final, string? expected) => final != null && expected != null &&
        string.Equals(final.TrimEnd('\\'), expected.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <param name="expected">Where the thing must really be, or null if that is not known.</param>
    /// <param name="look">A last look at the open handle; false leaves it alone.</param>
    public static void Delete(string path, string? expected, bool mustKnow, uint share, Func<SafeFileHandle, FileAttributes, bool>? look = null)
    {
        const uint delete = 0x10000, readAttributes = 0x80, writeAttributes = 0x100, flags = 0x02000000 | 0x00200000; // also folders; the link itself, not its target
        var p = Places.Long(path);
        var h = CreateFile(p, delete | readAttributes | writeAttributes, share, IntPtr.Zero, 3, flags, IntPtr.Zero);
        int err = h.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
        if (err == 5) { h.Dispose(); h = CreateFile(p, delete | readAttributes, share, IntPtr.Zero, 3, flags, IntPtr.Zero); err = h.IsInvalid ? Marshal.GetLastPInvokeError() : 0; }
        using (h)
        {
            if (err != 0) throw Error(err);
            if (expected == null ? mustKnow : !Is(Final(h), expected)) throw new RefusedException("It is reached through a link, or its folder was swapped. It was not deleted.");
            var marks = File.GetAttributes(h);
            if (look != null && !look(h, marks)) return;
            uint how = 0x13; // delete, at once, also when read-only
            if (SetInformation(h, 21, ref how, 4)) return;
            err = Marshal.GetLastPInvokeError();
            if (err is not (1 or 50 or 87 or 124)) throw Error(err);
            // Older Windows and many network disks know only the old way.
            bool readOnly = marks.HasFlag(FileAttributes.ReadOnly);
            if (readOnly) File.SetAttributes(h, marks & ~FileAttributes.ReadOnly);
            uint yes = 1;
            if (SetInformation(h, 4, ref yes, 1)) return;
            err = Marshal.GetLastPInvokeError();
            if (readOnly) try { File.SetAttributes(h, marks); } catch { }
            throw Error(err);
        }
    }

    public static bool IsNotEmpty(Exception ex) => (ex.HResult & 0xFFFF) == 145;

    private static Exception Error(int code)
    {
        var text = new Win32Exception(code).Message;
        return code switch { 5 => new UnauthorizedAccessException(text), 2 => new FileNotFoundException(text), 3 => new DirectoryNotFoundException(text), _ => new IOException(text, unchecked((int)(0x80070000u | (uint)code))) };
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetFinalPathNameByHandleW")]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path, uint size, uint flags);
    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "SetFileInformationByHandle")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformation(SafeFileHandle file, int kind, ref uint info, int size);
}
