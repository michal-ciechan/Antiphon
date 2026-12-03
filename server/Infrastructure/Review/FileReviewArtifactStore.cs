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
    private readonly int _maxBytes = settings.Value.EffectiveMaxBytes;
    private readonly int _retentionDays = settings.Value.EffectiveRetentionDays;

    public bool Enabled => !string.IsNullOrWhiteSpace(_root);
    public int MaxBytes => _maxBytes;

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
                await WriteGzipAsync(file, text, _maxBytes, ct);
            using var lease = settings.Value.SweepEnabled ? await LockDirectoryAsync(directory, ct) : null;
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

    private DateTime Cutoff => time.GetUtcNow().UtcDateTime.AddDays(-_retentionDays);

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

    private static async Task<FileStream> LockDirectoryAsync(string directory, CancellationToken ct)
    {
        var path = Path.Combine(directory, ".artifact.lock");
        for (var retry = 0; ; retry++)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 11 or 32 or 33 && retry < 20)
            {
                await Task.Delay(50, ct);
            }
        }
    }
}
