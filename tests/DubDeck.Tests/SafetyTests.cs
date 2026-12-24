using System.Diagnostics;
using DubDeck.Core;

namespace DubDeck.Tests;

/// <summary>Every way we know of in which a copy tool can lose or damage files. These tests look at the files, not at the job status.</summary>
public class SafetyTests
{
    private const long MB = 1024 * 1024;
    private static CopyOptions Preset(string id) => Presets.Find(id)!.Options with { RetryDelayMs = 50 };

    private static void Junction(string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!;
        p.WaitForExit();
        Assert.True(Directory.Exists(link));
    }

    private static async Task<CopyJob> Until(CopyJob job, Func<JobSnapshot, bool> ok)
    {
        for (var i = 0; i < 3000 && !ok(job.GetSnapshot()); i++) await Task.Delay(10);
        Assert.True(ok(job.GetSnapshot()), "never got there: " + job.State + " " + job.Message);
        return job;
    }

    private static CopyJob Make(Sandbox s, CopyOptions o, bool journal = true, string? report = null) =>
        new(new JobDefinition { Source = s.Src, Destination = s.Dst, Options = o }, new JobPaths(journal ? s.Journal : null, null, report));

    // ---- continuing an unfinished copy

    [Theory]
    [InlineData("nas", 10)]    // unbuffered kernel copy
    [InlineData("nas", 4096)]  // buffered kernel copy
    [InlineData("verified", 4096)]
    public async Task Stopped_copy_continues_and_is_identical(string preset, int largeMB)
    {
        using var s = new Sandbox();
        var f = s.File("big.bin", 220 * MB + 777);
        var o = Preset(preset) with { BandwidthLimitMBps = 80, LargeFileThresholdMB = largeMB };
        var job = Make(s, o);
        var run = job.RunAsync();
        await Until(job, x => x.Stats.BytesCopied > 150 * MB);
        job.Stop();
        await run;
        Assert.Equal(JobState.Stopped, job.State);

        var second = Make(s, o with { BandwidthLimitMBps = 0 });
        await second.RunAsync();
        Assert.Equal(JobState.Completed, second.State);
        Assert.InRange(second.GetSnapshot().Stats.BytesCopied, 1, 170 * MB); // it did carry on
        s.AssertTreesEqual();
        Assert.Equal(File.GetLastWriteTimeUtc(f), File.GetLastWriteTimeUtc(Path.Combine(s.Dst, "big.bin")));
    }

    [Theory]
    [InlineData("P\tbig.bin\t{0}\t{1}")]              // written by versions before 1.4
    [InlineData("P\tbig.bin\t{0}\t{1}\t{0}")]         // promises everything
    [InlineData("P\tbig.bin\t{0}\t{1}\t62914560")]    // promises more than is there
    [InlineData("D\tbig.bin")]
    public async Task Full_size_part_with_wrong_content_is_never_trusted(string note)
    {
        using var s = new Sandbox();
        var f = s.File("big.bin", 80 * MB);
        Directory.CreateDirectory(s.Dst);
        Directory.CreateDirectory(Path.GetDirectoryName(s.Journal)!);
        var part = Path.Combine(s.Dst, "big.bin" + CopyJob.PartSuffix);
        using (var from = File.OpenRead(f))
        using (var to = File.Create(part)) { var b = new byte[40 * MB]; from.ReadExactly(b); to.Write(b); to.SetLength(80 * MB); } // half data, half zeros: what a kill leaves
        File.WriteAllText(s.Journal, string.Format(note, 80 * MB, File.GetLastWriteTimeUtc(f).Ticks) + "\n");
        var job = await s.Run(Preset("nas"), journal: true);
        Assert.Equal(JobState.Completed, job.State);
        s.AssertTreesEqual();
    }

    [Fact]
    public async Task Finished_note_is_checked_against_the_real_copy()
    {
        using var s = new Sandbox();
        s.File("deleted.bin", 5000); s.File("damaged.bin", 5000); var changed = s.File("changed.bin", 5000); s.File("slow.bin", 60 * MB);
        var o = Preset("nas") with { BandwidthLimitMBps = 10 };
        var job = Make(s, o);
        var run = job.RunAsync();
        await Until(job, x => x.Stats.FilesCopied == 3);
        await Task.Delay(600); // the notes are on the disk
        job.Stop(); await run;
        File.Delete(Path.Combine(s.Dst, "deleted.bin"));
        File.WriteAllText(Path.Combine(s.Dst, "damaged.bin"), "short");
        Sandbox.WriteRandom(changed, 7000, 99);
        Assert.Equal(JobState.Completed, (await s.Run(o with { BandwidthLimitMBps = 0 }, journal: true)).State);
        s.AssertTreesEqual();
    }

