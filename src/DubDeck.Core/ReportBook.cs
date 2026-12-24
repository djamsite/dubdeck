using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace DubDeck.Core;

/// <summary>
/// Turns the plain report of a run into an Excel workbook: an overview with charts, a table with every file, the
/// files that took longest, problems, and totals. An .xlsx is a zip with XML files, so no Excel and no library is needed.
/// </summary>
public static class ReportBook
{
    private const string Ink = "FF191919", Soft = "FF5F6670", Night = "FF10243F", NightSoft = "FFB9D4F5", Panel = "FFF1F5FA", Line = "FFD5DDE7", White = "FFFFFFFF";
    // Chart colours: a set that stays apart for colour-blind readers too. The rest is grey.
    private static readonly string[] Hues = { "257DE0", "F47230", "00B894", "F2A600", "EE7FAC" };
    private const string Grey = "A7ADB5";

    private sealed record Kind(string Name, string Many, string Chart, string Fill, string Font);
    private static readonly Kind[] Kinds =
    {
        new("Failed", "Failed", "DC3C3D", "FFFADBDB", "FF8E1B1C"), new("Left out", "Left out", "F2A600", "FFFDEFC9", "FF6E4A00"),
        new("Copied", "Copied", "0AAC23", "FFD9F3DD", "FF0B5C18"), new("Same", "Same on both sides", "0AAC23", "FFD9F3DD", "FF0B5C18"),
        new("Would copy", "Would copy", "257DE0", "FFDCEAFB", "FF134A8C"), new("Skipped", "Skipped, already there", Grey, "FFE9ECF0", "FF4A525C"),
        new("Deleted", "Deleted", "6A4CE2", "FFE5DFFB", "FF42299F"), new("Would delete", "Would delete", "6A4CE2", "FFE5DFFB", "FF42299F"),
    };
    private static Kind KindOf(string r) => Kinds.FirstOrDefault(k => k.Name == r) ?? new(r, r, Grey, "FFE9ECF0", "FF4A525C");

    private sealed record Sum(string Name, long Files, long Bytes, double Seconds);

    public static void Write(string csv, string xlsx, JobSnapshot s)
    {
        // The last line of a file counts: a second try adds lines for the files that failed the first time.
        var last = new Dictionary<string, ReportRow>(PathFilter.PathComparer);
        string? cut = null;
        foreach (var r in ReportTable.Read(csv))
            if (r.Result == ReportTable.CutOff) cut = r.Note; else last[r.Path] = Complete(r, s);
        var rows = last.Values.OrderBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToList();

        var moved = rows.Where(r => r.Result is "Copied" or "Same" or "Would copy").ToList();
        var main = moved.Count > 0 ? moved : rows.Where(r => r.Result is "Skipped" or "Failed").ToList();
        var timed = rows.Where(r => r.Seconds > 0 && r.Result is ("Copied" or "Same" or "Failed")).OrderByDescending(r => r.Seconds).ToList();
        double end = timed.Count == 0 ? 0 : timed.Max(r => r.Start + r.Seconds), ran = s.IsRetry ? Math.Max(end, s.ElapsedSeconds) : s.ElapsedSeconds > 0 ? s.ElapsedSeconds : end;
        bool check = moved.Any(r => r.Result == "Same"), dry = s.DryRun;

        using var b = new Book(xlsx);
        var over = b.Add("Overview", "10243F");
        Files(b.Add("Files", Hues[0]), rows);
        var ranking = timed.Count > 0 ? timed : main.OrderByDescending(r => r.Bytes).ToList();
        if (ranking.Count > 0) Ranking(b.Add(timed.Count > 0 ? "Longest" : "Biggest", Hues[1]), ranking, timed.Sum(r => r.Seconds));
        var bad = rows.Where(r => r.Result is "Failed" or "Left out").OrderBy(r => r.Result).ThenBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToList();
        if (bad.Count > 0) Problems(b.Add("Problems", "DC3C3D"), bad);
        var types = Group(main, r => TypeOf(r.Path));
        var folders = Group(main, r => TopFolder(r.Path));
        Totals(b.Add("Totals", Hues[2]), rows, types, folders, main);
        var data = b.Add("Chart data", Grey);
        Overview(over, data, s, rows, main, timed, types, folders, ran, check, dry, cut);
        b.Finish();
    }

    private static ReportRow Complete(ReportRow r, JobSnapshot s) =>
        r.Source != "" || r.Destination != "" ? r : r with   // tables of older versions
        {
            Source = r.Result is "Deleted" or "Would delete" ? "" : Path.Combine(s.Source, r.Path),
            Destination = r.Result == "Left out" ? "" : Path.Combine(s.Destination, r.Path),
        };

    private static List<Sum> Group(IEnumerable<ReportRow> rows, Func<ReportRow, string> key) => rows.GroupBy(key, StringComparer.OrdinalIgnoreCase)
        .Select(g => new Sum(g.Key, g.LongCount(), g.Sum(r => r.Bytes), g.Sum(r => Math.Max(0, r.Seconds)))).OrderByDescending(x => x.Bytes).ThenBy(x => x.Name).ToList();

    private static string TypeOf(string path)
    {
        var e = Path.GetExtension(path).ToLowerInvariant();
        return e.Length is > 1 and <= 12 ? e : "no type";
    }
    private static string TopFolder(string path) { int i = path.IndexOfAny(new[] { '\\', '/' }); return i <= 0 ? "(top folder)" : path[..i]; }
    private static string Short(string t, int max) => t.Length <= max ? t : t[..(max * 2 / 3 - 1)] + "…" + t[^(max / 3)..];
    private static string Clock(double sec) => sec < 0.95 ? $"{sec:0.00} s" : sec < 59.5 ? $"{sec:0.#} s" : sec < 3600 ? $"{(int)Math.Round(sec) / 60} min {(int)Math.Round(sec) % 60} s" : $"{(int)(sec / 3600)} h {(int)(sec % 3600 / 60)} min";
    private static double Speed(long bytes, double sec) => bytes / 1048576.0 / sec;

    // ------------------------------------------------------------------ sheets

