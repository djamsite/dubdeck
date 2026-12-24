using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DubDeck.Core;

/// <summary>
/// Windows shadow copies: a frozen picture of a disk, in which files that another program holds open can be read.
/// Made only when the first such file turns up, one for each disk, and removed when the job ends. Needs administrator rights.
/// </summary>
internal sealed class Snapshots : IDisposable
{
    /// <summary>Makes one for a volume such as "C:\" and returns where it can be read, and its id.</summary>
    internal Func<string, (string Device, string Id)> Make = CreateShadow;
    internal Action<string> Remove = DeleteShadow;
    // The notes lie in the folder of the user, so another program could write the id of somebody else's shadow copy into
    // them. Only ids that are also in the registry, where it takes an administrator to write, are removed.
    internal Action<string, bool> Mark = MarkShadow;
    internal Func<string, bool> Ours = IsMarked;
    internal bool Allowed = OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess;

    private readonly Dictionary<string, (string? Device, string Id)> _made = new(StringComparer.OrdinalIgnoreCase);
    private readonly string? _notes; // ids on disk, so a crash does not leave them behind for good
    private readonly Action<string> _log;

    public Snapshots(string? notes, Action<string> log) { _notes = notes; _log = log; }

    /// <summary>Removes what a crashed run left behind.</summary>
    public void CleanUp()
    {
        if (!Allowed || _notes == null || !File.Exists(_notes)) return;
        foreach (var id in File.ReadAllLines(_notes)) try { if (Ours(id)) { Remove(id); Mark(id, false); } } catch { }
        try { File.Delete(_notes); } catch { }
    }

    /// <summary>The same file in the frozen picture of its disk, or null if there is no way to get one.</summary>
    public string? PathOf(string full)
    {
        var p = Places.Show(full);
        if (!Allowed || p.Length < 3 || p[1] != ':' || Places.Server(full) != null) return null;
        var volume = VolumeOf(p);
        lock (_made)
        {
            if (!_made.TryGetValue(volume, out var s))
            {
                try
                {
                    s = Make(volume);
                    if (_notes != null) try { Mark(s.Id, true); File.AppendAllLines(_notes, [s.Id]); } catch (Exception ex) { _log("The shadow copy could not be noted down: " + ex.Message); }
                    _log($"Files on {volume} are open in other programs. They are read from a shadow copy of the disk");
                }
                catch (Exception ex) { s = (null, ""); _log($"No shadow copy of {volume}: {ex.Message}"); }
                _made[volume] = s;
            }
            return s.Device == null ? null : s.Device.TrimEnd('\\') + "\\" + p[volume.Length..].TrimStart('\\');
        }
    }

    public void Dispose()
    {
        lock (_made)
        {
            bool all = true;
            foreach (var s in _made.Values.Where(s => s.Device != null)) try { Remove(s.Id); if (_notes != null) try { Mark(s.Id, false); } catch { } } catch (Exception ex) { all = false; _log("The shadow copy could not be removed: " + ex.Message); }
            if (all && _made.Count > 0 && _notes != null) try { File.Delete(_notes); } catch { }
            _made.Clear();
        }
    }

    private static string VolumeOf(string path)
    {
        var buf = new char[512];
        return GetVolumePathName(path, buf, buf.Length) ? new string(buf, 0, Array.IndexOf(buf, '\0')) : path[..3];
    }

    [SupportedOSPlatform("windows")]
    private static (string, string) CreateShadow(string volume)
    {
        using var c = new ManagementClass("Win32_ShadowCopy");
        using var a = c.GetMethodParameters("Create");
        a["Volume"] = volume; a["Context"] = "ClientAccessible";
        using var r = c.InvokeMethod("Create", a, null);
        var code = Convert.ToUInt32(r["ReturnValue"]);
        if (code != 0) throw new IOException(code switch { 1 => "access denied", 3 => "this disk has no room for one", 5 => "this kind of disk has none", 9 or 10 => "another program is making one", _ => $"Windows error {code}" });
        var id = (string)r["ShadowID"];
        using var s = new ManagementObject($"Win32_ShadowCopy.ID='{id}'");
        s.Get();
        return ((string)s["DeviceObject"], id);
    }

    private const string Key = @"SOFTWARE\DubDeck\ShadowCopies";
    private static void MarkShadow(string id, bool on)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var k = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(Key);
        if (on) k.SetValue(id, ""); else k.DeleteValue(id, false);
    }
    private static bool IsMarked(string id)
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(Key);
        return k?.GetValue(id) != null;
    }

    [SupportedOSPlatform("windows")]
    private static void DeleteShadow(string id)
    {
        if (!Guid.TryParse(id, out _)) return;
        using var s = new ManagementObject($"Win32_ShadowCopy.ID='{id}'");
        s.Delete();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetVolumePathNameW")]
    private static extern bool GetVolumePathName(string file, [Out] char[] root, int size);
}

/// <summary>Rights an administrator has but must switch on: reading and setting owner and audit rules.</summary>
internal static class Privileges
{
    [SupportedOSPlatform("windows")]
    public static bool Enable(params string[] names)
    {
        if (!OpenProcessToken(System.Diagnostics.Process.GetCurrentProcess().Handle, 0x28, out var token)) return false;
        try
        {
            foreach (var n in names)
            {
                var t = new Token { Count = 1, Attributes = 2 };
                if (!LookupPrivilegeValue(null, n, out t.Luid) || !AdjustTokenPrivileges(token, false, ref t, 0, IntPtr.Zero, IntPtr.Zero) || Marshal.GetLastPInvokeError() != 0) return false;
            }
            return true;
        }
        finally { CloseHandle(token); }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)] private struct Token { public int Count; public long Luid; public int Attributes; }
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "LookupPrivilegeValueW")] private static extern bool LookupPrivilegeValue(string? system, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool AdjustTokenPrivileges(IntPtr token, bool none, ref Token state, int size, IntPtr before, IntPtr length);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
}
