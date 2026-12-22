using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ReviewApprovalStore(AppDbContext db) : IReviewApprovalStore
{
    private IQueryable<ReviewApprovalIntent> History => db.ReviewApprovalIntents.AsNoTracking();

    public void Append(ReviewApprovalIntent intent) => db.ReviewApprovalIntents.Add(intent);

    public Task<bool> CurrentAsync(Guid run, int iteration, string acceptedHead, CancellationToken ct) =>
        db.ReviewRuns.AnyAsync(r => r.Id == run && r.Subject.HeadSha == acceptedHead
            && r.Iterations.Max(i => i.Iteration) == iteration, ct);

    public Task RetireAsync(Guid run, CancellationToken ct) =>
        History.Where(i => i.RunId == run && i.NextAttemptAt != null)
            .ExecuteUpdateAsync(set => set.SetProperty(i => i.Delivery, ReviewApprovalDelivery.Superseded)
                .SetProperty(i => i.NextAttemptAt, (DateTime?)null), ct);

    public async Task<bool> HasApprovalAsync(string repository, string sha, CancellationToken ct)
    {
        if (await History.AnyAsync(i => i.RepositoryKey == repository && i.Sha == sha && i.State == nameof(CodeHostStatusState.Success), ct))
            return true;

        // Before the ledger, the successful node kept the approved SHA even after the subject moved or the run closed.
        var approval = JsonSerializer.Serialize(new { approvedSha = sha });
        var carry = JsonSerializer.Serialize(new { origin = "approved", newHead = sha });
        return await db.ReviewRuns.AnyAsync(r => !r.DryRun && r.Subject.ProviderRepositoryKey == repository
            && (r.Status == ReviewRunStatus.Approved && r.Subject.HeadSha == sha
                || r.Nodes.Any(n => n.Status == ReviewNodeStatus.Succeeded && n.OutputJson != null
                    && (EF.Functions.JsonContains(n.OutputJson, approval) || EF.Functions.JsonContains(n.OutputJson, carry)))), ct);
    }

    public Task<ReviewApprovalIntent?> ForStepAsync(Guid run, int iteration, Guid? execution, string state, CancellationToken ct) =>
        History.Where(i => i.RunId == run && i.Iteration == iteration && i.ExecutionId == execution && i.State == state)
            .OrderByDescending(i => i.Sequence).FirstOrDefaultAsync(ct);

    // A newer decision masks every older one, including while delayed or after retirement.
    public Task<List<ReviewApprovalIntent>> DueAsync(DateTime now, int limit, CancellationToken ct) =>
        History.Where(i => i.NextAttemptAt <= now && i.Delivery != ReviewApprovalDelivery.Superseded
                && !db.ReviewApprovalIntents.Any(j => j.RepositoryKey == i.RepositoryKey && j.Sha == i.Sha && j.Sequence > i.Sequence))
            .OrderBy(i => i.NextAttemptAt).ThenBy(i => i.Sequence).Take(limit).ToListAsync(ct);

    public Task<ReviewApprovalIntent?> LatestAsync(string repository, string sha, CancellationToken ct) =>
        History.Where(i => i.RepositoryKey == repository && i.Sha == sha).OrderByDescending(i => i.Sequence).FirstOrDefaultAsync(ct);

    public Task<DateTime?> UncertainUntilAsync(string repository, string sha, DateTime now, CancellationToken ct) =>
        History.Where(i => i.RepositoryKey == repository && i.Sha == sha && i.UncertainUntil > now)
            .MaxAsync(i => i.UncertainUntil, ct);

    private IQueryable<ReviewApprovalIntent> Pending(ReviewApprovalIntent intent) =>
        History.Where(i => i.Sequence == intent.Sequence && i.Delivery == intent.Delivery && i.NextAttemptAt != null);

    public async Task<bool> BeginAttemptAsync(ReviewApprovalIntent intent, DateTime now, DateTime until, Guid? auditKey, CancellationToken ct) =>
        await Pending(intent).ExecuteUpdateAsync(set => set.SetProperty(i => i.AttemptedAt, now)
            .SetProperty(i => i.Attempts, i => i.Attempts + 1).SetProperty(i => i.NextAttemptAt, until)
            .SetProperty(i => i.UncertainUntil, until).SetProperty(i => i.AuditKey, auditKey)
            .SetProperty(i => i.Outcome, "sending"), ct) == 1;

    public Task CompleteAsync(ReviewApprovalIntent intent, ReviewApprovalDelivery delivery, string outcome, DateTime? due,
        DateTime? uncertainUntil, CancellationToken ct) =>
        Pending(intent).ExecuteUpdateAsync(set => set.SetProperty(i => i.Delivery, delivery)
            .SetProperty(i => i.Outcome, outcome).SetProperty(i => i.NextAttemptAt, due)
            .SetProperty(i => i.UncertainUntil, uncertainUntil), ct);
}