    private static readonly Look Head = new(Bold: true, Color: White, Fill: Night, Wrap: true, Middle: true), Text = new(), Num0 = new(Format: "#,##0"), Num1 = new(Format: "#,##0.0"),
        Num2 = new(Format: "#,##0.00"), Num3 = new(Format: "#,##0.000"), Num6 = new(Format: "#,##0.000000"), Time = new(Format: "[h]:mm:ss.00"), Date = new(Format: "yyyy\\-mm\\-dd hh:mm"),
        Pct = new(Format: "0.0%"), Right = new(Align: "right"), H1 = new(Bold: true, Size: 14, Color: Night), Hint = new(Color: Soft, Size: 10);

    private static object? Secs(double s) => s < 0 ? null : s / 86400;

    private static void Files(Sheet w, List<ReportRow> rows)
    {
        string[] heads = { "Result", "File", "Source", "Destination", "Size", "Time taken", "MB per second", "Bytes", "KB", "MB", "GB", "TB", "Type", "Started after", "Changed on", "Note", "Checksum" };
        w.Widths(13, 44, 58, 58, 11, 12, 11, 17, 15, 13, 11, 11, 9, 12, 17, 36, 36);
        w.Freeze = "C2"; w.Row(32);
        foreach (var t in heads) w.Cell(t, Head);
        foreach (var r in rows)
        {
            var k = KindOf(r.Result);
            bool clock = r.Seconds >= 0 && r.Result is ("Copied" or "Same" or "Failed");
            w.Row();
            w.Cell(r.Result, new Look(Bold: true, Color: k.Font, Fill: k.Fill));
            w.Cell(Path.GetFileName(r.Path), Text); w.Cell(r.Source, Text); w.Cell(r.Destination, Text);
            w.Cell(Format.Bytes(r.Bytes), new Look(Align: "right", Bold: true));
            w.Cell(clock ? Secs(r.Seconds) : null, Time);
            w.Cell(clock && r.Seconds > 0 && r.Bytes > 0 && r.Result != "Failed" ? Speed(r.Bytes, r.Seconds) : null, Num1);
            w.Cell(r.Bytes, Num0); w.Cell(r.Bytes / 1024.0, Num1); w.Cell(r.Bytes / 1048576.0, Num2); w.Cell(r.Bytes / 1073741824.0, Num3); w.Cell(r.Bytes / 1099511627776.0, Num6);
            w.Cell(TypeOf(r.Path), Text); w.Cell(clock ? Secs(r.Start) : null, Time);
            w.Cell(r.ModifiedUtc?.ToLocalTime(), Date); w.Cell(r.Note, Text); w.Cell(r.Checksum, Text);
        }
        w.Table("AllFiles", heads, 1, rows.Count);
        w.Bars("F", 2, rows.Count, "F9C3A4"); w.Bars("H", 2, rows.Count, "B5D3F7");
    }

    private static void Ranking(Sheet w, List<ReportRow> rows, double all)
    {
        bool time = all > 0;
        string[] heads = { "Place", "File", "Time taken", "Share of file time", "Size", "Bytes", "MB per second", "Source", "Destination" };
        w.Widths(8, 50, 14, 14, 12, 18, 12, 62, 62);
        w.Freeze = "C2"; w.Row(32);
        foreach (var t in heads) w.Cell(t, Head);
        int n = Math.Min(rows.Count, 200);
        for (int i = 0; i < n; i++)
        {
            var r = rows[i];
            w.Row();
            w.Cell(i + 1, Num0); w.Cell(Path.GetFileName(r.Path), new Look(Bold: true)); w.Cell(time ? Secs(r.Seconds) : null, Time); w.Cell(time ? r.Seconds / all : null, Pct);
            w.Cell(Format.Bytes(r.Bytes), Right); w.Cell(r.Bytes, Num0); w.Cell(time && r.Result != "Failed" && r.Bytes > 0 ? Speed(r.Bytes, r.Seconds) : null, Num1); w.Cell(r.Source, Text); w.Cell(r.Destination, Text);
        }
        w.Table("Ranking", heads, 1, n);
        w.Bars("C", 2, n, "F9C3A4"); w.Bars("F", 2, n, "B5D3F7");
    }

    private static void Problems(Sheet w, List<ReportRow> rows)
    {
        string[] heads = { "Result", "File", "Why", "Size", "Source", "Destination" };
        w.Widths(13, 44, 80, 12, 62, 62);
        w.Freeze = "C2"; w.Row(32);
        foreach (var t in heads) w.Cell(t, Head);
        foreach (var r in rows)
        {
            var k = KindOf(r.Result);
            w.Row();
            w.Cell(r.Result, new Look(Bold: true, Color: k.Font, Fill: k.Fill, Middle: true)); w.Cell(Path.GetFileName(r.Path), new Look(Middle: true)); w.Cell(r.Note, new Look(Wrap: true, Middle: true));
            w.Cell(r.Result == "Left out" ? null : Format.Bytes(r.Bytes), new Look(Align: "right", Middle: true)); w.Cell(r.Source, new Look(Middle: true)); w.Cell(r.Destination, new Look(Middle: true));
        }
        w.Table("ProblemFiles", heads, 1, rows.Count);
    }

