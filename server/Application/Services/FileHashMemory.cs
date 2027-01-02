using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2941: the content hash of a workspace file, read again only when its size or its time of writing changed. The files page asks
/// for all of them every time, and a standing agent's list has 15,000.
/// </summary>
internal static class FileHashMemory
{
    private const int MostFiles = 100_000;

    /// <summary>A file system's time steps can be this coarse: a file written just now can change again without a new time.</summary>
    private static readonly TimeSpan Settled = TimeSpan.FromSeconds(3);

    private static readonly ConcurrentDictionary<string, (long Size, DateTime Written, string Hash)> Known = new(StringComparer.Ordinal);

    public static string Read(FileInfo file)
    {
        var (path, size, written) = (file.FullName, file.Length, file.LastWriteTimeUtc);
        if (Known.TryGetValue(path, out var known) && known.Size == size && known.Written == written)
            return known.Hash;
        string hash;
        using (var stream = File.OpenRead(path))
            hash = Convert.ToHexString(SHA256.HashData(stream))[..16].ToLowerInvariant();
        if (DateTime.UtcNow - written < Settled)
            return hash;
        if (Known.Count >= MostFiles)
            Known.Clear();
        Known[path] = (size, written, hash);
        return hash;
    }
}
