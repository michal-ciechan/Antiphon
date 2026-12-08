using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #192: after the migration the learn proposals carry the A/B eval gate's columns (the suite, the proposal's own cases as an array
/// defaulting to empty, both evals and the variant, estimate and spend, when it ran, the jsonb outcome table) and the status index, and an
/// evaluated proposal round-trips through AppDbContext, found by the per-day cap's query.
/// </summary>
[Category("Integration")]
public sealed class ReviewLearnEvalSchemaTests
{
    [Test]
    public async Task Migrated_learn_proposal_eval_columns_round_trip()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261207135427_AddReviewLearnEval");
        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT column_name || ':' || data_type || ':' || is_nullable || ':' || coalesce(column_default, '') AS "Value" FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'ReviewLearnProposals' AND column_name LIKE 'Eval%' AND column_name <> 'EvalResult'
            ORDER BY column_name
            """).ToListAsync();
        columns.ShouldBe([
            "EvalBaselineId:character varying:YES:", "EvalCandidateId:character varying:YES:", "EvalCases:ARRAY:NO:'{}'::text[]",
            "EvalCompletedAt:timestamp with time zone:YES:", "EvalCostUsd:numeric:NO:0.0", "EvalEstimateUsd:numeric:NO:0.0", "EvalJson:jsonb:YES:",
            "EvalStartedAt:timestamp with time zone:YES:", "EvalSuite:character varying:YES:", "EvalVariant:character varying:YES:",
        ]);
        (await db.Database.SqlQueryRaw<string>("""
            SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = current_schema() AND tablename = 'ReviewLearnProposals'
              AND indexname = 'IX_ReviewLearnProposals_Status_EvalStartedAt'
            """).ToListAsync()).ShouldHaveSingleItem();

        var now = DateTime.UtcNow;
        var proposal = new ReviewLearnProposal
        {
            Id = Guid.NewGuid(), LearnRunId = Guid.NewGuid(), Trigger = "on-demand", Status = "merged", Kind = "context-note", Host = ReviewHost.GitHub,
            Repo = "acme/widgets", Repos = ["acme/widgets"], LayerKind = "repo", NormalizedKey = "context-note|SEED-0001|label x", RequestedBy = "ops",
            EvalResult = "A/B passed (merge): new case fails -> passes", EvalSuite = "ab-1a2b3c4d", EvalCases = ["widgets-19200-a1b2c3"],
            EvalBaselineId = "0123456789ab", EvalCandidateId = "ba9876543210", EvalVariant = "learn-1a2b3c4d", EvalEstimateUsd = 2.5m, EvalCostUsd = 0.123456m,
            EvalStartedAt = now, EvalCompletedAt = now, EvalJson = """{"decision":"merge","reasons":[]}""", CreatedAt = now, UpdatedAt = now,
        };
        db.ReviewLearnProposals.Add(proposal);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var stored = await db.ReviewLearnProposals.SingleAsync(p => p.Id == proposal.Id);
        (stored.EvalSuite, stored.EvalBaselineId, stored.EvalCandidateId, stored.EvalVariant, stored.EvalCostUsd)
            .ShouldBe(("ab-1a2b3c4d", "0123456789ab", "ba9876543210", "learn-1a2b3c4d", 0.123456m));
        stored.EvalCases.ShouldBe(["widgets-19200-a1b2c3"]);
        stored.EvalJson!.ShouldContain("\"decision\"");
        (await db.ReviewLearnProposals.Where(p => p.EvalStartedAt >= now.Date).SumAsync(p => p.EvalCostUsd > 0 ? p.EvalCostUsd : p.EvalEstimateUsd))
            .ShouldBe(0.123456m);
    }
}
