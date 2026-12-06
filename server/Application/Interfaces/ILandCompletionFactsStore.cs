using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the untracked reads behind <c>LandCompletionFacts</c> (the completion note's land
/// facts and the active Review evidence).
/// </summary>
public interface ILandCompletionFactsStore
{
    /// <summary>The landing row with id <paramref name="id"/> (untracked), or null.</summary>
    Task<AgentTaskLanding?> FindLandingAsync(Guid id, CancellationToken ct);

    /// <summary>The land request with id <paramref name="id"/> (untracked), or null.</summary>
    Task<AgentTaskLandRequest?> FindLandRequestAsync(Guid id, CancellationToken ct);

    /// <summary>The task's newest Outcome land notification by creation time (untracked), or null.</summary>
    Task<AgentTaskLandNotification?> FindLatestOutcomeNoteAsync(Guid taskId, CancellationToken ct);

    /// <summary>
    /// The newest active (not superseded) Review stage outcome the task recorded, by recording time then id (untracked).
    /// </summary>
    Task<StageOutcome?> FindLatestActiveReviewAsync(Guid stageTaskId, CancellationToken ct);
}
