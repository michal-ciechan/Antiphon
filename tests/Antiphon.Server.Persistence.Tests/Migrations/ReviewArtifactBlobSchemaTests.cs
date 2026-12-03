using Antiphon.Review.Artifacts.Postgres;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.Review;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

[Category("Integration")]
public sealed class ReviewArtifactBlobSchemaTests : ReviewArtifactStoreContract
{
    [Test]
    public async Task Shared_artifact_store_contract()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        var clock = CreateClock();
        var store = new PostgresReviewArtifactStore(() => new NpgsqlConnection(isolated.ConnectionString),
            new ReviewArtifactSettings { RetentionDays = 1 }, clock, NullLogger<PostgresReviewArtifactStore>.Instance);
        await VerifyAsync(store, clock);
    }

    [Test]
    public async Task Migrated_table_round_trips_through_EF_and_store_and_expires_old_parts()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain(id => id.EndsWith("_AddReviewArtifactBlobs"));
        var indexes = await db.Database.SqlQuery<string>($"""
            SELECT indexname AS "Value" FROM pg_indexes
            WHERE schemaname = current_schema() AND tablename = 'ReviewArtifactBlobs'
            """).ToListAsync();
        indexes.ShouldContain("PK_ReviewArtifactBlobs");
        indexes.ShouldContain("IX_ReviewArtifactBlobs_LastWrittenAt");

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 3, 15, 0, 0, TimeSpan.Zero));
        var created = clock.GetUtcNow().UtcDateTime;
        var location = new ReviewArtifactLocation(Guid.NewGuid(), Guid.NewGuid(), 1, created);
        var store = new PostgresReviewArtifactStore(() => new NpgsqlConnection(isolated.ConnectionString),
            new ReviewArtifactSettings { RetentionDays = 1 }, clock, NullLogger<PostgresReviewArtifactStore>.Instance);
        var ct = CancellationToken.None;
        using var gzip = new MemoryStream();
        await ReviewArtifactFormat.WriteGzipAsync(gzip, "written through EF", store.MaxBytes, ct);
        db.ReviewArtifactBlobs.Add(new ReviewArtifactBlob
        {
            RunId = location.RunId, ExecutionId = location.ExecutionId, Iteration = location.Iteration,
            Attempt = 1, Part = "input", Body = gzip.ToArray(), CreatedAt = created, LastWrittenAt = created,
        });
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        (await db.ReviewArtifactBlobs.AsNoTracking().SingleAsync(ct)).Body.ShouldBe(gzip.ToArray());
        (await store.ReadAsync(location, 1, "input", ct)).ShouldBe("written through EF");
        (await store.ListAsync(location with { Iteration = 2 }, ct)).ShouldBeEmpty();

        await store.WriteAsync(location, 1, "output", "old answer", ct);
        clock.Advance(TimeSpan.FromHours(23));
        await store.WriteAsync(location, 1, "output", "updated answer", ct);

        var updated = await db.ReviewArtifactBlobs.AsNoTracking().SingleAsync(row => row.Part == "output", ct);
        updated.CreatedAt.ShouldBe(created);
        updated.LastWrittenAt.ShouldBe(clock.GetUtcNow().UtcDateTime);
        updated.Body.Take(2).ShouldBe(new byte[] { 0x1f, 0x8b });
        clock.Advance(TimeSpan.FromHours(2));
        (await store.ListAsync(location, ct)).ShouldBe([new(1, "output")]);
        (await store.ReadAsync(location, 1, "input", ct)).ShouldBeNull();
        (await store.ReadAsync(location, 1, "output", ct)).ShouldBe("updated answer");
        (await store.DeleteOlderThanAsync(clock.GetUtcNow().AddDays(-1), ct)).ShouldBe(1);
        (await db.ReviewArtifactBlobs.CountAsync(ct)).ShouldBe(1);
        await store.DeleteAsync(location, 1, "output", ct);
        (await db.ReviewArtifactBlobs.CountAsync(ct)).ShouldBe(0);
    }
}
