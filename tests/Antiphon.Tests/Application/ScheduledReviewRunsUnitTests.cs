using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="ScheduledReviewRuns.IsOpenAsync"/> over an in-memory <see cref="IScheduledReviewRunStore"/> (CARD-1729
/// Phase 9): the answer is the store's for exactly that run. Phase9ScheduledReviewRunStoreTests covers the query.
/// </summary>
[Category("Unit")]
public sealed class ScheduledReviewRunsUnitTests
{
    [Test]
    public async Task A_run_is_open_exactly_when_the_store_says_so_for_that_run()
    {
        var open = Guid.NewGuid();
        var store = new FakeStore(open);
        var runs = new ScheduledReviewRuns(null!, store);

        (await runs.IsOpenAsync(open, default)).ShouldBeTrue();
        (await runs.IsOpenAsync(Guid.NewGuid(), default)).ShouldBeFalse();
        store.Reads.Count.ShouldBe(2);
        store.Reads[0].ShouldBe(open);
    }

    private sealed class FakeStore(Guid open) : IScheduledReviewRunStore
    {
        public List<Guid> Reads { get; } = [];

        public Task<bool> IsOpenAsync(Guid runId, CancellationToken ct)
        {
            Reads.Add(runId);
            return Task.FromResult(runId == open);
        }
    }
}
