using DubDeck.Core;

namespace DubDeck.Tests;

public class CopyJobTests
{
    [Fact]
    public async Task Copies_tree_exactly_with_full_verification()
    {
        using var s = new Sandbox();
        s.File("empty.bin", 0);
        s.File("one.bin", 1);
        s.File("odd.bin", 4095);
        s.File("a/b/c/mb.bin", 1024 * 1024 + 7);
        s.File("a/big.bin", 40L * 1024 * 1024 + 123);
        s.File("ünïcødé/файл 日本.txt", 5000);
        Directory.CreateDirectory(Path.Combine(s.Src, "empty-dir", "nested"));
        var ts = new DateTime(2020, 5, 17, 10, 30, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(s.Src, "odd.bin"), ts);

        var job = await s.Run(Opts.Base with { Verify = VerifyMode.Full });

        Assert.Equal(JobState.Completed, job.State);
        s.AssertTreesEqual();
        var st = job.GetSnapshot().Stats;
        Assert.Equal(6, st.FilesCopied);
        Assert.Equal(6, st.FilesVerified);
        Assert.True(Directory.Exists(Path.Combine(s.Dst, "empty-dir", "nested")));
        Assert.Equal(ts, File.GetLastWriteTimeUtc(Path.Combine(s.Dst, "odd.bin")));
        Assert.Equal(100, job.GetSnapshot().Percent);
    }

    [Theory]
    [InlineData(HashAlgorithmKind.Sha256)]
    [InlineData(HashAlgorithmKind.XxHash128)]
    public async Task Second_run_skips_unchanged_and_recopies_changed(HashAlgorithmKind hash)
    {
        using var s = new Sandbox();
        for (int i = 0; i < 20; i++) s.File($"d{i % 3}/f{i}.dat", 10_000 + i);
        await s.Run(Opts.Base with { Hash = hash, Verify = VerifyMode.Full });

        var changed = s.File("d1/f4.dat", 77_777, seed: 99);
        File.SetLastWriteTimeUtc(changed, DateTime.UtcNow.AddMinutes(5));
        var job2 = await s.Run(Opts.Base with { Hash = hash });

        var st = job2.GetSnapshot().Stats;
        Assert.Equal(1, st.FilesCopied);
        Assert.Equal(19, st.FilesSkipped);
        s.AssertTreesEqual();
    }

    [Fact]
    public async Task Checksum_mode_catches_same_size_same_time_different_content()
    {
        using var s = new Sandbox();
        var src = s.File("x.bin", 100_000, seed: 1);
        await s.Run(Opts.Base);
        var dst = Path.Combine(s.Dst, "x.bin");
        var t = File.GetLastWriteTimeUtc(dst);
        Sandbox.WriteRandom(dst, 100_000, seed: 2); // silent corruption
        File.SetLastWriteTimeUtc(dst, t);

        var quick = await s.Run(Opts.Base);
        Assert.Equal(0, quick.GetSnapshot().Stats.FilesCopied); // size+time can't see it…

        var deep = await s.Run(Opts.Base with { Overwrite = OverwriteMode.Checksum });
        Assert.Equal(1, deep.GetSnapshot().Stats.FilesCopied); // …checksum can
        Assert.Equal(Sandbox.Hash(src), Sandbox.Hash(dst));
    }

    [Fact]
    public async Task Mirror_removes_extras_but_keeps_excluded_and_filtered_files()
    {
        using var s = new Sandbox();
        s.File("keep.txt", 10);
        s.File("sub/keep2.txt", 10);
        s.File("big-filtered.bin", 5000);
        await s.Run(Opts.Base);
        Directory.CreateDirectory(Path.Combine(s.Dst, "old", "deeper"));
        File.WriteAllText(Path.Combine(s.Dst, "old", "deeper", "stale.txt"), "x");
        File.WriteAllText(Path.Combine(s.Dst, "stale.txt"), "x");
        File.WriteAllText(Path.Combine(s.Dst, "notes.keep"), "user file excluded by pattern");

        var job = await s.Run(Opts.Base with { Mirror = true, Exclude = new() { "*.keep" }, MaxSizeBytes = 1000 });

        Assert.Equal(JobState.Completed, job.State);
        Assert.False(File.Exists(Path.Combine(s.Dst, "stale.txt")));
        Assert.False(Directory.Exists(Path.Combine(s.Dst, "old")));
        Assert.True(File.Exists(Path.Combine(s.Dst, "notes.keep")));        // excluded pattern: never purged
        Assert.True(File.Exists(Path.Combine(s.Dst, "big-filtered.bin")));  // exists in source: never purged
        Assert.True(File.Exists(Path.Combine(s.Dst, "sub", "keep2.txt")));
        Assert.Equal(2, job.GetSnapshot().Stats.FilesDeleted);
    }

