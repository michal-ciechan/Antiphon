using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #191: after the migration the learn proposals table exists with its columns (array columns for signals, threads, repos and
/// promotions, jsonb provenance) and indexes, and a proposal round-trips through AppDbContext, found by a repo it was promoted from.
/// </summary>
[Category("Integration")]
public sealed class ReviewLearnProposalSchemaTests
{
    [Test]
    public async Task Migrated_learn_proposals_round_trip()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261207132327_AddReviewLearnProposals");
        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT column_name || ':' || data_type || ':' || is_nullable AS "Value" FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'ReviewLearnProposals'
              AND column_name IN ('SignalIds', 'SourceThreads', 'Repos', 'PromotedFrom', 'ProvenanceJson', 'EvalResult', 'GateId', 'NormalizedKey',
                                  'Status', 'LayerKind', 'CostUsd', 'PatchText')
            ORDER BY column_name
            """).ToListAsync();
        columns.ShouldBe([
            "CostUsd:numeric:NO", "EvalResult:character varying:YES", "GateId:uuid:YES", "LayerKind:character varying:NO",
            "NormalizedKey:character varying:NO", "PatchText:text:YES", "PromotedFrom:ARRAY:NO", "ProvenanceJson:jsonb:YES", "Repos:ARRAY:NO",
            "SignalIds:ARRAY:NO", "SourceThreads:ARRAY:NO", "Status:character varying:NO",
        ]);
        var indexes = await db.Database.SqlQueryRaw<string>("""
            SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = current_schema() AND tablename = 'ReviewLearnProposals' ORDER BY indexname
            """).ToListAsync();
        // GitHub #192 (AddReviewLearnEval) adds the Status/EvalStartedAt index for the A/B gate's pass and its per-day cost cap.
        indexes.ShouldBe([
            "IX_ReviewLearnProposals_LearnRunId", "IX_ReviewLearnProposals_NormalizedKey_LayerKind", "IX_ReviewLearnProposals_Repo_CreatedAt",
            "IX_ReviewLearnProposals_Status_EvalStartedAt", "PK_ReviewLearnProposals",
        ]);

        var now = DateTime.UtcNow;
        var signal = Guid.NewGuid();
        var from = Guid.NewGuid();
        var proposal = new ReviewLearnProposal
        {
            Id = Guid.NewGuid(), LearnRunId = Guid.NewGuid(), Trigger = "scheduled", Status = "awaiting-eval", Kind = "context-note", Host = ReviewHost.GitHub,
            Repo = "acme/deploy", Repos = ["acme/deploy", "acme/infra"], Team = "acme/platform", CheckId = "DEPLOY-1", LayerKind = "team",
            Layer = "team acme/platform@0123456789ab", LayerRepo = "acme/platform-review", FilePath = "prompts/learn-1a2b3c4d.patch.md",
            Target = "check:DEPLOY-1", Anchor = "prompt", NormalizedKey = "context-note|DEPLOY-1|label x only for fixed ip firewall",
            Change = "Only add label X when a firewall needs a fixed IP.", PatchText = "---\npatches: check:DEPLOY-1\n---\n@append prompt\nx\n",
            SignalIds = [signal], SourceThreads = ["https://github.com/acme/deploy/pull/7#discussion_r1"],
            ProvenanceJson = """{"threads":["https://github.com/acme/deploy/pull/7#discussion_r1"],"eval":"awaiting (GitHub #192)"}""",
            Chain = "completions-deep", Model = "deep-1", PromptVersion = "learn-v1-0123456789ab", CostUsd = 0.012345m, PromotedFrom = [from],
            PullRequestNumber = 12, PullRequestUrl = "https://github.com/acme/platform-review/pull/12", Branch = "antiphon/learn-1-team-1",
            RequestedBy = "dana", CreatedAt = now, UpdatedAt = now,
        };
        db.ReviewLearnProposals.Add(proposal);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var stored = await db.ReviewLearnProposals.SingleAsync(p => p.Repos.Contains("acme/infra"));
        (stored.Id, stored.Status, stored.LayerKind, stored.CostUsd).ShouldBe((proposal.Id, "awaiting-eval", "team", 0.012345m));
        stored.SignalIds.ShouldBe([signal]);
        stored.PromotedFrom.ShouldBe([from]);
        stored.SourceThreads.ShouldBe(["https://github.com/acme/deploy/pull/7#discussion_r1"]);
        stored.ProvenanceJson!.ShouldContain("awaiting (GitHub #192)");
        stored.EvalResult.ShouldBeNull("the eval gate (#192) fills it");
        (await db.ReviewLearnProposals.Select(p => p.SignalIds).ToListAsync()).SelectMany(ids => ids).ShouldContain(signal);
    }
}
