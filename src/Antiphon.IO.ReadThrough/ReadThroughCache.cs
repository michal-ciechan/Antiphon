using System.Collections.Concurrent;
using System.IO.Abstractions;
using System.Runtime.ExceptionServices;

namespace Antiphon.IO.ReadThrough;

/// <summary>
/// The texts a <see cref="ReadThroughFileSystem"/> keeps, keyed by full path, and the reader threads that fill it.
/// </summary>
internal sealed class ReadThroughCache
{
    // What a stat says about a file: kept texts are served only while it is unchanged.
    private readonly record struct Stamp(bool Exists, long Length, long WriteTicks);

    private sealed record Entry(Stamp Stamp, string Text);

    private sealed record Loaded(Stamp Before, string Text, bool Kept);

    private readonly IFileSystem inner;
    private readonly ReadThroughOptions options;
    private readonly StringComparer comparer;
    private readonly ConcurrentDictionary<string, Entry> entries;
    private readonly ConcurrentDictionary<string, Lazy<Loaded>> loading;
    private long chars;

    public ReadThroughCache(IFileSystem inner, ReadThroughOptions options)
    {
        this.inner = inner;
        this.options = options;
        // On Windows two spellings that differ only in case name one file.
        comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        entries = new ConcurrentDictionary<string, Entry>(comparer);
        loading = new ConcurrentDictionary<string, Lazy<Loaded>>(comparer);
    }

    public int Count => entries.Count;

    public long Chars => Interlocked.Read(ref chars);

    public string Full(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return inner.Path.GetFullPath(path);
    }

    private Stamp StampOf(string full)
    {
        var info = inner.FileInfo.New(full);
        return info.Exists ? new Stamp(true, info.Length, info.LastWriteTimeUtc.Ticks) : default;
    }

    private bool Settled(Stamp stamp) =>
        DateTime.UtcNow - new DateTime(stamp.WriteTicks, DateTimeKind.Utc) > options.SettleTime;

    public string ReadText(string path)
    {
        var full = Full(path);
        var stamp = StampOf(full);
        if (!stamp.Exists)
        {
            Forget(full);
            return inner.File.ReadAllText(full);
        }
        if (entries.TryGetValue(full, out var entry) && entry.Stamp == stamp) return entry.Text;
        if (!Settled(stamp)) return inner.File.ReadAllText(full);

        var load = loading.GetOrAdd(full, key => new Lazy<Loaded>(() => Load(key), LazyThreadSafetyMode.ExecutionAndPublication));
        Loaded loaded;
        try
        {
            loaded = load.Value;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The shared read failed. This caller opens the file itself: it sees its own error, or the file if it is back.
            return inner.File.ReadAllText(full);
        }
        finally
        {
            loading.TryRemove(new KeyValuePair<string, Lazy<Loaded>>(full, load));
        }

        // A shared read that started before this call read the file this call saw only if the stamps agree.
        return loaded.Kept && loaded.Before == stamp ? loaded.Text : inner.File.ReadAllText(full);
    }

    public async Task<string> ReadTextAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var full = Full(path);
        var before = StampOf(full);
        if (before.Exists && entries.TryGetValue(full, out var entry) && entry.Stamp == before) return entry.Text;
        var text = await inner.File.ReadAllTextAsync(full, cancellationToken).ConfigureAwait(false);
        var after = StampOf(full);
        if (before.Exists && before == after && Settled(after)) Keep(full, new Entry(after, text));
        return text;
    }

    private Loaded Load(string full)
    {
        var before = StampOf(full);
        var text = inner.File.ReadAllText(full);
        var after = StampOf(full);
        var kept = before.Exists && before == after && Settled(after);
        if (kept) Keep(full, new Entry(after, text));
        else Forget(full);
        return new Loaded(before, text, kept);
    }

    private void Keep(string full, Entry entry)
    {
        while (true)
        {
            if (entries.TryGetValue(full, out var old))
            {
                if (!entries.TryUpdate(full, entry, old)) continue;
                Interlocked.Add(ref chars, entry.Text.Length - old.Text.Length);
                return;
            }
            if (!entries.TryAdd(full, entry)) continue;
            Interlocked.Add(ref chars, entry.Text.Length);
            return;
        }
    }

    public void Forget(string full)
    {
        if (entries.TryRemove(full, out var old)) Interlocked.Add(ref chars, -old.Text.Length);
    }

    public void Clear()
    {
        foreach (var key in entries.Keys) Forget(key);
    }

    private static bool Skippable(Exception error) => error is IOException or UnauthorizedAccessException or ArgumentException;

    public void Prefetch(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var pending = paths.Where(path => !string.IsNullOrEmpty(path)).Select(Full).Distinct(comparer).ToArray();
        Run(pending.Length, i =>
        {
            try
            {
                ReadText(pending[i]);
            }
            catch (Exception error) when (Skippable(error))
            {
                // Left for the caller's own read to report.
            }
        });
    }

    public void ForEach(IReadOnlyList<string> paths, Action<int, string> visit)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(visit);
        Run(paths.Count, i => visit(i, ReadText(paths[i])));
    }

    public string[] ReadAll(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var list = paths as IReadOnlyList<string> ?? paths.ToList();
        var texts = new string[list.Count];
        ForEach(list, (i, text) => texts[i] = text);
        return texts;
    }

    // Runs body for every index below count, Readers at a time: the calling thread and threads of its own. Once every
    // body has ended, the error of the lowest index is rethrown.
    private void Run(int count, Action<int> body)
    {
        if (count <= 0) return;
        var errors = new Exception?[count];
        var next = -1;
        void Work()
        {
            int i;
            while ((i = Interlocked.Increment(ref next)) < count)
            {
                try
                {
                    body(i);
                }
                catch (Exception error)
                {
                    errors[i] = error;
                }
            }
        }

        var helpers = new Thread[Math.Min(options.Readers, count) - 1];
        for (var t = 0; t < helpers.Length; t++)
        {
            helpers[t] = new Thread(Work) { IsBackground = true, Name = "ReadThrough reader" };
            helpers[t].Start();
        }
        Work();
        foreach (var helper in helpers) helper.Join();
        foreach (var error in errors)
            if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }

    public ReadThroughWarmup Warm(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var pending = paths.Where(path => !string.IsNullOrEmpty(path)).Select(Full).Distinct(comparer).ToArray();
        var warmup = new ReadThroughWarmup(pending.Length);
        var running = Math.Min(options.Readers, pending.Length);
        if (running == 0)
        {
            warmup.Finish();
            return warmup;
        }

        var next = -1;
        void Work()
        {
            int i;
            while (!warmup.IsCancelled && (i = Interlocked.Increment(ref next)) < pending.Length)
            {
                try
                {
                    ReadText(pending[i]);
                    warmup.CountRead();
                }
                catch (Exception)
                {
                    // Nobody waits on a warm-up's reads: a file it cannot read is read again, and reported, by its caller.
                    warmup.CountFailed();
                }
            }
            if (Interlocked.Decrement(ref running) == 0) warmup.Finish();
        }

        for (var t = running; t > 0; t--)
            new Thread(Work) { IsBackground = true, Name = "ReadThrough warm-up" }.Start();
        return warmup;
    }
}
