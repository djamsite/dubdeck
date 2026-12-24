using System.Text;
using System.Text.RegularExpressions;

namespace DubDeck.Core;

/// <summary>
/// Glob filters. A pattern without a path separator matches the file/dir name ("*.tmp");
/// a pattern with one matches the relative path ("logs/**/*.log"). Case-insensitive on Windows.
/// </summary>
public sealed class PathFilter
{
    private readonly Regex[] _includeName, _includePath, _excludeName, _excludePath, _excludeDirName, _excludeDirPath;
    private readonly CopyOptions _o;
    private readonly DateTime? _after, _before;

    public static StringComparer PathComparer { get; } =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public PathFilter(CopyOptions o)
    {
        _o = o;
        var now = DateTime.UtcNow;
        _after = o.ModifiedWithinDays is { } w ? now.AddDays(-w) : o.ModifiedAfterUtc;
        _before = o.ModifiedOverDays is { } b ? now.AddDays(-b) : o.ModifiedBeforeUtc;
        (_includeName, _includePath) = Compile(o.Include);
        (_excludeName, _excludePath) = Compile(o.Exclude);
        (_excludeDirName, _excludeDirPath) = Compile(o.ExcludeDirectories);
    }

    public bool HasIncludes => _includeName.Length + _includePath.Length > 0;

    public bool IsDirectoryExcluded(string name, string relPath, FileAttributes attrs)
    {
        if (_o.ExcludeHidden && attrs.HasFlag(FileAttributes.Hidden)) return true;
        if (_o.ExcludeSystem && attrs.HasFlag(FileAttributes.System)) return true;
        return Any(_excludeDirName, name) || Any(_excludeDirPath, Norm(relPath));
    }

    /// <summary>Name/path rules only (used by mirror purge so excluded files are never deleted).</summary>
    public bool IsFileExcludedByPattern(string name, string relPath)
    {
        var rp = Norm(relPath);
        if (Any(_excludeName, name) || Any(_excludePath, rp)) return true;
        if (HasIncludes && !(Any(_includeName, name) || Any(_includePath, rp))) return true;
        return false;
    }

    public bool IsFileExcluded(string name, string relPath, long size, DateTime lastWriteUtc, FileAttributes attrs)
    {
        if (_o.ExcludeHidden && attrs.HasFlag(FileAttributes.Hidden)) return true;
        if (_o.ExcludeSystem && attrs.HasFlag(FileAttributes.System)) return true;
        if (_o.MinSizeBytes is { } min && size < min) return true;
        if (_o.MaxSizeBytes is { } max && size > max) return true;
        if (_after is { } a && lastWriteUtc < a) return true;
        if (_before is { } b && lastWriteUtc > b) return true;
        return IsFileExcludedByPattern(name, relPath);
    }

    private static string Norm(string p) => p.Replace('\\', '/');

    private static bool Any(Regex[] set, string s)
    {
        foreach (var r in set) if (r.IsMatch(s)) return true;
        return false;
    }

    private static (Regex[] name, Regex[] path) Compile(IEnumerable<string> patterns)
    {
        var names = new List<Regex>(); var paths = new List<Regex>();
        foreach (var raw in patterns)
        {
            var p = raw?.Trim();
            if (string.IsNullOrEmpty(p)) continue;
            p = Norm(p).Trim('/');
            var rx = new Regex("^" + GlobToRegex(p) + "$",
                RegexOptions.NonBacktracking | RegexOptions.CultureInvariant |
                (PathComparer == StringComparer.OrdinalIgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None));
            (p.Contains('/') ? paths : names).Add(rx);
        }
        return (names.ToArray(), paths.ToArray());
    }

    internal static string GlobToRegex(string glob)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < glob.Length; i++)
        {
            char c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    i++;
                    if (i + 1 < glob.Length && glob[i + 1] == '/') { i++; sb.Append("(?:.*/)?"); }
                    else sb.Append(".*");
                }
                else sb.Append("[^/]*");
            }
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        return sb.ToString();
    }
}
