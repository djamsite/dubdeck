using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace DubDeck.Core;

/// <summary>
/// Answers "is this really the same place on disk?". Text comparison is not enough: a junction, a mapped
/// drive, SUBST or a hard link gives one place two names, and Move or Mirror would then delete the only copy.
/// </summary>
internal static class Places
{
    /// <summary>
    /// The \\?\ form of a full path. Windows then takes names as they are: longer than 260 characters,
    /// ending in a dot or a space, or called "aux".
    /// </summary>
    public static string Long(string full)
    {
        if (!OperatingSystem.IsWindows() || full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal)) return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    /// <summary>The way people write paths; for messages and logs.</summary>
    public static string Show(string text) => text.Replace(@"\\?\UNC\", @"\\").Replace(@"\\?\", "");

    /// <summary>Path of <paramref name="full"/> below <paramref name="root"/>, without cleaning up odd names.</summary>
    public static string Below(string root, string full) => full.Length <= root.Length ? "" : full[root.Length..].TrimStart('\\', '/');

    public static bool Same(string a, string b)
    {
        if (PathFilter.PathComparer.Equals(a, b)) return true;
        return Identity.Of(a) is { } x && Identity.Of(b) is { } y && x.Equals(y);
    }

    /// <summary>True if <paramref name="child"/> is <paramref name="parent"/> or below it, by name or in reality.</summary>
    public static bool Inside(string child, string parent)
    {
        var target = Identity.Of(parent);
        for (string? p = Path.TrimEndingDirectorySeparator(child); !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
        {
            if (PathFilter.PathComparer.Equals(p, parent)) return true;
            if (target != null && Identity.Of(p) is { } id && id.Equals(target)) return true;
        }
        return false;
    }

    /// <summary>The computer that holds the path, or null for a disk in this PC.</summary>
    public static string? Server(string full)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var p = Show(full);
        if (!p.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var root = Path.GetPathRoot(p);
            if (string.IsNullOrEmpty(root)) return null;
            try { if (new DriveInfo(root).DriveType != DriveType.Network) return null; } catch { return null; }
            p = Identity.Of(Long(root))?.Final is { } f ? Show(f) : "";
            if (!p.StartsWith(@"\\", StringComparison.Ordinal)) return root; // a network drive that hides its server
        }
        return p[2..].Split('\\')[0].ToUpperInvariant();
    }

    /// <summary>When the file last changed in any way. Unlike the dates people see, no copy tool sets this one.</summary>
    public static DateTime? ChangedUtc(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var h = CreateFile(Long(path), 0x80 /* read attributes */, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        return !h.IsInvalid && GetFileInformationByHandleEx(h, 0, out var i, 40) && i.Changed > 0 ? DateTime.FromFileTimeUtc(i.Changed) : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInformation { public long Created, Accessed, Written, Changed; public uint Attributes; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int kind, out BasicInformation info, int size);

    private sealed record Identity(string? Final, uint Volume, ulong Index, long Created)
    {
        public bool Equals(Identity? o) => o != null &&
            ((Final != null && o.Final != null && string.Equals(Final, o.Final, StringComparison.OrdinalIgnoreCase)) ||
             (Index != 0 && Index == o.Index && Volume == o.Volume && Created == o.Created));
        public override int GetHashCode() => 0;

        public static Identity? Of(string path)
        {
            if (!OperatingSystem.IsWindows()) return null;
            using var h = CreateFile(Long(path), 0, 7, IntPtr.Zero, 3, 0x02000000 /* also folders */, IntPtr.Zero);
            if (h.IsInvalid) return null;
            var buf = new char[1024];
            uint n = GetFinalPathNameByHandle(h, buf, (uint)buf.Length, 0);
            if (n > buf.Length) { buf = new char[n]; n = GetFinalPathNameByHandle(h, buf, n, 0); }
            string? final = n > 0 && n <= buf.Length ? new string(buf, 0, (int)n) : null;
            return GetFileInformationByHandle(h, out var i)
                ? new Identity(final, i.Volume, ((ulong)i.IndexHigh << 32) | i.IndexLow, i.Created)
                : final == null ? null : new Identity(final, 0, 0, 0);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct FileInformation
    {
        public uint Attributes;
        public long Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetFinalPathNameByHandleW")]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path, uint size, uint flags);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);
}

/// <summary>Extra data streams of a file (NTFS), such as "downloaded from the internet" marks and tags.</summary>
[SupportedOSPlatform("windows")]
internal static class Streams
{
    /// <summary>Names of the extra streams, as ":name". Empty where the disk has none or does not know them.</summary>
    public static List<string> List(string path)
    {
        var list = new List<string>();
        var h = FindFirstStream(Places.Long(path), 0, out var d, 0);
        if (h == new IntPtr(-1)) return list;
        try
        {
            do
            {
                // "::$DATA" is the file itself, ":name:$DATA" is an extra stream
                if (d.Name.EndsWith(":$DATA", StringComparison.OrdinalIgnoreCase) && d.Name.Length > 7) list.Add(d.Name[..^6]);
            } while (FindNextStream(h, out d));
        }
        finally { FindClose(h); }
        return list;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StreamData
    {
        public long Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)] public string Name;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "FindFirstStreamW")]
    private static extern IntPtr FindFirstStream(string file, int level, out StreamData data, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "FindNextStreamW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextStream(IntPtr find, out StreamData data);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr find);
}
