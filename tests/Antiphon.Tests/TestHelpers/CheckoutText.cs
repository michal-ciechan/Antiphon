using Antiphon.IO.ReadThrough;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// The text of checkout files, through <see cref="ReadThroughFileSystem.Shared"/>: the process's one read-through cache.
/// Antiphon.Nightly's readers (the live-lane gate scan, the expected-skip scans, the C# index) read through it too, and
/// <see cref="CheckoutWarmup"/> fills it in the background when the run selects a repository invariant. A kept text is
/// served while the file's length and last write time are unchanged, so a test that rewrites a file reads its new text.
/// <para>
/// Windows Defender scans a file the first time it is opened after a signature update or a fresh copy, about 15-20 ms
/// a file on the laptop, and the open waits for the scan. Repository invariants that each read every
/// <c>server/*.cs</c> file in directory order queued behind the same file's scan: on 2026-12-24 four such guards took
/// 61 s each cold against 3-7 s warm. Files nobody has read yet are read 16 at a time, on threads of their own, so the
/// scans overlap: 3,065 freshly copied files took 5.5 s with 16 threads on different files, against 67 s for four
/// readers walking the same list. The waits are I/O, so the readers stay off the thread pool, where a blocked worker
/// would stall unrelated tests.
/// </para>
/// </summary>
internal static class CheckoutText
{
    /// <summary>The text of <paramref name="path"/>, as <see cref="File.ReadAllText(string)"/> reads it.</summary>
    internal static string Read(string path) => ReadThroughFileSystem.Shared.File.ReadAllText(path);

    /// <summary>
    /// The texts of <paramref name="paths"/>, in their order, 16 at a time; a file that cannot be read throws what
    /// <see cref="File.ReadAllText(string)"/> throws (the first such path's error, once every read has ended).
    /// </summary>
    internal static string[] ReadAll(IEnumerable<string> paths) => ReadThroughFileSystem.Shared.ReadAll(paths);

    /// <summary>
    /// Hands each file's text to <paramref name="visit"/> with its index in <paramref name="paths"/>, 16 at a time.
    /// <paramref name="visit"/> runs on the reader threads, several at once.
    /// </summary>
    internal static void ForEach(IReadOnlyList<string> paths, Action<int, string> visit) => ReadThroughFileSystem.Shared.ForEach(paths, visit);
}
