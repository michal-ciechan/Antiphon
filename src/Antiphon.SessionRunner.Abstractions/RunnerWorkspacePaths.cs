namespace Antiphon.SessionRunner;

/// <summary>
/// Link-following path resolution shared by the runner workspace code and the Herdr attach check
/// (Herdr extraction slice 8: moved verbatim out of <c>RunnerWorkspaceService</c> and
/// <c>RunnerWorkspaceUseGate</c>, which forward here, so the Herdr project can normalize a pane's
/// cwd the same way without referencing the runner).
/// </summary>
internal static class RunnerWorkspacePaths
{
    /// <summary>Follow directory and file links. Null when a link cannot be resolved.</summary>
    internal static string? TryResolveFinal(string path) => TryResolveFinal(path, ResolveFinalTarget);

    /// <summary>
    /// <see cref="TryResolveFinal(string)"/> over a final-target resolver seam, so a test can stand in for a
    /// platform resolution failure that the local file system cannot produce.
    /// </summary>
    internal static string? TryResolveFinal(string path, Func<FileSystemInfo, FileSystemInfo?> resolveFinal)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root))
            return full;
        var segments = full[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        for (var i = 0; i < segments.Length; i++)
        {
            var candidate = Path.Combine(current, segments[i]);
            if (IsSymbolicLink(candidate))
            {
                if (!TryResolveLinkTarget(candidate, resolveFinal, out var resolved))
                    return null;
                current = resolved;
                continue;
            }

            FileSystemInfo? info = Directory.Exists(candidate)
                ? new DirectoryInfo(candidate)
                : File.Exists(candidate) ? new FileInfo(candidate) : null;
            if (info is null)
                return Path.GetFullPath(Path.Combine(current, Path.Combine(segments[i..])));
            current = Path.GetFullPath(info.FullName);
        }

        return Path.GetFullPath(current);
    }

    /// <summary>
    /// True when <paramref name="path"/> is a symlink or junction. <see cref="File.Exists"/> is
    /// false for a dangling link, so it cannot answer this.
    /// </summary>
    internal static bool IsSymbolicLink(string path) =>
        LinkTargetOf(new FileInfo(path)) is not null
        || LinkTargetOf(new DirectoryInfo(path)) is not null;

    private static string? LinkTargetOf(FileSystemInfo info)
    {
        try
        {
            return info.LinkTarget;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Follow the link to a target that exists. An unresolved link, including a dangling one,
    /// returns false so the caller refuses the write.
    /// </summary>
    private static bool TryResolveLinkTarget(
        string path, Func<FileSystemInfo, FileSystemInfo?> resolveFinal, out string resolved)
    {
        resolved = "";
        FileSystemInfo? final = null;
        foreach (FileSystemInfo info in new FileSystemInfo[] { new DirectoryInfo(path), new FileInfo(path) })
        {
            try
            {
                var found = resolveFinal(info);
                if (found is not null)
                {
                    final = found;
                    break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file/directory mismatch throws. The other shape may still resolve the same link. Windows
                // denies the final open of a file link to a directory: unresolved, so the caller refuses.
            }
        }

        if (final is null)
            return false;
        var full = Path.GetFullPath(final.FullName);
        // The target path, not the link. Exists is false when the final target was never created.
        if (!Directory.Exists(full) && !File.Exists(full))
            return false;
        resolved = full;
        return true;
    }

    private static FileSystemInfo? ResolveFinalTarget(FileSystemInfo info) =>
        info.ResolveLinkTarget(returnFinalTarget: true);

    /// <summary>The workspace identity of <paramref name="path"/>: its final target without a trailing separator.</summary>
    internal static string? Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var resolved = TryResolveFinal(path);
        return resolved is null ? null : Path.TrimEndingDirectorySeparator(resolved);
    }
}
