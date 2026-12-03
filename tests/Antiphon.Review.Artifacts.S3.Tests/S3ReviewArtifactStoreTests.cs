using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Antiphon.Tests.Review;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Review.Artifacts.S3.Tests;

[Category("Unit")]
public sealed class S3ReviewArtifactStoreTests : ReviewArtifactStoreContract
{
    [Test]
    public async Task Shared_artifact_store_contract()
    {
        var clock = CreateClock();
        using var store = new S3ReviewArtifactStore(new MemoryS3(clock),
            new ReviewArtifactSettings { RetentionDays = 1, S3 = new() { Bucket = "reviews" } },
            clock, NullLogger<S3ReviewArtifactStore>.Instance);
        await VerifyAsync(store, clock);
    }

    [Test]
    public async Task Preserves_dated_keys_and_gzip_and_expires_objects_using_conditional_delete()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 3, 23, 59, 0, TimeSpan.Zero));
        var client = new MemoryS3(clock);
        var settings = new ReviewArtifactSettings
        {
            RetentionDays = 1, MaxBytes = 1024,
            S3 = new() { Bucket = "reviews", Prefix = "/tenant/review/", ServerSideEncryption = "AES256" },
        };
        using var store = new S3ReviewArtifactStore(client, settings, clock, NullLogger<S3ReviewArtifactStore>.Instance);
        var location = new ReviewArtifactLocation(Guid.NewGuid(), Guid.NewGuid(), 1, clock.GetUtcNow().UtcDateTime,
            clock.GetUtcNow().UtcDateTime, "owner/repo", 110, "review", "security");
        var prefix = $"tenant/review/2026/12/03/_owner_repo/110/{location.RunId:N}/1/_review-_security-{location.ExecutionId:N}/";
        var ct = CancellationToken.None;
        await store.WriteAsync(location, 1, "transcript", "", ct);
        client.Objects[prefix + "1-transcript.txt.gz"].Body.Take(2).ShouldBe(new byte[] { 0x1f, 0x8b });
        (await store.ReadAsync(location, 1, "transcript", ct)).ShouldBe("");
        await store.DeleteAsync(location, 1, "transcript", ct);
        await store.WriteAsync(location, 1, "input", new string('x', 1001) + "\U0001F680" + new string('y', 100), ct);
        await store.WriteAsync(location, 1, "output", "answer", ct);
        client.Objects[prefix + "1-input.txt.gz"].Body.Take(2).ShouldBe(new byte[] { 0x1f, 0x8b });
        client.LastEncryption.ShouldBe(ServerSideEncryptionMethod.AES256);
        var input = await store.ReadAsync(location, 1, "input", ct);
        input.ShouldNotBeNull();
        input.ShouldEndWith("[artifact truncated]");
        input.ShouldNotContain("\uFFFD");

        clock.Advance(TimeSpan.FromHours(1));
        var retry = location with { StartedAt = clock.GetUtcNow().UtcDateTime };
        await store.WriteAsync(retry, 2, "input", "next", ct);
        (await store.ListAsync(retry, ct)).ShouldBe([
            new(1, "input"), new(1, "output"), new(2, "input"),
        ]);
        client.Objects["tenant/review/unmanaged.txt.gz"] = new([], location.StartedAt!.Value, "unmanaged");

        clock.Advance(TimeSpan.FromHours(23.5));
        (await store.ReadAsync(retry, 1, "input", ct)).ShouldBeNull();
        var racedKey = prefix + "1-output.txt.gz";
        client.BeforeDelete = key =>
        {
            if (key == racedKey)
                client.Objects[key] = client.Objects[key] with { ETag = "refreshed", Written = clock.GetUtcNow().UtcDateTime };
        };
        (await store.DeleteOlderThanAsync(clock.GetUtcNow().AddDays(-1), ct)).ShouldBe(1);
        client.Objects.Keys.Order().ShouldBe(new[] { racedKey, prefix + "2-input.txt.gz", "tenant/review/unmanaged.txt.gz" }.Order());
        await store.DeleteAsync(retry, 2, "input", ct);
        (await store.ReadAsync(retry, 2, "input", ct)).ShouldBeNull();
    }

    [Test]
    public async Task Maps_missing_keys_but_surfaces_bucket_and_permission_errors()
    {
        var clock = new FakeTimeProvider();
        var client = new MemoryS3(clock);
        var settings = new ReviewArtifactSettings { S3 = new() { Bucket = "reviews" } };
        using var store = new S3ReviewArtifactStore(client, settings, clock, NullLogger<S3ReviewArtifactStore>.Instance);
        var location = new ReviewArtifactLocation(Guid.NewGuid(), Guid.NewGuid(), 1, clock.GetUtcNow().UtcDateTime);
        var ct = CancellationToken.None;

        (await store.ReadAsync(location, 1, "input", ct)).ShouldBeNull();
        await store.DeleteAsync(location, 1, "input", ct);
        client.GetFailure = new AmazonS3Exception("bucket missing") { StatusCode = HttpStatusCode.NotFound, ErrorCode = "NoSuchBucket" };
        (await Should.ThrowAsync<AmazonS3Exception>(() => store.ReadAsync(location, 1, "input", ct)))
            .ErrorCode.ShouldBe("NoSuchBucket");

        var denied = new AmazonS3Exception("denied") { StatusCode = HttpStatusCode.Forbidden, ErrorCode = "AccessDenied" };
        client.GetFailure = denied;
        (await Should.ThrowAsync<AmazonS3Exception>(() => store.ReadAsync(location, 1, "input", ct)))
            .ErrorCode.ShouldBe("AccessDenied");
        client.PutFailure = denied;
        await store.WriteAsync(location, 1, "input", "unwritten", ct);
        (await store.ListAsync(location, ct)).ShouldBeEmpty();
    }

    private sealed record StoredObject(byte[] Body, DateTime Written, string ETag);

    private sealed class MemoryS3(FakeTimeProvider clock) : AmazonS3Client(
        new BasicAWSCredentials("fixture-id", "fixture-key"), new AmazonS3Config { ServiceURL = "http://127.0.0.1:1" })
    {
        public Dictionary<string, StoredObject> Objects { get; } = new(StringComparer.Ordinal);
        public ServerSideEncryptionMethod? LastEncryption { get; private set; }
        public Action<string>? BeforeDelete { get; set; }
        public AmazonS3Exception? GetFailure { get; set; }
        public AmazonS3Exception? PutFailure { get; set; }

        public override async Task<PutObjectResponse> PutObjectAsync(PutObjectRequest request, CancellationToken ct)
        {
            request.BucketName.ShouldBe("reviews");
            if (PutFailure is { } failure)
                throw failure;
            using var buffer = new MemoryStream();
            await request.InputStream.CopyToAsync(buffer, ct);
            var bytes = buffer.ToArray();
            Objects[request.Key] = new(bytes, clock.GetUtcNow().UtcDateTime,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)));
            LastEncryption = request.ServerSideEncryptionMethod;
            return new();
        }

        public override Task<GetObjectResponse> GetObjectAsync(string bucketName, string key, CancellationToken ct)
        {
            if (GetFailure is { } failure)
                throw failure;
            if (!Objects.TryGetValue(key, out var item))
                throw new AmazonS3Exception("missing") { StatusCode = HttpStatusCode.NotFound, ErrorCode = "NoSuchKey" };
            return Task.FromResult(new GetObjectResponse { ResponseStream = new MemoryStream(item.Body), LastModified = item.Written });
        }

        public override Task<ListObjectsV2Response> ListObjectsV2Async(ListObjectsV2Request request, CancellationToken ct)
        {
            var keys = Objects.Keys.Where(key => key.StartsWith(request.Prefix, StringComparison.Ordinal)
                    && string.CompareOrdinal(key, request.ContinuationToken) > 0).Order(StringComparer.Ordinal).Take(2).ToArray();
            return Task.FromResult(new ListObjectsV2Response
            {
                IsTruncated = keys.Length == 2,
                NextContinuationToken = keys.FirstOrDefault(),
                S3Objects = keys.Take(1).Select(key => new S3Object
                {
                    Key = key, LastModified = Objects[key].Written, ETag = Objects[key].ETag,
                }).ToList(),
            });
        }

        public override Task<DeleteObjectResponse> DeleteObjectAsync(DeleteObjectRequest request, CancellationToken ct)
        {
            BeforeDelete?.Invoke(request.Key);
            if (request.IfMatch is { } tag && Objects.TryGetValue(request.Key, out var item) && item.ETag != tag)
                throw new AmazonS3Exception("changed") { StatusCode = HttpStatusCode.PreconditionFailed };
            Objects.Remove(request.Key);
            return Task.FromResult(new DeleteObjectResponse());
        }
    }
}