    private static void Totals(Sheet w, List<ReportRow> rows, List<Sum> types, List<Sum> folders, List<ReportRow> main)
    {
        w.Widths(34, 12, 13, 18, 14, 14, 14, 13);
        (string, long)[] steps = { ("Under 1 MB", 1L << 20), ("1 to 10 MB", 10L << 20), ("10 to 100 MB", 100L << 20), ("100 MB to 1 GB", 1L << 30), ("1 to 10 GB", 10L << 30), ("10 GB and more", long.MaxValue) };
        int StepOf(long b) => Array.FindIndex(steps, x => b < x.Item2) is var i && i < 0 ? steps.Length - 1 : i;
        var sizes = main.GroupBy(r => StepOf(r.Bytes)).OrderBy(g => g.Key).Select(g => new Sum(steps[g.Key].Item1, g.Count(), g.Sum(r => r.Bytes), g.Sum(r => Math.Max(0, r.Seconds)))).ToList();
        void Part(string title, string first, List<Sum> list, bool result = false)
        {
            w.Row(24); w.Cell(title, H1);
            w.Row(32);
            foreach (var t in new[] { first, "Files", "Size", "Bytes", "MB", "GB", "File time", "MB per second" }) w.Cell(t, Head);
            foreach (var x in list.Take(100))
            {
                var k = result ? KindOf(x.Name) : null;
                bool timed = x.Seconds > 0 && (!result || x.Name is "Copied" or "Same");
                w.Row();
                w.Cell(k?.Many ?? x.Name, k == null ? new Look(Bold: true) : new Look(Bold: true, Color: k.Font, Fill: k.Fill));
                w.Cell(x.Files, Num0); w.Cell(Format.Bytes(x.Bytes), Right); w.Cell(x.Bytes, Num0); w.Cell(x.Bytes / 1048576.0, Num2); w.Cell(x.Bytes / 1073741824.0, Num3);
                w.Cell(timed ? Secs(x.Seconds) : null, Time); w.Cell(timed && x.Bytes > 0 ? Speed(x.Bytes, x.Seconds) : null, Num1);
            }
            if (list.Count > 100) { w.Row(); w.Cell($"and {list.Count - 100:N0} more", Hint); }
            w.Row();
        }
        w.Row(); w.Cell("File time adds up the time of every file. Several files are copied at once, so it can be longer than the run itself.", Hint);
        w.Row();
        Part("What happened", "Result", Group(rows, r => r.Result), true);
        Part("By type of file", "Type", types);
        Part("By size of file", "Size of the file", sizes);
        Part("By folder", "Folder", folders);
    }

