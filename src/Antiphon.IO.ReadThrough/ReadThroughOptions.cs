namespace Antiphon.IO.ReadThrough;

/// <summary>Settings for a <see cref="ReadThroughFileSystem"/>.</summary>
public sealed class ReadThroughOptions
{
    /// <summary>
    /// How many files <see cref="ReadThroughFileSystem.Prefetch"/>, <see cref="ReadThroughFileSystem.ReadAll"/>,
    /// <see cref="ReadThroughFileSystem.ForEach"/> and <see cref="ReadThroughFileSystem.Warm"/> read at once. Default 16.
    /// <para>
    /// The first open of a file can wait on the disk or on an on-access virus scan; reading many files at once overlaps
    /// those waits. The readers are threads of their own, never thread-pool workers, so a blocked read does not hold a
    /// worker that unrelated work is queued behind.
    /// </para>
    /// </summary>
    public int Readers { get; init; } = 16;

    /// <summary>
    /// A file whose last write is more recent than this is read but not kept. Default 3 seconds.
    /// <para>
    /// A kept text is served while the file's length and last write time are unchanged. A rewrite of the same length
    /// inside one tick of the file system's write-time clock would not change either, so only files that have been
    /// quiet for longer than this are kept (git's "racy clean" rule).
    /// </para>
    /// </summary>
    public TimeSpan SettleTime { get; init; } = TimeSpan.FromSeconds(3);
}
