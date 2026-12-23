using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>Spend one visit before dispatch. The endpoint still owns the destructive command.</summary>
public sealed class WorktreeResidueAdmission(IWorktreeResidueSweepStore store, IUnitOfWork work, TimeProvider clock)
{
    public async Task<string?> AcceptAsync(WorktreeResidueRunCandidate row, string key, CancellationToken ct)
    {
        await using var tx = await work.BeginAsync(ct, joinExisting: false);
        var run = await store.LockRunAsync(row.RunId, ct);
        if (run.Preview || !run.Execute || run.FinishedAt is not null) return "run_inactive";
        if (await store.HasAdmissionAsync(row.RunId, key, ct)) return "already_accepted";
        if (run.ActionsAccepted >= run.ActionBudget) return "budget_exhausted";

        run.ActionsAccepted++;
        row.ActionKey = key;
        row.AcceptedAt = clock.GetUtcNow().UtcDateTime;
        row.Outcome = nameof(WorktreeResidueCandidateOutcome.Deferred);
        row.ReasonCode = "admitted";
        store.AddCandidate(row);
        await work.SaveAsync(ct);
        await tx.CommitAsync(ct);
        return null;
    }
}
