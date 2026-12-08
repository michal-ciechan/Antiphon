using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #204: after the migration a learn proposal carries the layer its file was written to (<c>TargetLayer</c>) and why auto-merge never
/// applies to it (<c>AutoMergeBlock</c>), both nullable, and a targeted, blocked proposal round-trips through AppDbContext.
/// </summary>
[Category("Integration")]
public sealed class ReviewLearnTargetSchemaTests
{
    [Test]
    public async Task Migrated_learn_proposal_target_columns_round_trip()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261208011255_AddReviewLearnTargets");
        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT column_name || ':' || data_type || ':' || is_nullable || ':' || coalesce(character_maximum_length::text, '') AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'ReviewLearnProposals' AND column_name IN ('TargetLayer', 'AutoMergeBlock')
            ORDER BY column_name
            """).ToListAsync();
        columns.ShouldBe(["AutoMergeBlock:character varying:YES:1000", "TargetLayer:character varying:YES:16"]);

        var now = DateTime.UtcNow;
        var proposal = new ReviewLearnProposal
        {
            Id = Guid.NewGuid(), LearnRunId = Guid.NewGuid(), Trigger = "on-demand", Status = "proposed", Kind = "context-note", Host = ReviewHost.GitHub,
            Repo = "acme/widgets", Repos = ["acme/widgets"], LayerKind = "repo", TargetLayer = "team", LayerRepo = "acme/review-config",
            FilePath = "teams/platform/prompts/learn-1a2b3c4d.patch.md", NormalizedKey = "context-note|SEED-0001|label x", RequestedBy = "ops",
            AutoMergeBlock = "Auto-merge never applies: it changes check SEC-1, which is requiresHuman.", CreatedAt = now, UpdatedAt = now,
        };
        db.ReviewLearnProposals.Add(proposal);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var stored = await db.ReviewLearnProposals.SingleAsync(p => p.Id == proposal.Id);
        (stored.LayerKind, stored.TargetLayer, stored.LayerRepo).ShouldBe(("repo", "team", "acme/review-config"));
        stored.AutoMergeBlock.ShouldBe("Auto-merge never applies: it changes check SEC-1, which is requiresHuman.");
        (await db.ReviewLearnProposals.CountAsync(p => p.Id == proposal.Id && p.AutoMergeBlock != null && p.TargetLayer == "team")).ShouldBe(1);
    }
}
