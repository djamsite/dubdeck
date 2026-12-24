using System.Diagnostics;
using DubDeck.Core;

namespace DubDeck.Tests;

public class StressTests
{
    [Fact]
    public async Task Many_small_files_across_parallel_jobs()
    {
        using var s = new Sandbox();
        const int perJob = 2500;
        var jobs = new List<(string src, string dst)>();
        for (int j = 0; j < 3; j++)
        {
            var src = Path.Combine(s.Root, $"src{j}");
            for (int i = 0; i < perJob; i++)
            {
                var p = Path.Combine(src, $"d{i % 50}", $"f{i}.bin");
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                Sandbox.WriteRandom(p, 500 + (i * 37) % 9000, i + j * 100000);
            }
            jobs.Add((src, Path.Combine(s.Root, $"dst{j}")));
        }

        var sw = Stopwatch.StartNew();
        var runs = jobs.Select(x => new CopyJob(new JobDefinition { Source = x.src, Destination = x.dst, Options = Opts.Base with { Verify = VerifyMode.Full } }))
            .Select(async job => { await job.RunAsync(); return job; }).ToList();
        var done = await Task.WhenAll(runs).WaitAsync(TimeSpan.FromMinutes(5));
        sw.Stop();

        foreach (var (job, (src, dst)) in done.Zip(jobs))
        {
            Assert.Equal(JobState.Completed, job.State);
            Assert.Equal(perJob, job.GetSnapshot().Stats.FilesCopied);
            s.AssertTreesEqual(src, dst);
        }
    }

    [Fact]
    public async Task Mixed_sizes_with_tiny_memory_budget_and_adaptive_threads()
    {
        using var s = new Sandbox();
        for (int i = 0; i < 6; i++) s.File($"big{i}.bin", (8 + i) * 1024L * 1024);
        for (int i = 0; i < 300; i++) s.File($"small/{i}.txt", i * 13);
        var job = await s.Run(Opts.Base with { MemoryBudgetMB = 16, ChunkSizeKB = 256, PipelineDepth = 3, Threads = 32, Verify = VerifyMode.Full });
        Assert.Equal(JobState.Completed, job.State);
        s.AssertTreesEqual();
    }
}

public class UnitTests
{
    [Theory]
    [InlineData("*.txt", "a.txt", true)]
    [InlineData("*.txt", "a.txt.bak", false)]
    [InlineData("data?.csv", "data1.csv", true)]
    [InlineData("logs/**/*.log", "logs/a/b/c.log", true)]
    [InlineData("logs/**/*.log", "logs/c.log", true)]
    [InlineData("logs/*.log", "logs/a/c.log", false)]
    public void Glob_matching(string glob, string path, bool expected)
    {
        var rx = new System.Text.RegularExpressions.Regex("^" + PathFilter.GlobToRegex(glob) + "$");
        Assert.Equal(expected, rx.IsMatch(path));
    }

    [Fact]
    public async Task DynamicLimiter_respects_changing_limit()
    {
        var lim = new DynamicLimiter(2);
        await lim.AcquireAsync(default);
        await lim.AcquireAsync(default);
        var third = lim.AcquireAsync(default);
        Assert.False(third.IsCompleted);
        lim.Limit = 3;
        await third.WaitAsync(TimeSpan.FromSeconds(1));
        lim.Limit = 1;
        lim.Release(); lim.Release();
        var next = lim.AcquireAsync(default);
        Assert.False(next.IsCompleted); // 1 active, limit 1
        lim.Release();
        await next.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task DynamicLimiter_cancelled_waiter_does_not_leak_a_permit()
    {
        var lim = new DynamicLimiter(1);
        await lim.AcquireAsync(default);
        using var cts = new CancellationTokenSource();
        var w = lim.AcquireAsync(cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => w);
        lim.Release();
        Assert.Equal(0, lim.Active);
        await lim.AcquireAsync(default).WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Throttle_limits_rate()
    {
        var t = new Throttle(10); // 10 MB/s
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 30; i++) await t.WaitAsync(1024 * 1024, default);
        sw.Stop();
        // 30 MB at 10 MB/s with a 1 s burst ≈ 2 s
        Assert.InRange(sw.Elapsed.TotalSeconds, 1.6, 4.0);
    }

    [Fact]
    public async Task PauseGate_blocks_until_resumed()
    {
        var g = new PauseGate();
        g.Pause();
        var w = g.WaitAsync(default);
        await Task.Delay(50);
        Assert.False(w.IsCompleted);
        g.Resume();
        await w.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void Options_normalize_clamps_garbage()
    {
        var o = new CopyOptions { Threads = -5, ChunkSizeKB = 100, PipelineDepth = 999, CpuCeilingPercent = 0, MoveFiles = true, AtomicWrite = false }.Normalize();
        Assert.Equal(1, o.Threads);
        Assert.Equal(64, o.ChunkSizeKB);
        Assert.Equal(16, o.PipelineDepth);
        Assert.Equal(10, o.CpuCeilingPercent);
        Assert.True(o.AtomicWrite); // move forces safe writes
    }

    [Fact]
    public void Error_classifier_maps_win32_codes()
    {
        Assert.Equal(ErrorKind.Transient, ErrorClassifier.Classify(new IOException("x", unchecked((int)0x80070020))));
        Assert.Equal(ErrorKind.DiskFull, ErrorClassifier.Classify(new IOException("x", unchecked((int)0x80070070))));
        Assert.Equal(ErrorKind.Permanent, ErrorClassifier.Classify(new UnauthorizedAccessException()));
        Assert.Equal(ErrorKind.Verify, ErrorClassifier.Classify(new VerifyFailedException("x")));
    }

    [Fact]
    public async Task Default_nas_preset_skips_synology_metadata_folders()
    {
        var nas = Presets.Find(Presets.DefaultId)!;
        Assert.Equal(4, nas.Options.Threads);
        using var s = new Sandbox();
        s.File("photos/a.jpg", 1000);
        s.File("photos/@eaDir/a.jpg/SYNOPHOTO_THUMB_XL.jpg", 500);
        s.File("#recycle/old.txt", 10);
        var job = await s.Run(nas.Options with { RetryDelayMs = 50 });
        Assert.Equal(JobState.Completed, job.State);
        Assert.Equal(1, job.GetSnapshot().Stats.FilesCopied);
        Assert.False(Directory.Exists(Path.Combine(s.Dst, "photos", "@eaDir")));
        Assert.False(Directory.Exists(Path.Combine(s.Dst, "#recycle")));
    }

    [Fact]
    public void Presets_are_valid()
    {
        foreach (var p in Presets.All) Assert.Equal(p.Options.Normalize(), p.Options.Normalize().Normalize());
        Assert.NotNull(Presets.Find("FAST"));
    }
}
