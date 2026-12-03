using System.Globalization;
using System.IO.Compression;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Review;

public sealed class FileReviewArtifactStore(IOptions<ReviewArtifactSettings> settings, TimeProvider time, ILogger<FileReviewArtifactStore> logger)
    : IReviewArtifactStore
{
    private readonly string? _root = settings.Value.Path;
    private readonly int _maxBytes = Math.Clamp(settings.Value.MaxBytes, 1024, 16 * 1024 * 1024);
    private readonly int _retentionDays = Math.Clamp(settings.Value.RetentionDays, 1, 3650);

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
            await using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                var length = bytes.Length;
                if (length > _maxBytes)
                {
                    ReadOnlyMemory<byte> marker = "\n[artifact truncated]"u8.ToArray();
                    length = _maxBytes - marker.Length;
                    while ((bytes[length] & 0xC0) == 0x80)
                        length--;
                    await gzip.WriteAsync(bytes.AsMemory(0, length), ct);
                    await gzip.WriteAsync(marker, ct);
                }
                else
                    await gzip.WriteAsync(bytes, ct);
            }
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

    public IReadOnlyList<int> Attempts(ReviewArtifactLocation location, string part)
    {
        if (!ValidPart(part))
            return [];
        var cutoff = Cutoff;
        return ReadDirectories(location).SelectMany(directory => List(directory, part, cutoff))
            .Distinct().Order().ToArray();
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
                await using var gzip = new GZipStream(file, CompressionMode.Decompress);
                using var reader = new StreamReader(gzip);
                return await reader.ReadToEndAsync(ct);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        }
        return null;
    }

    private DateTime Cutoff => time.GetUtcNow().UtcDateTime.AddDays(-_retentionDays);

    private static IReadOnlyList<int> List(string directory, string part, DateTime cutoff)
    {
        if (!Directory.Exists(directory))
            return [];
        try
        {
            return new DirectoryInfo(directory).EnumerateFiles($"*-{part}.txt.gz")
                .Where(file => file.LastWriteTimeUtc >= cutoff)
                .Select(file => AttemptNumber(file.Name))
                .Where(attempt => attempt > 0)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static int AttemptNumber(string name) =>
        int.TryParse(name.AsSpan(0, name.IndexOf('-')), NumberStyles.None, CultureInfo.InvariantCulture, out var attempt)
            ? attempt : 0;

    private IEnumerable<string> ReadDirectories(ReviewArtifactLocation location)
    {
        if (DirectoryFor(location) is { } current)
            yield return current;
        if (location.RunStartedAt is not null && DirectoryFor(location with { RunStartedAt = null }) is { } legacy)
            yield return legacy;
    }

    private string? DirectoryFor(ReviewArtifactLocation location)
    {
        if (string.IsNullOrWhiteSpace(_root) || (location.RunStartedAt ?? location.StartedAt) is not { } date)
            return null;
        var day = Path.Combine(_root, date.ToString("yyyy", CultureInfo.InvariantCulture),
            date.ToString("MM", CultureInfo.InvariantCulture), date.ToString("dd", CultureInfo.InvariantCulture));
        var run = location.RunId.ToString("N");
        var iteration = location.Iteration.ToString(CultureInfo.InvariantCulture);
        var execution = location.ExecutionId.ToString("N");
        if (location.RunStartedAt is null)
            return Path.Combine(day, run, iteration, execution);

        var repo = Slug(location.Repo ?? "unknown");
        var pr = location.PrNumber?.ToString(CultureInfo.InvariantCulture) ?? "local";
        var node = Slug(location.NodeId ?? "node");
        var item = location.ItemKey is { Length: > 0 } key ? "-" + Slug(key) : "";
        return Path.Combine(day, repo, pr, run, iteration, $"{node}{item}-{execution}");
    }

    // A fixed prefix and a bounded alphabet make these safe path segments on Windows and Linux.
    private static string Slug(string value) =>
        "_" + new string(value.Take(48).Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());

    private static bool ValidPart(string part) => part is "input" or "output" or "transcript";

    private static string FileName(int attempt, string part) =>
        $"{attempt.ToString(CultureInfo.InvariantCulture)}-{part}.txt.gz";
}
