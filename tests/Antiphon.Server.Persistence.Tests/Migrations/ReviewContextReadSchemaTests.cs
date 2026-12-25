using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #172: the reviewer reads table exists after the migration, round-trips through AppDbContext, and the store returns a
/// repo's files reviewers opened outside their pack as the next run's history.
/// </summary>
[Category("Integration")]
public sealed class ReviewContextReadSchemaTests
{
    [Test]
    public async Task Migrated_context_reads_round_trip_and_feed_the_next_runs_history()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261207010000_AddReviewContextReads");
        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT column_name || ':' || data_type || ':' || is_nullable AS "Value" FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'ReviewContextReads'
            ORDER BY column_name
            """).ToListAsync();
        // GitHub #275 follow-up: Cited (20261216155409_AddContextReadCited).
        columns.ShouldBe([
            "Cited:boolean:NO", "CreatedAt:timestamp with time zone:NO", "Greps:integer:NO", "GroupKey:character varying:NO", "Id:uuid:NO", "InPack:boolean:NO",
            "Iteration:integer:NO", "Path:character varying:NO", "PlanDecision:character varying:YES", "Reads:integer:NO",
            "Repo:character varying:NO", "RunId:uuid:NO",
        ]);
        var indexes = await db.Database.SqlQueryRaw<string>("""
            SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = current_schema() AND tablename = 'ReviewContextReads' ORDER BY indexname
            """).ToListAsync();
        indexes.ShouldBe(["IX_ReviewContextReads_Repo_CreatedAt", "IX_ReviewContextReads_RunId_Iteration", "PK_ReviewContextReads"]);

        var now = DateTime.UtcNow;
        ReviewRun Run() => new()
        {
            Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "acme/widgets", CreatedAt = now },
            StartedAt = now, UpdatedAt = now,
        };
        var first = Run();
        var next = Run();
        db.ReviewRuns.AddRange(first, next);
        await db.SaveChangesAsync();

        ReviewContextRead Read(Guid runId, string path, bool inPack, string? decision, int iteration = 1) => new()
        {
            Id = Guid.NewGuid(), RunId = runId, Iteration = iteration, Repo = "acme/widgets", GroupKey = "deep", Path = path, Reads = 2, Greps = 1,
            InPack = inPack, PlanDecision = decision, CreatedAt = now,
        };
        var store = new ReviewContextReadStore(db);
        await store.ReplaceAsync(first.Id, 1, [Read(first.Id, "src/Cache/Hydrator.cs", false, "skip"), Read(first.Id, "src/Billing/Tax.cs", true, "full")],
            CancellationToken.None);
        await db.SaveChangesAsync();
        // Replacing an iteration's rows drops the old ones.
        var cited = Read(first.Id, "src/Billing/Tax.cs", true, "full");
        cited.Cited = true;
        await store.ReplaceAsync(first.Id, 1, [Read(first.Id, "src/Cache/Hydrator.cs", false, "skip"), cited], CancellationToken.None);
        await db.SaveChangesAsync();
        // The next run's own current iteration is not its history.
        await store.ReplaceAsync(next.Id, 1, [Read(next.Id, "src/Other.cs", false, null)], CancellationToken.None);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var stored = await db.ReviewContextReads.Where(r => r.RunId == first.Id).OrderBy(r => r.Path).ToListAsync();
        stored.Select(r => (r.Path, r.Reads, r.Greps, r.InPack, r.PlanDecision)).ShouldBe(
            [("src/Billing/Tax.cs", 2, 1, true, "full"), ("src/Cache/Hydrator.cs", 2, 1, false, "skip")]);

        // GitHub #274: the context map reads the rows of the named repositories (case-insensitive) with each run's pull request.
        var (mapRows, truncated) = await store.MapReadsAsync(["acme/widgets"], now.AddDays(-1), 100, CancellationToken.None);
        truncated.ShouldBeFalse();
        mapRows.Select(r => (r.RunId, r.Path, r.InPack, r.PrNumber)).OrderBy(r => r.Path).ThenBy(r => r.RunId == next.Id)
            .ShouldBe([(first.Id, "src/Billing/Tax.cs", true, (int?)null), (first.Id, "src/Cache/Hydrator.cs", false, null), (next.Id, "src/Other.cs", false, null)]);
        // GitHub #275 follow-up: a read the group's findings cited reaches the map (the prefetch rules' Used evidence).
        mapRows.Where(r => r.Cited).Select(r => r.Path).ShouldBe(["src/Billing/Tax.cs"]);
        (await store.MapReadsAsync(["acme/widgets"], now.AddDays(-1), 2, CancellationToken.None)).Truncated.ShouldBeTrue();
        (await store.MapReadsAsync(["other/repo"], now.AddDays(-1), 100, CancellationToken.None)).Rows.ShouldBeEmpty();
        (await store.ForRunsAsync([first.Id, next.Id], CancellationToken.None)).Count.ShouldBe(3);

        db.ReviewRuns.Remove(await db.ReviewRuns.SingleAsync(r => r.Id == first.Id));
        await db.SaveChangesAsync();
        (await db.ReviewContextReads.CountAsync(r => r.RunId == first.Id)).ShouldBe(0, "a run's reads go with it");
    }

    /// <summary>
    /// GitHub #172 follow-up: the context plan's budget reads the reviewer outputs that recorded a prompt-cache prefix hit in the
    /// repo's earlier runs and this run's earlier iterations; other repos, later iterations, outputs without one and non-reviewer
    /// executions are left out.
    /// </summary>
    [Test]
    public async Task The_store_returns_earlier_reviewer_outputs_that_recorded_a_prefix_hit()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        var now = DateTime.UtcNow;
        ReviewRun Run(string repo, int minutes) => new()
        {
            Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = repo, CreatedAt = now },
            StartedAt = now.AddMinutes(minutes), UpdatedAt = now,
        };
        var earlier = Run("acme/widgets", -10);
        var current = Run("acme/widgets", 0);
        var other = Run("other/repo", -5);
        db.ReviewRuns.AddRange(earlier, current, other);
        var sequence = 0;
        ReviewNodeExecution Node(ReviewRun run, int iteration, string? group, string json) => new()
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = "reviewer", ItemKey = group, Iteration = iteration, Sequence = ++sequence,
            Kind = Antiphon.Server.Domain.Enums.ReviewNodeKind.Agent, Status = Antiphon.Server.Domain.Enums.ReviewNodeStatus.Succeeded, OutputJson = json,
        };
        const string hit = """{"findings":[],"prefixCache":{"prefixTokens":100,"prefixHitTokens":100}}""";
        db.ReviewNodeExecutions.AddRange(
            Node(earlier, 1, "security", hit), Node(earlier, 1, "deep", hit), Node(earlier, 1, "style", """{"findings":[]}"""),
            Node(earlier, 1, null, hit), Node(current, 1, "security", hit), Node(current, 2, "security", hit), Node(other, 1, "security", hit));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewContextReadStore(db);

        var rows = await store.PrefixCacheOutputsAsync("acme/widgets", current.Id, 2, 20, CancellationToken.None);

        rows.Count.ShouldBe(3);
        rows.Count(r => r.RunId == earlier.Id).ShouldBe(2);
        rows.Single(r => r.RunId == current.Id).Iteration.ShouldBe(1, "the run's own current iteration is not history");
        rows.ShouldAllBe(r => r.OutputJson.Contains("prefixCache"));
        (await store.PrefixCacheOutputsAsync("acme/widgets", current.Id, 2, 0, CancellationToken.None)).Count.ShouldBe(1,
            "no earlier runs asked: this run's earlier iterations only");
    }
}
