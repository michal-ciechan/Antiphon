using System.Globalization;
using static Antiphon.Server.Application.Core.ReviewArtifactFormat;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Review;

public sealed class FileReviewArtifactStore(IOptions<ReviewArtifactSettings> settings, TimeProvider time, ILogger<FileReviewArtifactStore> logger)
    : IReviewArtifactStore
{
    private readonly string? _root = settings.Value.Path;
    // CARD-2494: the path and SweepEnabled (whether the sweeper runs, decided at startup) are read once; the size and retention
    // limits per use, so a Review:Artifacts override of them applies at once.
    private readonly bool _sweep = settings.Value.SweepEnabled;

    public bool Enabled => !string.IsNullOrWhiteSpace(_root);
    public int MaxBytes => settings.Value.EffectiveMaxBytes;

    public async Task WriteAsync(ReviewArtifactLocation location, int attempt, string part, string text, CancellationToken ct)
    {
        if (DirectoryFor(location) is not { } directory || !ValidPart(part) || attempt < 1)
            return;
        var path = Path.Combine(directory, FileName(attempt, part));
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(directory);
            await using (var file = File.Create(temporary))
                await WriteGzipAsync(file, text, MaxBytes, ct);
            using var lease = _sweep ? await LockDirectoryAsync(directory, ct) : null;
            File.SetLastWriteTimeUtc(temporary, time.GetUtcNow().UtcDateTime);
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not write review artifact for {ExecutionId}: {ErrorType}", location.ExecutionId, ex.GetType().Name);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public Task<IReadOnlyList<ReviewArtifactPart>> ListAsync(ReviewArtifactLocation location, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var cutoff = Cutoff;
        IReadOnlyList<ReviewArtifactPart> parts = ReadDirectories(location).SelectMany(directory => List(directory, cutoff))
            .Distinct().OrderBy(part => part.Attempt).ToArray();
        return Task.FromResult(parts);
    }

    public async Task<string?> ReadAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct)
    {
        if (!ValidPart(part) || attempt < 1)
            return null;
        var cutoff = Cutoff;
        foreach (var directory in ReadDirectories(location))
        {
            var path = Path.Combine(directory, FileName(attempt, part));
            try
            {
                if (File.GetLastWriteTimeUtc(path) < cutoff)
                    continue;
                await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                return await ReadGzipAsync(file, ct);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        }
        return null;
    }

    private DateTime Cutoff => time.GetUtcNow().UtcDateTime.AddDays(-settings.Value.EffectiveRetentionDays);

    private static IReadOnlyList<ReviewArtifactPart> List(string directory, DateTime cutoff)
    {
        if (!Directory.Exists(directory))
            return [];
        try
        {
            return new DirectoryInfo(directory).EnumerateFiles("*.txt.gz")
                .Where(file => file.LastWriteTimeUtc >= cutoff)
                .Select(file => ParseFileName(file.Name))
                .OfType<ReviewArtifactPart>()
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private IEnumerable<string> ReadDirectories(ReviewArtifactLocation location)
    {
        if (DirectoryFor(location) is { } current)
            yield return current;
        if (location.RunStartedAt is not null && DirectoryFor(location with { RunStartedAt = null }) is { } legacy)
            yield return legacy;
    }

    private string? DirectoryFor(ReviewArtifactLocation location) =>
        Enabled && DirectoryKey(location) is { } key ? Path.Combine(_root!, key.Replace('/', Path.DirectorySeparatorChar)) : null;

    public async Task DeleteAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct)
    {
        if (!ValidPart(part) || attempt < 1)
            return;
        foreach (var directory in ReadDirectories(location).Where(Directory.Exists))
        {
            using var lease = await LockDirectoryAsync(directory, ct);
            File.Delete(Path.Combine(directory, FileName(attempt, part)));
        }
    }

    public async Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct)
    {
        if (!Enabled || !Directory.Exists(_root) || File.GetAttributes(_root!).HasFlag(FileAttributes.ReparsePoint))
            return 0;
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            RecurseSubdirectories = true,
            MaxRecursionDepth = 8,
        };
        var removed = 0;
        foreach (var path in Directory.EnumerateFiles(_root!, "*.txt.gz", options))
        {
            ct.ThrowIfCancellationRequested();
            if (!IsArtifactKey(Path.GetRelativePath(_root!, path).Replace(Path.DirectorySeparatorChar, '/'))
                || File.GetLastWriteTimeUtc(path) >= cutoff.UtcDateTime)
                continue;
            using var lease = await LockDirectoryAsync(Path.GetDirectoryName(path)!, ct);
            var file = new FileInfo(path);
            if (file.Exists && file.LastWriteTimeUtc < cutoff.UtcDateTime && !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                file.Delete();
                removed++;
            }
        }
        return removed;
    }

    // GitHub #134: the run-aware pruner's inventory and whole-run deletion.
    //
    // Safety rules, each enforced below: every path is resolved with Path.GetFullPath and must be strictly under the
    // configured root; a directory or file that is a reparse point (symlink, junction, mount point) is never followed,
    // listed through or deleted; only a run directory in the dated layout (yyyy/MM/dd/<run> or yyyy/MM/dd/_repo/pr/<run>,
    // the run in "N" GUID form) is ever a deletion target; deletion is file by file, by exact path, inside that run's
    // iteration/execution folders; a folder is removed only when empty, up to and never including the root. A failure on
    // one run is reported on its result and the next run is still tried.

    private const string LockFileName = ".artifact.lock";

    public bool CanPrune => Enabled;

    public Task<ReviewArtifactInventory> InventoryAsync(CancellationToken ct)
    {
        if (PruneRoot() is not { } root)
            return Task.FromResult(ReviewArtifactInventory.Empty);
        var runs = new Dictionary<Guid, ReviewArtifactRunUsage>();
        foreach (var run in RunDirectories(root, ct))
        {
            ct.ThrowIfCancellationRequested();
            var (files, bytes, newest) = Measure(run.Path);
            var lastWritten = run.Date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddDays(1);
            if (newest > lastWritten)
                lastWritten = newest;
            runs[run.RunId] = runs.TryGetValue(run.RunId, out var seen)
                ? seen with
                {
                    OldestDate = seen.OldestDate < run.Date ? seen.OldestDate : run.Date,
                    LastWrittenAt = seen.LastWrittenAt > lastWritten ? seen.LastWrittenAt : lastWritten,
                    Bytes = seen.Bytes + bytes,
                    Files = seen.Files + files,
                }
                : new ReviewArtifactRunUsage(run.RunId, run.Date, lastWritten, bytes, files);
        }
        var (free, volume) = VolumeSpace(root);
        return Task.FromResult(new ReviewArtifactInventory(runs.Values.OrderBy(run => run.OldestDate).ToArray(), free, volume));
    }

    public async Task<IReadOnlyList<ReviewArtifactRunDeletion>> DeleteRunsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct)
    {
        var results = runIds.Distinct().ToDictionary(id => id, id => new ReviewArtifactRunDeletion(id, 0, 0));
        if (results.Count == 0 || PruneRoot() is not { } root)
            return results.Values.ToArray();
        foreach (var run in RunDirectories(root, ct).Where(run => results.ContainsKey(run.RunId)).ToArray())
        {
            ct.ThrowIfCancellationRequested();
            var total = results[run.RunId];
            try
            {
                var (files, bytes, kept) = await DeleteRunDirectoryAsync(root, run, ct);
                results[run.RunId] = total with { Files = total.Files + files, Bytes = total.Bytes + bytes, Kept = total.Kept + kept };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                logger.LogWarning("Could not prune review artifacts of run {RunId}: {ErrorType}", run.RunId, ex.GetType().Name);
                results[run.RunId] = total with { Error = $"{ex.GetType().Name}: {ex.Message}" };
            }
        }
        return results.Values.ToArray();
    }

    /// <summary>The full root path, when capture is on and the root is an existing directory that is not a link.</summary>
    private string? PruneRoot()
    {
        if (!Enabled)
            return null;
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_root!));
            var info = new DirectoryInfo(root);
            return info.Exists && !IsLink(info) ? root : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal readonly record struct RunDirectory(Guid RunId, DateOnly Date, string Path);

    /// <summary>Every run directory in the dated layout under <paramref name="root"/>, never through a link.</summary>
    internal static IEnumerable<RunDirectory> RunDirectories(string root, CancellationToken ct)
    {
        foreach (var year in Subdirectories(root, name => IsDigits(name, 4)))
        foreach (var month in Subdirectories(year.FullName, name => IsDigits(name, 2)))
        foreach (var day in Subdirectories(month.FullName, name => IsDigits(name, 2)))
        {
            ct.ThrowIfCancellationRequested();
            if (!DateOnly.TryParseExact($"{year.Name}/{month.Name}/{day.Name}", "yyyy/MM/dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date))
                continue;
            foreach (var child in Subdirectories(day.FullName, _ => true))
            {
                if (IsRunName(child.Name, out var legacy))
                    yield return new(legacy, date, child.FullName);
                else if (child.Name.StartsWith('_'))
                    foreach (var pr in Subdirectories(child.FullName, name => name == "local" || IsDigits(name, 0)))
                    foreach (var run in Subdirectories(pr.FullName, name => IsRunName(name, out _)))
                        yield return new(Guid.ParseExact(run.Name, "N"), date, run.FullName);
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="path"/> is a run directory of <paramref name="runId"/> in the dated layout, strictly under
    /// the full, trimmed <paramref name="root"/>, with no link on the way from the root to it.
    /// </summary>
    internal static bool IsPrunableRunDirectory(string root, string path, Guid runId)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!IsStrictlyUnder(root, full))
            return false;
        var segments = Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (segments.Length is not (4 or 6) || segments.Any(segment => segment is "" or "." or ".."))
            return false;
        if (!IsDigits(segments[0], 4) || !IsDigits(segments[1], 2) || !IsDigits(segments[2], 2)
            || !DateOnly.TryParseExact(string.Join('/', segments.Take(3)), "yyyy/MM/dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _))
            return false;
        if (!IsRunName(segments[^1], out var named) || named != runId)
            return false;
        if (segments.Length == 6 && (!segments[3].StartsWith('_') || !(segments[4] == "local" || IsDigits(segments[4], 0))))
            return false;
        for (DirectoryInfo? directory = new(full); directory is not null; directory = directory.Parent)
        {
            if (!directory.Exists || IsLink(directory))
                return false;
            if (PathsEqual(Path.TrimEndingDirectorySeparator(directory.FullName), root))
                return true;
        }
        return false;
    }

    private async Task<(int Files, long Bytes, int Kept)> DeleteRunDirectoryAsync(string root, RunDirectory run, CancellationToken ct)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(run.Path));
        if (!IsPrunableRunDirectory(root, full, run.RunId))
            throw new InvalidOperationException("The run directory is outside the dated artifact layout or behind a link.");
        var (files, bytes, kept) = (0, 0L, 0);
        foreach (var entry in new DirectoryInfo(full).EnumerateFileSystemInfos().ToArray())
        {
            if (entry is not DirectoryInfo iteration || IsLink(entry) || !IsDigits(entry.Name, 0))
            {
                kept++;
                continue;
            }
            foreach (var item in iteration.EnumerateFileSystemInfos().ToArray())
            {
                if (item is not DirectoryInfo execution || IsLink(item) || !IsExecutionName(item.Name))
                {
                    kept++;
                    continue;
                }
                var (deleted, freed, left) = await DeleteExecutionFilesAsync(full, execution, ct);
                (files, bytes, kept) = (files + deleted, bytes + freed, kept + left);
                TryRemoveEmpty(full, execution.FullName);
            }
            TryRemoveEmpty(full, iteration.FullName);
        }
        if (TryRemoveEmpty(root, full))
        {
            // The dated parents (pr, repo, day, month, year) go only when empty, and never the root itself.
            for (var parent = Path.GetDirectoryName(full); parent is not null && IsStrictlyUnder(root, parent);
                 parent = Path.GetDirectoryName(parent))
            {
                if (!TryRemoveEmpty(root, parent))
                    break;
            }
        }
        return (files, bytes, kept);
    }

    private static async Task<(int Files, long Bytes, int Kept)> DeleteExecutionFilesAsync(string runDirectory, DirectoryInfo execution,
        CancellationToken ct)
    {
        var (files, bytes, kept) = (0, 0L, 0);
        var lockPath = Path.GetFullPath(Path.Combine(execution.FullName, LockFileName));
        using (await LockDirectoryAsync(execution.FullName, ct))
        {
            foreach (var entry in execution.EnumerateFileSystemInfos().ToArray())
            {
                ct.ThrowIfCancellationRequested();
                if (entry is not FileInfo file || IsLink(file))
                {
                    kept++;
                    continue;
                }
                var path = Path.GetFullPath(file.FullName);
                if (PathsEqual(path, lockPath))
                    continue;
                if (!IsStrictlyUnder(runDirectory, path))
                {
                    kept++;
                    continue;
                }
                var length = file.Length;
                File.Delete(path);
                files++;
                bytes += length;
            }
        }
        try { File.Delete(lockPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return (files, bytes, kept);
    }

    /// <summary>Removes <paramref name="directory"/> when it is strictly under <paramref name="root"/>, not a link, and empty.</summary>
    private static bool TryRemoveEmpty(string root, string directory)
    {
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            var info = new DirectoryInfo(full);
            if (!IsStrictlyUnder(root, full) || !info.Exists || IsLink(info) || info.EnumerateFileSystemInfos().Any())
                return false;
            Directory.Delete(full, recursive: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static (int Files, long Bytes, DateTime Newest) Measure(string runDirectory)
    {
        // run/iteration/execution/file: files sit two directory levels below the run.
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            RecurseSubdirectories = true,
            MaxRecursionDepth = 2,
            IgnoreInaccessible = true,
        };
        var (files, bytes, newest) = (0, 0L, DateTime.MinValue);
        try
        {
            foreach (var file in new DirectoryInfo(runDirectory).EnumerateFiles("*", options))
            {
                if (file.Name == LockFileName)
                    continue;
                files++;
                bytes += file.Length;
                if (file.LastWriteTimeUtc > newest)
                    newest = file.LastWriteTimeUtc;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return (files, bytes, newest);
    }

    private (long? Free, long? Total) VolumeSpace(string root)
    {
        try
        {
            // Off Windows any folder names the volume it is on. Do not list the volumes: on macOS two first DriveInfo.GetDrives()
            // calls at once read freed memory, which ends the process (GitHub #377).
            var drive = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(root)! : root);
            return (drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            logger.LogWarning(ex, "The free space of the review artifact volume could not be read: {Reason}", ex.Message);
            return (null, null);
        }
    }

    private static DirectoryInfo[] Subdirectories(string directory, Func<string, bool> name)
    {
        try
        {
            return new DirectoryInfo(directory).EnumerateDirectories()
                .Where(child => name(child.Name) && !IsLink(child))
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool IsLink(FileSystemInfo entry) =>
        entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || entry.LinkTarget is not null;

    private static bool IsDigits(string value, int length) =>
        value.Length > 0 && (length == 0 || value.Length == length) && value.All(char.IsAsciiDigit);

    private static bool IsRunName(string name, out Guid runId) =>
        Guid.TryParseExact(name, "N", out runId) && name == runId.ToString("N");

    private static bool IsExecutionName(string name) =>
        IsRunName(name, out _)
        || (name.Length > 33 && name[0] == '_' && name[^33] == '-' && IsRunName(name[^32..], out _));

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool PathsEqual(string left, string right) => string.Equals(left, right, PathComparison);

    /// <summary>Whether <paramref name="path"/> resolves strictly inside the full <paramref name="root"/> (never the root itself).</summary>
    internal static bool IsStrictlyUnder(string root, string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return full.Length > prefix.Length && full.StartsWith(prefix, PathComparison);
    }

    // Windows: sharing or lock violation. Linux: EAGAIN 11. macOS: EWOULDBLOCK 35.
    private static bool IsHeldElsewhere(IOException ex) =>
        (ex.HResult & 0xffff) is 11 or 32 or 33 || OperatingSystem.IsMacOS() && ex.HResult == 35;

    private static async Task<FileStream> LockDirectoryAsync(string directory, CancellationToken ct)
    {
        var path = Path.Combine(directory, ".artifact.lock");
        for (var retry = 0; ; retry++)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when (IsHeldElsewhere(ex) && retry < 20)
            {
                await Task.Delay(50, ct);
            }
        }
    }
}
