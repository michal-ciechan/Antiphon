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
/// GitHub #165: after the migration the eval variant and import tables and the run's eval label and run-override columns exist;
/// a variant's writes bump its revision (a stale expected revision is refused), imports round-trip, and eval case runs are found
/// by their labels through the eval store and the runs-list filter.
/// </summary>
[Category("Integration")]
public sealed class ReviewEvalVariantSchemaTests
{
    [Test]
    public async Task Migrated_eval_variant_tables_and_run_labels_round_trip()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261206235000_AddReviewEvalVariants");

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT table_name || ':' || column_name || ':' || data_type || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema()
              AND (table_name IN ('ReviewEvalVariants', 'ReviewEvalImports')
                OR (table_name = 'ReviewRuns' AND column_name IN ('EvalId', 'EvalSuite', 'EvalCase', 'EvalVariant', 'EvalRepeat', 'RunOverrides')))
            """).ToListAsync();
        columns.ShouldContain("ReviewEvalVariants:DefinitionJson:jsonb:NO");
        columns.ShouldContain("ReviewEvalVariants:Revision:integer:NO");
        columns.ShouldContain("ReviewEvalImports:BundleJson:jsonb:NO");
        columns.ShouldContain("ReviewEvalImports:Variant:character varying:YES");
        columns.ShouldContain("ReviewRuns:EvalId:character varying:YES");
        columns.ShouldContain("ReviewRuns:EvalRepeat:integer:YES");
        columns.ShouldContain("ReviewRuns:RunOverrides:jsonb:YES");
        var indexes = await db.Database.SqlQueryRaw<string>("""
            SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = current_schema()
              AND tablename IN ('ReviewEvalVariants', 'ReviewEvalImports', 'ReviewRuns')
            """).ToListAsync();
        indexes.ShouldContain("IX_ReviewEvalVariants_Name");
        indexes.ShouldContain("IX_ReviewEvalImports_EvalId");
        indexes.ShouldContain("IX_ReviewRuns_EvalId");
        indexes.ShouldContain("IX_ReviewRuns_EvalSuite_EvalVariant");

        var ct = CancellationToken.None;
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var store = new ReviewEvalStore(db);
        var first = await store.SaveVariantAsync("haiku-chain", "cheap reviewers", """{ "decisionChain": "decisions-cheap" }""", "alice", now, 0, ct);
        first.Revision.ShouldBe(1);
        var second = await store.SaveVariantAsync("haiku-chain", null, """{ "decisionChain": "decisions-cheap", "checkIds": ["SEED-0001"] }""", "bob",
            now.AddHours(1), 1, ct);
        second.Revision.ShouldBe(2);
        await Should.ThrowAsync<InvalidOperationException>(() =>
            store.SaveVariantAsync("haiku-chain", null, "{}", "carol", now.AddHours(2), 1, ct));
        await store.SaveVariantAsync("baseline", null, "{}", "alice", now, null, ct);
        db.ChangeTracker.Clear();
        (await store.ListVariantsAsync(ct)).Select(v => (v.Name, v.Revision, v.UpdatedBy)).ShouldBe([("baseline", 1, "alice"), ("haiku-chain", 2, "bob")]);
        var found = (await store.FindVariantAsync(second.Id.ToString(), ct)).ShouldNotBeNull();
        found.DefinitionJson.ShouldContain("SEED-0001");
        (await db.Database.SqlQuery<string>($"""
            SELECT "DefinitionJson" -> 'checkIds' ->> 0 AS "Value" FROM "ReviewEvalVariants" WHERE "Name" = 'haiku-chain'
            """).SingleAsync()).ShouldBe("SEED-0001");
        (await store.DeleteVariantAsync("baseline", ct)).ShouldBeTrue();
        (await store.DeleteVariantAsync("baseline", ct)).ShouldBeFalse();

        await store.AddImportAsync(new ReviewEvalImport
        {
            Id = Guid.NewGuid(), EvalId = "imp000000001", Suite = "core", Variant = "engine-9", Source = "replay engine 9.1", SourceEvalId = "abc",
            BundleJson = """{ "version": 1, "evalId": "abc", "suite": "core", "cases": [] }""", Cases = 0, CostUsd = 1.25m, ImportedBy = "alice",
            ImportedAt = now,
        }, ct);
        (await store.FindImportAsync("imp000000001", ct)).ShouldNotBeNull().CostUsd.ShouldBe(1.25m);
        (await store.RecentImportsAsync("core", "engine-9", 10, ct)).ShouldHaveSingleItem();
        (await store.RecentImportsAsync("core", "other", 10, ct)).ShouldBeEmpty();

        // Two evals of one suite: labelled case runs, found by eval id, by suite and variant, and through the runs-list filter.
        ReviewRun Run(string evalId, string evalCase, string? variant, int repeat, DateTime started) => new()
        {
            Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "acme/widgets", CreatedAt = started }, StartedAt = started,
            UpdatedAt = started, Status = ReviewRunStatus.Closed, DryRun = true, CostUsd = 0.5m, EvalId = evalId, EvalSuite = "core",
            EvalCase = evalCase, EvalVariant = variant, EvalRepeat = repeat,
            RunOverrides = variant is null ? null : """{"decisionChain":"decisions-cheap","checkIds":["SEED-0001"]}""",
        };
        db.ReviewRuns.AddRange(
            Run("eval00000001", "lease", null, 1, now), Run("eval00000001", "sync", null, 1, now),
            Run("eval00000002", "lease", "haiku-chain", 1, now.AddHours(1)), Run("eval00000002", "lease", "haiku-chain", 2, now.AddHours(1)),
            new ReviewRun
            {
                Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "acme/widgets", CreatedAt = now }, StartedAt = now,
                UpdatedAt = now,
            });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var second2 = await store.EvalRunsAsync("eval00000002", ct);
        second2.Select(r => (r.Case, r.Repeat, r.Variant)).ShouldBe([("lease", 1, "haiku-chain"), ("lease", 2, "haiku-chain")]);
        (await store.RecentEvalRunsAsync("core", null, 10, ct)).Select(r => r.EvalId).Distinct().Order()
            .ShouldBe(["eval00000001", "eval00000002"]);
        (await store.RecentEvalRunsAsync(null, "haiku-chain", 10, ct)).ShouldAllBe(r => r.EvalId == "eval00000002");
        (await store.RecentEvalRunsAsync(null, null, 1, ct)).ShouldAllBe(r => r.EvalId == "eval00000002", "the most recently started eval");
        (await db.Database.SqlQuery<string>($"""
            SELECT "RunOverrides" ->> 'decisionChain' AS "Value" FROM "ReviewRuns" WHERE "EvalId" = 'eval00000002' AND "EvalRepeat" = 2
            """).SingleAsync()).ShouldBe("decisions-cheap");

        var runs = new ReviewStore(db);
        var filtered = await runs.ListRunsAsync(ReviewRunScope.Instance,
            new ReviewRunFilter { Eval = new ReviewRunEvalFilter(Suite: "core", Variant: "haiku-chain") }, ct);
        filtered.Select(r => r.EvalRepeat).Order().ShouldBe([1, 2]);
        (await runs.CountRunsAsync(ReviewRunScope.Instance, new ReviewRunFilter { Eval = new ReviewRunEvalFilter(Case: "sync") }, ct)).ShouldBe(1);
        (await runs.CountRunsAsync(ReviewRunScope.Instance, new ReviewRunFilter(), ct)).ShouldBe(5, "no eval filter keeps every run");
    }
}