    private static void Overview(Sheet w, Sheet data, JobSnapshot s, List<ReportRow> rows, List<ReportRow> main, List<ReportRow> timed, List<Sum> types, List<Sum> folders, double ran, bool check, bool dry, string? cut)
    {
        w.Widths(3, 13, 13, 13, 13, 13, 13, 13, 13, 13, 13, 13, 13, 3);
        w.Grid = false; w.Page = true;
        void Band(double height, string? text, Look look) { w.Row(height); for (int i = 0; i < 14; i++) w.Cell(i == 1 ? text : null, look); w.Merge($"B{w.At}:M{w.At}"); }
        void Fact(string name, string value, string? link = null) { w.Row(20); w.Cell(null, Text); w.Cell(name, new Look(Bold: true, Color: Soft)); w.Cell(value, new Look(Color: link == null ? Ink : "FF1B64BE", Underline: link != null)); w.Merge($"C{w.At}:M{w.At}"); if (link != null) w.Link($"C{w.At}", link); }

        long failed = rows.LongCount(r => r.Result == "Failed"), left = rows.LongCount(r => r.Result == "Left out"), same = rows.LongCount(r => r.Result == "Skipped"), done = main.LongCount(r => r.Result is "Copied" or "Same" or "Would copy"), bytes = main.Where(r => r.Result is "Copied" or "Same" or "Would copy").Sum(r => r.Bytes);
        if (cut != null && !s.IsRetry) { failed = s.Stats.FilesFailed; left = s.Stats.LeftOut; same = s.Stats.FilesSkipped; done = check ? s.Stats.FilesVerified : s.Stats.FilesCopied; if (!check && !dry) bytes = s.Stats.BytesCopied; }
        var state = s.State switch { JobState.Completed => "Done", JobState.CompletedWithErrors => "Done, with problems", JobState.Stopped => "Stopped before the end", JobState.Failed => "Failed", JobState.Interrupted => "Cut off", _ => s.State.ToString() };

        Band(12, null, new Look(Fill: Night));
        Band(34, s.Name, new Look(Bold: true, Size: 22, Color: White, Fill: Night, Middle: true));
        Band(22, $"DubDeck report  ·  {state}{(dry ? "  ·  rehearsal, nothing was written" : check ? "  ·  check only, nothing was written" : "")}", new Look(Size: 12, Color: NightSoft, Fill: Night, Middle: true));
        Band(10, null, new Look(Fill: Night));
        w.Row(12);

        var tiles = new (string Name, string Value, string Under, string Color)[]
        {
            (check ? "Files the same" : dry ? "Files to copy" : "Files copied", done.ToString("N0"), $"{same:N0} skipped, already there", "FF134A8C"),
            (check ? "Data compared" : dry ? "Data to copy" : "Data copied", Format.Bytes(bytes), $"{bytes:N0} bytes", "FF134A8C"),
            ("Running time", Clock(ran), "without pauses", "FF134A8C"),
            ("Average speed", dry || ran <= 0 || bytes == 0 ? "–" : Format.Bytes(bytes / ran) + "/s", "data by running time", "FF134A8C"),
            ("Longest file", timed.Count == 0 ? "–" : Clock(timed[0].Seconds), timed.Count == 0 ? "no times for this run" : Short(Path.GetFileName(timed[0].Path), 26), "FF134A8C"),
            ("Problems", (failed + left).ToString("N0"), failed + left == 0 ? "every file is fine" : $"{failed:N0} failed, {left:N0} left out", failed > 0 ? "FF8E1B1C" : left > 0 ? "FF6E4A00" : "FF0B5C18"),
        };
        void Tiles(double height, Func<(string Name, string Value, string Under, string Color), (string, Look)> of)
        {
            w.Row(height); w.Cell(null, Text);
            foreach (var t in tiles) { var (v, k) = of(t); k = k with { Fill = Panel, Align = "center", Middle = true, Sides = true }; w.Cell(v, k with { Left = true }); w.Cell(null, k with { Left = false }); }
            for (int i = 0; i < 6; i++) w.Merge($"{(char)('B' + 2 * i)}{w.At}:{(char)('C' + 2 * i)}{w.At}");
        }
        Tiles(22, t => (t.Name, new Look(Color: Soft, Size: 10)));
        Tiles(32, t => (t.Value, new Look(Bold: true, Size: 18, Color: t.Color)));
        Tiles(20, t => (t.Under, new Look(Color: Soft, Size: 9)));
        w.Row(12);
        Fact("From", s.Source, s.Source);
        Fact("To", s.Destination, s.Destination);
        Fact("When", s.StartedUtc is { } a ? $"{a.ToLocalTime():yyyy-MM-dd HH:mm:ss}{(s.FinishedUtc is { } z ? $" to {z.ToLocalTime():yyyy-MM-dd HH:mm:ss}" : "")}{(s.IsRetry ? "  (second try of the files that failed)" : "")}" : "–");
        if (!string.IsNullOrEmpty(s.Message)) Fact("Result", s.Message);
        Fact("Units", "1 KB = 1,024 bytes, 1 MB = 1,024 KB, 1 GB = 1,024 MB, 1 TB = 1,024 GB. The same as Windows shows.");
        if (cut != null) Fact("Note", cut + ". Totals above are for the whole run where DubDeck knows them; the charts show the listed files.");
        w.Row(10);

        // ---- charts. Each reads its numbers from the sheet "Chart data".
        data.Widths(46, 16);
        List<(string, double, string)> Slices(List<Sum> list, Func<Sum, double> of)
        {
            var o = list.Where(x => of(x) > 0).OrderByDescending(of).ToList();
            double all = o.Sum(of);
            string Label(string n, double v) => $"{Short(n, 24)}  {(v / all is var p && p is > 0 and < 0.001 ? "<0.1%" : v / all > 0.999 && v < all ? ">99.9%" : p.ToString("0.#%", CultureInfo.InvariantCulture))}";
            var top = o.Take(5).Select((x, i) => (Label(x.Name, of(x)), of(x), Hues[i])).ToList();
            double rest = o.Skip(5).Sum(of);
            if (rest > 0) top.Add((Label($"{o.Count - 5:N0} others", rest), rest, Grey));
            return top;
        }
        List<(string, double, string)> Put(string title, string unit, IEnumerable<(string, double, string)> list, Look look, out int from)
        {
            data.Row(22); data.Cell(title, H1); data.Row(); data.Cell("Name", Head); data.Cell(unit, Head);
            from = data.At + 1;
            var l = list.ToList();
            foreach (var (n, v, _) in l) { data.Row(); data.Cell(n, Text); data.Cell(v, look); }
            data.Row();
            return l;
        }
        int row = w.At, x0 = 1;
        void Pie(string title, string unit, List<(string, double, string)> list, Look look)
        {
            if (list.Count == 0) return;
            Put(title, unit, list, look, out int from);
            w.Chart(Charts.Ring(title, "Chart data", from, list), x0, row, x0 + 4, row + 14);
            x0 += 4;
        }
        var results = Group(rows, r => r.Result);
        Pie("What happened to the files", "Files", results.OrderByDescending(x => x.Files).Select(x => (KindOf(x.Name).Many + $"  {x.Files:N0}", (double)x.Files, KindOf(x.Name).Chart)).ToList(), Num0);
        var byFile = Group(main, r => Path.GetFileName(r.Path));
        var (by, what) = types.Count > 1 ? (types, "type") : folders.Count > 1 ? (folders, "folder") : (byFile, "file");
        Pie($"{(check ? "Data compared" : dry ? "Data to copy" : done > 0 ? "Data copied" : "Data")}, by {what}", "Bytes", Slices(by, x => x.Bytes), Num0);
        if (timed.Count > 0)
        {
            var ok = timed.Count <= 30 ? Group(timed, r => r.Path).Select(x => x with { Name = Path.GetFileName(x.Name) }).ToList() : by;
            Pie($"Where the time went, by {(timed.Count <= 30 ? "file" : what)}", "Seconds", Slices(ok, x => x.Seconds), Num2);
        }
        row += 15;

        var top = (timed.Count > 0 ? timed : main.OrderByDescending(r => r.Bytes).ToList()).Take(10).ToList();
        var speed = SpeedOverTime(timed);
        int half = speed.Count >= 3 ? 7 : 13;
        if (top.Count > 0)
        {
            bool time = timed.Count > 0;
            var title = time ? "Files that took longest" : "Biggest files";
            var list = Put(title, time ? "Seconds" : "Bytes", top.Select(r => (Short(Path.GetFileName(r.Path), 30) + "   " + (time ? Clock(r.Seconds) : Format.Bytes(r.Bytes)), time ? r.Seconds : r.Bytes, Hues[0])), time ? Num2 : Num0, out int from);
            w.Chart(Charts.Bars(title, "Chart data", from, list), 1, row, half, row + 18);
        }
        if (speed.Count >= 3)
        {
            var list = Put("Speed during the run, in MB per second", "MB per second", speed, Num1, out int from);
            w.Chart(Charts.Area("Speed during the run, in MB per second", "Chart data", from, list, Hues[2]), 7, row, 13, row + 18);
        }
        for (; w.At < row + 19;) w.Row();
        w.Row(); w.Cell(null, Text); w.Cell("Speed is worked out from when each file started and how long it took. File time adds up all files, so it can be longer than the run. More sheets: see the tabs below.", Hint);
    }

    /// <summary>Spreads the bytes of each file evenly over the time it took.</summary>
    private static List<(string, double, string)> SpeedOverTime(List<ReportRow> timed)
    {
        var ok = timed.Where(r => r.Result != "Failed").ToList();
        double end = ok.Count == 0 ? 0 : ok.Max(r => r.Start + r.Seconds);
        if (end < 3) return new();
        double step = new double[] { 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 14400 }.FirstOrDefault(x => end / x <= 60, Math.Ceiling(end / 60));
        int n = (int)Math.Ceiling(end / step);
        var sum = new double[n];
        foreach (var r in ok)
            for (int i = Math.Clamp((int)(r.Start / step), 0, n - 1); i < n && i * step < r.Start + r.Seconds; i++)
                sum[i] += r.Bytes * Math.Max(0, Math.Min(r.Start + r.Seconds, (i + 1) * step) - Math.Max(r.Start, i * step)) / r.Seconds;
        return sum.Select((b, i) => { var t = TimeSpan.FromSeconds(i * step); return ($"{(int)t.TotalHours}:{t:mm\\:ss}", b / 1048576 / Math.Min(step, end - i * step), ""); }).ToList();
    }

