using System.IO;

namespace DubDeck.App;

/// <summary>
/// Paths that the Explorer menu (or files dropped on the DubDeck icon) hands to the window that is already open.
/// Windows starts one program per selected file, so each leaves a small note and the window collects them.
/// </summary>
internal static class Inbox
{
    public sealed record Item(bool To, string[] Paths);

    public static string DataDir => Environment.GetEnvironmentVariable("DUBDECK_DATADIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DubDeck");
    private static string Dir => Path.Combine(DataDir, "inbox");

    /// <summary>Leaves a note for the paths on the command line. Returns its file, or null if there are none.</summary>
    public static string? Leave(string[] args)
    {
        bool to = args.Contains("--to");
        // "D:\" arrives as D:" because the backslash escapes the quote
        var paths = args.Where(a => !a.StartsWith("--")).Select(a => a.EndsWith('"') ? a[..^1] + "\\" : a)
            .Where(p => Path.IsPathFullyQualified(p) && (Directory.Exists(p) || (!to && File.Exists(p)))).ToArray();
        if (paths.Length == 0) return null;
        try
        {
            Directory.CreateDirectory(Dir);
            var file = Path.Combine(Dir, $"{DateTime.UtcNow.Ticks:D19}-{Guid.NewGuid():N}");
            File.WriteAllLines(file + ".tmp", paths.Prepend(to ? "to" : "from"));
            File.Move(file + ".tmp", file + ".txt"); // complete before the window can see it
            return file + ".txt";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static bool Waiting { get { try { return Directory.Exists(Dir) && Directory.EnumerateFiles(Dir, "*.txt").Any(); } catch { return false; } } }

    public static List<Item> Take()
    {
        var list = new List<Item>();
        if (!Directory.Exists(Dir)) return list;
        foreach (var f in Directory.GetFiles(Dir, "*.txt").Order())
            try
            {
                var l = File.ReadAllLines(f);
                File.Delete(f);
                if (l.Length > 1) list.Add(new Item(l[0] == "to", l[1..]));
            }
            catch (IOException) { }
        return list;
    }
}
