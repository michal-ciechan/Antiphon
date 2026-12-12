using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// GitHub #125: <see cref="IReviewTraceExportFeed"/> over the caller's <see cref="AppDbContext"/>, read only and untracked.
/// Node executions have no <c>CompletedAt</c> index, so candidate runs come first (open, or updated after the cutoff: the
/// <c>(Status, UpdatedAt)</c> index), then their executions through the <c>(RunId, Iteration)</c> index.
/// </summary>
public sealed class ReviewTraceExportFeed(AppDbContext db) : IReviewTraceExportFeed
{
    /// <summary>At most this many candidate runs are read per scan.</summary>
    public const int MaxCandidateRuns = 2_000;

    public async Task<IReadOnlyList<ReviewTraceNodeCompletion>> CompletedNodesAsync(DateTime after, int take, CancellationToken ct)
    {
        after = Utc(after);
        var runIds = await db.ReviewRuns.AsNoTracking()
            .Where(run => run.UpdatedAt > after
                || (run.Status != ReviewRunStatus.Merged && run.Status != ReviewRunStatus.Closed
                    && run.Status != ReviewRunStatus.Failed && run.Status != ReviewRunStatus.SkippedBudget))
            .OrderByDescending(run => run.UpdatedAt)
            .Select(run => run.Id)
            .Take(MaxCandidateRuns)
            .ToArrayAsync(ct);
        if (runIds.Length == 0)
            return [];

        var rows = await db.ReviewNodeExecutions.AsNoTracking()
            .Where(node => runIds.Contains(node.RunId) && node.CompletedAt != null && node.CompletedAt > after)
            .OrderBy(node => node.CompletedAt).ThenBy(node => node.Sequence)
            .Select(node => new { node.RunId, node.Id, CompletedAt = node.CompletedAt!.Value })
            .Take(take)
            .ToListAsync(ct);
        return rows.Select(row => new ReviewTraceNodeCompletion(row.RunId, row.Id, Utc(row.CompletedAt))).ToList();
    }

    public async Task<IReadOnlyList<ReviewTraceRunCompletion>> FinishedRunsAsync(DateTime after, int take, CancellationToken ct)
    {
        after = Utc(after);
        var rows = await db.ReviewRuns.AsNoTracking()
            .Where(run => (run.Status == ReviewRunStatus.Merged || run.Status == ReviewRunStatus.Closed
                    || run.Status == ReviewRunStatus.Failed || run.Status == ReviewRunStatus.SkippedBudget)
                && run.UpdatedAt > after)
            .OrderBy(run => run.UpdatedAt)
            .Select(run => new { run.Id, run.UpdatedAt })
            .Take(take)
            .ToListAsync(ct);
        return rows.Select(row => new ReviewTraceRunCompletion(row.Id, Utc(row.UpdatedAt))).ToList();
    }

    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
