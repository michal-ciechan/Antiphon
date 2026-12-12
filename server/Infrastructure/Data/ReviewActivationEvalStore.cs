using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ReviewActivationEvalStore(AppDbContext db) : IReviewActivationEvalStore
{
    public Task<List<ReviewSourcePinEvent>> HoldsAsync(string[] sources, string? action, string? candidateHash, CancellationToken ct) =>
        db.ReviewSourcePinEvents.AsNoTracking()
            .Where(row => sources.Contains(row.SourceName) && (action == null || row.Action == action)
                && (candidateHash == null || row.ConfigSha == candidateHash))
            .OrderByDescending(row => row.At).ThenByDescending(row => row.Id).ToListAsync(ct);

    public Task<List<ReviewSourcePinEvent>> OverlayAttemptsAsync(string source, string inputHash, CancellationToken ct) =>
        db.ReviewSourcePinEvents.AsNoTracking().Where(row => row.SourceName == source && row.OldHash == inputHash)
            .OrderByDescending(row => row.At).ThenByDescending(row => row.Id).ToListAsync(ct);

    public Task<ReviewSourcePinEvent?> LatestAcceptedAsync(string source, CancellationToken ct) =>
        db.ReviewSourcePinEvents.AsNoTracking().Where(row => row.SourceName == source && row.Action == "Accepted")
            .OrderByDescending(row => row.At).ThenByDescending(row => row.Id).FirstOrDefaultAsync(ct);

    public Task<ReviewSourcePinEvent?> FindHoldAsync(Guid id, string[] sources, CancellationToken ct) =>
        db.ReviewSourcePinEvents.SingleOrDefaultAsync(row => row.Id == id && sources.Contains(row.SourceName), ct);

    public Task<ReviewWorkflowRevision?> LiveOverlayAsync(string prefix, CancellationToken ct) =>
        db.ReviewWorkflowRevisions.AsNoTracking().Where(row => row.Scope == null && row.Name.StartsWith(prefix))
            .OrderByDescending(row => row.CreatedAt).ThenByDescending(row => row.Id).FirstOrDefaultAsync(ct);

    public Task<ReviewWorkflowRevision?> UnscopedRevisionAsync(string hash, CancellationToken ct) =>
        db.ReviewWorkflowRevisions.AsNoTracking().SingleOrDefaultAsync(row => row.Scope == null && row.Hash == hash, ct);

    public void AddHold(ReviewSourcePinEvent hold) => db.ReviewSourcePinEvents.Add(hold);

    public void AddRevision(ReviewWorkflowRevision revision) => db.ReviewWorkflowRevisions.Add(revision);

    public async Task<bool> CasesFinishedAsync(Guid[] baseline, Guid[] candidate, string closeAuditNode, CancellationToken ct)
    {
        var runs = baseline.Concat(candidate).ToArray();
        var finished = await db.ReviewRuns.AsNoTracking().Where(run => runs.Contains(run.Id) && run.DryRun && run.Stage == ReviewStage.Done
            && run.Status != ReviewRunStatus.Failed && run.Status != ReviewRunStatus.SkippedBudget)
            .Select(run => new { run.Id, run.Subject.BaseSha, run.Subject.HeadSha }).ToListAsync(ct);
        var ranges = finished.ToDictionary(run => run.Id, run => (run.BaseSha, run.HeadSha));
        return ranges.Count == runs.Length
            && baseline.Zip(candidate).All(pair => ranges[pair.First] == ranges[pair.Second])
            && !await db.ReviewNodeExecutions.AnyAsync(node => runs.Contains(node.RunId) && node.NodeId == closeAuditNode, ct);
    }
}
