using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9: in-memory <see cref="ITrackerCardStatePushStore"/>. Like the EF store's context it returns the
/// same tracked card graph on every read (identity resolution), so the service's cursor stamps are visible to a later
/// call in the same unit of work. What is committed is recorded per card as the external issue ref's sync cursor when
/// the unit of work saves; <see cref="InMemoryUnitOfWork.Discard"/> puts the tracked ref back to the committed cursor.
/// </summary>
internal sealed class InMemoryTrackerCardStatePushStore : ITrackerCardStatePushStore
{
    private readonly Dictionary<Guid, Card> _cards = [];
    private readonly Dictionary<Guid, IssueRefCursor> _committed = [];

    public InMemoryTrackerCardStatePushStore(InMemoryUnitOfWork unitOfWork) => unitOfWork.Participate(Flush, Discard);

    /// <summary>The number of saves the unit of work flushed through this store.</summary>
    public int Saves { get; private set; }

    /// <summary>Adds a card graph (card, column, board with columns and definitions, revisions, ref) as committed rows.</summary>
    public void Seed(Card card)
    {
        _cards[card.Id] = card;
        Commit(card);
    }

    /// <summary>The card's external issue ref cursor as last committed; null for an unlinked card.</summary>
    public IssueRefCursor? Committed(Guid cardId) => _committed.GetValueOrDefault(cardId);

    public Task<Card?> FindCardForPushAsync(Guid cardId, CancellationToken ct) =>
        Task.FromResult(_cards.GetValueOrDefault(cardId));

    private void Flush()
    {
        Saves++;
        foreach (var card in _cards.Values)
            Commit(card);
    }

    private void Discard()
    {
        foreach (var card in _cards.Values)
        {
            if (card.ExternalIssueRef is not { } issueRef || !_committed.TryGetValue(card.Id, out var cursor))
                continue;
            issueRef.LastKnownExternalState = cursor.LastKnownExternalState;
            issueRef.LastOutboundSyncedAt = cursor.LastOutboundSyncedAt;
            issueRef.LastRevisionSynced = cursor.LastRevisionSynced;
        }
    }

    private void Commit(Card card)
    {
        if (card.ExternalIssueRef is { } issueRef)
        {
            _committed[card.Id] = new IssueRefCursor(
                issueRef.LastKnownExternalState, issueRef.LastOutboundSyncedAt, issueRef.LastRevisionSynced);
        }
    }

    public sealed record IssueRefCursor(string? LastKnownExternalState, DateTime? LastOutboundSyncedAt, int LastRevisionSynced);
}
