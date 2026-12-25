using System.IO.Abstractions;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.IO.ReadThrough;

/// <summary>
/// <see cref="IFile"/> for <see cref="ReadThroughFileSystem"/>: whole-file text reads answer from the cache, operations
/// that change a file drop its kept text first, everything else goes to the inner file system.
/// </summary>
internal sealed class ReadThroughFile : IFile
{
    private readonly IFileSystem owner;
    private readonly IFile inner;
    private readonly ReadThroughCache cache;

    public ReadThroughFile(IFileSystem owner, IFileSystem inner, ReadThroughCache cache)
    {
        this.owner = owner;
        this.inner = inner.File;
        this.cache = cache;
    }

    public IFileSystem FileSystem => owner;

    // ---- Reads answered from the cache ---------------------------------------------------------------------

    // File.ReadAllText(path) decodes UTF-8 (or the byte-order mark's encoding) and replaces invalid bytes. An explicit
    // UTF-8 encoding that also replaces them reads the same text; any other encoding reads the disk.
    private static bool Cacheable(Encoding? encoding) =>
        encoding is null || (encoding is UTF8Encoding && encoding.DecoderFallback is DecoderReplacementFallback { DefaultString: "�" });

    // As File.ReadAllLines: lines end at \r, \n or \r\n, and a final line ending adds no empty line.
    private static string[] Lines(string text)
    {
        var lines = new List<string>();
        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null) lines.Add(line);
        return lines.ToArray();
    }

    private static async IAsyncEnumerable<string> AsAsync(Task<string> text, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var line in Lines(await text.ConfigureAwait(false)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return line;
        }
    }

    public string ReadAllText(string path) => cache.ReadText(path);
    public string ReadAllText(string path, Encoding? encoding) => Cacheable(encoding) ? cache.ReadText(path) : inner.ReadAllText(path, encoding!);
    public Task<string> ReadAllTextAsync(string path, CancellationToken cancellationToken = default) => cache.ReadTextAsync(path, cancellationToken);
    public Task<string> ReadAllTextAsync(string path, Encoding encoding, CancellationToken cancellationToken = default) =>
        Cacheable(encoding) ? cache.ReadTextAsync(path, cancellationToken) : inner.ReadAllTextAsync(path, encoding, cancellationToken);

    public string[] ReadAllLines(string path) => Lines(cache.ReadText(path));
    public string[] ReadAllLines(string path, Encoding encoding) => Cacheable(encoding) ? Lines(cache.ReadText(path)) : inner.ReadAllLines(path, encoding);
    public async Task<string[]> ReadAllLinesAsync(string path, CancellationToken cancellationToken = default) =>
        Lines(await cache.ReadTextAsync(path, cancellationToken).ConfigureAwait(false));
    public Task<string[]> ReadAllLinesAsync(string path, Encoding encoding, CancellationToken cancellationToken = default) =>
        Cacheable(encoding) ? ReadAllLinesAsync(path, cancellationToken) : inner.ReadAllLinesAsync(path, encoding, cancellationToken);

    public IEnumerable<string> ReadLines(string path) => Lines(cache.ReadText(path));
    public IEnumerable<string> ReadLines(string path, Encoding encoding) => Cacheable(encoding) ? Lines(cache.ReadText(path)) : inner.ReadLines(path, encoding);
    public IAsyncEnumerable<string> ReadLinesAsync(string path, CancellationToken cancellationToken = default) =>
        AsAsync(cache.ReadTextAsync(path, cancellationToken), cancellationToken);
    public IAsyncEnumerable<string> ReadLinesAsync(string path, Encoding encoding, CancellationToken cancellationToken = default) =>
        Cacheable(encoding) ? ReadLinesAsync(path, cancellationToken) : inner.ReadLinesAsync(path, encoding, cancellationToken);

    // ---- Reads from the disk -------------------------------------------------------------------------------

    public bool Exists(string? path) => inner.Exists(path);
    public byte[] ReadAllBytes(string path) => inner.ReadAllBytes(path);
    public Task<byte[]> ReadAllBytesAsync(string path, CancellationToken cancellationToken = default) => inner.ReadAllBytesAsync(path, cancellationToken);
    public StreamReader OpenText(string path) => inner.OpenText(path);
    public FileSystemStream OpenRead(string path) => inner.OpenRead(path);
    public IFileSystemInfo? ResolveLinkTarget(string linkPath, bool returnFinalTarget) => inner.ResolveLinkTarget(linkPath, returnFinalTarget);
    public FileAttributes GetAttributes(string path) => inner.GetAttributes(path);
    public FileAttributes GetAttributes(SafeFileHandle fileHandle) => inner.GetAttributes(fileHandle);
    public DateTime GetCreationTime(string path) => inner.GetCreationTime(path);
    public DateTime GetCreationTime(SafeFileHandle fileHandle) => inner.GetCreationTime(fileHandle);
    public DateTime GetCreationTimeUtc(string path) => inner.GetCreationTimeUtc(path);
    public DateTime GetCreationTimeUtc(SafeFileHandle fileHandle) => inner.GetCreationTimeUtc(fileHandle);
    public DateTime GetLastAccessTime(string path) => inner.GetLastAccessTime(path);
    public DateTime GetLastAccessTime(SafeFileHandle fileHandle) => inner.GetLastAccessTime(fileHandle);
    public DateTime GetLastAccessTimeUtc(string path) => inner.GetLastAccessTimeUtc(path);
    public DateTime GetLastAccessTimeUtc(SafeFileHandle fileHandle) => inner.GetLastAccessTimeUtc(fileHandle);
    public DateTime GetLastWriteTime(string path) => inner.GetLastWriteTime(path);
    public DateTime GetLastWriteTime(SafeFileHandle fileHandle) => inner.GetLastWriteTime(fileHandle);
    public DateTime GetLastWriteTimeUtc(string path) => inner.GetLastWriteTimeUtc(path);
    public DateTime GetLastWriteTimeUtc(SafeFileHandle fileHandle) => inner.GetLastWriteTimeUtc(fileHandle);
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public UnixFileMode GetUnixFileMode(string path) => inner.GetUnixFileMode(path);
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public UnixFileMode GetUnixFileMode(SafeFileHandle fileHandle) => inner.GetUnixFileMode(fileHandle);

    // ---- Changes: the path's kept text is dropped first ----------------------------------------------------

    private string Changing(string path)
    {
        if (!string.IsNullOrEmpty(path)) cache.Forget(cache.Full(path));
        return path;
    }

    public void WriteAllBytes(string path, byte[] bytes) => inner.WriteAllBytes(Changing(path), bytes);
    public void WriteAllBytes(string path, ReadOnlySpan<byte> bytes) => inner.WriteAllBytes(Changing(path), bytes);
    public Task WriteAllBytesAsync(string path, byte[] bytes, CancellationToken cancellationToken = default) => inner.WriteAllBytesAsync(Changing(path), bytes, cancellationToken);
    public Task WriteAllBytesAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) => inner.WriteAllBytesAsync(Changing(path), bytes, cancellationToken);

    public void WriteAllText(string path, string? contents) => inner.WriteAllText(Changing(path), contents);
    public void WriteAllText(string path, string? contents, Encoding encoding) => inner.WriteAllText(Changing(path), contents, encoding);
    public void WriteAllText(string path, ReadOnlySpan<char> contents) => inner.WriteAllText(Changing(path), contents);
    public void WriteAllText(string path, ReadOnlySpan<char> contents, Encoding encoding) => inner.WriteAllText(Changing(path), contents, encoding);
    public Task WriteAllTextAsync(string path, string? contents, CancellationToken cancellationToken = default) => inner.WriteAllTextAsync(Changing(path), contents, cancellationToken);
    public Task WriteAllTextAsync(string path, string? contents, Encoding encoding, CancellationToken cancellationToken = default) => inner.WriteAllTextAsync(Changing(path), contents, encoding, cancellationToken);
    public Task WriteAllTextAsync(string path, ReadOnlyMemory<char> contents, CancellationToken cancellationToken = default) => inner.WriteAllTextAsync(Changing(path), contents, cancellationToken);
    public Task WriteAllTextAsync(string path, ReadOnlyMemory<char> contents, Encoding encoding, CancellationToken cancellationToken = default) => inner.WriteAllTextAsync(Changing(path), contents, encoding, cancellationToken);

    public void WriteAllLines(string path, string[] contents) => inner.WriteAllLines(Changing(path), contents);
    public void WriteAllLines(string path, IEnumerable<string> contents) => inner.WriteAllLines(Changing(path), contents);
    public void WriteAllLines(string path, string[] contents, Encoding encoding) => inner.WriteAllLines(Changing(path), contents, encoding);
    public void WriteAllLines(string path, IEnumerable<string> contents, Encoding encoding) => inner.WriteAllLines(Changing(path), contents, encoding);
    public Task WriteAllLinesAsync(string path, IEnumerable<string> contents, CancellationToken cancellationToken = default) => inner.WriteAllLinesAsync(Changing(path), contents, cancellationToken);
    public Task WriteAllLinesAsync(string path, IEnumerable<string> contents, Encoding encoding, CancellationToken cancellationToken = default) => inner.WriteAllLinesAsync(Changing(path), contents, encoding, cancellationToken);

    public void AppendAllBytes(string path, byte[] bytes) => inner.AppendAllBytes(Changing(path), bytes);
    public void AppendAllBytes(string path, ReadOnlySpan<byte> bytes) => inner.AppendAllBytes(Changing(path), bytes);
    public Task AppendAllBytesAsync(string path, byte[] bytes, CancellationToken cancellationToken = default) => inner.AppendAllBytesAsync(Changing(path), bytes, cancellationToken);
    public Task AppendAllBytesAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) => inner.AppendAllBytesAsync(Changing(path), bytes, cancellationToken);
    public void AppendAllLines(string path, IEnumerable<string> contents) => inner.AppendAllLines(Changing(path), contents);
    public void AppendAllLines(string path, IEnumerable<string> contents, Encoding encoding) => inner.AppendAllLines(Changing(path), contents, encoding);
    public Task AppendAllLinesAsync(string path, IEnumerable<string> contents, CancellationToken cancellationToken = default) => inner.AppendAllLinesAsync(Changing(path), contents, cancellationToken);
    public Task AppendAllLinesAsync(string path, IEnumerable<string> contents, Encoding encoding, CancellationToken cancellationToken = default) => inner.AppendAllLinesAsync(Changing(path), contents, encoding, cancellationToken);
    public void AppendAllText(string path, string? contents) => inner.AppendAllText(Changing(path), contents);
    public void AppendAllText(string path, string? contents, Encoding encoding) => inner.AppendAllText(Changing(path), contents, encoding);
    public void AppendAllText(string path, ReadOnlySpan<char> contents) => inner.AppendAllText(Changing(path), contents);
    public void AppendAllText(string path, ReadOnlySpan<char> contents, Encoding encoding) => inner.AppendAllText(Changing(path), contents, encoding);
    public Task AppendAllTextAsync(string path, string? contents, CancellationToken cancellationToken = default) => inner.AppendAllTextAsync(Changing(path), contents, cancellationToken);
    public Task AppendAllTextAsync(string path, string? contents, Encoding encoding, CancellationToken cancellationToken = default) => inner.AppendAllTextAsync(Changing(path), contents, encoding, cancellationToken);
    public Task AppendAllTextAsync(string path, ReadOnlyMemory<char> contents, CancellationToken cancellationToken = default) => inner.AppendAllTextAsync(Changing(path), contents, cancellationToken);
    public Task AppendAllTextAsync(string path, ReadOnlyMemory<char> contents, Encoding encoding, CancellationToken cancellationToken = default) => inner.AppendAllTextAsync(Changing(path), contents, encoding, cancellationToken);
    public StreamWriter AppendText(string path) => inner.AppendText(Changing(path));

    public void Delete(string path) => inner.Delete(Changing(path));
    public void Copy(string sourceFileName, string destFileName) => inner.Copy(sourceFileName, Changing(destFileName));
    public void Copy(string sourceFileName, string destFileName, bool overwrite) => inner.Copy(sourceFileName, Changing(destFileName), overwrite);
    public void Move(string sourceFileName, string destFileName) => inner.Move(Changing(sourceFileName), Changing(destFileName));
    public void Move(string sourceFileName, string destFileName, bool overwrite) => inner.Move(Changing(sourceFileName), Changing(destFileName), overwrite);
    public void Replace(string sourceFileName, string destinationFileName, string? destinationBackupFileName) =>
        inner.Replace(Changing(sourceFileName), Changing(destinationFileName), destinationBackupFileName is null ? null : Changing(destinationBackupFileName));
    public void Replace(string sourceFileName, string destinationFileName, string? destinationBackupFileName, bool ignoreMetadataErrors) =>
        inner.Replace(Changing(sourceFileName), Changing(destinationFileName), destinationBackupFileName is null ? null : Changing(destinationBackupFileName), ignoreMetadataErrors);

    public FileSystemStream Create(string path) => inner.Create(Changing(path));
    public FileSystemStream Create(string path, int bufferSize) => inner.Create(Changing(path), bufferSize);
    public FileSystemStream Create(string path, int bufferSize, FileOptions options) => inner.Create(Changing(path), bufferSize, options);
    public StreamWriter CreateText(string path) => inner.CreateText(Changing(path));
    public FileSystemStream Open(string path, FileMode mode) => inner.Open(Changing(path), mode);
    public FileSystemStream Open(string path, FileMode mode, FileAccess access) => inner.Open(access == FileAccess.Read ? path : Changing(path), mode, access);
    public FileSystemStream Open(string path, FileMode mode, FileAccess access, FileShare share) => inner.Open(access == FileAccess.Read ? path : Changing(path), mode, access, share);
    public FileSystemStream Open(string path, FileStreamOptions options) => inner.Open(options.Access == FileAccess.Read ? path : Changing(path), options);
    public FileSystemStream OpenWrite(string path) => inner.OpenWrite(Changing(path));
    public IFileSystemInfo CreateSymbolicLink(string path, string pathToTarget) => inner.CreateSymbolicLink(Changing(path), pathToTarget);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void Decrypt(string path) => inner.Decrypt(Changing(path));
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void Encrypt(string path) => inner.Encrypt(Changing(path));

    public void SetAttributes(string path, FileAttributes fileAttributes) => inner.SetAttributes(path, fileAttributes);
    public void SetAttributes(SafeFileHandle fileHandle, FileAttributes fileAttributes) => inner.SetAttributes(fileHandle, fileAttributes);
    public void SetCreationTime(string path, DateTime creationTime) => inner.SetCreationTime(path, creationTime);
    public void SetCreationTime(SafeFileHandle fileHandle, DateTime creationTime) => inner.SetCreationTime(fileHandle, creationTime);
    public void SetCreationTimeUtc(string path, DateTime creationTimeUtc) => inner.SetCreationTimeUtc(path, creationTimeUtc);
    public void SetCreationTimeUtc(SafeFileHandle fileHandle, DateTime creationTimeUtc) => inner.SetCreationTimeUtc(fileHandle, creationTimeUtc);
    public void SetLastAccessTime(string path, DateTime lastAccessTime) => inner.SetLastAccessTime(path, lastAccessTime);
    public void SetLastAccessTime(SafeFileHandle fileHandle, DateTime lastAccessTime) => inner.SetLastAccessTime(fileHandle, lastAccessTime);
    public void SetLastAccessTimeUtc(string path, DateTime lastAccessTimeUtc) => inner.SetLastAccessTimeUtc(path, lastAccessTimeUtc);
    public void SetLastAccessTimeUtc(SafeFileHandle fileHandle, DateTime lastAccessTimeUtc) => inner.SetLastAccessTimeUtc(fileHandle, lastAccessTimeUtc);
    // A new write time is a new stamp, so the kept text would not be served anyway; dropping it frees the memory.
    public void SetLastWriteTime(string path, DateTime lastWriteTime) => inner.SetLastWriteTime(Changing(path), lastWriteTime);
    public void SetLastWriteTime(SafeFileHandle fileHandle, DateTime lastWriteTime) => inner.SetLastWriteTime(fileHandle, lastWriteTime);
    public void SetLastWriteTimeUtc(string path, DateTime lastWriteTimeUtc) => inner.SetLastWriteTimeUtc(Changing(path), lastWriteTimeUtc);
    public void SetLastWriteTimeUtc(SafeFileHandle fileHandle, DateTime lastWriteTimeUtc) => inner.SetLastWriteTimeUtc(fileHandle, lastWriteTimeUtc);
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void SetUnixFileMode(string path, UnixFileMode mode) => inner.SetUnixFileMode(path, mode);
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void SetUnixFileMode(SafeFileHandle fileHandle, UnixFileMode mode) => inner.SetUnixFileMode(fileHandle, mode);
}
