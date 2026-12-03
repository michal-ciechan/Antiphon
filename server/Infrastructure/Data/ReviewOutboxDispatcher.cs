using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed class ReviewOutboxDispatcher(AppDbContext db) : IReviewOutboxDispatcher
{
    public async Task<int?> ReplayAsync(Guid runId, CancellationToken ct)
    {
        if (!await db.ReviewRuns.AnyAsync(run => run.Id == runId, ct))
            return null;

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Serialize replay with acknowledgement so a send in flight cannot swallow the reset.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(106, 1)", ct);
        var requeued = await db.ReviewOutboxEvents.Where(row => row.RunId == runId && row.PublishedAt != null)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.PublishedAt, (DateTime?)null), ct);
        await transaction.CommitAsync(ct);
        return requeued;
    }

    public async Task<bool> DispatchNextAsync(Func<ReviewOutboxMessage, CancellationToken, Task> publish, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // A single drainer across server replicas keeps retries ahead of later events.
        if (!await db.Database.SqlQuery<bool>($"""
            SELECT pg_try_advisory_xact_lock(106, 1) AS "Value"
            """).SingleAsync(ct))
            return false;

        var row = await db.ReviewOutboxEvents.Where(row => row.PublishedAt == null)
            .OrderBy(row => row.Sequence).FirstOrDefaultAsync(ct);
        if (row is null)
            return false;

        var subject = await db.ReviewRuns.Where(run => run.Id == row.RunId)
            .Select(run => new { run.Subject.Repo, run.Subject.PrNumber, run.Subject.Url })
            .SingleOrDefaultAsync(ct);
        await publish(new ReviewOutboxMessage(row.Id, row.RunId, row.Type, row.OccurredAt, row.Data,
            subject?.Repo, subject?.PrNumber, subject?.Url), ct);

        row.PublishedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }
}