    [Fact]
    public async Task Unreadable_notes_do_not_block_the_job()
    {
        using var s = new Sandbox();
        s.File("a.bin", 5000);
        Directory.CreateDirectory(Path.GetDirectoryName(s.Journal)!);
        using var hold = new FileStream(s.Journal, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(JobState.Completed, (await s.Run(Preset("nas"), journal: true)).State);
        s.AssertTreesEqual();
    }

    [Fact]
    public async Task Dry_run_keeps_the_notes_of_the_real_run()
    {
        using var s = new Sandbox();
        s.File("a.bin", 5000);
        Directory.CreateDirectory(Path.GetDirectoryName(s.Journal)!);
        File.WriteAllText(s.Journal, "D\tx\t1\t1\n");
        await s.Run(Preset("nas") with { DryRun = true }, journal: true);
        Assert.True(File.Exists(s.Journal));
    }

    // ---- one place with two names

    [Theory]
    [InlineData("move")]
    [InlineData("mirror")]
    [InlineData("nas")]
    public async Task Same_folder_behind_a_junction_is_refused(string preset)
    {
        using var s = new Sandbox();
        var f = s.File("only.bin", 5000);
        var hash = Sandbox.Hash(f);
        var link = Path.Combine(s.Root, "link");
        Junction(link, s.Src);
        var job = await s.Run(Preset(preset), dst: link);
        Assert.Equal(JobState.Failed, job.State);
        Assert.Contains("same folder", job.Message);
        Assert.Equal(hash, Sandbox.Hash(f));

        var inside = await s.Run(Preset(preset), dst: Path.Combine(link, "sub"));
        Assert.Contains("inside the source", inside.Message);
        Assert.Equal(new[] { f }, Directory.GetFiles(s.Src, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Moving_a_file_into_its_own_folder_keeps_it()
    {
        using var s = new Sandbox();
        var f = s.File("only.bin", 5000);
        Assert.Equal(JobState.Failed, (await s.Run(Preset("move"), src: f, dst: s.Src)).State);
        Assert.True(File.Exists(f));
    }

    [Fact]
    public async Task Move_never_deletes_through_a_junction_deeper_down()
    {
        using var s = new Sandbox();
        var f = s.File("sub/only.bin", 5000);
        var hash = Sandbox.Hash(f);
        Directory.CreateDirectory(s.Dst);
        Junction(Path.Combine(s.Dst, "sub"), Path.Combine(s.Src, "sub"));
        var job = await s.Run(Preset("move"));
        Assert.Equal(JobState.CompletedWithErrors, job.State);
        Assert.Equal(hash, Sandbox.Hash(f));
    }

    // ---- move

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Move_keeps_a_file_that_was_edited_after_it_was_read(bool detect)
    {
        using var s = new Sandbox();
        var f = s.File("doc.bin", 300 * MB);
        var job = Make(s, Preset("move") with { DetectSourceChanges = detect });
        var run = job.RunAsync();
        await Until(job, x => x.Workers.Any(w => w.Phase == "verify") || x.State != JobState.Running);
        File.AppendAllText(f, "the new last line");
        await run;
        Assert.True(File.Exists(f));
        Assert.EndsWith("the new last line", File.ReadAllText(f, System.Text.Encoding.Latin1)[^40..]);
        Assert.Equal(JobState.CompletedWithErrors, job.State);
        Assert.Contains(job.GetErrors(), e => e.Message.Contains("changed right after"));
    }

    [Fact]
    public async Task Move_reports_a_source_it_could_not_delete()
    {
        using var s = new Sandbox();
        var f = s.File("open.bin", 5000);
        using var hold = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read);
        var job = await s.Run(Preset("move") with { Retries = 0 });
        Assert.Equal(JobState.CompletedWithErrors, job.State);
        Assert.Equal("open.bin", Assert.Single(job.GetErrors()).Path);
        Assert.Equal(Sandbox.Hash(f), Sandbox.Hash(Path.Combine(s.Dst, "open.bin")));
    }

    // ---- mirror

    private static string Precious(Sandbox s, string rel)
    {
        var p = Path.Combine(s.Dst, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, "precious");
        return p;
    }

    [Fact]
    public async Task Mirror_with_nothing_to_copy_deletes_nothing()
    {
        using var s = new Sandbox();
        s.File("only.tmp", 100);
        var keep = Precious(s, "photos/a.jpg");
        var job = await s.Run(Preset("mirror") with { Exclude = new() { "*.tmp" } });
        Assert.True(File.Exists(keep));
        Assert.Equal(JobState.CompletedWithErrors, job.State);
    }

    [Fact]
    public async Task Mirror_leaves_folders_alone_that_became_a_junction_or_are_filtered()
    {
        using var s = new Sandbox();
        s.File("a.bin", 100);
        s.File("hidden/x.bin", 100);
        File.SetAttributes(Path.Combine(s.Src, "hidden"), FileAttributes.Directory | FileAttributes.Hidden);
        var elsewhere = Path.Combine(s.Root, "moved-to-other-disk");
        Directory.CreateDirectory(elsewhere);
        Junction(Path.Combine(s.Src, "photos"), elsewhere);
        var one = Precious(s, "photos/2019/a.jpg");
        var two = Precious(s, "hidden/old.txt");
        var extra = Precious(s, "gone.txt");
        var job = await s.Run(Preset("mirror") with { ExcludeHidden = true });
        Assert.True(File.Exists(one));
        Assert.True(File.Exists(two));
        Assert.False(File.Exists(extra));
        Assert.Equal(1, job.GetSnapshot().Stats.LeftOut);
    }

    [Fact]
    public async Task Mirror_refuses_a_source_inside_the_destination_and_mirror_with_move()
    {
        using var s = new Sandbox();
        var f = s.File("a.bin", 100);
        Assert.Equal(JobState.Failed, (await s.Run(Preset("mirror"), dst: s.Root)).State);
        Assert.Equal(JobState.Failed, (await s.Run(Preset("mirror") with { MoveFiles = true })).State);
        Assert.True(File.Exists(f));
    }

    [Fact]
    public async Task Mirror_deletes_nothing_while_files_could_not_be_copied()
    {
        using var s = new Sandbox();
        s.File("ok.bin", 100);
        var renamed = s.File("new-name.bin", 100);
        var old = Precious(s, "old-name.bin");
        using (new FileStream(renamed, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var job = await s.Run(Preset("mirror") with { Retries = 0 });
            Assert.Equal(JobState.CompletedWithErrors, job.State);
            Assert.Contains("Mirror removed nothing", job.Message);
            Assert.True(File.Exists(old));
        }
        Assert.Equal(JobState.Completed, (await s.Run(Preset("mirror"))).State);
        Assert.False(File.Exists(old));
    }

    [Fact]
    public async Task Pause_also_stops_the_deleting()
    {
        using var s = new Sandbox();
        s.File("a.bin", 100);
        for (var i = 0; i < 4000; i++) Precious(s, $"d{i % 20}/{i}.txt");
        var job = Make(s, Preset("mirror"), journal: false);
        var run = job.RunAsync();
        await Until(job, x => x.Stats.FilesDeleted > 0);
        job.Pause();
        await Task.Delay(200);
        var a = job.GetSnapshot().Stats.FilesDeleted;
        await Task.Delay(400);
        Assert.Equal(a, job.GetSnapshot().Stats.FilesDeleted);
        Assert.InRange(a, 1, 3999);
        job.Resume();
        await run;
        Assert.Equal(4000, job.GetSnapshot().Stats.FilesDeleted);
    }

    [Fact]
    public async Task Dry_mirror_counts_what_it_would_delete()
    {
        using var s = new Sandbox();
        s.File("a.bin", 100);
        var x = Precious(s, "x/y.txt");
        var st = (await s.Run(Preset("mirror") with { DryRun = true })).GetSnapshot().Stats;
        Assert.Equal((1, 8), (st.FilesDeleted, st.BytesDeleted));
        Assert.True(File.Exists(x));
    }

    // ---- faithful copies

    [Theory]
    [InlineData("nas")]
    [InlineData("verified")]
    [InlineData("move")]
    [InlineData("backup")]
    public async Task Extra_streams_and_odd_names_arrive(string preset)
    {
        using var s = new Sandbox();
        var f = s.File("a.txt", 3000);
        File.WriteAllText(f + ":note", "written by hand");
        var stamp = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(f, stamp);
        foreach (var name in new[] { "dot.", "dot", "space ", "aux", "deep. /in.txt" })
        {
            var p = @"\\?\" + Path.Combine(s.Src, name);
            Directory.CreateDirectory(p[..p.LastIndexOf('\\')].Replace('/', '\\'));
            if (name.Contains('/')) { p = p.Replace('/', '\\'); Directory.CreateDirectory(p[..p.LastIndexOf('\\')]); }
            File.WriteAllText(p, "I am " + name);
        }
        var job = await s.Run(Preset(preset));
        Assert.Equal(JobState.Completed, job.State);
        Assert.Equal("written by hand", File.ReadAllText(Path.Combine(s.Dst, "a.txt:note")));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(Path.Combine(s.Dst, "a.txt")));
        foreach (var name in new[] { "dot.", "dot", "space ", "aux", @"deep. \in.txt" })
            Assert.Equal("I am " + name.Replace('\\', '/'), File.ReadAllText(@"\\?\" + Path.Combine(s.Dst, name)));
        foreach (var root in new[] { s.Src, s.Dst })   // Windows cannot delete these names without the prefix
            if (Directory.Exists(root)) Directory.Delete(@"\\?\" + root, true);
    }

    [Fact]
    public async Task Left_out_links_and_unfinished_files_are_counted()
    {
        using var s = new Sandbox();
        s.File("a.bin", 100);
        s.File("b.bin" + CopyJob.PartSuffix, 100);
        Directory.CreateDirectory(Path.Combine(s.Root, "x"));
        Junction(Path.Combine(s.Src, "link"), Path.Combine(s.Root, "x"));
        var job = await s.Run(Preset("nas"));
        Assert.Equal(2, job.GetSnapshot().Stats.LeftOut);
        Assert.Contains("2 links or unfinished files left out", job.Message);
    }

    [Fact]
    public async Task Following_a_link_that_leads_back_ends()
    {
        using var s = new Sandbox();
        s.File("d/a.bin", 100);
        Junction(Path.Combine(s.Src, "d", "back"), s.Src);
        var job = await s.Run(Preset("nas") with { FollowJunctions = true }).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(1, job.GetSnapshot().Stats.FilesCopied);
    }

    [Fact]
    public async Task Read_only_destination_is_kept_when_asked()
    {
        using var s = new Sandbox();
        s.File("a.bin", 100);
        var d = Precious(s, "a.bin");
        File.SetAttributes(d, FileAttributes.ReadOnly);
        var job = await s.Run(Preset("nas") with { OverwriteReadOnly = false });
        Assert.Equal(JobState.CompletedWithErrors, job.State);
        Assert.Equal("precious", File.ReadAllText(d));
    }

    // ---- keep both, check, checksum list, report

    [Fact]
    public async Task Keep_both_never_overwrites_and_does_not_pile_up()
    {
        using var s = new Sandbox();
        s.File("a.txt", 100); s.File("a (2).txt", 200); s.File("new.txt", 300);
        Precious(s, "a.txt");
        for (var i = 0; i < 2; i++) Assert.Equal(JobState.Completed, (await s.Run(Preset("nas") with { Overwrite = OverwriteMode.KeepBoth })).State);
        Assert.Equal("precious", File.ReadAllText(Path.Combine(s.Dst, "a.txt")));
        var there = Directory.GetFiles(s.Dst).Select(Sandbox.Hash).ToHashSet();
        Assert.All(Directory.GetFiles(s.Src), f => Assert.Contains(Sandbox.Hash(f), there));
        Assert.Equal(4, Directory.GetFiles(s.Dst).Length);
    }

    [Fact]
    public async Task Check_finds_every_difference_and_writes_nothing()
    {
        using var s = new Sandbox();
        s.File("same.bin", 3 * MB); s.File("missing.bin", 10); s.File("size.bin", 10); var c = s.File("content.bin", 2 * MB);
        await s.Run(Preset("nas"));
        File.Delete(Path.Combine(s.Dst, "missing.bin"));
        File.WriteAllText(Path.Combine(s.Dst, "size.bin"), "x");
        var d = Path.Combine(s.Dst, "content.bin");
        using (var fs = File.OpenWrite(d)) { fs.Position = MB + 5; fs.WriteByte(1); fs.WriteByte(2); fs.WriteByte(3); }
        File.SetLastWriteTimeUtc(d, File.GetLastWriteTimeUtc(c)); // same size, same date
        var job = await s.Run(Preset("nas") with { CheckOnly = true, Mirror = true, MoveFiles = true });
        Assert.Equal(new[] { "content.bin", "missing.bin", "size.bin" }, job.GetErrors().Select(e => e.Path).Order());
        Assert.Equal("3 of 4 files are missing or different", job.Message);
        Assert.False(File.Exists(Path.Combine(s.Dst, "missing.bin")));
        Assert.Equal(4, Directory.GetFiles(s.Src).Length);
    }

    [Theory]
    [InlineData("nas")]
    [InlineData("mirror")]
    public async Task Checksum_list_and_report_name_every_file(string preset)
    {
        using var s = new Sandbox();
        s.File("a.bin", 5000); s.File("sub/b.bin", 40 * MB);
        var report = Path.Combine(s.Root, "report.csv");
        var o = Preset(preset) with { ChecksumFile = true, Hash = HashAlgorithmKind.Sha256 };
        await Make(s, o, false, report).RunAsync();
        void Check(int lists)
        {
            var list = Directory.GetFiles(s.Dst, "DubDeck checksums *.sha256").Order().ToArray();
            Assert.Equal(lists, list.Length);
            var lines = File.ReadAllLines(list[^1]);
            Assert.Equal(2, lines.Length);
            foreach (var l in lines) Assert.Equal(l[..64], Sandbox.Hash(Path.Combine(s.Dst, l[66..])), true);
        }
        Check(1);
        Assert.Contains("Copied,\"sub\\b.bin\",41943040", File.ReadAllText(report));
        await Task.Delay(1100);
        await Make(s, o, false, report).RunAsync(); // nothing to copy: the list is still complete, and Mirror keeps the old one
        Check(2);
        Assert.Contains("Skipped,\"a.bin\"", File.ReadAllText(report));
    }

    // ---- the disk goes away

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Copy_survives_a_place_that_disappears_for_a_while(bool source)
    {
        using var s = new Sandbox();
        for (var i = 0; i < 40; i++) s.File($"d{i % 4}/f{i}.bin", MB);
        Directory.CreateDirectory(s.Dst);
        var drive = "QRSTUVW".Select(c => c + ":").First(d => !Directory.Exists(d + "\\"));
        void Subst(string a) { using var p = Process.Start(new ProcessStartInfo("subst", a) { CreateNoWindow = true })!; p.WaitForExit(); }
        CopyJob.OutagePoll = TimeSpan.FromMilliseconds(100);
        Subst($"{drive} \"{(source ? s.Src : s.Dst)}\"");
        try
        {
            var job = new CopyJob(new JobDefinition { Source = source ? drive + "\\" : s.Src, Destination = source ? s.Dst : drive + "\\", Options = Preset("nas") with { BandwidthLimitMBps = 20, Retries = 1 } });
            var run = job.RunAsync();
            await Until(job, x => x.Stats.FilesCopied > 5);
            Subst($"{drive} /D");
            await Until(job, x => x.Message?.Contains("waiting for it") == true);
            await Task.Delay(1000);
            Subst($"{drive} \"{(source ? s.Src : s.Dst)}\"");
            job.SetBandwidth(0);
            await run.WaitAsync(TimeSpan.FromMinutes(1));
            Assert.Equal((JobState.Completed, 40), (job.State, job.GetSnapshot().Stats.FilesCopied));
            s.AssertTreesEqual();
        }
        finally { Subst($"{drive} /D"); }
    }

    [Fact]
    public void Rolling_dates_count_back_from_the_run()
    {
        var f = new PathFilter(new CopyOptions { ModifiedWithinDays = 30 });
        Assert.False(f.IsFileExcluded("a", "a", 1, DateTime.UtcNow.AddDays(-29), 0));
        Assert.True(f.IsFileExcluded("a", "a", 1, DateTime.UtcNow.AddDays(-31), 0));
    }

    // ---- crash, open files, rights

    /// <summary>Right size and date, but the content never reached the disk: what a power cut leaves behind.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)] // ended by itself: nothing to doubt
    public async Task Copies_from_just_before_a_crash_are_checked(bool crashed, bool repaired)
    {
        using var s = new Sandbox();
        for (var i = 0; i < 5; i++) s.File($"f{i}.bin", 50_000 + i);
        Assert.Equal(JobState.Completed, await Run(Make(s, Preset("nas"))));
        var hurt = Path.Combine(s.Dst, "f3.bin");
        var date = File.GetLastWriteTimeUtc(hurt);
        File.WriteAllBytes(hurt, new byte[50_003]);
        File.SetLastWriteTimeUtc(hurt, date);
        Directory.CreateDirectory(Path.GetDirectoryName(s.Journal)!);
        File.WriteAllLines(s.Journal, Directory.GetFiles(s.Src).Select(f => new FileInfo(f)).Select(f => $"D\t{f.Name}\t{f.Length}\t{f.LastWriteTimeUtc.Ticks}").Concat(crashed ? [] : ["E"]));

        var job = Make(s, Preset("nas"));
        Assert.Equal(JobState.Completed, await Run(job));
        Assert.Equal(repaired ? 1 : 0, job.GetSnapshot().Stats.FilesCopied);
        Assert.Equal(repaired, File.ReadAllBytes(hurt).SequenceEqual(File.ReadAllBytes(Path.Combine(s.Src, "f3.bin"))));
    }

    [Fact]
    public async Task A_stopped_run_notes_that_it_ended_by_itself()
    {
        using var s = new Sandbox();
        s.File("big.bin", 60 * MB);
        var job = Make(s, Preset("nas") with { BandwidthLimitMBps = 20 });
        var run = job.RunAsync();
        await Until(job, x => x.Stats.BytesCopied > 5 * MB);
        job.Stop();
        await run;
        Assert.Equal("E", File.ReadLines(s.Journal).Last());
    }

    [Fact]
    public async Task Open_files_come_from_a_shadow_copy_which_is_removed_afterwards()
    {
        using var s = new Sandbox();
        s.File("mail.pst", 300_000); s.File("free.txt", 1000);
        var frozen = Path.Combine(s.Root, "frozen"); // stands in for the frozen disk
        var file = Path.Combine(s.Src, "mail.pst");
        var under = Path.Combine(frozen, file[3..]);
        Directory.CreateDirectory(Path.GetDirectoryName(under)!);
        File.Copy(file, under);
        var removed = new List<string>(); var made = 0;
        var job = Make(s, Preset("nas"));
        job.Shadows.Allowed = true; job.Shadows.Make = _ => { made++; return (frozen, "id-1"); }; job.Shadows.Remove = removed.Add;
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(JobState.Completed, await Run(job));
        Assert.Equal(File.ReadAllBytes(under), File.ReadAllBytes(Path.Combine(s.Dst, "mail.pst")));
        Assert.Equal((1, "id-1"), (made, string.Join(",", removed)));
        Assert.False(File.Exists(s.Journal + ".shadows"));
    }

    [Fact]
    public async Task An_open_file_without_administrator_rights_says_what_to_do()
    {
        using var s = new Sandbox();
        var file = s.File("mail.pst", 3000);
        var job = Make(s, Preset("nas") with { Retries = 1 });
        job.Shadows.Allowed = false;
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(JobState.CompletedWithErrors, await Run(job));
        Assert.Contains("administrator", job.GetErrors().Single().Message);
    }

    [Fact]
    public async Task Permissions_really_arrive_and_a_missing_owner_is_reported()
    {
        using var s = new Sandbox();
        var file = new FileInfo(s.File("a.txt", 1000));
        var guests = new System.Security.Principal.SecurityIdentifier("S-1-5-32-546");
        var sec = file.GetAccessControl();
        sec.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(guests, System.Security.AccessControl.FileSystemRights.Read, System.Security.AccessControl.AccessControlType.Allow));
        file.SetAccessControl(sec);
        var job = Make(s, Preset("nas") with { CopyAcls = true, CopyOwner = true });
        await Run(job);
        var rules = new FileInfo(Path.Combine(s.Dst, "a.txt")).GetAccessControl().GetAccessRules(true, false, typeof(System.Security.Principal.SecurityIdentifier));
        Assert.Contains(rules.Cast<System.Security.AccessControl.FileSystemAccessRule>(), r => r.IdentityReference.Equals(guests));
        Assert.Equal(!Environment.IsPrivilegedProcess, job.GetErrors().Any(e => e.Message.Contains("administrator")));
    }

    [Fact]
    public async Task Move_keeps_the_read_only_mark()
    {
        using var s = new Sandbox();
        var f = s.File("a.txt", 5000);
        File.SetAttributes(f, FileAttributes.ReadOnly);
        Assert.Equal(JobState.Completed, await Run(Make(s, Preset("move") with { Verify = VerifyMode.Quick })));
        var d = Path.Combine(s.Dst, "a.txt");
        Assert.True(!File.Exists(f) && File.GetAttributes(d).HasFlag(FileAttributes.ReadOnly));
        File.SetAttributes(d, FileAttributes.Normal);
    }

    private static async Task<JobState> Run(CopyJob job) { await job.RunAsync(); return job.State; }
}
