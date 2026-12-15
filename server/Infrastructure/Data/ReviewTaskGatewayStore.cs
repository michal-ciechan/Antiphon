using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IReviewTaskGatewayStore"/>. The superseded-reviewer read composes the same
/// query the gateway composed, over the same captured names (<c>runId</c>, <c>through</c>, <c>after</c>).
/// </summary>
public sealed class ReviewTaskGatewayStore(AppDbContext db) : IReviewTaskGatewayStore
{
    public Task<ReviewTaskRow?> ReadAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.Id == taskId)
            .Select(t => new ReviewTaskRow(t.Id, t.Status, t.Result, t.ResultFilePath, t.FailureReason, t.AgentKind, t.ModelLevel,
                t.RequestedModelAlias, t.TokensIn + t.CacheReadTokens + t.CacheCreationTokens, t.TokensOut, t.CostUsd, t.CreatedAt, t.CompletedAt,
                t.DispatchedAt, t.Goal.Length))
            .SingleOrDefaultAsync(ct);

    public Task<List<ReviewRetirementPosition>> SupersededReviewersAsync(Guid? runId, DateTime? sweepThrough, ReviewRetirementPosition? sweepAfter,
        CancellationToken ct)
    {
        var candidates = db.AgentTasks.AsNoTracking()
            .Where(task => task.ReviewerRunId != null && (runId == null || task.ReviewerRunId == runId)
                && (task.Status == AgentTaskStatus.Queued || task.Status == AgentTaskStatus.Dispatched
                    || task.Status == AgentTaskStatus.Working || task.Status == AgentTaskStatus.Blocked)
                && db.ReviewNodeExecutions.Any(node => node.Id == task.ReviewerNodeId
                    && node.RunId == task.ReviewerRunId
                    && (node.Status == ReviewNodeStatus.Superseded
                        || node.Status == ReviewNodeStatus.Skipped && node.Outcome == ReviewNodeExecution.SupersededOutcome)));
        if (sweepThrough is { } through)
            candidates = candidates.Where(task => task.CreatedAt <= through);
        if (sweepAfter is { } after)
            candidates = candidates.Where(task => task.CreatedAt > after.CreatedAt
                || task.CreatedAt == after.CreatedAt && task.Id.CompareTo(after.Id) > 0);
        return candidates.OrderBy(task => task.CreatedAt).ThenBy(task => task.Id).Take(IReviewTaskGatewayStore.RetirementBatchSize)
            .Select(task => new ReviewRetirementPosition(task.CreatedAt, task.Id)).ToListAsync(ct);
    }
}
