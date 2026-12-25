using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: <see cref="ReviewModelCacheReadStore"/>, the model-call cache's explanation reads, against PostgreSQL.
/// Each read is seeded with rows that pass and rows that fail its filter, and every read leaves the tracker empty.
/// </summary>
[Category("Integration")]
public sealed class Phase9ReviewModelCacheReadStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Peers_are_the_newest_keyed_earlier_executions_of_the_node_and_item_on_the_same_subject()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var subject = Phase9ReviewSignInStoreTests.Subject(ReviewHost.GitHub, "org/cache", 7);
        var otherPr = Phase9ReviewSignInStoreTests.Subject(ReviewHost.GitHub, "org/cache", 8);
        var older = Run(subject, Now.AddHours(-3));
        var newer = Run(subject, Now.AddHours(-1));
        var later = Run(subject, Now.AddHours(1));
        var elsewhere = Run(otherPr, Now.AddHours(-2));
        db.ReviewRuns.AddRange(older, newer, later, elsewhere);
        var current = Node(newer, "review", "g1", Now.AddMinutes(-10), "k-current");
        var p1 = Node(older, "review", "g1", Now.AddHours(-3), "k1");
        var p2 = Node(newer, "review", "g1", Now.AddHours(-1), "k2");
        db.ReviewNodeExecutions.AddRange(current, p1, p2,
            Node(older, "review", "g2", Now.AddHours(-3), "other-item"),
            Node(older, "verify", "g1", Now.AddHours(-3), "other-node"),
            Node(older, "review", "g1", Now.AddHours(-3), null),
            Node(newer, "review", "g1", Now.AddMinutes(-5), "too-late"),
            Node(later, "review", "g1", Now.AddHours(1), "later-run"),
            Node(elsewhere, "review", "g1", Now.AddHours(-2), "other-pr"));
        for (var i = 0; i < 6; i++)
            db.ReviewNodeExecutions.Add(Node(older, "review", "g1", Now.AddHours(-4).AddMinutes(-i), $"old-{i}"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewModelCacheReadStore(db);

        var peers = await store.PeersAsync(ReviewHost.GitHub, "org/cache", 7, current.Id, "review", "g1", Now.AddMinutes(-10), default);

        peers.Select(p => p.Key).ShouldBe(["k2", "k1", "old-0", "old-1", "old-2"]);
        peers[0].ShouldBe(new ReviewModelCachePeer(p2.Id, newer.Id, 1, p2.StartedAt, ReviewModelCacheOutcome.Miss, "k2", "{}"));
        (await store.PeersAsync(ReviewHost.GitHub, "org/cache", 9, current.Id, "review", "g1", Now, default)).ShouldBeEmpty();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    [Test]
    public async Task Entry_execution_and_miss_reads_return_only_the_matching_rows()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var subject = Phase9ReviewSignInStoreTests.Subject(ReviewHost.GitHub, "org/cache", 7);
        var run = Run(subject, Now);
        var other = Run(subject, Now.AddHours(-1));
        db.ReviewRuns.AddRange(run, other);
        var miss = Node(run, "review", "g1", Now, "k-miss");
        var hit = Node(run, "review", "g2", Now, "k-hit");
        hit.CacheStatus = ReviewModelCacheOutcome.Hit;
        hit.OutputJson = "{\"hit\": true}";
        hit.CacheSavedUsd = 0.25m;
        var otherMiss = Node(other, "review", "g1", Now, "k-other");
        otherMiss.OutputJson = "{\"other\": true}";
        db.ReviewNodeExecutions.AddRange(miss, hit, otherMiss);
        db.ReviewModelCacheEntries.AddRange(Entry("k-hit", Now.AddDays(-1), 3), Entry("k-miss", Now.AddDays(-2), 0));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewModelCacheReadStore(db);

        (await store.CachedAtAsync(new ReviewModelCacheLookup("reviewer", ReviewModelCacheOutcome.Hit, "k-hit", []), default))
            .ShouldBe(Now.AddDays(-1));
        (await store.CachedAtAsync(new ReviewModelCacheLookup("reviewer", ReviewModelCacheOutcome.Hit, "gone", []), default)).ShouldBeNull();
        (await store.MissOutputsAsync([run.Id], default)).ShouldBe(["{}"]);
        (await store.MissOutputsAsync([run.Id, other.Id], default)).Order().ShouldBe(["{\"other\": true}", "{}"]);
        (await store.ExecutionAsync(run.Id, hit.Id, default))
            .ShouldBe(new ReviewModelCacheExecutionRow("review", "g2", 1, Now, ReviewModelCacheOutcome.Hit, "k-hit", 0.25m, "{\"hit\": true}"));
        (await store.ExecutionAsync(other.Id, hit.Id, default)).ShouldBeNull();
        (await store.SubjectAsync(run.Id, default)).ShouldBe(new ReviewModelCacheSubjectRow(Now, ReviewHost.GitHub, "org/cache", 7));
        (await store.StoredKeysAsync(["k-hit", "absent"], default)).ShouldBe(["k-hit"]);
        (await store.EntriesAsync(["k-hit", "absent"], default)).ShouldBe([new ReviewModelCacheEntryRow("k-hit", Now.AddDays(-1), 3, "response-k-hit")]);
        (await store.EntryAsync("k-miss", default)).ShouldBe(new ReviewModelCacheOriginEntryRow(Now.AddDays(-2), 0, "response-k-miss"));
        (await store.EntryAsync("absent", default)).ShouldBeNull();
        var made = new ReviewModelCacheOrigin(run.Id, hit.Id, null, null, null);
        (await store.OriginExecutionAsync(hit.Id, made, default)).ShouldBe(new ReviewModelCacheOriginExecutionRow("review", "g2", 1));
        (await store.OriginExecutionAsync(hit.Id, made with { RunId = other.Id }, default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static ReviewRun Run(ReviewSubject subject, DateTime startedAt) => new()
    {
        Id = Guid.NewGuid(), SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Running,
        Stage = ReviewStage.Review, StartedAt = startedAt, UpdatedAt = startedAt,
    };

    private static ReviewNodeExecution Node(ReviewRun run, string nodeId, string itemKey, DateTime startedAt, string? key) => new()
    {
        Id = Guid.NewGuid(), RunId = run.Id, NodeId = nodeId, Iteration = 1, Kind = ReviewNodeKind.Agent, ItemKey = itemKey,
        Status = ReviewNodeStatus.Succeeded, StartedAt = startedAt, CacheKey = key, CacheStatus = ReviewModelCacheOutcome.Miss,
        OutputJson = "{}",
    };

    private static ReviewModelCacheEntry Entry(string key, DateTime createdAt, int hits) => new()
    {
        Id = Guid.NewGuid(), Key = key, Kind = "reviewer", Epoch = "e1", SchemaVersion = 1, Response = "response-" + key,
        CreatedAt = createdAt, LastUsedAt = createdAt, Hits = hits,
    };
}
