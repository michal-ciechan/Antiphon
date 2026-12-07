using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9HostCleanupAttentionStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task History_candidate_owner_and_hold_reads_filter_order_and_bound_as_the_service_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var board = Guid.NewGuid();
        HostCleanupRun Run(Guid boardId, string? receipt, DateTime? finished)
        {
            var run = new HostCleanupRun
            {
                Id = Guid.NewGuid(), BoardId = boardId, HostId = "host-a", StorageId = "storage-a", RunnerStoreId = "store",
                ProcessBootId = "boot", SourceSha = "a", ConfigDigest = "b", PlanDigest = "c", ReceiptDigest = receipt,
                LocalDate = DateOnly.FromDateTime(At), PlannedAt = At.AddDays(-3), FinishedAt = finished,
                AttemptLimit = 1, ByteLimit = 1,
            };
            db.HostCleanupRuns.Add(run);
            return run;
        }
        var later = Run(board, "d", At.AddHours(-1));
        var edge = Run(board, "d", At);
        var earlier = Run(board, "d", At.AddHours(-2));
        Run(board, null, At.AddHours(-3));
        Run(board, "d", At.AddSeconds(1));
        Run(Guid.NewGuid(), "d", At.AddHours(-1));
        var ordinal = 0;
        void Candidate(Guid runId, bool worktree, string disposition, string owner, string? refusal) =>
            db.HostCleanupCandidates.Add(new HostCleanupCandidate
            {
                Id = Guid.NewGuid(), RunId = runId, Ordinal = ordinal++, CanonicalPath = "/p" + ordinal, StorageId = "storage-a",
                Family = "worktree", Worktree = worktree, Disposition = disposition, ReasonCode = "r", ContentClass = "c",
                ExistingOwner = owner, OwnerRefusalCode = refusal,
            });
        Candidate(later.Id, true, "would-remove", "zeta", null);
        Candidate(later.Id, true, "would-remove", "alpha", "owner_unavailable");
        Candidate(later.Id, true, "would-remove", "alpha", "owner_unavailable");
        Candidate(later.Id, true, "keep", "beta", null);
        Candidate(later.Id, false, "would-remove", "gamma", null);
        Candidate(earlier.Id, true, "would-remove", "delta", null);
        HostCleanupHold Hold(Guid boardId, DateTime expires, DateTime? disposed)
        {
            var hold = new HostCleanupHold
            {
                Id = Guid.NewGuid(), BoardId = boardId, HostId = "host-a", StorageId = "storage-a", Reason = "r",
                Creator = "phase9", CreatedAt = At.AddDays(-2), ExpiresAt = expires, DisposedAt = disposed, Revision = Guid.NewGuid(),
            };
            db.HostCleanupHolds.Add(hold);
            return hold;
        }
        var expiredLater = Hold(board, At, null);
        var expiredEarlier = Hold(board, At.AddHours(-5), null);
        Hold(board, At.AddSeconds(1), null);
        Hold(board, At.AddHours(-1), At.AddMinutes(-1));
        Hold(Guid.NewGuid(), At.AddHours(-1), null);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new HostCleanupAttentionStore(db);

        (await store.ListHistoryAsync(board, At, default)).Select(r => r.Id).ShouldBe([earlier.Id, later.Id, edge.Id]);
        (await store.CountEligibleWorktreesAsync(later.Id, default)).ShouldBe(3);
        (await store.CountEligibleWorktreesAsync(edge.Id, default)).ShouldBe(0);
        (await store.ListBacklogOwnersAsync(later.Id, default)).ShouldBe([
            new HostCleanupBacklogOwner("alpha", "owner_unavailable"), new HostCleanupBacklogOwner("zeta", null)]);
        (await store.ListExpiredHoldsAsync(board, At, default)).Select(h => h.Id).ShouldBe([expiredEarlier.Id, expiredLater.Id]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
        IHostCleanupAttentionStore.HistoryBound.ShouldBe(10_000);
        IHostCleanupAttentionStore.OwnerBound.ShouldBe(100);
        IHostCleanupAttentionStore.HoldBound.ShouldBe(1000);
    }
}
