using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// The text of checkout files, read once per test host and shared by every test that asks. Use it for files no test in
/// the run changes (the checkout's sources and docs); a test that writes a file and reads it back reads it directly.
/// <para>
/// Windows Defender scans a file the first time it is opened after a signature update or a fresh copy, about 15-20 ms
/// a file on the laptop, and the open waits for the scan. Repository invariants that each read every
/// <c>server/*.cs</c> file in directory order queued behind the same file's scan: on 2026-12-24 four such guards took
/// 61 s each cold against 3-7 s warm. Files nobody has read yet are read <see cref="Readers"/> at a time, on threads of
/// their own, so the scans overlap: 3,065 freshly copied files took 5.5 s with 16 threads on different files, against
/// 67 s for four readers walking the same list. The waits are I/O, so the readers stay off the thread pool, where a
/// blocked worker would stall unrelated tests.
/// </para>
/// </summary>
internal static class CheckoutText
{
    /// <summary>How many files are read at once.</summary>
    internal const int Readers = 16;

    // The guards find the checkout root three ways (a walk up from the test output, LibGit2Sharp, git); on Windows the
    // spellings may differ in case and still name one file.
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly ConcurrentDictionary<string, Lazy<string>> Texts = new(PathComparer);

    /// <summary>The text of <paramref name="path"/>, as <see cref="File.ReadAllText(string)"/> reads it.</summary>
    internal static string Read(string path)
    {
        var key = Path.GetFullPath(path);
        var entry = Texts.GetOrAdd(key, static full => new Lazy<string>(() => File.ReadAllText(full)));
        try
        {
            return entry.Value;
        }
        catch
        {
            // A failed read is not kept: the next caller opens the file again and sees its own error.
            Texts.TryRemove(new KeyValuePair<string, Lazy<string>>(key, entry));
            throw;
        }
    }

    /// <summary>
    /// The texts of <paramref name="paths"/>, in their order, kept for later callers. Files not read yet are read
    /// <see cref="Readers"/> at a time first; a file that cannot be read throws what <see cref="File.ReadAllText(string)"/>
    /// throws. With <paramref name="keep"/> false they are read the same way and kept by nobody: for a walk that runs once
    /// in a long-lived host over more text than it should hold.
    /// </summary>
    internal static string[] ReadAll(IEnumerable<string> paths, bool keep = true)
    {
        var keys = paths.Select(Path.GetFullPath).ToArray();
        if (!keep)
        {
            var texts = new string[keys.Length];
            ForEach(keys, (index, text) => texts[index] = text);
            return texts;
        }

        var unread = keys.Where(key => !(Texts.TryGetValue(key, out var entry) && entry.IsValueCreated))
            .Distinct(PathComparer).ToArray();
        if (unread.Length > 1)
        {
            RunReaders(unread.Length, index =>
            {
                try
                {
                    Read(unread[index]);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Left unread: the caller's own read below throws it.
                }
            });
        }

        return keys.Select(Read).ToArray();
    }

    /// <summary>
    /// Hands each file's text to <paramref name="visit"/> with its index in <paramref name="paths"/>, reading
    /// <see cref="Readers"/> files at a time and keeping none of them: for a one-off walk over more text than the host
    /// should hold. A file some test has already read is not read again. <paramref name="visit"/> runs on the reader
    /// threads, several at once.
    /// </summary>
    internal static void ForEach(IReadOnlyList<string> paths, Action<int, string> visit) =>
        RunReaders(paths.Count, index =>
        {
            var key = Path.GetFullPath(paths[index]);
            visit(index, Texts.TryGetValue(key, out var entry) && entry.IsValueCreated ? entry.Value : File.ReadAllText(key));
        });

    private static void RunReaders(int count, Action<int> read)
    {
        var next = -1;
        var readers = Enumerable.Range(0, Math.Min(Readers, count)).Select(_ => Task.Factory.StartNew(() =>
        {
            for (var index = Interlocked.Increment(ref next); index < count; index = Interlocked.Increment(ref next))
                read(index);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        try
        {
            Task.WaitAll(readers);
        }
        catch (AggregateException error)
        {
            ExceptionDispatchInfo.Capture(error.InnerExceptions[0]).Throw();
        }
    }
}