    // ------------------------------------------------------------------ the file format

    private sealed record Look(bool Bold = false, double Size = 11, string Color = Ink, string? Fill = null, string? Format = null, string? Align = null, bool Wrap = false, bool Middle = false, bool Underline = false, bool Sides = false, bool Left = false);

    private static string Esc(string t)
    {
        if (t.Length > 32000) t = t[..32000] + "…";
        StringBuilder? sb = null;
        for (int i = 0; i < t.Length; i++)
        {
            char c = t[i];
            string? r = c switch { '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", '"' => "&quot;", _ => null };
            bool pair = char.IsHighSurrogate(c) && i + 1 < t.Length && char.IsLowSurrogate(t[i + 1]);
            if (r == null && !pair && (c < ' ' && c is not ('\t' or '\n') || char.IsSurrogate(c) || c >= '\uFFFE')) r = c == '\r' ? "" : "\uFFFD"; // Windows allows names that XML does not
            if (r != null) (sb ??= new StringBuilder(t, 0, i, t.Length + 16)).Append(r); else sb?.Append(c);
            if (pair) { i++; sb?.Append(t[i]); }
        }
        return sb?.ToString() ?? t;
    }
    private static string N(double d) => (double.IsFinite(d) ? d : 0).ToString("R", CultureInfo.InvariantCulture);
    private const string Xml = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n", RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships", PkgRel = "http://schemas.openxmlformats.org/package/2006/relationships", MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    private sealed class Book : IDisposable
    {
        private readonly FileStream _file;
        private readonly ZipArchive _zip;
        private readonly List<Sheet> _sheets = new();
        private readonly Dictionary<Look, int> _looks = new() { [new Look()] = 0 };
        public Book(string path) { _file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite); _zip = new ZipArchive(_file, ZipArchiveMode.Create, true); }
        public int Of(Look l) { if (!_looks.TryGetValue(l, out var i)) _looks[l] = i = _looks.Count; return i; }
        public Sheet Add(string name, string tab) { var s = new Sheet(this, name, tab); _sheets.Add(s); return s; }
        public void Dispose() { foreach (var s in _sheets) s.Dispose(); _zip.Dispose(); _file.Dispose(); }

        private void Put(string name, string text) { using var w = new StreamWriter(_zip.CreateEntry(name, CompressionLevel.Fastest).Open(), new UTF8Encoding(false)); w.Write(text); }
        private static string Rels(IEnumerable<(string Type, string Target, bool Outside)> r) => Xml + $"<Relationships xmlns=\"{PkgRel}\">" + string.Concat(r.Select((x, i) => $"<Relationship Id=\"rId{i + 1}\" Type=\"{RelNs}/{x.Type}\" Target=\"{Esc(x.Target)}\"{(x.Outside ? " TargetMode=\"External\"" : "")}/>")) + "</Relationships>";

        public void Finish()
        {
            var types = new StringBuilder(Xml + "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/>");
            void Type(string part, string kind) => types.Append($"<Override PartName=\"/{part}\" ContentType=\"application/vnd.openxmlformats-officedocument.{kind}+xml\"/>");
            Type("xl/workbook.xml", "spreadsheetml.sheet.main"); Type("xl/styles.xml", "spreadsheetml.styles");
            int charts = 0, tables = 0;
            for (int i = 0; i < _sheets.Count; i++)
            {
                var s = _sheets[i];
                var rels = s.Links.Select(l => ("hyperlink", l.Target, true)).ToList();
                string tail = "";
                if (s.Charts.Count > 0)
                {
                    rels.Add(("drawing", $"../drawings/drawing{i + 1}.xml", false)); tail += $"<drawing r:id=\"rId{rels.Count}\"/>";
                    var d = new StringBuilder(Xml + $"<xdr:wsDr xmlns:xdr=\"http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\">");
                    var dr = new List<(string, string, bool)>();
                    foreach (var (xml, title, x1, y1, x2, y2) in s.Charts)
                    {
                        Put($"xl/charts/chart{++charts}.xml", xml); Type($"xl/charts/chart{charts}.xml", "drawingml.chart"); dr.Add(("chart", $"../charts/chart{charts}.xml", false));
                        d.Append($"<xdr:twoCellAnchor><xdr:from><xdr:col>{x1}</xdr:col><xdr:colOff>40000</xdr:colOff><xdr:row>{y1}</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:from><xdr:to><xdr:col>{x2 - 1}</xdr:col><xdr:colOff>880000</xdr:colOff><xdr:row>{y2}</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:to>" +
                            $"<xdr:graphicFrame macro=\"\"><xdr:nvGraphicFramePr><xdr:cNvPr id=\"{dr.Count + 1}\" name=\"Chart {dr.Count}\" descr=\"{Esc(title)}\"/><xdr:cNvGraphicFramePr/></xdr:nvGraphicFramePr><xdr:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"0\" cy=\"0\"/></xdr:xfrm><a:graphic><a:graphicData uri=\"http://schemas.openxmlformats.org/drawingml/2006/chart\"><c:chart xmlns:c=\"http://schemas.openxmlformats.org/drawingml/2006/chart\" xmlns:r=\"{RelNs}\" r:id=\"rId{dr.Count}\"/></a:graphicData></a:graphic></xdr:graphicFrame><xdr:clientData/></xdr:twoCellAnchor>");
                    }
                    Put($"xl/drawings/drawing{i + 1}.xml", d + "</xdr:wsDr>"); Put($"xl/drawings/_rels/drawing{i + 1}.xml.rels", Rels(dr)); Type($"xl/drawings/drawing{i + 1}.xml", "drawing");
                }
                if (s.TableXml is { } t)
                {
                    tables++; Put($"xl/tables/table{tables}.xml", t.Replace("id=\"0\"", $"id=\"{tables}\"")); Type($"xl/tables/table{tables}.xml", "spreadsheetml.table");
                    rels.Add(("table", $"../tables/table{tables}.xml", false)); tail += $"<tableParts count=\"1\"><tablePart r:id=\"rId{rels.Count}\"/></tableParts>";
                }
                using (var o = new StreamWriter(_zip.CreateEntry($"xl/worksheets/sheet{i + 1}.xml", CompressionLevel.Fastest).Open(), new UTF8Encoding(false), 1 << 16)) s.CopyTo(o, tail, i == 0);
                Type($"xl/worksheets/sheet{i + 1}.xml", "spreadsheetml.worksheet");
                if (rels.Count > 0) Put($"xl/worksheets/_rels/sheet{i + 1}.xml.rels", Rels(rels));
            }
            Put("xl/styles.xml", Styles());
            Put("xl/workbook.xml", Xml + $"<workbook xmlns=\"{MainNs}\" xmlns:r=\"{RelNs}\"><bookViews><workbookView activeTab=\"0\" tabRatio=\"800\"/></bookViews><sheets>" + string.Concat(_sheets.Select((s, i) => $"<sheet name=\"{s.Name}\" sheetId=\"{i + 1}\" r:id=\"rId{i + 1}\"/>")) + "</sheets></workbook>");
            Put("xl/_rels/workbook.xml.rels", Rels(_sheets.Select((_, i) => ("worksheet", $"worksheets/sheet{i + 1}.xml", false)).Append(("styles", "styles.xml", false))));
            Put("_rels/.rels", Rels(new[] { ("officeDocument", "xl/workbook.xml", false) }));
            Put("[Content_Types].xml", types + "</Types>");
        }

        private string Styles()
        {
            var fonts = new List<string>(); var fills = new List<string> { "<fill><patternFill patternType=\"none\"/></fill>", "<fill><patternFill patternType=\"gray125\"/></fill>" }; var formats = new List<string>();
            var borders = new List<string> { "<border><left/><right/><top/><bottom/><diagonal/></border>" };
            static int At(List<string> l, string x) { int i = l.IndexOf(x); if (i < 0) { i = l.Count; l.Add(x); } return i; }
            var xfs = string.Concat(_looks.OrderBy(p => p.Value).Select(p =>
            {
                var l = p.Key;
                int font = At(fonts, $"<font>{(l.Bold ? "<b/>" : "")}{(l.Underline ? "<u/>" : "")}<sz val=\"{N(l.Size)}\"/><color rgb=\"{l.Color}\"/><name val=\"Segoe UI\"/><family val=\"2\"/></font>");
                int fill = l.Fill == null ? 0 : At(fills, $"<fill><patternFill patternType=\"solid\"><fgColor rgb=\"{l.Fill}\"/><bgColor indexed=\"64\"/></patternFill></fill>");
                int format = l.Format == null ? 0 : 164 + At(formats, l.Format);
                string side = $" style=\"thick\"><color rgb=\"{White}\"/></";
                int border = !l.Sides ? 0 : At(borders, l.Left ? $"<border><left{side}left><right/><top/><bottom/><diagonal/></border>" : $"<border><left/><right{side}right><top/><bottom/><diagonal/></border>");
                var align = l.Align != null || l.Wrap || l.Middle ? $"<alignment{(l.Align != null ? $" horizontal=\"{l.Align}\"" : "")}{(l.Middle ? " vertical=\"center\"" : "")}{(l.Wrap ? " wrapText=\"1\"" : "")}/>" : "";
                return $"<xf numFmtId=\"{format}\" fontId=\"{font}\" fillId=\"{fill}\" borderId=\"{border}\" xfId=\"0\" applyNumberFormat=\"1\" applyFont=\"1\" applyFill=\"1\" applyBorder=\"1\" applyAlignment=\"1\">{align}</xf>";
            }));
            return Xml + $"<styleSheet xmlns=\"{MainNs}\">" + (formats.Count == 0 ? "" : $"<numFmts count=\"{formats.Count}\">" + string.Concat(formats.Select((f, i) => $"<numFmt numFmtId=\"{164 + i}\" formatCode=\"{Esc(f)}\"/>")) + "</numFmts>") +
                $"<fonts count=\"{fonts.Count}\">{string.Concat(fonts)}</fonts><fills count=\"{fills.Count}\">{string.Concat(fills)}</fills><borders count=\"{borders.Count}\">{string.Concat(borders)}</borders>" +
                $"<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs><cellXfs count=\"{_looks.Count}\">{xfs}</cellXfs><cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles><dxfs count=\"1\"><dxf><fill><patternFill patternType=\"solid\"><bgColor rgb=\"FFF5F8FB\"/></patternFill></fill></dxf></dxfs><tableStyles count=\"1\"><tableStyle name=\"DubDeck\" pivot=\"0\" count=\"1\"><tableStyleElement type=\"secondRowStripe\" dxfId=\"0\"/></tableStyle></tableStyles></styleSheet>";
        }
    }

    /// <summary>One sheet, written row by row. Rows wait in a temporary file, so a table with 250,000 files does not fill the memory.</summary>
    private sealed class Sheet : IDisposable
    {
        private readonly Book _b;
        private readonly string _tab;
        private readonly FileStream _temp = new(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);
        private readonly StreamWriter _w;
        private readonly List<string> _merged = new(), _bars = new();
        private double[] _widths = Array.Empty<double>();
        private int _col;
        private bool _open;
        public string Name { get; }
        public string? Freeze, TableXml;
        public bool Grid = true, Page;
        public int At { get; private set; }
        public readonly List<(string Cell, string Target)> Links = new();
        public readonly List<(string Xml, string Title, int X1, int Y1, int X2, int Y2)> Charts = new();
        public Sheet(Book b, string name, string tab) { _b = b; Name = name; _tab = tab; _w = new StreamWriter(_temp, new UTF8Encoding(false), 1 << 16, true); }
        public void Dispose() { try { _w.Dispose(); } catch { } _temp.Dispose(); }

        public void Widths(params double[] w) => _widths = w;
        public void Row(double height = 0)
        {
            if (_open) _w.Write("</row>");
            _open = true; At++; _col = 0;
            _w.Write($"<row r=\"{At}\"{(height > 0 ? $" ht=\"{N(height)}\" customHeight=\"1\"" : "")}>");
        }
        public void Cell(object? v, Look look)
        {
            int c = _col++, s = _b.Of(look);
            if (v is null or "") { if (look.Fill != null || look.Sides) _w.Write($"<c r=\"{Col(c)}{At}\" s=\"{s}\"/>"); return; }
            if (v is string t) { _w.Write($"<c r=\"{Col(c)}{At}\" s=\"{s}\" t=\"inlineStr\"><is><t xml:space=\"preserve\">{Esc(t)}</t></is></c>"); return; }
            double d = v is DateTime x ? x.Year < 1901 ? 1 : x.ToOADate() : Convert.ToDouble(v, CultureInfo.InvariantCulture);
            _w.Write($"<c r=\"{Col(c)}{At}\" s=\"{s}\"><v>{N(d)}</v></c>");
        }
        private static string Col(int i) => i < 26 ? ((char)('A' + i)).ToString() : "A" + (char)('A' + i - 26);
        public void Merge(string range) => _merged.Add(range);
        public void Link(string cell, string path) { try { Links.Add((cell, new Uri(path).AbsoluteUri)); } catch (UriFormatException) { } }
        public void Bars(string col, int from, int count, string color)
        {
            if (count > 0) _bars.Add($"<conditionalFormatting sqref=\"{col}{from}:{col}{from + count - 1}\"><cfRule type=\"dataBar\" priority=\"{_bars.Count + 1}\"><dataBar minLength=\"0\" maxLength=\"100\"><cfvo type=\"num\" val=\"0\"/><cfvo type=\"max\"/><color rgb=\"FF{color}\"/></dataBar></cfRule></conditionalFormatting>");
        }
        public void Table(string name, string[] heads, int top, int rows)
        {
            if (rows == 0) return;
            var range = $"A{top}:{Col(heads.Length - 1)}{top + rows}";
            TableXml = Xml + $"<table xmlns=\"{MainNs}\" id=\"0\" name=\"{name}\" displayName=\"{name}\" ref=\"{range}\" totalsRowShown=\"0\"><autoFilter ref=\"{range}\"/><tableColumns count=\"{heads.Length}\">" +
                string.Concat(heads.Select((h, i) => $"<tableColumn id=\"{i + 1}\" name=\"{Esc(h)}\"/>")) + "</tableColumns><tableStyleInfo name=\"DubDeck\" showFirstColumn=\"0\" showLastColumn=\"0\" showRowStripes=\"1\" showColumnStripes=\"0\"/></table>";
        }
        public void Chart((string Xml, string Title) c, int x1, int y1, int x2, int y2) => Charts.Add((c.Xml, c.Title, x1, y1, x2, y2));

        public void CopyTo(StreamWriter o, string tail, bool first)
        {
            if (_open) _w.Write("</row>");
            _w.Flush();
            o.Write(Xml + $"<worksheet xmlns=\"{MainNs}\" xmlns:r=\"{RelNs}\"><sheetPr><tabColor rgb=\"FF{_tab}\"/><pageSetUpPr fitToPage=\"1\"/></sheetPr><sheetViews><sheetView{(Grid ? "" : " showGridLines=\"0\"")}{(first ? " tabSelected=\"1\"" : "")} workbookViewId=\"0\">");
            if (Freeze is { } f)
            {
                int x = f[0] - 'A', y = int.Parse(f[1..]) - 1;
                o.Write($"<pane xSplit=\"{x}\" ySplit=\"{y}\" topLeftCell=\"{f}\" activePane=\"bottomRight\" state=\"frozen\"/><selection pane=\"bottomRight\" activeCell=\"{f}\" sqref=\"{f}\"/>");
            }
            o.Write("</sheetView></sheetViews><sheetFormatPr defaultRowHeight=\"17\" customHeight=\"1\"/><cols>");
            for (int i = 0; i < _widths.Length; i++) o.Write($"<col min=\"{i + 1}\" max=\"{i + 1}\" width=\"{N(_widths[i])}\" customWidth=\"1\"/>");
            o.Write("</cols><sheetData>");
            o.Flush();
            _temp.Position = 0; _temp.CopyTo(o.BaseStream);
            o.Write("</sheetData>");
            if (_merged.Count > 0) o.Write($"<mergeCells count=\"{_merged.Count}\">{string.Concat(_merged.Select(m => $"<mergeCell ref=\"{m}\"/>"))}</mergeCells>");
            foreach (var b in _bars) o.Write(b);
            if (Links.Count > 0) o.Write("<hyperlinks>" + string.Concat(Links.Select((l, i) => $"<hyperlink ref=\"{l.Cell}\" r:id=\"rId{i + 1}\" tooltip=\"Open this folder\"/>")) + "</hyperlinks>");
            o.Write($"<pageMargins left=\"0.4\" right=\"0.4\" top=\"0.4\" bottom=\"0.4\" header=\"0.2\" footer=\"0.2\"/><pageSetup paperSize=\"9\" orientation=\"{(Page ? "portrait" : "landscape")}\" fitToWidth=\"1\" fitToHeight=\"{(Page ? 1 : 0)}\"/>{tail}</worksheet>");
        }
    }

    private static class Charts
    {
        private static string Font(int size, string color, bool bold = false) => $"<a:defRPr sz=\"{size}\" b=\"{(bold ? 1 : 0)}\"><a:solidFill><a:srgbClr val=\"{color}\"/></a:solidFill><a:latin typeface=\"Segoe UI\"/></a:defRPr>";
        private static string Txt(int size, string color) => $"<c:txPr><a:bodyPr/><a:lstStyle/><a:p><a:pPr>{Font(size, color)}</a:pPr><a:endParaRPr lang=\"en-US\"/></a:p></c:txPr>";
        private static string Fill(string c) => $"<a:solidFill><a:srgbClr val=\"{c}\"/></a:solidFill>";

        private static string Series(string sheet, int from, List<(string Name, double Value, string Color)> l, string look, string format)
        {
            int to = from + l.Count - 1;
            return $"<c:ser><c:idx val=\"0\"/><c:order val=\"0\"/><c:tx><c:strRef><c:f>'{sheet}'!$B${from - 1}</c:f></c:strRef></c:tx>{look}" +
                $"<c:cat><c:strRef><c:f>'{sheet}'!$A${from}:$A${to}</c:f><c:strCache><c:ptCount val=\"{l.Count}\"/>{string.Concat(l.Select((x, i) => $"<c:pt idx=\"{i}\"><c:v>{Esc(x.Name)}</c:v></c:pt>"))}</c:strCache></c:strRef></c:cat>" +
                $"<c:val><c:numRef><c:f>'{sheet}'!$B${from}:$B${to}</c:f><c:numCache><c:formatCode>{format}</c:formatCode><c:ptCount val=\"{l.Count}\"/>{string.Concat(l.Select((x, i) => $"<c:pt idx=\"{i}\"><c:v>{N(x.Value)}</c:v></c:pt>"))}</c:numCache></c:numRef></c:val>";
        }
        private static (string, string) Frame(string title, string plot, string legend = "") => (Xml +
            $"<c:chartSpace xmlns:c=\"http://schemas.openxmlformats.org/drawingml/2006/chart\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"{RelNs}\"><c:roundedCorners val=\"0\"/><c:chart><c:title><c:tx><c:rich><a:bodyPr/><a:lstStyle/><a:p><a:pPr>{Font(1200, "10243F", true)}</a:pPr><a:r><a:rPr lang=\"en-US\" sz=\"1200\" b=\"1\">{Fill("10243F")}<a:latin typeface=\"Segoe UI\"/></a:rPr><a:t>{Esc(title)}</a:t></a:r></a:p></c:rich></c:tx><c:overlay val=\"0\"/></c:title><c:autoTitleDeleted val=\"0\"/>" +
            $"<c:plotArea><c:layout/>{plot}</c:plotArea>{legend}<c:plotVisOnly val=\"0\"/><c:dispBlanksAs val=\"zero\"/></c:chart><c:spPr>{Fill("FFFFFF")}<a:ln w=\"9525\">{Fill(Line[2..])}</a:ln></c:spPr></c:chartSpace>", title);
        private static string Axes(string catLook, string valLook, string catPos, string valPos, string catFormat) =>
            $"<c:catAx><c:axId val=\"1\"/><c:scaling><c:orientation val=\"{(catPos == "l" ? "maxMin" : "minMax")}\"/></c:scaling><c:delete val=\"0\"/><c:axPos val=\"{catPos}\"/><c:numFmt formatCode=\"General\" sourceLinked=\"0\"/><c:majorTickMark val=\"none\"/><c:minorTickMark val=\"none\"/><c:tickLblPos val=\"low\"/><c:spPr><a:ln w=\"9525\">{Fill(Line[2..])}</a:ln></c:spPr>{Txt(900, "3C434C")}<c:crossAx val=\"2\"/><c:crosses val=\"autoZero\"/>{catLook}</c:catAx>" +
            $"<c:valAx><c:axId val=\"2\"/><c:scaling><c:orientation val=\"minMax\"/><c:min val=\"0\"/></c:scaling>{valLook}<c:axPos val=\"{valPos}\"/>{(catPos == "l" ? "" : $"<c:majorGridlines><c:spPr><a:ln w=\"6350\">{Fill("E6EAF0")}</a:ln></c:spPr></c:majorGridlines>")}<c:numFmt formatCode=\"{catFormat}\" sourceLinked=\"0\"/><c:majorTickMark val=\"none\"/><c:minorTickMark val=\"none\"/><c:tickLblPos val=\"nextTo\"/><c:spPr><a:ln><a:noFill/></a:ln></c:spPr>{Txt(900, "5F6670")}<c:crossAx val=\"1\"/><c:crosses val=\"{(catPos == "l" ? "max" : "autoZero")}\"/></c:valAx>";

        public static (string, string) Ring(string title, string sheet, int from, List<(string, double, string Color)> l) => Frame(title,
            "<c:doughnutChart><c:varyColors val=\"1\"/>" + Series(sheet, from, l, string.Concat(l.Select((x, i) => $"<c:dPt><c:idx val=\"{i}\"/><c:bubble3D val=\"0\"/><c:spPr>{Fill(x.Color)}{(l.Count > 1 ? $"<a:ln w=\"19050\">{Fill("FFFFFF")}</a:ln>" : "<a:ln><a:noFill/></a:ln>")}</c:spPr></c:dPt>")), "General") + "</c:ser><c:firstSliceAng val=\"0\"/><c:holeSize val=\"58\"/></c:doughnutChart>",
            $"<c:legend><c:legendPos val=\"b\"/><c:overlay val=\"0\"/>{Txt(900, "3C434C")}</c:legend>");

        public static (string, string) Bars(string title, string sheet, int from, List<(string, double Value, string Color)> l)
        {
            return Frame(title, "<c:barChart><c:barDir val=\"bar\"/><c:grouping val=\"clustered\"/><c:varyColors val=\"0\"/>" + Series(sheet, from, l,
                $"<c:spPr>{Fill(l[0].Color)}</c:spPr><c:invertIfNegative val=\"0\"/>", "General") +
                "</c:ser><c:gapWidth val=\"60\"/><c:axId val=\"1\"/><c:axId val=\"2\"/></c:barChart>" + Axes("", "<c:delete val=\"1\"/>", "l", "b", "General"));
        }

        public static (string, string) Area(string title, string sheet, int from, List<(string, double, string)> l, string color) => Frame(title,
            "<c:areaChart><c:grouping val=\"standard\"/><c:varyColors val=\"0\"/>" + Series(sheet, from, l, $"<c:spPr><a:solidFill><a:srgbClr val=\"{color}\"><a:alpha val=\"35000\"/></a:srgbClr></a:solidFill><a:ln w=\"25400\">{Fill(color)}</a:ln></c:spPr>", "General") + "</c:ser><c:axId val=\"1\"/><c:axId val=\"2\"/></c:areaChart>" +
            Axes($"<c:tickLblSkip val=\"{Math.Max(1, (l.Count + 5) / 6)}\"/>", "<c:delete val=\"0\"/>", "b", "l", "#,##0"));
    }
}
