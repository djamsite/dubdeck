using System.Text.Json;
using DubDeck.Core;
using DubDeck.Service;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace DubDeck.Tests;

/// <summary>The job list, its statuses and its history must survive clearing, restarts and crashes.</summary>
public sealed class JobHistoryTests : IDisposable
{
    private readonly Sandbox _box = new();
    private string Data => Path.Combine(_box.Root, "data");
    public void Dispose() => _box.Dispose();

    private JobManager Open()
    {
        Environment.SetEnvironmentVariable("DUBDECK_DATADIR", Data); // only this class uses JobManager, and its tests run one by one
        return new JobManager(new ConfigurationBuilder().Build(), NullLogger<JobManager>.Instance);
    }

    private JobDefinition Def(double limit = 0, string dst = "dst") => new()
    { Name = "t", Source = _box.Src, Destination = Path.Combine(_box.Root, dst), Options = new CopyOptions { BandwidthLimitMBps = limit, Retries = 0 } };

    private static async Task<JobView> Until(JobManager m, string id, Func<JobView, bool> ok)
    {
        for (var i = 0; i < 300; i++) { if (m.Get(id) is { } v && ok(v)) return v; await Task.Delay(50); }
        throw new TimeoutException($"Still {m.Get(id)?.Snapshot.State}");
    }

    private JobRecord OnDisk(string id) =>
        JsonSerializer.Deserialize<List<JobRecord>>(File.ReadAllText(Path.Combine(Data, "jobs.json")), JobManager.Json)!.Single(r => r.Definition.Id == id);

    /// <summary>What a crash leaves: the files as they are at this moment, without a clean stop.</summary>
    private void Crash(JobManager running, string id)
    {
        var files = Directory.GetFiles(Data).ToDictionary(f => f, File.ReadAllBytes);
        running.Stop(id);
        for (var i = 0; i < 200 && running.IsActive(id); i++) Thread.Sleep(50);
        Thread.Sleep(300);
        running.Dispose();
        foreach (var (f, b) in files) File.WriteAllBytes(f, b);
    }

    [Fact]
    public async Task Cleared_job_stays_in_history_and_can_run_again()
    {
        _box.File("a.bin", 1000);
        string id;
        using (var m = Open())
        {
            id = m.Create(Def(), null, true).Definition.Id;
            var saved = m.Create(Def(dst: "later"), null, false).Definition.Id;
            await Until(m, id, v => v.Snapshot.State == JobState.Completed && !m.IsActive(id));
            Assert.Equal(1, m.ClearFinished());
            Assert.Equal(saved, Assert.Single(m.All()).Definition.Id); // a job that never ran is not "finished"
        }
        using (var m = Open())
        {
            var h = Assert.Single(m.Archived());
            Assert.Equal(JobState.Completed, h.Snapshot.State);
            Assert.Equal(1, h.History.Single().FilesCopied);
            Assert.NotEmpty(m.GetLog(id, 100, LogLevel.Debug));
            m.Start(id);
            await Until(m, id, v => v.History.Count == 2);
            Assert.Empty(m.Archived());
            Assert.Contains(m.All(), v => v.Definition.Id == id);
        }
    }

