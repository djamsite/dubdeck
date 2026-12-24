using System.IO.Compression;
using System.Xml.Linq;
using DubDeck.Core;
using Xunit;

namespace DubDeck.Tests;

public class ReportTests : IDisposable
{
    // Set DUBDECK_KEEP_REPORTS to a folder to look at the workbooks in Excel.
    private readonly string? _keep = Environment.GetEnvironmentVariable("DUBDECK_KEEP_REPORTS");
    private readonly string _dir;
    public ReportTests() => Directory.CreateDirectory(_dir = _keep ?? Path.Combine(Path.GetTempPath(), "dubdeck-report-" + Guid.NewGuid().ToString("N")));
    public void Dispose() { if (_keep == null) Directory.Delete(_dir, true); }

    private static JobSnapshot Snap(double secs = 60, JobState state = JobState.Completed, bool dry = false, bool retry = false) => new("id", "Games & <films>", state, "Done", @"G:\Games & more", @"D:\copy #2", "nas",
        new JobStatsSnapshot(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, true), 100, 0, 0, null, secs, 4, 4, 0, dry, Array.Empty<WorkerInfo>(), Array.Empty<double>(), 0, retry, DateTime.UtcNow.AddSeconds(-secs), DateTime.UtcNow);

    private static string Line(string result, string path, long bytes, double start, double secs, string note = "") =>
        FormattableString.Invariant($"{result},\"{path}\",{bytes},2026-05-01T10:00:00Z,,\"{note}\",{start},{secs},\"G:\\Games & more\\{path}\",\"D:\\copy #2\\{path}\"");

    private Dictionary<string, XDocument> Make(string name, IEnumerable<string> lines, JobSnapshot s, string header = ReportTable.Header)
    {
        string csv = Path.Combine(_dir, name + ".csv"), xlsx = Path.Combine(_dir, name + ".xlsx");
        File.WriteAllLines(csv, lines.Prepend(header));
        ReportBook.Write(csv, xlsx, s);
        return Open(xlsx);
    }
    private static Dictionary<string, XDocument> Open(string xlsx)
    {
        using var z = ZipFile.OpenRead(xlsx);
        var parts = z.Entries.ToDictionary(e => e.FullName, e => { using var r = e.Open(); return XDocument.Load(r); }); // every part is sound XML
        foreach (var o in parts["[Content_Types].xml"].Root!.Elements().Where(e => e.Name.LocalName == "Override")) Assert.True(parts.ContainsKey(((string)o.Attribute("PartName")!)[1..]));
        return parts;
    }
    private static string[] Names(Dictionary<string, XDocument> b) => b["xl/workbook.xml"].Descendants().Where(e => e.Name.LocalName == "sheet").Select(e => (string)e.Attribute("name")!).ToArray();
    private static List<List<string>> Cells(Dictionary<string, XDocument> b, string sheet) =>
        b[$"xl/worksheets/sheet{Array.IndexOf(Names(b), sheet) + 1}.xml"].Descendants().Where(e => e.Name.LocalName == "row").Select(r => r.Elements().Select(c => c.Value).ToList()).ToList();

    [Fact]
    public void Book_names_source_destination_every_unit_and_the_longest_file()
    {
        long gb = 1L << 30;
        var b = Make("game", new[]
        {
            Line("Copied", "setup-01.bin", 14 * gb, 0, 310), Line("Copied", "setup-02.bin", 5 * gb, 60, 190), Line("Copied", "setup-03.bin", 3 * gb, 250, 140), Line("Copied", "setup.exe", 9_000_000, 0, 1.2),
            Line("Copied", "MD5\\fitgirl.md5", 512, 0, 0.02), Line("Copied", "MD5\\QuickSFV.EXE", 103_424, 0, 0.04), Line("Copied", "Verify BIN files before installation.bat", 71, 0, 0.01),
        }, Snap(400));
        Assert.Equal(new[] { "Overview", "Files", "Longest", "Totals", "Chart data" }, Names(b));
        var files = Cells(b, "Files");
        Assert.Equal(new[] { "Result", "File", "Source", "Destination", "Size", "Time taken", "MB per second", "Bytes", "KB", "MB", "GB", "TB" }, files[0].Take(12));
        var big = files.Single(r => r[1] == "setup-01.bin");
        Assert.Equal(new[] { @"G:\Games & more\setup-01.bin", @"D:\copy #2\setup-01.bin", "14 GB" }, big.Skip(2).Take(3));
        Assert.Equal(new[] { (14 * gb).ToString(), (14 * gb / 1024).ToString(), "14336", "14" }, big.Skip(7).Take(4));
        Assert.Equal("setup-01.bin", Cells(b, "Longest")[1][1]);
        Assert.Equal(5, b.Keys.Count(k => k.StartsWith("xl/charts/")));
        Assert.Contains(b["xl/worksheets/_rels/sheet1.xml.rels"].Descendants(), e => (string?)e.Attribute("Target") == "file:///D:/copy%20%232");
    }

