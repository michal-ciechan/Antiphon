using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>GitHub #305: exercise the stored run identity through the map, history and per-group rules.</summary>
[Category("Integration")]
public sealed class ReviewContextReplayTests
{
    private const string Repo = "acme/widgets", Alias = "evals/widgets", File = "src/Cache.cs";
    private static readonly DateTime Now = new(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc);
    private static readonly ReviewContextMapSettings Map = new()
    {
        HalfLifeDays = 14, MinPullRequests = 2, Aliases = [new() { Alias = Alias, Repo = Repo }],
    };

    private static ReviewRun Record(AppDbContext db, string baseSha, string headSha, string repo = Repo, int? pr = null, int daysAgo = 0)
    {
        var at = Now.AddDays(-daysAgo);
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), StartedAt = at, UpdatedAt = at,
            Subject = new ReviewSubject
            {
                Id = Guid.NewGuid(), Host = pr is null ? ReviewHost.Local : ReviewHost.GitHub, Repo = repo, PrNumber = pr,
                BaseSha = baseSha, HeadSha = headSha, CreatedAt = at,
            },
        };
        db.ReviewRuns.Add(run);
        db.ReviewContextReads.Add(new ReviewContextRead
        {
            Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, Repo = repo, GroupKey = "deep", Path = File, Reads = 2, CreatedAt = at,
        });
        db.ReviewContextLookups.Add(new ReviewContextLookup
        {
            Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, Repo = repo, GroupKey = "deep", Turn = 1, Sequence = 1,
            Tool = "grep", SearchPath = "src", Pattern = "LoadCache", CreatedAt = at,
        });
        return run;
    }

    [Test]
    public async Task Map_scores_a_replayed_pair_once_at_its_latest_lookup_and_keeps_both_runs()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var first = Record(db, "aaaa", "bbbb", daysAgo: 14);
        var replay = Record(db, "AAAA", "BBBB", Alias);
        await db.SaveChangesAsync();
        var store = new ReviewContextReadStore(db);
        var (reads, _) = await store.MapReadsAsync(Map.Names(Repo), Now.AddDays(-30), 100, default);
        var (searches, _) = await store.MapSearchesAsync(Map.Names(Repo), Now.AddDays(-30), 100, default);

        var items = ReviewContextMap.Items(reads, searches, [], Map, Now);
        items.OrderBy(i => i.Kind, StringComparer.Ordinal).Select(i => (i.Kind, i.Key, i.PullRequests, i.Score, i.RepoWide, i.Runs, i.Calls))
            .ShouldBe([("file", File, 1, 1d, false, 2, 4), ("folder", "src", 1, 1d, false, 2, 6), ("pattern", "LoadCache", 1, 1d, false, 2, 2)]);
        foreach (var item in items)
            item.Evidence.Select(e => (e.RunId, e.PrNumber)).ShouldBe([(replay.Id, (int?)null), (first.Id, null)]);
    }

    [Test]
    public async Task Both_endpoints_distinguish_changes_while_numbers_take_precedence_and_incomplete_pairs_stay_per_run()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        Record(db, "aaaa", "bbbb");
        Record(db, "aaaa", "bbbb", Alias);
        Record(db, "cccc", "bbbb");
        Record(db, "aaaa", "cccc");
        Record(db, "aaaa", "bbbb", pr: 7);
        Record(db, "cccc", "dddd", Alias, pr: 7);
        Record(db, "aaaa", "bbbb", pr: 8);
        Record(db, "", "bbbb");
        Record(db, "", "bbbb");
        await db.SaveChangesAsync();
        var (reads, _) = await new ReviewContextReadStore(db).MapReadsAsync(Map.Names(Repo), Now.AddDays(-1), 100, default);

        var item = ReviewContextMap.Items(reads, [], [], Map, Now).Single(i => i.Kind == "file");
        (item.PullRequests, item.Score, item.RepoWide, item.Runs).ShouldBe((7, 7d, true, 9), "three pairs, two numbered PRs and two unpinned runs");
    }

    [Test]
    public async Task History_recognises_its_own_pair_but_replays_do_not_make_a_file_repo_wide()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        Record(db, "aaaa", "bbbb");
        var replay = Record(db, "aaaa", "bbbb", Alias);
        await db.SaveChangesAsync();
        var store = new ReviewContextReadStore(db);
        Task<IReadOnlyList<ReviewContextReadHistory>> History(ReviewRun run, int iteration) =>
            ReviewContextMap.HistoryAsync(store, Map, run.Subject.Repo, run.Subject.PrNumber, run.Id, iteration, Now, 20, default);

        var unrelated = new ReviewRun { Id = Guid.NewGuid(), Subject = new ReviewSubject { Repo = Repo, BaseSha = "cccc", HeadSha = "bbbb" } };
        (await History(unrelated, 1)).ShouldBeEmpty();
        (await History(replay, 1)).Select(h => (h.Path, h.PullRequests, h.Runs)).ShouldBe([(File, 1, 1)]);
        (await History(replay, 2)).Select(h => (h.Path, h.PullRequests, h.Runs)).ShouldBe([(File, 1, 2)]);
    }

    [Test]
    public async Task Prefetch_requires_a_second_pair_even_after_replays()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        Record(db, "aaaa", "bbbb", daysAgo: 28);
        Record(db, "aaaa", "bbbb", Alias, daysAgo: 14);
        var other = Record(db, "cccc", "bbbb");
        await db.SaveChangesAsync();
        var (reads, _) = await new ReviewContextReadStore(db).MapReadsAsync(Map.Names(Repo), Now.AddDays(-30), 100, default);
        ReviewContextPrefetchPlanner.Evidence Evidence(Guid current) =>
            ReviewContextPrefetchPlanner.EvidenceOf(reads, [], ["deep"], Map, current, 1, Now)["deep"][File];

        var repeated = Evidence(other.Id);
        (ReviewContextPrefetchPlanner.ByRules(repeated, 2, out _), repeated.PullRequests, repeated.Score, repeated.Runs)
            .ShouldBe((false, 1, 0.5, 2));
        var distinct = Evidence(Guid.NewGuid());
        (ReviewContextPrefetchPlanner.ByRules(distinct, 2, out var reason), distinct.PullRequests, distinct.Score, distinct.Runs)
            .ShouldBe((true, 2, 1.5, 3));
        reason.ShouldContain("2 pull requests (score 1.5)");
    }
}
