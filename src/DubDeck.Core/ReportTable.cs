using System.Globalization;
using System.Text;

namespace DubDeck.Core;

/// <summary>One file in the report of a run. Start and Seconds are running time (pauses do not count); -1 = not known.</summary>
public sealed record ReportRow(string Result, string Path, long Bytes, DateTime? ModifiedUtc, string Checksum, string Note, double Start, double Seconds, string Source, string Destination);

/// <summary>The plain table (CSV) that a run writes, one line for each file.</summary>
public static class ReportTable
{
    public const string Header = "result,path,bytes,modified_utc,checksum,note,start_s,seconds,source,destination";
    public const string CutOff = "Cut off";

    /// <summary>A leading ' keeps Excel from running a file name such as "=cmd..." as a formula. Read takes it off again.</summary>
    internal static string Guard(string s) => s.Length > 0 && "=+-@\t\r'".Contains(s[0]) ? "'" + s : s;
    private static string Plain(string s) => s.Length > 1 && s[0] == '\'' && "=+-@\t\r'".Contains(s[1]) ? s[1..] : s;

    /// <summary>Every line of the table. Tables of older versions have no times and no source and destination.</summary>
    public static IEnumerable<ReportRow> Read(string file)
    {
        using var sr = Open(file);
        bool first = true;
        foreach (var c in Lines(sr, null))
        {
            if (first) { first = false; continue; }
            if (c.Count < 6) continue;
            string At(int i) => i < c.Count ? Plain(c[i]) : "";
            double Num(int i) => double.TryParse(At(i), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : -1;
            yield return new ReportRow(c[0], Plain(c[1]), long.TryParse(c[2], out var b) ? b : 0,
                DateTime.TryParse(c[3], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var t) ? t : null, c[4], Plain(c[5]), Num(6), Num(7), At(8), At(9));
        }
    }

    /// <summary>True if a second try can add its lines to this table: same columns, and it ends with a whole line.</summary>
    internal static bool CanAdd(string file, out long lines, out double end)
    {
        lines = 0; end = 0;
        if (!File.Exists(file)) return false;
        try
        {
            using (var sr = Open(file)) if (sr.ReadLine() != Header) return false;
            var whole = new bool[1];
            using (var sr = Open(file)) foreach (var _ in Lines(sr, whole)) lines++;
            if (!whole[0]) return false;
            lines = Math.Max(0, lines - 1);
            foreach (var r in Read(file)) if (r.Seconds >= 0) end = Math.Max(end, r.Start + r.Seconds);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static StreamReader Open(string file) => new(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8);

    private static IEnumerable<List<string>> Lines(TextReader r, bool[]? whole)
    {
        var cells = new List<string>(10);
        var sb = new StringBuilder();
        bool quoted = false, any = false;
        for (int c; (c = r.Read()) >= 0;)
        {
            any = true;
            if (quoted)
            {
                if (c != '"') sb.Append((char)c);
                else if (r.Peek() == '"') { r.Read(); sb.Append('"'); }
                else quoted = false;
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { cells.Add(sb.ToString()); sb.Clear(); }
            else if (c == '\n')
            {
                cells.Add(sb.ToString()); sb.Clear();
                yield return cells;
                cells = new List<string>(10); any = false;
            }
            else if (c != '\r') sb.Append((char)c);
        }
        if (whole != null) whole[0] = !any;
        if (any && !quoted) { cells.Add(sb.ToString()); yield return cells; }
    }
}
