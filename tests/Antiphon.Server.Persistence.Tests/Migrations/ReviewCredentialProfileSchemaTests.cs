using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #157: the credential profile columns on review runs and node executions exist after the migration with the spend
/// index, round-trip through the context, and a profile's spend sums only its own executions inside the cap window.
/// </summary>
[Category("Integration")]
public sealed class ReviewCredentialProfileSchemaTests
{
    [Test]
    public async Task Migrated_credential_profile_columns_round_trip_and_sum_a_profiles_spend()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261206190000_AddReviewCredentialProfiles");
        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT table_name || ':' || data_type || ':' || character_maximum_length || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND column_name = 'CredentialProfile'
            ORDER BY table_name
            """).ToListAsync();
        columns.ShouldBe(["ReviewEvalReplyRuns:character varying:64:YES", "ReviewNodeExecutions:character varying:64:YES", "ReviewRuns:character varying:64:YES"]);
        var index = await db.Database.SqlQueryRaw<string>("""
            SELECT indexdef AS "Value" FROM pg_indexes
            WHERE schemaname = current_schema() AND indexname = 'IX_ReviewNodeExecutions_CredentialProfile_CompletedAt'
            """).SingleAsync();
        index.ShouldContain("(\"CredentialProfile\", \"CompletedAt\")");

        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), CreatedAt = now },
            StartedAt = now, UpdatedAt = now, CredentialProfile = "ab-tests",
        };
        ReviewNodeExecution Node(string? profile, decimal cost, DateTime? completed, DateTime? started = null) => new()
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = "reviewer", Iteration = 1, Kind = ReviewNodeKind.Agent,
            Status = ReviewNodeStatus.Succeeded, CostUsd = cost, CostBasis = "actual", CredentialProfile = profile,
            StartedAt = started ?? completed, CompletedAt = completed,
        };
        var recent = Node("ab-tests", 4.25m, now.AddDays(-1));
        db.ReviewRuns.Add(run);
        db.Set<ReviewNodeExecution>().AddRange(
            recent,
            Node("ab-tests", 10m, now.AddDays(-40)),
            Node("ab-tests", 1.5m, null, started: now.AddHours(-2)),
            Node("team-b", 7m, now.AddDays(-1)),
            Node(null, 3m, now.AddDays(-1)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        (await db.ReviewRuns.SingleAsync(r => r.Id == run.Id)).CredentialProfile.ShouldBe("ab-tests");
        (await db.Set<ReviewNodeExecution>().SingleAsync(n => n.Id == recent.Id)).CredentialProfile.ShouldBe("ab-tests");

        (await ReviewCredentialSpendQuery.SpentAsync(db, "ab-tests", 30, now, CancellationToken.None)).ShouldBe(5.75m);
        (await ReviewCredentialSpendQuery.SpentAsync(db, "ab-tests", null, now, CancellationToken.None)).ShouldBe(15.75m);
        (await ReviewCredentialSpendQuery.SpentAsync(db, null, null, now, CancellationToken.None)).ShouldBe(3m, "Default is the rows without a profile");
        (await ReviewCredentialSpendQuery.SpentAsync(db, "unused", null, now, CancellationToken.None)).ShouldBe(0m);
    }
}
