using System.Text;
using System.Threading.Channels;

namespace DubDeck.Core;

/// <summary>
/// Append-only checkpoint file. Lets a stopped, crashed or rebooted job continue where it left off:
///   D\t{rel}\t{size}\t{ticks}           file finished (size and time of the source it was copied from)
///   E                               the run ended by itself
///   P\t{rel}\t{size}\t{ticks}\t{offset} large file: the first {offset} bytes of its .dubpart are safely on the disk
/// The offset is written down only after those bytes were flushed. The length of the .dubpart says nothing:
/// the Windows kernel copy gives it the full size at the start.
/// Writes go through a single background writer so workers never block on disk.
/// </summary>
public sealed class JobJournal : IAsyncDisposable
{
    private readonly string? _path;
    private readonly Dictionary<string, (long size, long ticks)> _done = new(PathFilter.PathComparer);
    private readonly Dictionary<string, (long size, long ticks, long offset)> _partial = new(PathFilter.PathComparer);
    private readonly Channel<string> _lines = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _writer;

    public int LoadedCount { get; }

    /// <summary>
    /// Set if the last run did not end by itself (crash, power cut): the time of its last note. Files written shortly
    /// before may have the right size and date but no content, because Windows writes the content to the disk later.
    /// </summary>
    public DateTime? CutOffUtc { get; }

    public JobJournal(string? path)
    {
        _path = path;
        if (path != null && File.Exists(path))
        {
            var ended = false;
            CutOffUtc = File.GetLastWriteTimeUtc(path);
            foreach (var line in File.ReadLines(path, Encoding.UTF8))
            {
                ended = line == "E";
                // Lines of older versions are shorter and are left out: those files are compared again.
                var p = line.Split('\t');
                if (p.Length < 4 || !long.TryParse(p[2], out var size) || !long.TryParse(p[3], out var ticks)) continue;
                if (p[0] == "D") { _done[p[1]] = (size, ticks); _partial.Remove(p[1]); }
                else if (p[0] == "P" && p.Length >= 5 && long.TryParse(p[4], out var offset)) _partial[p[1]] = (size, ticks, offset);
            }
            LoadedCount = _done.Count;
            if (ended) CutOffUtc = null;
        }
        _writer = path == null ? Task.CompletedTask : Task.Run(WriteLoop);
    }

    /// <summary>True if this very version of the source file was finished in an earlier run. The caller still checks the copy.</summary>
    public bool IsDone(string rel, long size, long ticks)
    {
        lock (_done) return _done.TryGetValue(rel, out var v) && v == (size, ticks);
    }

    /// <summary>How many bytes of the unfinished copy can be trusted; 0 = start over.</summary>
    public long PartialOffset(string rel, long size, long ticks)
    {
        lock (_partial) return _partial.TryGetValue(rel, out var v) && v.size == size && v.ticks == ticks ? v.offset : 0;
    }

    public void MarkDone(string rel, long size, long ticks)
    {
        lock (_done) _done[rel] = (size, ticks);
        lock (_partial) _partial.Remove(rel);
        if (_path != null) _lines.Writer.TryWrite($"D\t{rel}\t{size}\t{ticks}");
    }

    /// <summary>Call only after the first <paramref name="offset"/> bytes were flushed to the disk. 0 = the part is worthless.</summary>
    public void MarkPartial(string rel, long size, long ticks, long offset)
    {
        lock (_partial) _partial[rel] = (size, ticks, offset);
        if (_path != null) _lines.Writer.TryWrite($"P\t{rel}\t{size}\t{ticks}\t{offset}");
    }

    private async Task WriteLoop()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path!)!);
        await using var fs = new FileStream(_path!, FileMode.Append, FileAccess.Write, FileShare.Read, 64 * 1024);
        await using var w = new StreamWriter(fs, new UTF8Encoding(false));
        var reader = _lines.Reader;
        while (await reader.WaitToReadAsync())
        {
            while (reader.TryRead(out var line)) await w.WriteLineAsync(line);
            await w.FlushAsync();
            await Task.WhenAny(Task.Delay(250), reader.Completion); // batch writes, but close at once at the end
        }
        await w.WriteLineAsync("E"); // ended by itself, not cut off
    }

    /// <summary>
    /// The run is over: forget the finished files, so the next run looks at everything afresh. Large files that
    /// failed half-way stay noted, so a retry carries on instead of starting over.
    /// </summary>
    public async Task CompleteAsync()
    {
        await DisposeAsync();
        if (_path == null) return;
        try
        {
            var left = _partial.Where(p => p.Value.offset > 0).Select(p => $"P\t{p.Key}\t{p.Value.size}\t{p.Value.ticks}\t{p.Value.offset}").ToList();
            if (left.Count > 0) left.Add("E");
            if (left.Count > 0) File.WriteAllLines(_path, left, new UTF8Encoding(false)); else File.Delete(_path);
        }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        _lines.Writer.TryComplete();
        try { await _writer; } catch { }
    }
}
