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

    /// <summary>
    /// GitHub #274: the context map reads a repository's searches with each run's pull request (alias names included, case ignored),
    /// and keeps one pin or exclude per item, replaced when set again.
    /// </summary>
    [Test]
    public async Task C274_map_searches_carry_the_pull_request_and_one_pin_is_kept_per_item()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261215012247_AddReviewContextMapPins");
        var now = DateTime.UtcNow;
        ReviewRun Run(string repo, int pr) => new()
        {
            Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = repo, PrNumber = pr, CreatedAt = now },
            StartedAt = now, UpdatedAt = now,
        };
        var live = Run("Acme/Widgets", 10);
        var eval = Run("acme/widgets-eval", 10);
        db.ReviewRuns.AddRange(live, eval);
        ReviewContextLookup Search(ReviewRun run, string? pattern) => new()
        {
            Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, Repo = run.Subject.Repo, GroupKey = "deep", Turn = 1, Sequence = 1, Tool = "grep",
            SearchPath = "src", Pattern = pattern, CreatedAt = now,
        };
        db.ReviewContextLookups.AddRange(Search(live, "RoundTax"), Search(eval, "Hydrate"), Search(live, null));
        await db.SaveChangesAsync();
        var store = new ReviewContextReadStore(db);

        var (searches, truncated) = await store.MapSearchesAsync(["acme/widgets", "acme/widgets-eval"], now.AddDays(-1), 100, CancellationToken.None);
        truncated.ShouldBeFalse();
        searches.Select(s => (s.Pattern, s.PrNumber, s.SearchPath)).OrderBy(s => s.Pattern).ToList()
            .ShouldBe([("Hydrate", (int?)10, "src"), ("RoundTax", 10, "src")], "a lookup with no pattern is not a search");

        ReviewContextMapPin Pin(string action) => new()
        {
            Id = Guid.NewGuid(), Repo = "acme/widgets", Kind = "file", Key = "src/Cache/Hydrator.cs", Action = action, SetBy = "dana", CreatedAt = now,
        };
        await store.SetPinAsync(Pin("pin"), CancellationToken.None);
        await store.SetPinAsync(Pin("exclude"), CancellationToken.None);
        db.ChangeTracker.Clear();
        (await store.PinsAsync("acme/widgets", CancellationToken.None)).Select(p => (p.Key, p.Action)).ShouldBe([("src/Cache/Hydrator.cs", "exclude")]);
        (await store.RemovePinAsync("acme/widgets", "file", "src/Cache/Hydrator.cs", CancellationToken.None)).ShouldBeTrue();
        (await store.RemovePinAsync("acme/widgets", "file", "src/Cache/Hydrator.cs", CancellationToken.None)).ShouldBeFalse();
        (await store.PinsAsync("acme/widgets", CancellationToken.None)).ShouldBeEmpty();
    }
    /// <summary>
    /// GitHub #275: the prefetch outcomes table exists after the migration, replaces one iteration's rows, returns a run's rows, gives the
    /// context map each outcome with its run's pull request (alias names included, case ignored) and goes with its run.
    /// </summary>
    [Test]
    public async Task C275_prefetch_outcomes_replace_per_iteration_carry_the_pull_request_and_go_with_the_run()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261215025555_AddReviewContextPrefetches");
        var indexes = await db.Database.SqlQueryRaw<string>("""
            SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = current_schema() AND tablename = 'ReviewContextPrefetches' ORDER BY indexname
            """).ToListAsync();
        indexes.ShouldBe(["IX_ReviewContextPrefetches_Repo_CreatedAt", "IX_ReviewContextPrefetches_RunId_Iteration", "PK_ReviewContextPrefetches"]);

        var now = DateTime.UtcNow;
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "Acme/Widgets", PrNumber = 12, CreatedAt = now },
            StartedAt = now, UpdatedAt = now,
        };
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync();
        ReviewContextPrefetch Row(int iteration, string group, string path, bool used) => new()
        {
            Id = Guid.NewGuid(), RunId = run.Id, Iteration = iteration, Repo = "Acme/Widgets", GroupKey = group, Path = path,
            Placement = ReviewContextPrefetch.GroupPlacement, Decision = "full", By = "rule", Reason = "opened by this group in 2 pull requests",
            Tokens = 400, Opened = used, Used = used, CreatedAt = now,
        };
        var store = new ReviewContextReadStore(db);
        await store.ReplacePrefetchesAsync(run.Id, 1, [Row(1, "deep", "src/Old.cs", false)], CancellationToken.None);
        await db.SaveChangesAsync();
        await store.ReplacePrefetchesAsync(run.Id, 1, [Row(1, "security", "src/Auth.cs", true), Row(1, "deep", "src/Cache.cs", false)], CancellationToken.None);
        await store.ReplacePrefetchesAsync(run.Id, 2, [Row(2, "deep", "src/Cache.cs", true)], CancellationToken.None);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        (await store.PrefetchesAsync(run.Id, CancellationToken.None)).Select(r => (r.Iteration, r.GroupKey, r.Path, r.Used)).ShouldBe(
            [(1, "deep", "src/Cache.cs", false), (1, "security", "src/Auth.cs", true), (2, "deep", "src/Cache.cs", true)]);
        var (outcomes, truncated) = await store.MapPrefetchesAsync(["acme/widgets"], now.AddDays(-1), 2, CancellationToken.None);
        truncated.ShouldBeTrue("three rows over a maximum of two");
        outcomes.Count.ShouldBe(2);
        outcomes.ShouldAllBe(o => o.PrNumber == 12 && o.Repo == "Acme/Widgets");
        (await store.MapPrefetchesAsync(["acme/other"], now.AddDays(-1), 10, CancellationToken.None)).Rows.ShouldBeEmpty();

        db.ReviewRuns.Remove(await db.ReviewRuns.SingleAsync(r => r.Id == run.Id));
        await db.SaveChangesAsync();
        (await db.ReviewContextPrefetches.CountAsync(r => r.RunId == run.Id)).ShouldBe(0, "a run's prefetch outcomes go with it");
    }
}
