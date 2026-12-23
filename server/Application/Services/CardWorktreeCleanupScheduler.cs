using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>Only composed by an explicitly opted-in caller. Discovery does not authorize removal.</summary>
public sealed class CardWorktreeCleanupScheduler(CardWorktreeCleanupService discovery, CardWorktreeCleanupExecutor local,
    CardWorktreeMirrorCleanupService? mirrors = null)
{
    internal async Task DiscoverAsync(IEnumerable<ResidueCard> cards, CancellationToken ct)
    {
        foreach (var card in cards)
            if (card.Status == CardStatus.Done && card.DoneRevisionId is not null)
                await discovery.DiscoverAsync(card.Id, ct);
    }

    internal async Task<(WorktreeResidueCandidateOutcome Outcome, string Code)> VisitAsync(
        WorktreeResidueRunCandidate row, Func<CancellationToken, Task<string?>> accept, CancellationToken ct)
    {
        string? reason;
        bool complete;
        if (row.Lane == nameof(WorktreeResidueLane.CardDoneLocal))
        {
            var result = await local.TryScheduledAsync(row.EndpointId!.Value, row.RunId, accept, ct);
            reason = result.Residue;
            complete = result.IsClean;
        }
        else
        {
            if (mirrors is null) return (WorktreeResidueCandidateOutcome.Held, "mirror_executor_unavailable");
            var result = await mirrors.TryScheduledAsync(row.EndpointId!.Value, row.RunId, accept, ct);
            reason = result.Reason;
            complete = result.Complete;
        }
        if (reason == "endpoint_already_claimed") return (WorktreeResidueCandidateOutcome.Deferred, reason);
        if (row.AcceptedAt is null)
            return (reason is "budget_exhausted" or "already_accepted" ? WorktreeResidueCandidateOutcome.Deferred
                : WorktreeResidueCandidateOutcome.Held, reason ?? "already_complete");
        if (complete) return (WorktreeResidueCandidateOutcome.Removed, "removed");
        if (reason == "publication_cleanup_queued") return (WorktreeResidueCandidateOutcome.Queued, reason);
        if (reason is WorkspaceAdmissionBusyException.ProblemCode or "land_request_pending")
            return (WorktreeResidueCandidateOutcome.Deferred, reason);
        return (WorktreeResidueCandidateOutcome.Refused, reason ?? "refused");
    }
}
