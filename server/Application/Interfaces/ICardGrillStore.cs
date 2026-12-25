using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>GitHub #182: where grill sessions on cards, their sends, per-person answers, agent pages and card proposals are kept.</summary>
public interface ICardGrillStore
{
    Task AddSessionAsync(CardGrillSession session, CancellationToken ct);

    Task<CardGrillSession?> GetSessionAsync(Guid cardId, Guid sessionId, CancellationToken ct);

    Task<IReadOnlyList<CardGrillSession>> ListSessionsAsync(Guid cardId, CancellationToken ct);

    /// <summary>Writes the session if its stored version is still <paramref name="expectedVersion"/>; false when another write won.</summary>
    Task<bool> TryUpdateSessionAsync(CardGrillSession session, int expectedVersion, CancellationToken ct);

    Task AddEventAsync(CardGrillEvent grillEvent, CancellationToken ct);

    Task<IReadOnlyList<CardGrillEvent>> ListEventsAsync(Guid sessionId, CancellationToken ct);

    Task MarkDeliveredAsync(IReadOnlyCollection<Guid> eventIds, Guid agentSessionId, DateTime at, CancellationToken ct);

    Task AddAnswerAsync(CardGrillAnswer answer, CancellationToken ct);

    Task<IReadOnlyList<CardGrillAnswer>> ListAnswersAsync(Guid sessionId, CancellationToken ct);

    Task AddPageAsync(CardAgentPage page, CancellationToken ct);

    /// <summary>Every version of every page on the card, newest version first per name.</summary>
    Task<IReadOnlyList<CardAgentPage>> ListPagesAsync(Guid cardId, CancellationToken ct);

    /// <summary>One version of a page (the newest when <paramref name="version"/> is null), optionally only one of a session.</summary>
    Task<CardAgentPage?> GetPageAsync(Guid cardId, string name, int? version, Guid? sessionId, CancellationToken ct);

    Task AddProposalAsync(CardChangeProposal proposal, CancellationToken ct);

    Task<IReadOnlyList<CardChangeProposal>> ListProposalsAsync(Guid cardId, CancellationToken ct);

    Task<CardChangeProposal?> GetProposalAsync(Guid cardId, Guid proposalId, CancellationToken ct);

    Task SaveProposalAsync(CardChangeProposal proposal, CancellationToken ct);
}

/// <summary>GitHub #182: each person's Antiphon inbox.</summary>
public interface IInboxStore
{
    Task AddAsync(IReadOnlyCollection<InboxItem> items, CancellationToken ct);

    Task<IReadOnlyList<InboxItem>> ListAsync(string recipient, bool unreadOnly, int limit, CancellationToken ct);

    /// <summary>Marks the item read when it is the recipient's; false when there is no such item for them.</summary>
    Task<bool> MarkReadAsync(Guid id, string recipient, DateTime at, CancellationToken ct);
}

/// <summary>
/// GitHub #182: tells the agent working on a card something (a grill send, a settled decision, an accepted proposal) through
/// Antiphon's existing delivery to its session. Returns the session it went to, or null when no agent is attached to the card.
/// </summary>
public interface ICardAgentNotifier
{
    Task<Guid?> AttachedSessionAsync(Guid cardId, CancellationToken ct);

    Task<Guid?> TryNotifyAsync(Guid cardId, string message, CancellationToken ct);
}