    [Fact]
    public async Task First_run_cut_off_by_a_crash_is_shown_as_interrupted_and_continues()
    {
        for (var i = 0; i < 6; i++) _box.File($"f{i}.bin", 2_000_000);
        var m = Open();
        var id = m.Create(Def(limit: 1), null, true).Definition.Id;
        await Until(m, id, v => v.Snapshot.State == JobState.Running);
        await Task.Delay(300);
        Assert.Equal(JobState.Running, OnDisk(id).LastSnapshot!.State); // known on disk from the first moment
        Crash(m, id);

        using var again = Open();
        var seen = again.Get(id)!;
        Assert.Equal(JobState.Interrupted, seen.Snapshot.State);
        Assert.Equal(JobState.Interrupted, seen.History[0].State);
        again.Update(id, seen.Definition with { Options = seen.Definition.Options with { BandwidthLimitMBps = 0 } }, null);
        await again.StartAsync(CancellationToken.None);
        await Until(again, id, v => v.Snapshot.State == JobState.Completed);
        Assert.Equal(6, Directory.GetFiles(Path.Combine(_box.Root, "dst")).Length);
        await again.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Waiting_job_is_remembered_after_a_crash()
    {
        _box.File("a.bin", 8_000_000);
        var m = Open();
        m.UpdateSettings(1, null);
        var first = m.Create(Def(limit: 1), null, true).Definition.Id;
        await Until(m, first, v => v.Snapshot.State == JobState.Running);
        var second = m.Create(Def(dst: "two"), null, true).Definition.Id;
        Assert.Equal(JobState.Queued, m.Get(second)!.Snapshot.State);
        Assert.True(OnDisk(second).ResumeOnStartup);
        m.Stop(second);
        Assert.False(OnDisk(second).ResumeOnStartup); // stopped by the user: it must not come back by itself
        m.Start(second);
        var files = File.ReadAllBytes(Path.Combine(Data, "jobs.json"));
        m.Stop(second);
        Crash(m, first);
        File.WriteAllBytes(Path.Combine(Data, "jobs.json"), files);
        using var again = Open();
        Assert.Equal(JobState.Interrupted, again.Get(second)!.Snapshot.State);
        Assert.Equal(1, again.Settings.MaxParallelJobs);
    }

    [Fact]
    public async Task Problems_are_still_listed_after_a_restart()
    {
        var f = _box.File("locked.bin", 1000);
        string id;
        using (var hold = new FileStream(f, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var m = Open())
        {
            id = m.Create(Def(), null, true).Definition.Id;
            await Until(m, id, v => v.History.Count >= 2 && !m.IsActive(id)); // the run and its automatic second try
            Assert.NotEmpty(m.GetErrors(id));
        }
        using var again = Open();
        Assert.Contains(again.GetErrors(id), e => e.Path.Contains("locked.bin"));
        again.Retry(id);
        await Until(again, id, v => !again.IsActive(id) && v.Snapshot.State == JobState.Completed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\0\0\0\0\0\0")]
    [InlineData("[{\"definition\":")]
    public void Damaged_job_file_falls_back_to_the_previous_one(string damage)
    {
        string id;
        using (var m = Open()) { id = m.Create(Def(), null, false).Definition.Id; m.Create(Def(dst: "b"), null, false); }
        File.WriteAllText(Path.Combine(Data, "jobs.json"), damage);
        using (var again = Open()) Assert.NotNull(again.Get(id));
        File.Delete(Path.Combine(Data, "jobs.json"));
        using (var third = Open()) Assert.NotNull(third.Get(id));
    }

    [Fact]
    public async Task Second_try_does_not_hide_problems_it_did_not_look_at()
    {
        var busy = _box.File("busy.bin", 1000);
        _box.File("blocked", 1000);
        Directory.CreateDirectory(Path.Combine(_box.Root, "dst", "blocked", "x")); // a folder is in the way: no retry can fix that
        using var m = Open();
        string id;
        using (new FileStream(busy, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            id = m.Create(Def(), null, true).Definition.Id;
            await Until(m, id, v => v.History.Count >= 1 && !m.IsActive(id));
        }
        await Until(m, id, v => !m.IsActive(id));
        await Task.Delay(500);
        if (m.GetErrors(id).Any(e => e.Path == "busy.bin")) { m.Retry(id); await Until(m, id, v => !m.IsActive(id)); }
        await Until(m, id, v => m.GetErrors(id).All(e => e.Path != "busy.bin"));
        Assert.Contains(m.GetErrors(id), e => e.Path == "blocked");
        Assert.Equal(JobState.CompletedWithErrors, m.Get(id)!.Snapshot.State);
    }

    [Fact]
    public void One_bad_job_does_not_lose_the_others()
    {
        string id;
        using (var m = Open()) { id = m.Create(Def(), null, false).Definition.Id; m.Create(Def(dst: "b"), null, false); }
        var file = Path.Combine(Data, "jobs.json");
        var list = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsArray();
        list[1]!["definition"]!["options"]!["overwrite"] = "FromTheFuture";
        File.WriteAllText(file, list.ToJsonString());
        using var again = Open();
        Assert.Equal(id, Assert.Single(again.All()).Definition.Id);
        Assert.Contains("FromTheFuture", File.ReadAllText(Path.Combine(Data, "jobs-unreadable.json")));
    }

    [Fact]
    public void Only_one_program_owns_the_job_list()
    {
        using (var m = Open()) Assert.Throws<InvalidOperationException>(() => Open());
        Open().Dispose();
    }

    [Fact]
    public async Task Ended_and_disk_problems_are_announced_once()
    {
        _box.File("a.bin", 1000);
        using var m = Open();
        var seen = new List<JobState>();
        m.JobEnded += s => { lock (seen) seen.Add(s.State); };
        var id = m.Create(Def(), null, true).Definition.Id;
        await Until(m, id, v => !m.IsActive(id) && seen.Count > 0);
        await Task.Delay(200);
        Assert.Equal(new[] { JobState.Completed }, seen);
        Assert.NotNull(m.ReportFile(id));
    }

    [Theory]
    [InlineData("2026-01-10T04:00Z", 1440, "2026-01-12T09:30Z", "2026-01-13T04:00Z")]   // two days late, still 04:00
    [InlineData("2026-03-28T04:00Z", 1440, "2026-03-28T04:00Z", "2026-03-29T03:00Z")]   // summer time: 04:00 on the clock
    [InlineData("2026-10-24T03:00Z", 1440, "2026-10-24T03:00Z", "2026-10-25T04:00Z")]   // and back
    [InlineData("2026-03-28T01:30Z", 1440, "2026-03-28T01:30Z", "2026-03-29T01:30Z")]   // 01:30 does not exist that night
    [InlineData("2026-01-10T04:00Z", 10080, "2026-01-10T04:01Z", "2026-01-17T04:00Z")]
    [InlineData("2026-01-10T04:00Z", 60, "2026-01-10T07:15Z", "2026-01-10T08:00Z")]
    public void Schedule_keeps_its_time(string at, int minutes, string now, string next)
    {
        static DateTime T(string s) => DateTimeOffset.Parse(s).UtcDateTime;
        Assert.Equal(T(next), JobManager.NextAfter(T(at), minutes, T(now), TimeZoneInfo.FindSystemTimeZoneById("GMT Standard Time")));
    }

    [Fact]
    public async Task Start_right_after_stop_is_not_lost()
    {
        _box.File("a.bin", 40_000_000);
        using var m = Open();
        var id = m.Create(Def(limit: 20), null, true).Definition.Id;
        await Until(m, id, v => v.Snapshot.Stats.BytesCopied > 0);
        m.Stop(id);
        m.Start(id);
        await Until(m, id, v => v.Snapshot.State == JobState.Completed);
        Assert.Equal(Sandbox.Hash(Path.Combine(_box.Src, "a.bin")), Sandbox.Hash(Path.Combine(_box.Root, "dst", "a.bin")));
    }
}
