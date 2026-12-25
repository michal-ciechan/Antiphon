using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class CardWorktreeCleanupServiceUnitTests
{
    [Test]
    public async Task Reopened_card_revokes_staged_endpoints_and_commits_the_change()
    {
        var now = new DateTimeOffset(2026, 10, 5, 0, 0, 0, TimeSpan.Zero);
        var card = new Card { Id = Guid.NewGuid(), Status = CardStatus.Review };
        var database = new InMemoryDatabase();
        var endpoints = database.Table(new InMemoryRows<CardWorktreeCleanupEndpoint>(e => e.Id), e => e.Id);
        var original = new CardWorktreeCleanupEndpoint { Id = Guid.NewGuid() };
        endpoints.Insert(original);
        var unitOfWork = database.OpenUnitOfWork();
        var store = new ReopenedCardStore(card, endpoints, unitOfWork);
        var cleanup = new CardWorktreeCleanupService(store, unitOfWork, null!, new FakeTimeProvider(now));

        (await cleanup.DiscoverAsync(card.Id, default)).ShouldBeEmpty();

        var revoked = endpoints.Snapshot().ShouldHaveSingleItem();
        revoked.State.ShouldBe(CardWorktreeCleanupEndpointState.Revoked);
        revoked.Reason.ShouldBe("done_generation_revoked");
        revoked.UpdatedAt.ShouldBe(now.UtcDateTime);
        revoked.ConcurrencyToken.ShouldNotBe(original.ConcurrencyToken);
        unitOfWork.InTransaction.ShouldBeFalse();
    }

    // Models a single tracked row returned by the store. The Postgres store test owns the endpoint filter.
    private sealed class ReopenedCardStore : ICardWorktreeCleanupStore
    {
        private readonly Card _card;
        private readonly InMemoryRows<CardWorktreeCleanupEndpoint> _endpoints;
        private CardWorktreeCleanupEndpoint? _tracked;

        public ReopenedCardStore(Card card, InMemoryRows<CardWorktreeCleanupEndpoint> endpoints, InMemoryUnitOfWork unitOfWork)
        {
            _card = card;
            _endpoints = endpoints;
            unitOfWork.Participate(() =>
            {
                unitOfWork.InTransaction.ShouldBeTrue();
                _endpoints.Update(_tracked!);
            }, () => _tracked = null);
        }

        public Task<Card?> FindCardAsync(Guid id, CancellationToken ct) => Task.FromResult<Card?>(_card);

        public Task<List<CardWorktreeCleanupEndpoint>> ReadRevocableEndpointsAsync(Guid cardId, Guid? revisionId, CancellationToken ct)
        {
            cardId.ShouldBe(_card.Id);
            revisionId.ShouldBeNull();
            _tracked = _endpoints.Snapshot().Single();
            return Task.FromResult<List<CardWorktreeCleanupEndpoint>>([_tracked]);
        }

        public Task<CardWorktreeCleanupTarget> ReadTargetWithEndpointsAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentTask> ReadTaskAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<CardRevision?> FindDoneRevisionAsync(Guid cardId, CancellationToken ct) => throw new NotSupportedException();
        public Task<CardWorktreeCleanup?> FindCleanupAsync(Guid cardId, Guid revisionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<CardWorktreeCleanupTarget>> ReadTargetsAsync(Guid cleanupId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<AgentTask>> ReadCardTasksAsync(Guid cardId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<TaskWorktreeMirrorBinding>> ReadMirrorBindingsAsync(Guid[] taskIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<CardWorktreeCleanupEndpoint>> ReadMirrorEndpointsAsync(Guid cleanupId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ReadCommittedTargetIdsAsync(Guid cardId, Guid revisionId, CancellationToken ct) => throw new NotSupportedException();
        public void Add(CardWorktreeCleanup cleanup) => throw new NotSupportedException();
        public void Add(CardWorktreeCleanupTarget target) => throw new NotSupportedException();
        public void Add(CardWorktreeCleanupEndpoint endpoint) => throw new NotSupportedException();
    }
}
