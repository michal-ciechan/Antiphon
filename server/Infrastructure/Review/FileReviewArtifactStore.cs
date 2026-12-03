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
        if (DirectoryFor(location) is not { } directory)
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
        if (DirectoryFor(location) is not { } directory || !Directory.Exists(directory))
            return [];
        try
        {
            return Directory.EnumerateFiles(directory, $"*-{part}.txt.gz")
                .Select(path => int.TryParse(Path.GetFileName(path).Split('-')[0], out var attempt) ? attempt : 0)
                .Where(attempt => attempt > 0)
                .Order()
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public async Task<string?> ReadAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct)
    {
        if (DirectoryFor(location) is not { } directory)
            return null;
        try
        {
            await using var file = new FileStream(Path.Combine(directory, FileName(attempt, part)),
                FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            await using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var reader = new StreamReader(gzip);
            return await reader.ReadToEndAsync(ct);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private string? DirectoryFor(ReviewArtifactLocation location)
    {
        if (string.IsNullOrWhiteSpace(_root) || location.StartedAt < time.GetUtcNow().UtcDateTime.AddDays(-_retentionDays))
            return null;
        var date = location.StartedAt;
        return Path.Combine(_root, date.ToString("yyyy", CultureInfo.InvariantCulture),
            date.ToString("MM", CultureInfo.InvariantCulture), date.ToString("dd", CultureInfo.InvariantCulture),
            location.RunId.ToString("N"), location.Iteration.ToString(CultureInfo.InvariantCulture), location.ExecutionId.ToString("N"));
    }

    private static string FileName(int attempt, string part) => $"{attempt}-{part}.txt.gz";
}
