using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #157: a credential profile's spend, the cost recorded on every node execution that ran under it.</summary>
public static class ReviewCredentialSpendQuery
{
    /// <summary>
    /// The cost under <paramref name="profile"/> (null: <c>Default</c>) of executions completed (or, still running, started) in the
    /// last <paramref name="days"/> days before <paramref name="now"/>; all time when <paramref name="days"/> is null.
    /// </summary>
    public static async Task<decimal> SpentAsync(AppDbContext db, string? profile, int? days, DateTime now, CancellationToken ct)
    {
        var rows = db.ReviewNodeExecutions.AsNoTracking().Where(n => n.CredentialProfile == profile && n.CostUsd != 0);
        // GitHub #387: reply-intent eval cases make their calls outside a run.
        var replies = db.ReviewEvalReplyRuns.AsNoTracking().Where(r => r.CredentialProfile == profile && r.CostUsd != 0);
        if (days is { } window)
        {
            var since = now.AddDays(-window);
            replies = replies.Where(r => r.UpdatedAt >= since);
            rows = rows.Where(n => n.CompletedAt >= since || (n.CompletedAt == null && n.StartedAt >= since));
        }
        return await rows.SumAsync(n => n.CostUsd, ct) + await replies.SumAsync(r => r.CostUsd, ct);
    }
}
