using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the untracked evidence reads behind <c>PublishedCardCompletion</c> and the shadow
/// proposal row it stages. The completion must run on the card transaction's context, so the store exposes that
/// context's identity for <c>CardService.CompletePublishedAsync</c>'s check.
/// </summary>
public interface IPublishedCardCompletionStore
{
    /// <summary>An opaque identity of the context the reads and writes use (compared by reference).</summary>
    object ContextIdentity { get; }

    Task<CardCompletionAcceptance?> ReadAcceptanceAsync(Guid acceptanceId, CancellationToken ct);

    /// <summary>The landing operation, untracked; null when the id is null or the row is gone.</summary>
    Task<AgentTaskLanding?> ReadLandingAsync(Guid? operationId, CancellationToken ct);

    /// <summary>Shadow events that carry an expected verdict, an adjudication time and an adjudicator.</summary>
    Task<List<CardCompletionShadowEvent>> ListAdjudicatedShadowEventsAsync(CancellationToken ct);

    /// <summary>Whether a shadow event was already recorded for the acceptance.</summary>
    Task<bool> HasShadowEventAsync(Guid acceptanceId, CancellationToken ct);

    /// <summary>Stages a shadow event for the unit of work's next save.</summary>
    void AddShadowEvent(CardCompletionShadowEvent shadow);

    /// <summary>The stage outcome, untracked; null when it is gone.</summary>
    Task<StageOutcome?> ReadStageOutcomeAsync(Guid stageOutcomeId, CancellationToken ct);

    /// <summary>The task, untracked; null when it is gone.</summary>
    Task<AgentTask?> ReadTaskAsync(Guid taskId, CancellationToken ct);

    /// <summary>Whether the card has a Queued, Dispatched, Working or Blocked task.</summary>
    Task<bool> HasOpenTaskAsync(Guid cardId, CancellationToken ct);

    /// <summary>The card's other Succeeded Code tasks (every one but <paramref name="implementationTaskId"/>).</summary>
    Task<List<Guid>> ListSucceededSiblingCodeTaskIdsAsync(Guid cardId, Guid implementationTaskId, CancellationToken ct);

    /// <summary>Every landing operation of these tasks, untracked.</summary>
    Task<List<AgentTaskLanding>> ListLandingsAsync(List<Guid> taskIds, CancellationToken ct);

    /// <summary>Whether the companion card is on the board, unarchived, and neither Canceled nor Done.</summary>
    Task<bool> IsOpenCompanionAsync(Guid companionId, Guid boardId, CancellationToken ct);
}
