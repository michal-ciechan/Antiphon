using Antiphon.Review.Artifacts.Postgres;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #171: the artifact blob table's part name is widened to 64 characters, so a model call's record parts
/// (<c>call-{32 hex}</c>, <c>-request</c>, <c>-response</c>) and transcript ranges are stored by the Postgres artifact store.
/// </summary>
[Category("Integration")]
public sealed class ReviewModelCallPartSchemaTests
{
    [Test]
    public async Task Migrated_part_column_holds_model_call_parts_through_EF_and_the_store()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain(id => id.EndsWith("_WidenReviewArtifactPart"));
        var length = await db.Database.SqlQuery<int>($"""
            SELECT character_maximum_length AS "Value" FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'ReviewArtifactBlobs' AND column_name = 'Part'
            """).SingleAsync();
        length.ShouldBe(64);

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero));
        var created = clock.GetUtcNow().UtcDateTime;
        var location = new ReviewArtifactLocation(Guid.NewGuid(), Guid.NewGuid(), 1, created);
        var callId = Guid.NewGuid();
        var ct = CancellationToken.None;

        // Through EF: the longest call part (call-{32 hex}-response, 46 characters) round-trips.
        var response = ReviewArtifactParts.CallResponse(callId);
        response.Length.ShouldBe(46);
        using var gzip = new MemoryStream();
        await ReviewArtifactFormat.WriteGzipAsync(gzip, "{\"id\":\"resp-1\"}", 64 * 1024, ct);
        db.ReviewArtifactBlobs.Add(new ReviewArtifactBlob
        {
            RunId = location.RunId, ExecutionId = location.ExecutionId, Iteration = location.Iteration,
            Attempt = 1, Part = response, Body = gzip.ToArray(), CreatedAt = created, LastWrittenAt = created,
        });
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        (await db.ReviewArtifactBlobs.AsNoTracking().SingleAsync(row => row.Part == response, ct)).Body.ShouldBe(gzip.ToArray());

        // Through the store: the record and the request are written, listed and read back.
        var store = new PostgresReviewArtifactStore(() => new NpgsqlConnection(isolated.ConnectionString),
            new ReviewArtifactSettings(), clock, NullLogger<PostgresReviewArtifactStore>.Instance);
        await store.WriteAsync(location, 1, ReviewArtifactParts.CallRecord(callId), "{\"schema\":\"antiphon.model-call.v1\"}", ct);
        await store.WriteAsync(location, 1, ReviewArtifactParts.CallRequest(callId), "{\"model\":\"jev\"}", ct);
        (await store.ListAsync(location, ct)).Select(part => part.Part).Order(StringComparer.Ordinal).ShouldBe(
            new[] { ReviewArtifactParts.CallRecord(callId), ReviewArtifactParts.CallRequest(callId), response }.Order(StringComparer.Ordinal));
        (await store.ReadAsync(location, 1, ReviewArtifactParts.CallRequest(callId), ct)).ShouldBe("{\"model\":\"jev\"}");
        (await store.ReadAsync(location, 1, response, ct)).ShouldBe("{\"id\":\"resp-1\"}");
    }
}
