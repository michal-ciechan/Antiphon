using System.IO.Abstractions;

namespace Antiphon.IO.ReadThrough;

/// <summary>
/// An <see cref="IFileSystem"/> that keeps whole-file text reads (<c>File.ReadAllText</c>, <c>ReadAllLines</c>,
/// <c>ReadLines</c>) in memory and serves them again while the file's length and last write time are unchanged.
/// <para>
/// Every read checks the file first, so a rewrite by anyone is read again. A file written in the last
/// <see cref="ReadThroughOptions.SettleTime"/> is read but not kept. Writes through this instance drop the path's text.
/// Directory operations, info objects and streams go straight to the inner file system.
/// </para>
/// <para>
/// <see cref="Prefetch"/>, <see cref="ReadAll"/>, <see cref="ForEach"/> and <see cref="Warm"/> read many files at once on
/// threads of their own. <see cref="Shared"/> is one instance per process over the real disk, so every reader in the
/// process shares what any of them has read.
/// </para>
/// </summary>
public sealed class ReadThroughFileSystem : IFileSystem
{
    private static readonly Lazy<ReadThroughFileSystem> SharedInstance = new(() => new ReadThroughFileSystem(new FileSystem()));

    private readonly IFileSystem inner;
    private readonly ReadThroughCache cache;

    /// <summary>Decorates <paramref name="inner"/> (for example <c>new FileSystem()</c>).</summary>
    public ReadThroughFileSystem(IFileSystem inner, ReadThroughOptions? options = null)
    {
        this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
        options ??= new ReadThroughOptions();
        if (options.Readers < 1) throw new ArgumentOutOfRangeException(nameof(options), options.Readers, "Readers must be at least 1.");
        if (options.SettleTime < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), options.SettleTime, "SettleTime must not be negative.");
        cache = new ReadThroughCache(inner, options);
        File = new ReadThroughFile(this, inner, cache);
    }

    /// <summary>The process's instance over the real disk.</summary>
    public static ReadThroughFileSystem Shared => SharedInstance.Value;

    /// <summary>The decorated file system.</summary>
    public IFileSystem Inner => inner;

    /// <summary>Files whose text is kept.</summary>
    public int CachedFiles => cache.Count;

    /// <summary>Characters kept across all files (about two bytes each).</summary>
    public long CachedChars => cache.Chars;

    /// <inheritdoc />
    public IFile File { get; }

    /// <inheritdoc />
    public IDirectory Directory => inner.Directory;

    /// <inheritdoc />
    public IFileInfoFactory FileInfo => inner.FileInfo;

    /// <inheritdoc />
    public IFileStreamFactory FileStream => inner.FileStream;

    /// <inheritdoc />
    public IPath Path => inner.Path;

    /// <inheritdoc />
    public IDirectoryInfoFactory DirectoryInfo => inner.DirectoryInfo;

    /// <inheritdoc />
    public IDriveInfoFactory DriveInfo => inner.DriveInfo;

    /// <inheritdoc />
    public IFileSystemWatcherFactory FileSystemWatcher => inner.FileSystemWatcher;

    /// <inheritdoc />
    public IFileVersionInfoFactory FileVersionInfo => inner.FileVersionInfo;

    /// <summary>
    /// Reads the files not kept yet, <see cref="ReadThroughOptions.Readers"/> at a time, and returns when all are done. A
    /// file that cannot be read is skipped; the caller's own read reports it.
    /// </summary>
    public void Prefetch(IEnumerable<string> paths) => cache.Prefetch(paths);

    /// <summary>
    /// The text of each path, in order, as <c>File.ReadAllText</c> reads it, <see cref="ReadThroughOptions.Readers"/> at a
    /// time. Once all reads have ended, the error of the first path that failed is thrown.
    /// </summary>
    public string[] ReadAll(IEnumerable<string> paths) => cache.ReadAll(paths);

    /// <summary>
    /// Hands each path's text to <paramref name="visit"/> with its index, <see cref="ReadThroughOptions.Readers"/> at a
    /// time. <paramref name="visit"/> runs on the reader threads, several at once. Once all have ended, the error of the
    /// lowest index is thrown.
    /// </summary>
    public void ForEach(IReadOnlyList<string> paths, Action<int, string> visit) => cache.ForEach(paths, visit);

    /// <summary>
    /// Starts reading the files in the background, in the given order, and returns at once. A caller that asks for a
    /// file before the warm-up reaches it reads it itself; one that asks while it is being read shares that read.
    /// </summary>
    public ReadThroughWarmup Warm(IEnumerable<string> paths) => cache.Warm(paths);

    /// <summary>Drops the path's kept text.</summary>
    public void Forget(string path) => cache.Forget(cache.Full(path));

    /// <summary>Drops every kept text.</summary>
    public void Clear() => cache.Clear();
}
