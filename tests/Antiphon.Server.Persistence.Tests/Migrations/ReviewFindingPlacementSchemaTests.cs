using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>GitHub #155: a finding's facts score, placement score and placement columns exist after the migration and round-trip.</summary>
[Category("Integration")]
public sealed class ReviewFindingPlacementSchemaTests
{
    [Test]
    public async Task Migrated_placement_columns_round_trip_through_app_db_context()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261206170000_AddReviewFindingPlacement");
        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT column_name || ':' || data_type || ':' || coalesce(character_maximum_length::text, '-') || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'ReviewFindings' AND column_name IN ('VerifierFacts', 'PlacedBy', 'Placement')
            ORDER BY column_name
            """).ToListAsync();
        columns.ShouldBe([
            "PlacedBy:character varying:16:YES",
            "Placement:character varying:16:YES",
            "VerifierFacts:double precision:-:YES",
        ]);

        var now = DateTime.UtcNow;
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), CreatedAt = now },
            StartedAt = now, UpdatedAt = now,
        };
        var placed = Finding(run.Id, "F1", now);
        placed.Confidence = 0.4;
        placed.VerifierFacts = 0.86;
        placed.PlacedBy = "facts";
        placed.Placement = "inline";
        var older = Finding(run.Id, "F2", now);
        db.ReviewRuns.Add(run);
        db.ReviewFindings.AddRange(placed, older);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var rows = await db.ReviewFindings.Where(f => f.RunId == run.Id).ToDictionaryAsync(f => f.Key);
        rows["F1"].VerifierFacts.ShouldBe(0.86);
        rows["F1"].PlacedBy.ShouldBe("facts");
        rows["F1"].Placement.ShouldBe("inline");
        rows["F1"].Confidence.ShouldBe(0.4);
        rows["F2"].VerifierFacts.ShouldBeNull("findings stored before GitHub #155 keep no facts score");
        rows["F2"].PlacedBy.ShouldBeNull();
        rows["F2"].Placement.ShouldBeNull();
    }

    /// <summary>GitHub #155 follow-up: the worth score column exists after its migration and round-trips; older findings read null.</summary>
    [Test]
    public async Task Migrated_verifier_worth_column_round_trips_through_app_db_context()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261207210000_AddReviewFindingVerifierWorth");
        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT column_name || ':' || data_type || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'ReviewFindings' AND column_name = 'VerifierWorth'
            """).ToListAsync();
        columns.ShouldBe(["VerifierWorth:double precision:YES"]);

        var now = DateTime.UtcNow;
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), CreatedAt = now },
            StartedAt = now, UpdatedAt = now,
        };
        var scored = Finding(run.Id, "F1", now);
        scored.VerifierFacts = 0.9;
        scored.VerifierWorth = 0.5;
        scored.PlacedBy = "facts";
        var older = Finding(run.Id, "F2", now);
        db.ReviewRuns.Add(run);
        db.ReviewFindings.AddRange(scored, older);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var rows = await db.ReviewFindings.Where(f => f.RunId == run.Id).ToDictionaryAsync(f => f.Key);
        rows["F1"].VerifierWorth.ShouldBe(0.5);
        rows["F1"].VerifierFacts.ShouldBe(0.9);
        rows["F2"].VerifierWorth.ShouldBeNull("findings stored before the worth score was kept read null");
    }

    private static ReviewFinding Finding(Guid runId, string key, DateTime now) => new()
    {
        Id = Guid.NewGuid(), RunId = runId, Key = key, Severity = ReviewSeverity.Major, FilePath = "src/Lease.cs", LineStart = 12,
        Anchor = "release();", Title = "Released twice", Body = "A second release throws.", Status = ReviewFindingStatus.Open,
        SyncState = ReviewSyncState.NotApplicable, CreatedAt = now, UpdatedAt = now,
    };
}
