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
        columns.ShouldBe([
            "CreatedAt:timestamp with time zone:NO", "Greps:integer:NO", "GroupKey:character varying:NO", "Id:uuid:NO", "InPack:boolean:NO",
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
        await store.ReplaceAsync(first.Id, 1, [Read(first.Id, "src/Cache/Hydrator.cs", false, "skip"), Read(first.Id, "src/Billing/Tax.cs", true, "full")],
            CancellationToken.None);
        await db.SaveChangesAsync();
        // The next run's own current iteration is not its history.
        await store.ReplaceAsync(next.Id, 1, [Read(next.Id, "src/Other.cs", false, null)], CancellationToken.None);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var stored = await db.ReviewContextReads.Where(r => r.RunId == first.Id).OrderBy(r => r.Path).ToListAsync();
        stored.Select(r => (r.Path, r.Reads, r.Greps, r.InPack, r.PlanDecision)).ShouldBe(
            [("src/Billing/Tax.cs", 2, 1, true, "full"), ("src/Cache/Hydrator.cs", 2, 1, false, "skip")]);

        var history = await store.MissedAsync("acme/widgets", next.Id, 1, 20, CancellationToken.None);
        history.ShouldBe([new Antiphon.Server.Application.Interfaces.ReviewContextReadHistory("src/Cache/Hydrator.cs", 1, 3, "skip")]);
        (await store.MissedAsync("other/repo", next.Id, 1, 20, CancellationToken.None)).ShouldBeEmpty();
        (await store.ForRunsAsync([first.Id, next.Id], CancellationToken.None)).Count.ShouldBe(3);

        db.ReviewRuns.Remove(await db.ReviewRuns.SingleAsync(r => r.Id == first.Id));
        await db.SaveChangesAsync();
        (await db.ReviewContextReads.CountAsync(r => r.RunId == first.Id)).ShouldBe(0, "a run's reads go with it");
    }
}