    [Fact]
    public async Task Mirror_refuses_to_wipe_destination_when_source_is_empty()
    {
        using var s = new Sandbox();
        Directory.CreateDirectory(s.Dst);
        File.WriteAllText(Path.Combine(s.Dst, "precious.txt"), "do not delete");
        var job = await s.Run(Opts.Base with { Mirror = true });
        Assert.True(File.Exists(Path.Combine(s.Dst, "precious.txt")));
        Assert.Equal(JobState.CompletedWithErrors, job.State);
    }

    [Fact]
    public async Task Move_deletes_source_only_after_verified_copy()
    {
        using var s = new Sandbox();
        s.File("m/1.bin", 3_000_000);
        s.File("m/2.bin", 10);
        var hash = Sandbox.Hash(Path.Combine(s.Src, "m", "1.bin"));
        var job = await s.Run(Opts.Base with { MoveFiles = true, Verify = VerifyMode.Full });
        Assert.Equal(JobState.Completed, job.State);
        Assert.Empty(Directory.EnumerateFiles(s.Src, "*", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(Path.Combine(s.Src, "m")));
        Assert.Equal(hash, Sandbox.Hash(Path.Combine(s.Dst, "m", "1.bin")));
    }

    [Fact]
    public async Task Dry_run_writes_nothing()
    {
        using var s = new Sandbox();
        s.File("a.txt", 100);
        s.File("b/c.txt", 100);
        var job = await s.Run(Opts.Base with { DryRun = true });
        Assert.False(Directory.Exists(s.Dst));
        Assert.Equal(2, job.GetSnapshot().Stats.FilesCopied);
    }

    [Fact]
    public async Task Filters_include_exclude_and_excluded_directories()
    {
        using var s = new Sandbox();
        s.File("doc.txt", 10);
        s.File("img.jpg", 10);
        s.File("tmp/skip.txt", 10);
        s.File("deep/x/keep.txt", 10);
        s.File("deep/x/skip.log", 10);
        var job = await s.Run(Opts.Base with
        {
            Include = new() { "*.txt" },
            ExcludeDirectories = new() { "tmp" },
        });
        Assert.True(File.Exists(Path.Combine(s.Dst, "doc.txt")));
        Assert.True(File.Exists(Path.Combine(s.Dst, "deep", "x", "keep.txt")));
        Assert.False(File.Exists(Path.Combine(s.Dst, "img.jpg")));
        Assert.False(File.Exists(Path.Combine(s.Dst, "tmp", "skip.txt")));
        Assert.False(File.Exists(Path.Combine(s.Dst, "deep", "x", "skip.log")));
        Assert.Equal(2, job.GetSnapshot().Stats.FilesCopied);
    }

    [Fact]
    public async Task Destination_inside_source_is_rejected()
    {
        using var s = new Sandbox();
        s.File("a.txt", 10);
        var job = await s.Run(Opts.Base, dst: Path.Combine(s.Src, "backup"));
        Assert.Equal(JobState.Failed, job.State);
        Assert.Contains("inside the source", job.Message);
    }

    [Fact]
    public async Task Missing_source_fails_cleanly()
    {
        using var s = new Sandbox();
        var job = await s.Run(Opts.Base, src: Path.Combine(s.Root, "nope"));
        Assert.Equal(JobState.Failed, job.State);
    }

    [Fact]
    public async Task Single_file_source_copies_into_destination_folder()
    {
        using var s = new Sandbox();
        var f = s.File("only.bin", 12345);
        var job = await s.Run(Opts.Base, src: f);
        Assert.Equal(JobState.Completed, job.State);
        Assert.Equal(Sandbox.Hash(f), Sandbox.Hash(Path.Combine(s.Dst, "only.bin")));
    }

    [Fact]
    public async Task Locked_source_file_is_retried_until_released()
    {
        using var s = new Sandbox();
        var p = s.File("locked.bin", 50_000);
        var holder = new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        _ = Task.Delay(700).ContinueWith(_ => holder.Dispose());
        var job = await s.Run(Opts.Base with { Retries = 8, RetryDelayMs = 150 });
        if (!OperatingSystem.IsWindows()) return; // FileShare.None is advisory elsewhere
        Assert.Equal(JobState.Completed, job.State);
        Assert.True(job.GetSnapshot().Stats.Retries >= 1);
        s.AssertTreesEqual();
    }

    [Fact]
    public async Task Permanently_locked_file_fails_without_stopping_the_job()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var s = new Sandbox();
        s.File("ok.bin", 1000);
        var p = s.File("locked.bin", 1000);
        using var holder = new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var job = await s.Run(Opts.Base with { Retries = 2, RetryDelayMs = 50 });
        Assert.Equal(JobState.CompletedWithErrors, job.State);
        Assert.Equal(1, job.GetSnapshot().Stats.FilesFailed);
        Assert.True(File.Exists(Path.Combine(s.Dst, "ok.bin")));
        Assert.Single(job.GetErrors());
        Assert.Empty(Directory.EnumerateFiles(s.Dst, "*" + CopyJob.PartSuffix));
    }

