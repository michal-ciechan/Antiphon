using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads and the warning event behind <c>CardTaskSettlement</c>, on the scoped context.
/// Every read is untracked. "Open bound" tasks are the non-specialist tasks Queued, Dispatched, Working or Blocked, in
/// creation order then id. <see cref="PromptSpans"/> is the transcript prompt-span store over the same context.
/// </summary>
public interface ICardTaskSettlementStore
{
    /// <summary>The card's open bound tasks.</summary>
    Task<List<AgentTask>> ListOpenBoundTasksAsync(Guid cardId, CancellationToken ct);

    /// <summary>Every open bound task that has a card.</summary>
    Task<List<AgentTask>> ListOpenCardBoundTasksAsync(CancellationToken ct);

    /// <summary>The cards among <paramref name="cardIds"/> that are Done, Canceled or archived, by id.</summary>
    Task<Dictionary<Guid, Card>> MapClosedCardsAsync(List<Guid> cardIds, CancellationToken ct);

    /// <summary>
    /// The status of the session's first (by sequence) Delegation row whose body contains <paramref name="marker"/>,
    /// created at or after <paramref name="dispatchedAt"/> when that is set; null when there is none.
    /// </summary>
    Task<QueuedMessageStatus?> FindBriefStatusAsync(Guid sessionId, string marker, DateTime? dispatchedAt,
        CancellationToken ct);

    /// <summary>Tracks a task event; the caller's unit of work saves it.</summary>
    void AddEvent(AgentTaskEvent taskEvent);

    ITranscriptPromptSpanStore PromptSpans { get; }
}
