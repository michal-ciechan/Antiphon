using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Cache;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// <see cref="ReviewModelCacheExplainer"/> over an in-memory <see cref="IReviewModelCacheReadStore"/> (CARD-1729 Phase 9): a
/// miss is explained against the peers the store returns for the execution's subject, node and item; a hit reads its
/// entry's date; an eval's misses are counted from the outputs the store returns, and no run means no read.
/// Phase9ReviewModelCacheReadStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class ReviewModelCacheExplainerUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task A_miss_asks_the_store_for_the_subjects_peers_and_a_hit_for_its_entrys_date()
    {
        var store = new FakeStore { CachedAt = Now.AddDays(-1) };
        var subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "org/repo", PrNumber = 4 };
        var lookup = new ReviewModelCacheLookup("reviewer", ReviewModelCacheOutcome.Miss, "k1", [new("pack.suffix", "h1", null)]);
        var miss = Execution(ReviewModelCacheOutcome.Miss);

        await ReviewModelCacheExplainer.AttachAsync(store, subject, miss, [lookup], Now, NullLogger.Instance, default);

        store.PeerCalls.ShouldBe([(ReviewHost.GitHub, "org/repo", (int?)4, miss.Id, "review", (string?)"g1", Now.AddMinutes(-1))]);
        ReviewModelCacheRecord.Read(miss.OutputJson)!.Reasons.ShouldBe([ReviewModelCacheRecord.ReasonNoPriorEntry]);

        var hit = Execution(ReviewModelCacheOutcome.Hit);
        await ReviewModelCacheExplainer.AttachAsync(store, subject, hit, [lookup with { Status = ReviewModelCacheOutcome.Hit }], Now,
            NullLogger.Instance, default);

        store.CachedAtKeys.ShouldBe(["k1"]);
        ReviewModelCacheRecord.Reason(hit.OutputJson).ShouldBe(ReviewModelCacheExplainer.HitReason(Now.AddDays(-1)));
    }

    [Test]
    public async Task An_evals_misses_are_counted_from_the_stores_outputs_and_no_run_reads_nothing()
    {
        var store = new FakeStore { Outputs = [null, null] };

        (await ReviewModelCacheExplainer.MissesAsync(store, [], default)).Misses.ShouldBe(0);
        store.MissReads.ShouldBe(0);

        var misses = await ReviewModelCacheExplainer.MissesAsync(store, [Guid.NewGuid()], default);

        misses.Summary.ShouldBe("2 misses: 2 unexplained");
        store.MissReads.ShouldBe(1);
    }

    private static ReviewNodeExecution Execution(string status) => new()
    {
        Id = Guid.NewGuid(), NodeId = "review", ItemKey = "g1", Iteration = 1, StartedAt = Now.AddMinutes(-1),
        CacheStatus = status, OutputJson = "{\"ok\":true}",
    };

    private sealed class FakeStore : IReviewModelCacheReadStore
    {
        public DateTime? CachedAt { get; init; }
        public List<string?> Outputs { get; init; } = [];
        public List<(ReviewHost, string, int?, Guid, string, string?, DateTime)> PeerCalls { get; } = [];
        public List<string> CachedAtKeys { get; } = [];
        public int MissReads { get; private set; }

        public Task<IReadOnlyList<ReviewModelCachePeer>> PeersAsync(ReviewHost host, string repo, int? prNumber, Guid executionId, string nodeId,
            string? itemKey, DateTime before, CancellationToken ct)
        {
            PeerCalls.Add((host, repo, prNumber, executionId, nodeId, itemKey, before));
            return Task.FromResult<IReadOnlyList<ReviewModelCachePeer>>([]);
        }

        public Task<DateTime?> CachedAtAsync(ReviewModelCacheLookup primary, CancellationToken ct)
        {
            CachedAtKeys.Add(primary.Key);
            return Task.FromResult(CachedAt);
        }

        public Task<List<string?>> MissOutputsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct)
        {
            MissReads++;
            return Task.FromResult(Outputs);
        }

        public Task<ReviewModelCacheExecutionRow?> ExecutionAsync(Guid runId, Guid executionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<ReviewModelCacheSubjectRow> SubjectAsync(Guid runId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<string>> StoredKeysAsync(List<string> keys, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ReviewModelCacheEntryRow>> EntriesAsync(IReadOnlyCollection<string> keys, CancellationToken ct) => throw new NotSupportedException();
        public Task<ReviewModelCacheOriginEntryRow?> EntryAsync(string key, CancellationToken ct) => throw new NotSupportedException();

        public Task<ReviewModelCacheOriginExecutionRow?> OriginExecutionAsync(Guid id, ReviewModelCacheOrigin made, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
