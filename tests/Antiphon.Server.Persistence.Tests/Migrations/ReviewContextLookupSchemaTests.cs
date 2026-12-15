using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #274: the reviewer lookups table exists after the migration, keeps a search's result files, replaces one iteration's calls,
/// returns a run's calls by iteration, group and order, and goes with its run.
/// </summary>
[Category("Integration")]
public sealed class ReviewContextLookupSchemaTests
{
    [Test]
    public async Task C274_migrated_lookups_round_trip_replace_per_iteration_and_go_with_the_run()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261215005000_AddReviewContextLookups");
        var indexes = await db.Database.SqlQueryRaw<string>("""
            SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = current_schema() AND tablename = 'ReviewContextLookups' ORDER BY indexname
            """).ToListAsync();
        indexes.ShouldBe(["IX_ReviewContextLookups_Repo_CreatedAt", "IX_ReviewContextLookups_RunId_Iteration", "PK_ReviewContextLookups"]);

        var now = DateTime.UtcNow;
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "acme/widgets", CreatedAt = now },
            StartedAt = now, UpdatedAt = now,
        };
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync();
        ReviewContextLookup Lookup(int iteration, string group, int sequence, string tool, string? path, string? pattern = null, List<string>? files = null) => new()
        {
            Id = Guid.NewGuid(), RunId = run.Id, Iteration = iteration, Repo = "acme/widgets", GroupKey = group, Turn = 1, Sequence = sequence, Tool = tool,
            Path = path, Pattern = pattern, Files = files ?? [], Kind = path is null ? null : ReviewContextLookup.Unchanged, CreatedAt = now,
        };
        var store = new ReviewContextReadStore(db);
        await store.ReplaceLookupsAsync(run.Id, 1, [Lookup(1, "deep", 1, "read", "src/Old.cs")], CancellationToken.None);
        await db.SaveChangesAsync();
        await store.ReplaceLookupsAsync(run.Id, 1,
            [Lookup(1, "deep", 2, "grep", null, "RoundTax", ["src/Billing/Tax.cs", "src/Billing/Model.cs"]), Lookup(1, "deep", 1, "read", "src/Billing/Tax.cs")],
            CancellationToken.None);
        await store.ReplaceLookupsAsync(run.Id, 2, [Lookup(2, "alpha", 1, "glob", null, "**/*.cs")], CancellationToken.None);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var stored = await store.LookupsAsync(run.Id, CancellationToken.None);
        stored.Select(r => (r.Iteration, r.GroupKey, r.Sequence, r.Tool, r.Path ?? r.Pattern)).ShouldBe(
            [(1, "deep", 1, "read", "src/Billing/Tax.cs"), (1, "deep", 2, "grep", "RoundTax"), (2, "alpha", 1, "glob", "**/*.cs")]);
        stored[1].Files.ShouldBe(["src/Billing/Tax.cs", "src/Billing/Model.cs"]);

        db.ReviewRuns.Remove(await db.ReviewRuns.SingleAsync(r => r.Id == run.Id));
        await db.SaveChangesAsync();
        (await db.ReviewContextLookups.CountAsync(r => r.RunId == run.Id)).ShouldBe(0, "a run's lookups go with it");
    }
}
