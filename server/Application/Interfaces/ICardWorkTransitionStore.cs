using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the three untracked reads behind <c>CardWorkTransitionService.ScanAsync</c>, on the scoped
/// context. Bound tasks are the non-specialist ones.
/// </summary>
public interface ICardWorkTransitionStore
{
    /// <summary>
    /// The unarchived, unowned Backlog, In Progress and Review cards that have at least one bound task (the join is the
    /// candidate set).
    /// </summary>
    Task<List<CardWorkTransitionCandidateRow>> ListCandidatesAsync(CancellationToken ct);

    /// <summary>The bound tasks of <paramref name="cardIds"/>.</summary>
    Task<List<CardWorkTransitionTaskRow>> ListBoundTasksAsync(List<Guid> cardIds, CancellationToken ct);

    /// <summary>Every Move and Reopen revision of <paramref name="cardIds"/>, unordered.</summary>
    Task<List<CardWorkTransitionRevisionRow>> ListMoveRevisionsAsync(List<Guid> cardIds, CancellationToken ct);
}

public sealed record CardWorkTransitionCandidateRow(Guid Id, string Identifier, CardStatus Status, DateTime UpdatedAt)
{
    public Guid ConcurrencyToken { get; init; }
}

public sealed record CardWorkTransitionTaskRow(Guid Id, Guid CardId, AgentTaskRole Role, AgentModelLevel ModelLevel,
    AgentTaskStatus Status, DateTime? DispatchedAt, DateTime? CompletedAt);

public sealed record CardWorkTransitionRevisionRow(Guid CardId, DateTime CreatedAt);
