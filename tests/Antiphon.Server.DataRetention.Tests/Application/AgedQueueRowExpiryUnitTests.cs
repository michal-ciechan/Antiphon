using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="AgedQueueRowExpiry"/>'s dry run over an in-memory <see cref="IAgedQueueRowExpiryStore"/> (CARD-1729
/// Phase 9): a full page asks again after its last id, typed rows are counted apart, and untyped rows are counted by
/// origin with their creation range; the queue is never reached. C0747QueueRowExpiryTests covers the apply on
/// PostgreSQL and Phase9AgedQueueRowExpiryStoreTests the scan.
/// </summary>
[Category("Unit")]
public sealed class AgedQueueRowExpiryUnitTests
{
    private static readonly DateTime Cutoff = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task A_dry_run_pages_by_cursor_and_counts_without_the_queue()
    {
        var session = Guid.NewGuid();
        var full = Enumerable.Range(0, IAgedQueueRowExpiryStore.BatchSize)
            .Select(i => new AgedQueueCandidateRow(Guid.NewGuid(), session, QueuedMessageOrigin.Delegation, i == 0 ? 1 : 0,
                Cutoff.AddMinutes(-i)))
            .ToList();
        var last = new AgedQueueCandidateRow(Guid.NewGuid(), session, QueuedMessageOrigin.Check, 0, Cutoff.AddDays(-5));
        var store = new FakeStore([full, [last]]);

        var result = await new AgedQueueRowExpiry(store, queue: null!).ExpireAsync(Cutoff, apply: false, lockWait: null, default);

        store.Cursors.ShouldBe([null, full[^1].Id]);
        store.Cutoffs.ShouldAllBe(c => c == Cutoff);
        result.Scanned.ShouldBe(IAgedQueueRowExpiryStore.BatchSize + 1);
        result.Outcomes[nameof(AgedQueueRowExpiry.Outcome.TypedPending)].ShouldBe(1);
        result.Outcomes[nameof(AgedQueueRowExpiry.Outcome.WouldCancel)].ShouldBe(IAgedQueueRowExpiryStore.BatchSize);
        result.EligibleByKind.ShouldBe(new Dictionary<string, int>
        {
            [nameof(QueuedMessageOrigin.Delegation)] = IAgedQueueRowExpiryStore.BatchSize - 1,
            [nameof(QueuedMessageOrigin.Check)] = 1,
        });
        (result.Oldest, result.Newest).ShouldBe((Cutoff.AddDays(-5), Cutoff.AddMinutes(-1)));
    }

    [Test]
    public async Task An_empty_scan_reports_nothing()
    {
        var store = new FakeStore([[]]);

        var result = await new AgedQueueRowExpiry(store, queue: null!).ExpireAsync(Cutoff, apply: true, lockWait: null, default);

        (result.Scanned, result.Outcomes.Count, result.Failures, result.Oldest).ShouldBe((0, 0, 0, (DateTime?)null));
        store.Cursors.ShouldBe([null]);
    }

    private sealed class FakeStore(List<List<AgedQueueCandidateRow>> pages) : IAgedQueueRowExpiryStore
    {
        public List<Guid?> Cursors { get; } = [];
        public List<DateTime> Cutoffs { get; } = [];

        public Task<List<AgedQueueCandidateRow>> ListCandidatePageAsync(
            AgedQueueRowRule rule, DateTime cutoff, Guid? cursor, CancellationToken ct)
        {
            Cutoffs.Add(cutoff);
            Cursors.Add(cursor);
            return Task.FromResult(pages[Cursors.Count - 1]);
        }
    }
}
