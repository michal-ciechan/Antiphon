using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class OrchestratorDispatchBudgetTests
{
    [Test]
    public async Task Orchestrator_skips_card_when_global_concurrency_full()
    {
        var (orchestrator, store) = CreateOrchestrator(boardMax: 1, columnMax: null);

        var result = await orchestrator.PollTickAsync(default);

        result.Dispatched.ShouldBe(0);
        result.SkippedGlobalConcurrency.ShouldBe(1);
        store.ClaimLookups.ShouldBe(0);
    }

    [Test]
    public async Task Orchestrator_respects_max_concurrent_by_column()
    {
        var (orchestrator, store) = CreateOrchestrator(boardMax: 5, columnMax: 1);

        var result = await orchestrator.PollTickAsync(default);

        result.Dispatched.ShouldBe(0);
        result.SkippedColumnConcurrency.ShouldBe(1);
        store.ClaimLookups.ShouldBe(0);
    }

    private static (OrchestratorService, OccupiedStore) CreateOrchestrator(int boardMax, int? columnMax)
    {
        var clock = TimeProvider.System;
        var now = clock.GetUtcNow().UtcDateTime;
        var candidate = new DispatchCandidate(
            Guid.NewGuid(), "CARD-1", "Waiting card", "", default, default, null, null, now,
            Guid.NewGuid(), boardMax, Guid.NewGuid(), columnMax, Guid.NewGuid(), null, null, null);
        var store = new OccupiedStore(candidate);
        var control = new OrchestratorControlState();
        control.MarkTrackerSynced(now);
        // The review pickup is due on the first tick and its service is null here: mark it just attempted.
        control.TryStartPickup(now, new OrchestratorSettings().GitHubReviewPickup.PollIntervalMinutes);
        return (new OrchestratorService(
            store, new InMemoryDatabase().OpenUnitOfWork(),
            null!, null!, null!, null!, null!, null!, control, new MockEventBus(),
            Options.Create(new OrchestratorSettings()), Options.Create(new DelegationSettings()),
            clock, NullLogger<OrchestratorService>.Instance), store);
    }

    // This fake supplies the store's read results. It deliberately has no claim or write path.
    private sealed class OccupiedStore(DispatchCandidate candidate) : IOrchestratorStore
    {
        public int ClaimLookups { get; private set; }

        public Task<List<Card>> ReadClaimedCardsAsync(CancellationToken ct) => Task.FromResult(new List<Card>());

        public Task<List<DispatchCandidate>> ReadEligibleCandidatesAsync(
            DateTime utcNow, SessionStatus[] activeStatuses, CancellationToken ct) =>
            Task.FromResult(new List<DispatchCandidate> { candidate });

        public Task<Dictionary<Guid, int>> CountActiveSessionsByBoardAsync(SessionStatus[] activeStatuses, CancellationToken ct) =>
            Task.FromResult(new Dictionary<Guid, int> { [candidate.BoardId] = 1 });

        public Task<Dictionary<Guid, int>> CountActiveSessionsByColumnAsync(SessionStatus[] activeStatuses, CancellationToken ct) =>
            Task.FromResult(new Dictionary<Guid, int> { [candidate.BoardColumnId] = 1 });

        public Task<Card?> FindUnclaimedCardAsync(Guid cardId, CancellationToken ct)
        {
            ClaimLookups++;
            throw new InvalidOperationException("A saturated budget must prevent a claim.");
        }

        public Task<List<OpenRunningTask>> ReadOpenTasksAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<Guid, RunningTaskCard>> ReadTaskCardsAsync(List<Guid> cardIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<OrchestratorTaskLink>> ReadTaskLinksAsync(List<Guid> rootIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<AgentSession>> ReadActiveSessionsAsync(List<Guid> sessionIds, SessionStatus[] activeStatuses, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<RetrySchedule>> ReadRetryQueueAsync(DateTime now, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<OrchestratorRetryTask>> ReadRetryTasksAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<OrchestratorUsageSum> GetCombinedUsageAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Agent?> FindAgentAsync(Guid assignedAgentId, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> ReconcileRuntimeAsync(Guid ownerId, DateTime startedAt, SessionStatus expectedStatus, SessionStatus outcome,
            DateTime endedAt, DateTime utcNow, string? failureReason, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunAttempt?> FindActiveAttemptAsync(Guid ownerId, CancellationToken ct) => throw new NotSupportedException();
        public void AddSession(AgentSession session) => throw new NotSupportedException();
        public Task<bool> SaveClaimAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Card>> ReadOtherQueuedCardsAsync(Guid agentId, Guid cardId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RetrySchedule> GetOrCreateRetryScheduleAsync(Guid cardId, CancellationToken ct) => throw new NotSupportedException();
    }
}