    [Fact]
    public void Book_is_sound_for_odd_names_problems_old_tables_and_nothing_at_all()
    {
        var rnd = new Random(5);
        string[] ext = { ".jpg", ".mp4", ".heic", ".mov", ".txt", ".docx", ".pdf", "" };
        double t = 0;
        var many = Enumerable.Range(0, 900).Select(i => { var e = ext[rnd.Next(ext.Length)]; long n = e is ".mp4" or ".mov" ? rnd.Next(20_000_000, 900_000_000) : rnd.Next(500, 9_000_000); double s = 0.02 + n / 80e6; t += s / 4; return Line(i % 40 == 0 ? "Skipped" : i % 211 == 5 ? "Failed" : "Copied", $"Trip {i % 7}\\photo {i}{e}", n, t, s, i % 211 == 5 ? "Access denied.\nClose \"\"that\"\" program" : ""); }).ToList();
        many.Add(Line("Copied", "=1+1 \u0001 \ud83d\ude00 é&<b>.txt", 10, 1, 0.1));
        many.Add(Line("Left out", "link.lnk", 0, -1, -1, "a link"));
        var b = Make("photos", many, Snap(300, JobState.CompletedWithErrors));
        Assert.Contains("Problems", Names(b));
        Assert.Contains(Cells(b, "Files"), r => r[1] == "=1+1 \ufffd \ud83d\ude00 é&<b>.txt");

        b = Make("old", new[] { "Copied,\"a\\b.txt\",2048,2026-05-01T10:00:00Z,,", "Deleted,\"x.txt\",5,,,\"not in the source\"" }, Snap(), "result,path,bytes,modified_utc,checksum,note");
        Assert.Contains(Cells(b, "Files"), r => r.Contains(@"G:\Games & more\a\b.txt") && r.Contains(@"D:\copy #2\a\b.txt"));
        Make("rehearsal", new[] { Line("Would copy", "a.mkv", 5_000_000_000, -1, -1), Line("Would copy", "b.srt", 5000, -1, -1) }, Snap(1, dry: true));
        Make("empty", Array.Empty<string>(), Snap(0));
        Make("skipped", new[] { Line("Skipped", "a.mkv", 5_000_000_000, 0, 0, "already there") }, Snap(1));
        Make("cut", new[] { Line("Copied", "a.mkv", 5_000_000_000, 0, 9), "Cut off,,,,,\"Only the first 250,000 files are listed\",,,," }, Snap(20));
    }

    [Fact]
    public void Big_table_is_quick()
    {
        var w = System.Diagnostics.Stopwatch.StartNew();
        string csv = Path.Combine(_dir, "big.csv"), xlsx = Path.Combine(_dir, "big.xlsx");
        File.WriteAllLines(csv, Enumerable.Range(0, 250_000).Select(i => Line("Copied", $"d{i % 300}\\f{i}.dat", i * 977L, i / 500.0, 0.01 + i % 9 / 10.0)).Prepend(ReportTable.Header));
        ReportBook.Write(csv, xlsx, Snap(500));
        Assert.True(w.Elapsed.TotalSeconds < 40, w.Elapsed.ToString());
        using var z = ZipFile.OpenRead(xlsx);
        Assert.True(z.GetEntry("xl/worksheets/sheet2.xml")!.Length > 50_000_000);
    }

    [Fact]
    public async Task Run_writes_times_and_a_second_try_keeps_the_rest()
    {
        using var s = new Sandbox();
        s.File("ok.bin", 3 * 1024 * 1024); s.File("sub/held.bin", 5000);
        var csv = Path.Combine(s.Root, "r.csv");
        CopyJob Job(string[]? only) => new(new JobDefinition { Source = s.Src, Destination = s.Dst, Options = new CopyOptions { Retries = 0, RetryDelayMs = 10, CopyOpenFiles = false } }, new JobPaths(s.Journal, null, csv), retryOnly: only);
        using (new FileStream(Path.Combine(s.Src, "sub", "held.bin"), FileMode.Open, FileAccess.Read, FileShare.None)) await Job(null).RunAsync();
        var first = ReportTable.Read(csv).ToList();
        Assert.Equal("Failed", first.Single(r => r.Path == @"sub\held.bin").Result);
        var ok = first.Single(r => r.Path == "ok.bin");
        Assert.True(ok.Seconds > 0 && ok.Start >= 0);
        Assert.Equal((Path.Combine(s.Src, "ok.bin"), Path.Combine(s.Dst, "ok.bin")), (ok.Source, ok.Destination));

        await Job(new[] { @"sub\held.bin" }).RunAsync();
        var both = ReportTable.Read(csv).ToList();
        Assert.Equal(new[] { "Failed", "Copied" }, both.Where(r => r.Path == @"sub\held.bin").Select(r => r.Result));
        Assert.True(both[^1].Start >= ok.Start + ok.Seconds);
        ReportBook.Write(csv, Path.Combine(s.Root, "r.xlsx"), Snap(retry: true));
        var rows = Cells(Open(Path.Combine(s.Root, "r.xlsx")), "Files");
        Assert.Equal(3, rows.Count); // heads and two files, both copied
        Assert.All(rows.Skip(1), r => Assert.Equal("Copied", r[0]));
    }
}
