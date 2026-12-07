using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

public sealed record ReviewEvidenceFacts(Guid Id, Guid SubjectTaskId, string ReviewedSourceSha);

/// <summary>
/// The land facts a completion note carries, and the active Review evidence.
/// CARD-1729 Phase 9: the reads go through <see cref="ILandCompletionFactsStore"/>; callers that still hold a context
/// pass a store over it.
/// </summary>
public sealed record LandCompletionFacts(string Publication, string Cleanup, string Land, string Receipt)
{
    public static async Task<LandCompletionFacts?> LoadAsync(ILandCompletionFactsStore store, AgentTask task, CancellationToken ct)
    {
        if (task.Workspace != WorkspaceMode.Worktree) return null;
        var operation = task.ActiveLandingId is Guid op ? await store.FindLandingAsync(op, ct) : null;
        var request = task.CurrentLandRequestId is Guid id ? await store.FindLandRequestAsync(id, ct) : null;
        var note = await store.FindLatestOutcomeNoteAsync(task.Id, ct);
        return new(operation?.Publication.ToString() ?? "Unconfirmed", operation?.Cleanup.ToString() ?? "NotStarted",
            request?.State.ToString() ?? (task.LandRequestedAt is null ? "NotRequested" : "Pending"),
            note?.State.ToString() ?? "Unverified");
    }

    public static async Task<ReviewEvidenceFacts?> LoadReviewAsync(ILandCompletionFactsStore store, AgentTask task, CancellationToken ct)
    {
        var row = await store.FindLatestActiveReviewAsync(task.Id, ct);
        // Interpret the selected active finding, so a later Found/unbound row cannot revive Clean.
        return row?.Outcome == StageOutcomeKind.Clean && row.SubjectTaskId is { } subject && row.ReviewedSourceSha is { } sha
            ? new ReviewEvidenceFacts(row.Id, subject, sha) : null;
    }
}
