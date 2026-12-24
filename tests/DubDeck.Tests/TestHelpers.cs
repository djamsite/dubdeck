using System.Security.Cryptography;
using DubDeck.Core;

namespace DubDeck.Tests;

public sealed class Sandbox : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "dubdeck-tests", Guid.NewGuid().ToString("n")[..10]);
    public string Src => Path.Combine(Root, "src");
    public string Dst => Path.Combine(Root, "dst");
    public string Journal => Path.Combine(Root, "state", "job.journal");

    public Sandbox()
    {
        Directory.CreateDirectory(Src);
    }

    public string File(string rel, long size, int seed = 0)
    {
        var p = Path.Combine(Src, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        WriteRandom(p, size, seed == 0 ? rel.GetHashCode() : seed);
        return p;
    }

    public static void WriteRandom(string path, long size, int seed)
    {
        var rnd = new Random(seed);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        var buf = new byte[1 << 20];
        long left = size;
        while (left > 0)
        {
            rnd.NextBytes(buf);
            int n = (int)Math.Min(buf.Length, left);
            fs.Write(buf, 0, n);
            left -= n;
        }
    }

    public async Task<CopyJob> Run(CopyOptions o, string? src = null, string? dst = null, bool journal = false)
    {
        var job = new CopyJob(new JobDefinition { Name = "t", Source = src ?? Src, Destination = dst ?? Dst, Options = o },
            new JobPaths(journal ? Journal : null, null));
        await job.RunAsync().WaitAsync(TimeSpan.FromMinutes(5));
        return job;
    }

    public static string Hash(string path)
    {
        using var fs = System.IO.File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    /// <summary>Every source file has an identical twin in dst; no temp files left anywhere.</summary>
    public void AssertTreesEqual(string? src = null, string? dst = null)
    {
        src ??= Src; dst ??= Dst;
        foreach (var f in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(src, f);
            var d = Path.Combine(dst, rel);
            Assert.True(System.IO.File.Exists(d), $"missing {rel}");
            Assert.Equal(new FileInfo(f).Length, new FileInfo(d).Length);
            Assert.Equal(Hash(f), Hash(d));
        }
        Assert.Empty(Directory.EnumerateFiles(dst, "*" + CopyJob.PartSuffix, SearchOption.AllDirectories));
    }

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                System.IO.File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(Root, true);
        }
        catch { }
    }
}

public static class Opts
{
    // Fast-retry defaults so failure tests don't take forever.
    public static CopyOptions Base => new() { RetryDelayMs = 100, Retries = 3 };
}
