using System.Reflection;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="AgentSessionLaunchQueue"/>'s claim release over an in-memory <see cref="IAgentSessionLaunchQueueStore"/> (CARD-1729
/// Phase 9): the tracked card read through the store has its owner session ended with the outcome and its claim released, and a
/// missing card changes nothing. The launch itself needs the session service and is covered by the launch queue's host tests;
/// Phase9AgentSessionLaunchQueueStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class AgentSessionLaunchQueueUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task A_claimed_card_has_its_owner_session_ended_and_its_claim_released()
    {
        var session = new AgentSession { Id = Guid.NewGuid(), Status = SessionStatus.Running };
        var card = new Card { Id = Guid.NewGuid(), BoardId = Guid.NewGuid(), OwnerSessionId = session.Id, OwnerSession = session };
        var token = card.ConcurrencyToken;
        var store = new FakeStore(card);

        var notified = await CompleteClaimAsync(store, card.Id, SessionStatus.Failed, "boom");

        notified.ShouldNotBeNull();
        (session.Status, session.EndedAt, session.LastSeenAt, session.FailureReason).ShouldBe((SessionStatus.Failed, Now, Now, "boom"));
        session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        (card.OwnerSessionId, card.UpdatedAt).ShouldBe((null, Now));
        card.ConcurrencyToken.ShouldNotBe(token);
        store.Calls.ShouldBe([$"owner {card.Id}"]);
    }

    [Test]
    public async Task A_missing_card_changes_nothing()
    {
        var store = new FakeStore(null);
        var missing = Guid.NewGuid();

        (await CompleteClaimAsync(store, missing, SessionStatus.Stopped, null)).ShouldBeNull();

        store.Calls.ShouldBe([$"owner {missing}"]);
    }

    private static async Task<object?> CompleteClaimAsync(IAgentSessionLaunchQueueStore store, Guid cardId, SessionStatus status, string? reason)
    {
        var method = typeof(AgentSessionLaunchQueue).GetMethod("CompleteClaimAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        var task = (Task)method.Invoke(null, [store, cardId, status, reason, Now, CancellationToken.None])!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task);
    }

    private sealed class FakeStore(Card? card) : IAgentSessionLaunchQueueStore
    {
        public List<string> Calls { get; } = [];
        public IRetrySchedulerStore RetrySchedules => throw new NotSupportedException();
        public ICardLifecycleTransitionsStore CardLifecycle => throw new NotSupportedException();

        public Task<bool> StartingGenerationExistsAsync(Guid sessionId, DateTime acceptedGeneration, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunAttempt> RunAttemptAsync(AgentSessionStartResult result, CancellationToken ct) => throw new NotSupportedException();
        public Task<Card?> FindCardWithColumnsAsync(Guid cardId, CancellationToken ct) => throw new NotSupportedException();

        public Task<Card?> FindCardWithOwnerSessionAsync(Guid cardId, CancellationToken ct)
        {
            Calls.Add($"owner {cardId}");
            return Task.FromResult(card?.Id == cardId ? card : null);
        }
    }
}
