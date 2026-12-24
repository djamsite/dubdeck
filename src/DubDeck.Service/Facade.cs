using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DubDeck.Core;

namespace DubDeck.Service;

public sealed record DirSizeView(string Path, long Size, long Files, long Dirs, bool Complete);
public sealed record DriveView(string Name, string Label, string Type, string Format, long Total, long Free);
public sealed record SystemInfoView(SystemSnapshot Current, SystemSnapshot[] History, string Machine, string Os, DriveView[] Drives);
public sealed record FsEntryView(string Name, string Path, bool IsDir, long? Size, DateTime? Modified, string? Label);
public sealed record FsListingView(string Path, string? Parent, IReadOnlyList<FsEntryView> Entries);

/// <summary>
/// Read-side queries shared by every front-end (web API and the desktop app) so they return
/// byte-identical JSON to the same UI. Pure functions over the OS + <see cref="JobManager"/>.
/// </summary>
public static class Facade
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static SystemInfoView SystemInfo(JobManager jobs) => new(
        jobs.Monitor.Current,
        jobs.Monitor.History,
        Environment.MachineName,
        System.Runtime.InteropServices.RuntimeInformation.OSDescription,
        DriveInfo.GetDrives().Where(SafeReady).Select(d => new DriveView(
            d.Name, SafeLabel(d), d.DriveType.ToString(), d.DriveFormat, d.TotalSize, d.AvailableFreeSpace)).ToArray());

    public static FsListingView BrowseFs(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            var drives = DriveInfo.GetDrives().Where(SafeReady)
                .Select(d => new FsEntryView(d.Name, d.RootDirectory.FullName, true, null, null, SafeLabel(d))).ToList();
            return new FsListingView("", null, drives);
        }
        var di = new DirectoryInfo(Path.GetFullPath(path));
        if (!di.Exists) throw new KeyNotFoundException($"Folder not found: {di.FullName}");
        var list = new List<FsEntryView>();
        try
        {
            foreach (var e in di.EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System }))
            {
                if (list.Count >= 2000) break;
                list.Add(e is FileInfo f
                    ? new FsEntryView(f.Name, f.FullName, false, f.Length, f.LastWriteTimeUtc, null)
                    : new FsEntryView(e.Name, e.FullName, true, null, e.LastWriteTimeUtc, null));
            }
        }
        catch (UnauthorizedAccessException) { throw new ArgumentException($"Access denied: {di.FullName}"); }
        var ordered = list.OrderByDescending(e => e.IsDir).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return new FsListingView(di.FullName, di.Parent?.FullName ?? "", ordered);
    }

    /// <summary>
    /// Recursive size of a folder (WinDirStat-style): total bytes, file and subfolder counts.
    /// Bails out after <paramref name="timeoutMs"/> and reports Complete=false so the UI can show a
    /// "≥" without ever hanging on a giant tree. Skips reparse points to avoid loops.
    /// </summary>
    public static DirSizeView DirSize(string path, int timeoutMs = 2500)
    {
        var full = Path.GetFullPath(path);
        if (File.Exists(full)) { var fi = new FileInfo(full); return new(full, fi.Length, 1, 0, true); }
        long size = 0, files = 0, dirs = 0; bool complete = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var opts = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = 0 };
        var stack = new Stack<string>();
        stack.Push(full);
        while (stack.Count > 0)
        {
            if (sw.ElapsedMilliseconds > timeoutMs) { complete = false; break; }
            var dir = stack.Pop();
            try
            {
                foreach (var e in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", opts))
                {
                    if (e is FileInfo f) { size += f.Length; files++; }
                    else if (e is DirectoryInfo d && !d.Attributes.HasFlag(FileAttributes.ReparsePoint)) { dirs++; stack.Push(d.FullName); }
                }
            }
            catch { /* skip folders we can't read */ }
        }
        return new(full, size, files, dirs, complete);
    }

    public static string ErrorsCsv(IEnumerable<FileError> errors)
    {
        var sb = new StringBuilder("time_utc,path,kind,attempts,message\n");
        foreach (var e in errors) sb.Append($"{e.TimeUtc:O},{Csv(e.Path)},{e.Kind},{e.Attempts},{Csv(e.Message)}\n");
        return sb.ToString();
    }

    // A leading ' keeps Excel from running a file name such as "=cmd..." as a formula.
    private static string Csv(string s) => "\"" + (s is { Length: > 0 } && "=+-@\t\r".Contains(s[0]) ? "'" : "") + (s ?? "").Replace("\"", "\"\"") + "\"";
    private static bool SafeReady(DriveInfo d) { try { return d.IsReady; } catch { return false; } }
    private static string SafeLabel(DriveInfo d) { try { return d.VolumeLabel; } catch { return ""; } }
}