    [Fact]
    public async Task Retry_pass_reattempts_only_failed_files_and_reports_recovery()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var s = new Sandbox();
        s.File("ok.bin", 1000);
        var p = s.File("locked.bin", 2000);
        var holder = new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var job = await s.Run(Opts.Base with { Retries = 1, RetryDelayMs = 50 });
        Assert.Equal(JobState.CompletedWithErrors, job.State);
        Assert.Equal(1, job.GetSnapshot().Stats.FilesFailed);
        var failed = job.GetErrors().Select(e => e.Path).Distinct().ToArray();
        Assert.Contains("locked.bin", failed);

        holder.Dispose(); // the lock clears, as a transient failure would

        var retry = new CopyJob(new JobDefinition { Source = s.Src, Destination = s.Dst, Options = Opts.Base },
            new JobPaths(null, null), null, failed);
        await retry.RunAsync().WaitAsync(TimeSpan.FromMinutes(1));

        var rs = retry.GetSnapshot();
        Assert.Equal(JobState.Completed, retry.State);
        Assert.True(rs.IsRetry);
        Assert.Equal(1, rs.Stats.FilesFound);   // only the one previously-failed file
        Assert.Equal(1, rs.Stats.FilesCopied);
        Assert.Contains("recovered", retry.Message);
        s.AssertTreesEqual();
    }

    [Fact]
    public async Task Readonly_destination_is_overwritten_and_attributes_copied()
    {
        using var s = new Sandbox();
        var p = s.File("ro.txt", 100, seed: 1);
        File.SetAttributes(p, FileAttributes.ReadOnly);
        await s.Run(Opts.Base);
        var d = Path.Combine(s.Dst, "ro.txt");
        Assert.True(new FileInfo(d).IsReadOnly);

        File.SetAttributes(p, FileAttributes.Normal);
        Sandbox.WriteRandom(p, 200, 2);
        File.SetAttributes(p, FileAttributes.ReadOnly);
        var job = await s.Run(Opts.Base);
        Assert.Equal(JobState.Completed, job.State);
        Assert.Equal(Sandbox.Hash(p), Sandbox.Hash(d));
    }

    [Fact]
    public async Task Long_paths_over_260_chars_work()
    {
        using var s = new Sandbox();
        var seg = new string('d', 60);
        var rel = Path.Combine(seg, seg, seg, seg, seg, "file-with-a-long-name.bin");
        s.File(rel, 2048);
        Assert.True(Path.Combine(s.Dst, rel).Length > 260);
        var job = await s.Run(Opts.Base with { Verify = VerifyMode.Full });
        Assert.Equal(JobState.Completed, job.State);
        s.AssertTreesEqual();
    }

    [Fact]
    public async Task Pause_freezes_progress_and_resume_finishes()
    {
        using var s = new Sandbox();
        s.File("big.bin", 120L * 1024 * 1024);
        var job = new CopyJob(new JobDefinition { Source = s.Src, Destination = s.Dst, Options = Opts.Base with { BandwidthLimitMBps = 60 } });
        var run = job.RunAsync();
        await Task.Delay(600);
        job.Pause();
        await Task.Delay(300); // let in-flight chunk land
        long a = job.GetSnapshot().Stats.BytesCopied;
        await Task.Delay(1000);
        long b = job.GetSnapshot().Stats.BytesCopied;
        Assert.Equal(JobState.Paused, job.State);
        Assert.Equal(a, b);
        Assert.True(a > 0);
        job.Resume();
        job.SetBandwidth(0);
        await run.WaitAsync(TimeSpan.FromMinutes(2));
        Assert.Equal(JobState.Completed, job.State);
        s.AssertTreesEqual();
    }

    [Fact]
    public async Task Stop_then_rerun_resumes_partial_large_file()
    {
        using var s = new Sandbox();
        long size = 160L * 1024 * 1024;
        s.File("huge.bin", size);
        var o = Opts.Base with { BandwidthLimitMBps = 80, Verify = VerifyMode.Full };
        var job = new CopyJob(new JobDefinition { Source = s.Src, Destination = s.Dst, Options = o }, new JobPaths(s.Journal, null));
        var run = job.RunAsync();
        await Task.Delay(1200);
        job.Stop();
        await run;
        Assert.Equal(JobState.Stopped, job.State);
        var part = Path.Combine(s.Dst, "huge.bin" + CopyJob.PartSuffix);
        Assert.True(File.Exists(part));
        long already = new FileInfo(part).Length;
        Assert.True(already > 0 && already < size);

        var job2 = await s.Run(o with { BandwidthLimitMBps = 0 }, journal: true);
        Assert.Equal(JobState.Completed, job2.State);
        Assert.True(job2.GetSnapshot().Stats.BytesCopied < size, "second run should only copy the remainder");
        s.AssertTreesEqual();
        Assert.False(File.Exists(s.Journal)); // cleaned after success
    }

    [Fact]
    public async Task Source_changed_during_copy_is_detected_and_recopied()
    {
        using var s = new Sandbox();
        var p = s.File("live.bin", 60L * 1024 * 1024, seed: 5);
        // A live writer that already holds the file open (e.g. a log being appended), the realistic
        // case. It allows readers, so the copy engine can still read it, but it grows mid-copy.
        using var writer = new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        var job = new CopyJob(new JobDefinition { Source = s.Src, Destination = s.Dst, Options = Opts.Base with { BandwidthLimitMBps = 60, Retries = 5 } });
        var run = job.RunAsync();
        await Task.Delay(400);
        writer.Seek(0, SeekOrigin.End); writer.Write(new byte[4096]); writer.Flush(true);
        writer.Dispose();
        job.SetBandwidth(0);
        await run.WaitAsync(TimeSpan.FromMinutes(2));
        Assert.Equal(JobState.Completed, job.State);
        Assert.True(job.GetSnapshot().Stats.Retries >= 1);
        s.AssertTreesEqual();
    }

    [Fact]
    public async Task Live_thread_and_bandwidth_tuning_is_safe()
    {
        using var s = new Sandbox();
        for (int i = 0; i < 400; i++) s.File($"t/{i % 20}/f{i}.bin", 20_000 + i);
        var job = new CopyJob(new JobDefinition { Source = s.Src, Destination = s.Dst, Options = Opts.Base with { Threads = 4 } });
        var run = job.RunAsync();
        for (int i = 0; i < 20 && !run.IsCompleted; i++)
        {
            job.SetThreads(i % 2 == 0 ? 16 : 1);
            job.SetBandwidth(i % 3 == 0 ? 5 : 0);
            await Task.Delay(20);
        }
        job.SetBandwidth(0);
        await run.WaitAsync(TimeSpan.FromMinutes(2));
        Assert.Equal(JobState.Completed, job.State);
        s.AssertTreesEqual();
    }
}
