using System.Net;
using System.Runtime.CompilerServices;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;

namespace Antiphon.Review.Artifacts.S3;

public sealed class S3ReviewArtifactStore(
    IAmazonS3 client, ReviewArtifactSettings settings, TimeProvider time, ILogger<S3ReviewArtifactStore> logger,
    Func<ReviewArtifactSettings>? current = null)
    : IReviewArtifactStore, IDisposable
{
    private readonly string _bucket = settings.S3.Bucket ?? throw new ArgumentException("Review:Artifacts:S3:Bucket is required.");
    private readonly string _prefix = settings.S3.Prefix.Trim('/');
    private readonly ServerSideEncryptionMethod? _encryption = ParseEncryption(settings.S3.ServerSideEncryption);

    public bool Enabled => true;
    public int MaxBytes => Limits.EffectiveMaxBytes;
    private DateTime Cutoff => time.GetUtcNow().UtcDateTime.AddDays(-Limits.EffectiveRetentionDays);

    /// <summary>
    /// CARD-2494: the size and retention limits come from the live settings when given, read per use; the bucket, prefix, encryption and
    /// client the store was created with stay until a restart.
    /// </summary>
    private ReviewArtifactSettings Limits => current?.Invoke() ?? settings;

    public static S3ReviewArtifactStore Create(ReviewArtifactSettings settings, TimeProvider time,
        ILogger<S3ReviewArtifactStore> logger, Func<ReviewArtifactSettings>? current = null)
    {
        var s3 = settings.S3;
        if (string.IsNullOrWhiteSpace(s3.Bucket) || string.IsNullOrWhiteSpace(s3.Region))
            throw new ArgumentException("Review:Artifacts:S3 requires Bucket and Region.");
        if (string.IsNullOrWhiteSpace(s3.AccessKeyId) != string.IsNullOrWhiteSpace(s3.SecretAccessKey)
            || (!string.IsNullOrWhiteSpace(s3.SessionToken) && string.IsNullOrWhiteSpace(s3.AccessKeyId)))
            throw new ArgumentException("Review:Artifacts:S3 requires both AccessKeyId and SecretAccessKey for explicit credentials.");
        _ = ParseEncryption(s3.ServerSideEncryption);
        var config = new AmazonS3Config { ForcePathStyle = s3.ForcePathStyle, MaxErrorRetry = 2 };
        if (string.IsNullOrWhiteSpace(s3.ServiceUrl))
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(s3.Region);
        else
        {
            if (!Uri.TryCreate(s3.ServiceUrl, UriKind.Absolute, out var url)
                || url.Scheme is not ("https" or "http") || url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0)
                throw new ArgumentException("Review:Artifacts:S3:ServiceUrl must be an HTTP or HTTPS endpoint.");
            config.ServiceURL = s3.ServiceUrl;
            config.AuthenticationRegion = s3.Region;
        }

        var client = string.IsNullOrWhiteSpace(s3.AccessKeyId)
            ? new AmazonS3Client(config)
            : new AmazonS3Client(string.IsNullOrWhiteSpace(s3.SessionToken)
                ? new BasicAWSCredentials(s3.AccessKeyId, s3.SecretAccessKey)
                : new SessionAWSCredentials(s3.AccessKeyId, s3.SecretAccessKey, s3.SessionToken), config);
        return new(client, settings, time, logger, current);
    }

    private static ServerSideEncryptionMethod? ParseEncryption(string? value) => value switch
    {
        null or "" => null,
        "AES256" => ServerSideEncryptionMethod.AES256,
        "aws:kms" => ServerSideEncryptionMethod.AWSKMS,
        _ => throw new ArgumentException("Review:Artifacts:S3:ServerSideEncryption must be AES256 or aws:kms."),
    };

    public async Task WriteAsync(ReviewArtifactLocation location, int attempt, string part, string text, CancellationToken ct)
    {
        if (Key(location, attempt, part) is not { } key)
            return;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var compressed = new MemoryStream();
            await ReviewArtifactFormat.WriteGzipAsync(compressed, text, MaxBytes, budget.Token);
            // A unique gzip header comment gives identical rewrites different ETags, so an
            // expiry sweep cannot delete a fresh rewrite using an old conditional delete.
            using var body = AddGzipComment(compressed);
            var request = new PutObjectRequest
            {
                BucketName = _bucket, Key = key, ContentType = "application/gzip", InputStream = body,
                ServerSideEncryptionMethod = _encryption,
            };
            await client.PutObjectAsync(request, budget.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is AmazonServiceException or IOException or OperationCanceledException)
        {
            logger.LogWarning("Could not write review artifact for {ExecutionId}: {ErrorType}", location.ExecutionId, ex.GetType().Name);
        }
    }

    private static MemoryStream AddGzipComment(MemoryStream compressed)
    {
        var bytes = compressed.GetBuffer();
        bytes[3] |= 0x10; // RFC 1952 FCOMMENT
        var result = new MemoryStream(checked((int)compressed.Length + 33));
        result.Write(bytes, 0, 10);
        result.Write(System.Text.Encoding.ASCII.GetBytes(Guid.NewGuid().ToString("N")));
        result.WriteByte(0);
        result.Write(bytes, 10, checked((int)compressed.Length - 10));
        result.Position = 0;
        return result;
    }

    public async Task<IReadOnlyList<ReviewArtifactPart>> ListAsync(ReviewArtifactLocation location, CancellationToken ct)
    {
        if (ReviewArtifactFormat.DirectoryKey(location) is not { } directory)
            return [];
        var prefix = Prefix + directory + "/";
        var cutoff = Cutoff;
        var parts = new List<ReviewArtifactPart>();
        await foreach (var item in ObjectsAsync(prefix, ct))
            if (item.LastModified >= cutoff && ReviewArtifactFormat.ParseFileName(item.Key[prefix.Length..]) is { } part)
                parts.Add(part);
        return parts.OrderBy(part => part.Attempt).ToArray();
    }

    public async Task<string?> ReadAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct)
    {
        if (Key(location, attempt, part) is not { } key)
            return null;
        try
        {
            using var response = await client.GetObjectAsync(_bucket, key, ct);
            return response.LastModified < Cutoff ? null : await ReviewArtifactFormat.ReadGzipAsync(response.ResponseStream, ct);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound && ex.ErrorCode != "NoSuchBucket")
        {
            return null;
        }
    }

    public async Task DeleteAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct)
    {
        if (Key(location, attempt, part) is { } key)
            await client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucket, Key = key }, ct);
    }

    public async Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct)
    {
        var removed = 0;
        await foreach (var item in ObjectsAsync(Prefix, ct))
        {
            if (item.LastModified is not { } written || written >= cutoff.UtcDateTime || string.IsNullOrEmpty(item.ETag)
                || !ReviewArtifactFormat.IsArtifactKey(item.Key[Prefix.Length..]))
                continue;
            try
            {
                await client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucket, Key = item.Key, IfMatch = item.ETag }, ct);
                removed++;
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
            {
                // Another writer changed the object between listing and deletion.
            }
        }
        return removed;
    }

    private string Prefix => _prefix.Length == 0 ? "" : _prefix + "/";

    // GitHub #134: the run-aware pruner. Only keys in the dated artifact layout under the prefix are counted or deleted.
    public bool CanPrune => true;

    public async Task<ReviewArtifactInventory> InventoryAsync(CancellationToken ct)
    {
        var runs = new Dictionary<Guid, ReviewArtifactRunUsage>();
        await foreach (var item in ObjectsAsync(Prefix, ct))
        {
            if (RunOf(item.Key) is not { } run)
                continue;
            var (runId, date) = run;
            var written = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddDays(1);
            if (item.LastModified is { } modified && modified.ToUniversalTime() > written)
                written = modified.ToUniversalTime();
            var size = item.Size ?? 0;
            runs[runId] = runs.TryGetValue(runId, out var seen)
                ? seen with
                {
                    OldestDate = seen.OldestDate < date ? seen.OldestDate : date,
                    LastWrittenAt = seen.LastWrittenAt > written ? seen.LastWrittenAt : written,
                    Bytes = seen.Bytes + size,
                    Files = seen.Files + 1,
                }
                : new ReviewArtifactRunUsage(runId, date, written, size, 1);
        }
        return new ReviewArtifactInventory(runs.Values.OrderBy(run => run.OldestDate).ToArray());
    }

    public async Task<IReadOnlyList<ReviewArtifactRunDeletion>> DeleteRunsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct)
    {
        var results = runIds.Distinct().ToDictionary(id => id, id => new ReviewArtifactRunDeletion(id, 0, 0));
        if (results.Count == 0)
            return [];
        var targets = new List<(Guid RunId, S3Object Item)>();
        await foreach (var item in ObjectsAsync(Prefix, ct))
            if (RunOf(item.Key) is { } run && results.ContainsKey(run.RunId))
                targets.Add((run.RunId, item));
        foreach (var (runId, item) in targets)
        {
            var total = results[runId];
            try
            {
                // Conditional on the listed ETag, as the expiry sweep: an object rewritten since the listing is kept.
                await client.DeleteObjectAsync(new DeleteObjectRequest
                {
                    BucketName = _bucket, Key = item.Key, IfMatch = string.IsNullOrEmpty(item.ETag) ? null : item.ETag,
                }, ct);
                results[runId] = total with { Files = total.Files + 1, Bytes = total.Bytes + (item.Size ?? 0) };
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
            {
                results[runId] = total with { Kept = total.Kept + 1 };
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is AmazonServiceException or IOException)
            {
                logger.LogWarning("Could not prune review artifact of run {RunId}: {ErrorType}", runId, ex.GetType().Name);
                results[runId] = total with { Error = ex.GetType().Name };
            }
        }
        return results.Values.ToArray();
    }

    /// <summary>The run id and dated folder of a managed artifact key under the prefix, else null.</summary>
    private (Guid RunId, DateOnly Date)? RunOf(string key)
    {
        if (!key.StartsWith(Prefix, StringComparison.Ordinal))
            return null;
        var relative = key[Prefix.Length..];
        if (!ReviewArtifactFormat.IsArtifactKey(relative))
            return null;
        var segments = relative.Split('/');
        return Guid.TryParseExact(segments[^4], "N", out var runId)
            && DateOnly.TryParseExact(string.Join('/', segments.Take(3)), "yyyy/MM/dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var date)
            ? (runId, date) : null;
    }

    private string? Key(ReviewArtifactLocation location, int attempt, string part) =>
        attempt > 0 && ReviewArtifactFormat.ValidPart(part) && ReviewArtifactFormat.DirectoryKey(location) is { } directory
            ? Prefix + directory + "/" + ReviewArtifactFormat.FileName(attempt, part) : null;

    private async IAsyncEnumerable<S3Object> ObjectsAsync(string prefix, [EnumeratorCancellation] CancellationToken ct)
    {
        string? continuation = null;
        do
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(20));
            var page = await client.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = _bucket, Prefix = prefix, ContinuationToken = continuation,
            }, budget.Token);
            foreach (var item in page.S3Objects ?? [])
                if (item.Key.StartsWith(prefix, StringComparison.Ordinal))
                    yield return item;
            continuation = page.IsTruncated == true
                ? page.NextContinuationToken ?? throw new IOException("S3 returned a truncated page without a continuation token.")
                : null;
        } while (continuation is not null);
    }

    public void Dispose() => client.Dispose();
}
