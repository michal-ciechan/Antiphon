using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="CardLifecycleTransitions.DequeueFinishedCardAsync(ICardLifecycleTransitionsStore, Card, DateTime, CancellationToken)"/>
/// over an in-memory <see cref="ICardLifecycleTransitionsStore"/> (CARD-1729 Phase 9): a finished card leaves its agent's
/// queue and the rest are compacted from 1, a card the store returns that is no longer assigned (dequeued earlier in the
/// same unit of work) is not handed a position back, and an unfinished or unassigned card is never read.
/// Phase9CardLifecycleTransitionsStoreTests covers the query on PostgreSQL.
/// </summary>
[Category("Unit")]
public sealed class CardLifecycleTransitionsUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 9, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task A_finished_card_leaves_the_queue_and_the_still_assigned_rest_compact()
    {
        var agentId = Guid.NewGuid();
        var finished = Card(CardStatus.Review, agentId, 1);
        var alreadyDequeued = Card(CardStatus.Done, null, null);
        var second = Card(CardStatus.InProgress, agentId, 3);
        var third = Card(CardStatus.Backlog, agentId, 3);
        var store = new FakeStore([alreadyDequeued, second, third]);

        var removal = (await CardLifecycleTransitions.DequeueFinishedCardAsync(store, finished, Now, default)).ShouldNotBeNull();

        store.Reads.ShouldBe([(agentId, finished.Id)]);
        finished.AssignedAgentId.ShouldBeNull();
        finished.AgentQueuePosition.ShouldBeNull();
        finished.UpdatedAt.ShouldBe(Now);
        removal.AgentId.ShouldBe(agentId);
        removal.CardId.ShouldBe(finished.Id);
        removal.ShiftedCards.ShouldBe([second, third]);
        (second.AgentQueuePosition, third.AgentQueuePosition).ShouldBe((1, 2));
        alreadyDequeued.AgentQueuePosition.ShouldBeNull();
    }

    [Test]
    public async Task An_unfinished_or_unassigned_card_is_not_dequeued_and_nothing_is_read()
    {
        var store = new FakeStore([]);

        (await CardLifecycleTransitions.DequeueFinishedCardAsync(store, Card(CardStatus.InProgress, Guid.NewGuid(), 1), Now, default))
            .ShouldBeNull();
        (await CardLifecycleTransitions.DequeueFinishedCardAsync(store, Card(CardStatus.Done, null, null), Now, default))
            .ShouldBeNull();

        store.Reads.ShouldBeEmpty();
    }

    private static Card Card(CardStatus status, Guid? agentId, int? position) => new()
    {
        Id = Guid.NewGuid(), BoardId = Guid.NewGuid(), Status = status, AssignedAgentId = agentId,
        AgentQueuePosition = position, Identifier = "CARD-0001", Title = "card",
    };

    private sealed class FakeStore(List<Card> others) : ICardLifecycleTransitionsStore
    {
        public List<(Guid AgentId, Guid CardId)> Reads { get; } = [];

        public Task<List<Card>> ReadOtherQueuedCardsAsync(Guid agentId, Guid cardId, CancellationToken ct)
        {
            Reads.Add((agentId, cardId));
            return System.Threading.Tasks.Task.FromResult(others.ToList());
        }
    }
}
