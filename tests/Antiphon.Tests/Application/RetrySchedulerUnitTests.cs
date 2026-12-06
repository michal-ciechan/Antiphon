using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="RetryScheduler"/> over an in-memory <see cref="IRetrySchedulerStore"/> (CARD-1729 Phase 9).
/// Phase9RetrySchedulerStoreTests covers the get-or-create read; the dispatch paths stay in
/// OrchestratorServiceIntegrationTests.
/// </summary>
[Category("Unit")]
public sealed class RetrySchedulerUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);

    [Test]
    public void RetryScheduler_backoff_matches_spec()
    {
        var scheduler = new RetryScheduler(Options.Create(new OrchestratorSettings()));

        scheduler.GetContinuationDelay().ShouldBe(TimeSpan.FromSeconds(1));
        scheduler.GetFailureDelay(1).ShouldBe(TimeSpan.FromSeconds(10));
        scheduler.GetFailureDelay(2).ShouldBe(TimeSpan.FromSeconds(20));
        scheduler.GetFailureDelay(3).ShouldBe(TimeSpan.FromSeconds(40));
        scheduler.GetFailureDelay(10).ShouldBe(TimeSpan.FromMinutes(5));
    }

    [Test]
    public async Task A_failure_counts_an_attempt_and_the_last_allowed_attempt_clears_the_next_retry()
    {
        var store = new Store();
        var scheduler = new RetryScheduler(Options.Create(new OrchestratorSettings()));
        var cardId = Guid.NewGuid();

        var first = await scheduler.ScheduleFailureAsync(store, cardId, "boom", Now, default);
        first.AttemptCount.ShouldBe(1);
        first.LastError.ShouldBe("boom");
        first.LastAttemptAt.ShouldBe(Now);
        first.NextRetryAt.ShouldBe(Now + TimeSpan.FromSeconds(10));

        await scheduler.ScheduleFailureAsync(store, cardId, "boom", Now, default);
        var last = await scheduler.ScheduleFailureAsync(store, cardId, "final", Now, default);
        last.ShouldBeSameAs(first);
        last.AttemptCount.ShouldBe(3);
        last.NextRetryAt.ShouldBeNull();
        store.Asked.ShouldBe([cardId, cardId, cardId]);
    }

    [Test]
    public async Task A_continuation_clears_the_error_without_counting_an_attempt()
    {
        var cardId = Guid.NewGuid();
        var store = new Store();
        store.Rows[cardId] = new RetrySchedule { Id = Guid.NewGuid(), CardId = cardId, AttemptCount = 2, LastError = "old" };
        var scheduler = new RetryScheduler(Options.Create(new OrchestratorSettings()));

        var schedule = await scheduler.ScheduleContinuationAsync(store, cardId, Now, default);

        schedule.ShouldBeSameAs(store.Rows[cardId]);
        schedule.AttemptCount.ShouldBe(2);
        schedule.LastError.ShouldBeNull();
        schedule.LastAttemptAt.ShouldBe(Now);
        schedule.NextRetryAt.ShouldBe(Now + TimeSpan.FromSeconds(1));
    }

    private sealed class Store : IRetrySchedulerStore
    {
        public Dictionary<Guid, RetrySchedule> Rows { get; } = [];
        public List<Guid> Asked { get; } = [];

        public Task<RetrySchedule> GetOrCreateAsync(Guid cardId, CancellationToken ct)
        {
            Asked.Add(cardId);
            if (!Rows.TryGetValue(cardId, out var row))
                Rows[cardId] = row = new RetrySchedule { Id = Guid.NewGuid(), CardId = cardId };
            return Task.FromResult(row);
        }
    }
}
