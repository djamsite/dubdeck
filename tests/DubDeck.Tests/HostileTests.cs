using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using DubDeck.Core;
using DubDeck.Service;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace DubDeck.Tests;

/// <summary>Sources, destinations and saved files made to do harm. Nothing may be lost, and nothing outside the chosen folders touched.</summary>
public class HostileTests
{
    static CopyOptions P(string id) => Presets.Find(id)!.Options with { RetryDelayMs = 50, Retries = 1 };
    static void Cmd(string a) { using var p = Process.Start(new ProcessStartInfo("cmd", "/c " + a) { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!; p.WaitForExit(); }
    static void Junction(string link, string target) { Cmd($"mklink /J \"{link}\" \"{target}\""); Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint)); }
    static void Unlink(string l) { if (Directory.Exists(l) && File.GetAttributes(l).HasFlag(FileAttributes.ReparsePoint)) Directory.Delete(l); }
    static string Put(string p, string text) { Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); return p; }
    static CopyJob J(string s, string d, CopyOptions op, JobPaths? paths = null) => new(new JobDefinition { Source = s, Destination = d, Options = op }, paths);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern uint GetShortPathName(string l, System.Text.StringBuilder s, uint n);
    static string Short(string p) { var b = new System.Text.StringBuilder(300); GetShortPathName(p, b, 300); return Path.GetFileName(b.ToString()); }

    [Theory] [InlineData("move")] [InlineData("verified")]
    public async Task Two_names_that_differ_in_capitals_are_never_merged(string preset)
    {
        using var s = new Sandbox();
        var d = Path.Combine(s.Src, "cs"); Directory.CreateDirectory(d);
        Cmd($"fsutil file setCaseSensitiveInfo \"{d}\" enable");
        File.WriteAllText(Path.Combine(d, "Photo.jpg"), "content ONE"); File.WriteAllText(Path.Combine(d, "photo.jpg"), "content two!");
        if (Directory.GetFiles(d).Length != 2) return; // this Windows does not have the feature
        var j = J(s.Src, s.Dst, P(preset)); await j.RunAsync();
        Assert.Equal(JobState.CompletedWithErrors, j.State);
        Assert.Equal("content ONE", File.ReadAllText(Path.Combine(s.Dst, "cs", "Photo.jpg")));
        Assert.Equal("content two!", File.ReadAllText(Path.Combine(d, "photo.jpg")));
        // "Retry failed" looks at that one file only, and must not overwrite the first one either
        var again = new CopyJob(new JobDefinition { Source = s.Src, Destination = s.Dst, Options = P(preset) }, retryOnly: new[] { @"cs\photo.jpg" }); await again.RunAsync();
        Assert.Equal(preset == "move" ? "content two!" : "content ONE", File.ReadAllText(Path.Combine(s.Dst, "cs", "Photo.jpg")));
        Assert.True(File.Exists(Path.Combine(d, "photo.jpg")) || preset == "move");
    }

    [Theory] [InlineData("nas")] [InlineData("move")]
    public async Task A_short_name_does_not_overwrite_another_file(string preset)
    {
        using var s = new Sandbox();
        var user = Put(Path.Combine(s.Dst, "Important document.txt"), "users own data");
        var sn = Short(user); if (!sn.Contains('~')) return; // this disk makes no short names
        var f = Put(Path.Combine(s.Src, sn), "from the stick, other size");
        var j = J(s.Src, s.Dst, P(preset)); await j.RunAsync();
        Assert.Equal("users own data", File.ReadAllText(user)); Assert.True(File.Exists(f)); Assert.Equal(1, j.GetSnapshot().Stats.FilesFailed);
    }

    [Theory] [InlineData(1)] [InlineData(8)]
    public async Task Move_keeps_both_a_short_name_and_its_long_name(int threads)
    {
        using var s = new Sandbox();
        var probe = Put(Path.Combine(s.Dst, "Important document.txt"), "x"); var sn = Short(probe); File.Delete(probe); if (!sn.Contains('~')) return;
        Put(Path.Combine(s.Src, sn), "ONE"); Put(Path.Combine(s.Src, "Important document.txt"), "number two");
        await J(s.Src, s.Dst, P("move") with { Threads = threads, AdaptiveConcurrency = false }).RunAsync();
        var all = Directory.GetFiles(s.Src).Concat(Directory.GetFiles(s.Dst)).Select(File.ReadAllText).ToList();
        Assert.Contains("ONE", all); Assert.Contains("number two", all);
    }

    [Fact] public async Task Move_keeps_the_source_when_extra_data_is_not_at_the_destination()
    {
        using var s = new Sandbox();
        var f = s.File("a.txt", 3000); Directory.CreateDirectory(s.Dst); File.Copy(f, Path.Combine(s.Dst, "a.txt"));
        var t = File.GetLastWriteTimeUtc(f); File.WriteAllText(f + ":note", "only here"); File.SetLastWriteTimeUtc(f, t);
        var j = J(s.Src, s.Dst, P("move")); await j.RunAsync();
        Assert.Equal("only here", File.ReadAllText(f + ":note")); Assert.Equal(JobState.CompletedWithErrors, j.State);
    }

    [Fact] public async Task Move_keeps_the_source_when_extra_data_cannot_be_read()
    {
        using var s = new Sandbox();
        var f = s.File("a.txt", 3000); File.WriteAllText(f + ":note", "only here"); File.WriteAllText(f + ":zz", "second");
        using (new FileStream(f + ":note", FileMode.Open, FileAccess.Read, FileShare.Delete)) { var j = J(s.Src, s.Dst, P("move")); await j.RunAsync(); Assert.Equal(JobState.CompletedWithErrors, j.State); }
        Assert.Equal("only here", File.ReadAllText(f + ":note"));
    }

    [Theory] [InlineData("move")] [InlineData("nas")]
    public async Task Move_takes_extra_data_along(string preset)
    {
        using var s = new Sandbox();
        var f = s.File("a.txt", 3000); File.WriteAllText(f + ":note", "keep me"); File.WriteAllText(f + ":Zone.Identifier", "[ZoneTransfer]"); File.SetAttributes(f, FileAttributes.ReadOnly);
        var j = J(s.Src, s.Dst, P(preset) with { MoveFiles = true }); await j.RunAsync();
        Assert.Equal(JobState.Completed, j.State); Assert.False(File.Exists(f)); Assert.Equal("keep me", File.ReadAllText(Path.Combine(s.Dst, "a.txt:note")));
    }

    [Fact] public async Task Check_tells_about_extra_data()
    {
        using var s = new Sandbox();
        var f = s.File("a.txt", 3000); await s.Run(P("nas")); File.WriteAllText(f + ":note", "x");
        var j = J(s.Src, s.Dst, P("nas") with { CheckOnly = true }); await j.RunAsync(); Assert.Contains("extra file data", j.Message);
    }

    [Theory] [InlineData("nas")] [InlineData("verified")]
    public async Task With_special_rights_links_in_the_destination_are_not_followed(string preset)
    {
        using var s = new Sandbox();
        s.File("sub/x.dll", 100); s.File("sub/deep/new.bin", 100); s.File("ok.bin", 100);
        var outside = Path.Combine(s.Root, "protected"); var v = Put(Path.Combine(outside, "x.dll"), "victim");
        Directory.CreateDirectory(s.Dst); var l = Path.Combine(s.Dst, "sub"); Junction(l, outside);
        var j = J(s.Src, s.Dst, P(preset)); j.Strict = true; await j.RunAsync();
        Assert.Equal("victim", File.ReadAllText(v)); Assert.Single(Directory.GetFileSystemEntries(outside));
        Assert.True(File.Exists(Path.Combine(s.Dst, "ok.bin"))); Assert.Equal(JobState.CompletedWithErrors, j.State);
        // Without special rights a link the user made on purpose still works, and is mentioned
        j = J(s.Src, s.Dst, P(preset)); j.Strict = false; await j.RunAsync();
        Assert.Equal(JobState.Completed, j.State); Assert.Equal(100, new FileInfo(v).Length); Assert.Contains(j.GetLog(500, LogLevel.Warn), x => x.Message.Contains("is a link to"));
        Unlink(l);
    }

    [Theory] [InlineData("nas")] [InlineData("move")] [InlineData("verified")]
    public async Task With_special_rights_normal_jobs_still_work(string preset)
    {
        using var s = new Sandbox();
        s.File("a/b/c.bin", 5000); s.File("d.bin", 3 << 20); s.File("e.txt", 10); var want = Directory.GetFiles(s.Src, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(s.Src, f), Sandbox.Hash);
        var j = J(s.Src, s.Dst, P(preset)); j.Strict = true; await j.RunAsync();
        Assert.Equal(JobState.Completed, j.State); foreach (var (r, h) in want) Assert.Equal(h, Sandbox.Hash(Path.Combine(s.Dst, r)));
        if (preset == "move") Assert.Empty(Directory.GetFileSystemEntries(s.Src));
    }

    [Theory] [InlineData("nas")] [InlineData("verified")]
    public async Task A_planted_unfinished_file_is_replaced_not_followed(string preset)
    {
        using var s = new Sandbox();
        s.File("big.bin", 2 << 20); var v = Put(Path.Combine(s.Root, "protected", "v.txt"), "victim"); Directory.CreateDirectory(s.Dst);
        var part = Path.Combine(s.Dst, "big.bin.dubpart"); try { File.CreateSymbolicLink(part, v); } catch (IOException) { Cmd($"mklink /H \"{part}\" \"{v}\""); }
        var j = J(s.Src, s.Dst, P(preset)); await j.RunAsync();
        Assert.Equal("victim", File.ReadAllText(v)); s.AssertTreesEqual();
    }

    [Fact] public async Task Mirror_does_not_delete_through_a_swapped_folder()
    {
        using var s = new Sandbox();
        s.File("a.bin", 100); string one = Path.Combine(s.Dst, "0"), two = Path.Combine(s.Dst, "zz"), outside = Path.Combine(s.Root, "protected");
        foreach (var d in new[] { one, two, outside }) for (int i = 0; i < 2000; i++) Put(Path.Combine(d, $"{i}.txt"), "x");
        var j = J(s.Src, s.Dst, P("mirror")); var run = j.RunAsync();
        while (Directory.GetFiles(one).Length == 2000 && Directory.GetFiles(two).Length == 2000 && !run.IsCompleted) { }
        var later = Directory.GetFiles(one).Length == 2000 ? one : two; bool moved = false;
        for (int k = 0; k < 500 && !moved; k++) try { Directory.Move(later, Path.Combine(s.Root, "aside")); moved = true; } catch (IOException) { }
        if (moved) Junction(later, outside);
        await run;
        Assert.Equal(2000, Directory.GetFiles(outside).Length); if (moved) Assert.Equal(JobState.CompletedWithErrors, j.State);
        Unlink(later);
    }

    [Fact] public async Task Mirror_deletes_one_name_of_a_hard_link()
    {
        using var s = new Sandbox(); s.File("a.bin", 100); var keep = Put(Path.Combine(s.Root, "elsewhere", "keep.txt"), "mine"); Directory.CreateDirectory(Path.Combine(s.Dst, "old"));
        var extra = Path.Combine(s.Dst, "old", "extra.txt"); Cmd($"mklink /H \"{extra}\" \"{keep}\""); Assert.True(File.Exists(extra)); File.SetAttributes(extra, FileAttributes.ReadOnly);
        var j = J(s.Src, s.Dst, P("mirror")); await j.RunAsync();
        Assert.Equal(JobState.Completed, j.State); Assert.False(Directory.Exists(Path.Combine(s.Dst, "old"))); Assert.Equal("mine", File.ReadAllText(keep)); File.SetAttributes(keep, 0);
    }

    [Fact] public async Task Move_does_not_delete_through_a_swapped_folder()
    {
        for (int n = 0; n < 10; n++)
        {
            using var s = new Sandbox(); var v = Put(Path.Combine(s.Root, "protected", "v.bin"), new string('V', 1000)); var t = File.GetLastWriteTimeUtc(v);
            var bait = Put(Path.Combine(s.Src, "sub", "v.bin"), new string('A', 1000)); File.SetLastWriteTimeUtc(bait, t);
            var link = Path.Combine(s.Root, "ready"); Junction(link, Path.GetDirectoryName(v)!);
            var end = Path.Combine(s.Dst, "sub", "v.bin"); var sub = Path.Combine(s.Src, "sub"); bool stop = false;
            var a = new Thread(() => { while (!stop) if (File.Exists(end)) { try { Directory.Move(sub, Path.Combine(s.Root, "aside")); Directory.Move(link, sub); } catch { } return; } }); a.Start();
            await J(s.Src, s.Dst, P("move")).RunAsync(); stop = true; a.Join();
            Assert.True(File.Exists(v)); Unlink(link); Unlink(sub);
        }
    }

    [Fact] public async Task Move_through_a_link_keeps_the_files_outside()
    {
        using var s = new Sandbox();
        s.File("a.bin", 100); var v = Put(Path.Combine(s.Root, "documents", "mine.txt"), "mine"); var l = Path.Combine(s.Src, "l"); Junction(l, Path.GetDirectoryName(v)!);
        var j = J(s.Src, s.Dst, P("move") with { FollowJunctions = true }); await j.RunAsync();
        Assert.Equal("mine", File.ReadAllText(v)); Assert.Equal("mine", File.ReadAllText(Path.Combine(s.Dst, "l", "mine.txt"))); Unlink(l);
    }

    [Theory] [InlineData("")] [InlineData("sub/")]
    public async Task One_impossible_date_does_not_block_its_folder(string dir)
    {
        using var s = new Sandbox();
        for (int i = 0; i < 5; i++) s.File($"{dir}f{i}.bin", 100);
        var f = s.File($"{dir}bad.bin", 100); long t = 0x7000000000000000;
        using (var h = File.OpenHandle(f, FileMode.Open, FileAccess.ReadWrite)) Assert.True(SetFileTime(h, 0, 0, ref t));
        var j = J(s.Src, s.Dst, P("nas")); await j.RunAsync();
        Assert.Equal(JobState.CompletedWithErrors, j.State); Assert.Equal(5, j.GetSnapshot().Stats.FilesCopied); Assert.Contains(j.GetErrors(), e => e.Path.EndsWith("bad.bin"));
    }
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetFileTime(Microsoft.Win32.SafeHandles.SafeFileHandle h, IntPtr c, IntPtr a, ref long w);

    [Fact] public async Task A_folder_with_its_own_name_inside_does_not_land_on_itself()
    {
        using var s = new Sandbox();
        var root = Path.Combine(s.Root, "photos"); var f = Put(Path.Combine(root, "list.txt"), "ORIGINAL"); var inner = Put(Path.Combine(root, "photos", "list.txt"), "the inner one");
        var j = J(root, s.Root, P("verified")); await j.RunAsync();
        Assert.Equal(JobState.Failed, j.State); Assert.Equal("ORIGINAL", File.ReadAllText(f));
        File.Delete(inner); Directory.Delete(Path.GetDirectoryName(inner)!);
        j = J(root, s.Root, P("verified")); await j.RunAsync(); // without it this is a normal copy
        Assert.Equal(JobState.Completed, j.State); Assert.Equal("ORIGINAL", File.ReadAllText(Path.Combine(s.Root, "list.txt")));
    }

    [Fact] public async Task Copied_permissions_hold_from_the_first_file_on()
    {
        using var s = new Sandbox();
        var everyone = new SecurityIdentifier("S-1-1-0"); var me = WindowsIdentity.GetCurrent().User!; var both = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        s.File("secret/salary.txt", 5000); s.File("zbig.bin", 40 << 20);
        var ac = new DirectorySecurity(); ac.SetAccessRuleProtection(true, false); ac.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.Modify, both, 0, AccessControlType.Allow)); new DirectoryInfo(Path.Combine(s.Src, "secret")).SetAccessControl(ac);
        var dd = Directory.CreateDirectory(s.Dst); var da = dd.GetAccessControl(); da.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.Read, both, 0, AccessControlType.Allow)); dd.SetAccessControl(da);
        static string Rights(string p) => new DirectoryInfo(p).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        var copy = Path.Combine(s.Dst, "secret");
        var j = J(s.Src, s.Dst, P("nas") with { CopyAcls = true, BandwidthLimitMBps = 10 }); var run = j.RunAsync();
        while (j.GetSnapshot().Stats.FilesCopied < 1 && !run.IsCompleted) await Task.Delay(20);
        Assert.DoesNotContain(";WD)", Rights(copy)); j.Stop(); await run; Assert.DoesNotContain(";WD)", Rights(copy));
        j = J(s.Src, s.Dst, P("nas") with { CopyAcls = true }); await j.RunAsync();
        Assert.Equal(Rights(Path.Combine(s.Src, "secret")), Rights(copy)); Assert.Equal(Rights(Path.Combine(s.Src, "secret", "salary.txt")), Rights(Path.Combine(copy, "salary.txt")));
    }

    [Fact] public async Task Move_checks_every_byte_of_an_unfinished_copy()
    {
        using var s = new Sandbox(); const int MB = 1 << 20;
        var f = s.File("big.bin", 100 * MB); var date = File.GetLastWriteTimeUtc(f); var h = Sandbox.Hash(f);
        Directory.CreateDirectory(s.Dst); var part = Path.Combine(s.Dst, "big.bin.dubpart"); File.Copy(f, part);
        using (var w = File.OpenWrite(part)) { w.Position = 17L * MB + 5; w.Write(new byte[100]); w.SetLength(80 * MB); }
        Put(s.Journal, $"P\tbig.bin\t{100 * MB}\t{date.Ticks}\t{80 * MB}\nE\n");
        await J(s.Src, s.Dst, P("nas") with { MoveFiles = true }, new JobPaths(s.Journal, null)).RunAsync();
        Assert.Equal(h, Sandbox.Hash(Path.Combine(s.Dst, "big.bin"))); Assert.False(File.Exists(f));
    }

    [Theory] [InlineData(OverwriteMode.Never)] [InlineData(OverwriteMode.KeepBoth)]
    public async Task A_file_that_appears_during_the_copy_is_kept(OverwriteMode m)
    {
        using var s = new Sandbox(); s.File("a.bin", 20 << 20);
        var j = J(s.Src, s.Dst, P("nas") with { Overwrite = m, BandwidthLimitMBps = 15 }); var run = j.RunAsync();
        while (j.GetSnapshot().Stats.BytesCopied < (3 << 20)) await Task.Delay(10);
        var mine = Put(Path.Combine(s.Dst, "a.bin"), "made by the user meanwhile"); await run;
        Assert.Equal("made by the user meanwhile", File.ReadAllText(mine)); Assert.Equal(JobState.CompletedWithErrors, j.State);
    }

    [Fact] public async Task A_file_name_is_not_a_formula()
    {
        using var s = new Sandbox(); s.File("=1+1", 10); s.File("'quoted'", 10); s.File("-x.txt", 10); var r = Path.Combine(s.Root, "r.csv");
        await J(s.Src, s.Dst, P("nas"), new JobPaths(null, null, r)).RunAsync();
        Assert.DoesNotContain("\"=", File.ReadAllText(r)); Assert.DoesNotContain("\"-", File.ReadAllText(r));
        Assert.Equal(new[] { "'quoted'", "-x.txt", "=1+1" }, ReportTable.Read(r).Select(x => x.Path).Order(StringComparer.Ordinal));
        Assert.Contains("\"'=1+1\"", Facade.ErrorsCsv(new[] { new FileError(DateTime.UtcNow, "=1+1", ErrorKind.Permanent, "x", 1) }));
    }

    [Fact] public void Filters_stay_fast()
    {
        var f = new PathFilter(new CopyOptions { Exclude = new() { "*a*a*a*a*a*a*b", "x?z*", "**/tmp/*" } }); var sw = Stopwatch.StartNew();
        Assert.False(f.IsFileExcluded(new string('a', 250), "x", 1, DateTime.UtcNow, 0)); Assert.True(sw.ElapsedMilliseconds < 500);
        Assert.True(f.IsFileExcluded("xyz1", "xyz1", 1, DateTime.UtcNow, 0)); Assert.True(f.IsFileExcluded("q", @"a\tmp\q", 1, DateTime.UtcNow, 0));
    }

    [Fact] public void Only_our_own_shadow_copies_are_removed()
    {
        using var s = new Sandbox(); var n = Put(Path.Combine(s.Root, "j.shadows"), "{of-somebody-else}\n{ours}\n"); var gone = new List<string>();
        new Snapshots(n, _ => { }) { Allowed = true, Remove = gone.Add, Ours = id => id == "{ours}", Mark = (_, _) => { } }.CleanUp(); Assert.Equal(new[] { "{ours}" }, gone);
    }

    // ---------------------------------------------------------------- the server and its saved files

    static JobManager Manager(string dir) => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["DubDeck:DataDir"] = dir }).Build(), NullLogger<JobManager>.Instance);

    [Fact] public void Job_ids_do_not_reach_other_files_and_an_empty_key_is_replaced()
    {
        using var s = new Sandbox(); var data = Path.Combine(s.Root, "data"); var victim = Put(Path.Combine(s.Root, "v.log"), "x");
        Put(Path.Combine(data, "settings.json"), "{\"apiKey\":\"\"}");
        Put(Path.Combine(data, "jobs.json"), "[{\"definition\":{\"id\":\"..\\\\..\\\\v\",\"source\":\"a\",\"destination\":\"b\",\"options\":{}}}]");
        using var m = Manager(data);
        Assert.True(m.Settings.ApiKey.Length >= 40); Assert.Empty(m.All());
        Assert.Throws<KeyNotFoundException>(() => m.Delete(@"..\..\v")); Assert.Throws<KeyNotFoundException>(() => m.GetErrors(@"..\..\v")); Assert.Throws<KeyNotFoundException>(() => m.GetLog(@"..\..\v", 5, LogLevel.Info));
        Assert.True(File.Exists(victim)); var old = m.Settings.ApiKey; m.NewKey(); Assert.NotEqual(old, m.Settings.ApiKey);
    }

    [Fact] public async Task Waiting_jobs_can_be_held_back()
    {
        using var s = new Sandbox(); s.File("a.bin", 10); var data = Path.Combine(s.Root, "data");
        Put(Path.Combine(data, "jobs.json"), System.Text.Json.JsonSerializer.Serialize(new[] { new JobRecord { Definition = new JobDefinition { Id = "planted", Source = s.Src, Destination = s.Dst, Options = P("nas") }, ResumeOnStartup = true, Schedule = new JobSchedule(true, DateTime.UtcNow.AddMinutes(-5), null) } }, JobManager.Json));
        using var m = Manager(data); Assert.Single(m.WouldStartByItself); m.StartsByItself = false;
        await m.StartAsync(default); await Task.Delay(1500); Assert.False(Directory.Exists(s.Dst)); await m.StopAsync(default);
    }

    [Fact] public void Switches_are_read_and_taken_out()
    {
        string[] a = ["--require-key", "--urls", "x"]; Assert.True(Guard.TakeSwitch(ref a, "--require-key")); Assert.Equal(new[] { "--urls", "x" }, a);
        a = ["--require-key=true"]; Assert.True(Guard.TakeSwitch(ref a, "--require-key")); a = ["--require-key=false"]; Assert.False(Guard.TakeSwitch(ref a, "--require-key"));
        a = ["--require-key=yes"]; Assert.Throws<ArgumentException>(() => Guard.TakeSwitch(ref a, "--require-key"));
    }

    [Fact] public void The_service_folders_are_closed_to_others()
    {
        using var s = new Sandbox(); var dir = Path.Combine(s.Root, "svc", "DubDeck");
        Assert.False(Guard.LockFolder(dir)); Assert.True(new DirectoryInfo(dir).GetAccessControl().AreAccessRulesProtected); Assert.False(Guard.LockFolder(dir));
        var open = Directory.CreateDirectory(Path.Combine(s.Root, "open")).FullName; Put(Path.Combine(open, "settings.json"), "{}"); Assert.True(Guard.LockFolder(open)); Assert.False(Guard.LockFolder(open));
        var l = Path.Combine(s.Root, "link"); Junction(l, open); Assert.Throws<InvalidOperationException>(() => Guard.LockFolder(l)); Unlink(l);
        Guard.CheckProgramFolder(dir); Guard.CheckProgramFolder(Environment.SystemDirectory);
        var shared = Directory.CreateDirectory(Path.Combine(s.Root, "shared")); var ac = shared.GetAccessControl(); ac.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-5-11"), FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, 0, AccessControlType.Allow)); shared.SetAccessControl(ac);
        Assert.Throws<InvalidOperationException>(() => Guard.CheckProgramFolder(shared.FullName));
    }
}
