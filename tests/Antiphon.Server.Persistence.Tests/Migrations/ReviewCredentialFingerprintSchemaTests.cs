using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #158: the node execution's credential fingerprint column exists after the migration (nullable, 256 characters) and a
/// recorded fingerprint list round-trips through the context. Fake keys only; the key itself is never stored.
/// </summary>
[Category("Integration")]
public sealed class ReviewCredentialFingerprintSchemaTests
{
    [Test]
    public async Task Migrated_credential_fingerprint_column_round_trips_and_never_holds_the_key()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261206200000_AddReviewCredentialFingerprints");
        var column = await db.Database.SqlQueryRaw<string>("""
            SELECT table_name || ':' || data_type || ':' || character_maximum_length || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND column_name = 'CredentialFingerprint'
            """).SingleAsync();
        column.ShouldBe("ReviewNodeExecutions:character varying:256:YES");

        const string oldKey = "fake-key-before-the-reload-0001";
        const string newKey = "fake-key-after-the-reload-0002";
        var recorded = ReviewKeyFingerprint.Append(ReviewKeyFingerprint.Of(oldKey)!.ToString(), ReviewKeyFingerprint.Of(newKey)!.ToString());
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), CreatedAt = now }, StartedAt = now, UpdatedAt = now,
        };
        var execution = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = "reviewer", Iteration = 1, Kind = ReviewNodeKind.Agent,
            Status = ReviewNodeStatus.Succeeded, CostBasis = "actual", StartedAt = now, CompletedAt = now, CredentialFingerprint = recorded,
        };
        var older = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = "intake", Iteration = 1, Kind = ReviewNodeKind.Code,
            Status = ReviewNodeStatus.Succeeded, CostBasis = "actual", StartedAt = now, CompletedAt = now,
        };
        db.ReviewRuns.Add(run);
        db.Set<ReviewNodeExecution>().AddRange(execution, older);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var stored = (await db.Set<ReviewNodeExecution>().SingleAsync(n => n.Id == execution.Id)).CredentialFingerprint;
        stored.ShouldBe(recorded);
        stored!.ShouldStartWith("...0001 sha256:");
        stored.ShouldContain(", ...0002 sha256:");
        stored.ShouldNotContain("fake-key");
        (await db.Set<ReviewNodeExecution>().SingleAsync(n => n.Id == older.Id)).CredentialFingerprint.ShouldBeNull();
    }
}
