using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed class ReviewOutboxDispatcher(AppDbContext db, IReviewArtifactStore? artifacts = null) : IReviewOutboxDispatcher
{
    public async Task CaptureHostWriteAsync(Guid? runId, string type, object data, string partitionKey, string repo, int? prNumber)
    {
        ReviewOutboxCapture.Enqueue(db, runId ?? Guid.Empty, type, data, runId is null ? partitionKey : null, repo, prNumber);
        await db.SaveChangesAsync(CancellationToken.None);
    }

    public async Task ObserveConfigAsync(string partitionKey, string type, string? repo, string fingerprint, object metadata, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // The unique key serializes observers across server replicas.
        var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ReviewConfigObservations" ("PartitionKey", "Type", "Fingerprint")
            VALUES ({partitionKey}, {type}, {fingerprint})
            ON CONFLICT ("PartitionKey", "Type") DO UPDATE SET "Fingerprint" = excluded."Fingerprint"
            WHERE "ReviewConfigObservations"."Fingerprint" <> excluded."Fingerprint"
            """, ct);
        if (changed != 0)
        {
            ReviewOutboxCapture.Enqueue(db, Guid.Empty, type, metadata, partitionKey, repo);
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    public async Task<int?> ReplayAsync(Guid runId, CancellationToken ct)
    {
        if (!await db.ReviewRuns.AnyAsync(run => run.Id == runId, ct))
            return null;

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Serialize replay with acknowledgement so a send in flight cannot swallow the reset.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(106, 1)", ct);
        var requeued = await db.ReviewOutboxEvents.Where(row => row.RunId == runId && row.PublishedAt != null)
            .ExecuteUpdateAsync(update => update
                .SetProperty(row => row.PublishedAt, (DateTime?)null)
                .SetProperty(row => row.Attempts, 0)
                .SetProperty(row => row.LastError, (string?)null), ct);
        await transaction.CommitAsync(ct);
        return requeued;
    }

    public Task<bool> DispatchNextAsync(Func<ReviewOutboxMessage, CancellationToken, Task> publish, CancellationToken ct) =>
        DispatchNextAsync(publish, 20, () => { }, ct);

    public async Task<bool> DispatchNextAsync(Func<ReviewOutboxMessage, CancellationToken, Task> publish, int maxAttempts,
        Action onFailure, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // A single drainer across server replicas keeps retries ahead of later events.
        if (!await db.Database.SqlQuery<bool>($"""
            SELECT pg_try_advisory_xact_lock(106, 1) AS "Value"
            """).SingleAsync(ct))
            return false;

        var row = await Pending().AsTracking()
            .OrderBy(row => row.Sequence).FirstOrDefaultAsync(ct);
        if (row is null || row.NextAttemptAt > DateTime.UtcNow)
            return false;

        var subject = await db.ReviewRuns.Where(run => run.Id == row.RunId)
            .Select(run => new { run.Subject.Repo, run.Subject.PrNumber, run.Subject.Url })
            .SingleOrDefaultAsync(ct);
        var data = await AttachTranscriptLinksAsync(row.RunId, row.Type, row.Data, artifacts, FindLocationAsync, ct);
        try
        {
            await publish(new ReviewOutboxMessage(row.Id, row.RunId, row.Type, row.OccurredAt, data,
                row.Repo ?? subject?.Repo, row.PrNumber ?? subject?.PrNumber, subject?.Url, row.PartitionKey), ct);
            row.PublishedAt = DateTime.UtcNow;
            row.NextAttemptAt = null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            onFailure();
            row.Attempts++;
            row.LastError = ex is ReviewOutboxPublishException known ? known.Message : ex.GetType().Name;
            if (row.Attempts >= maxAttempts)
            {
                row.DeadLetteredAt = DateTime.UtcNow;
                row.NextAttemptAt = null;
            }
            else
                row.NextAttemptAt = DateTime.UtcNow.AddSeconds(1 << Math.Min(row.Attempts, 6));
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private IQueryable<ReviewOutboxEvent> Pending() =>
        db.ReviewOutboxEvents.Where(row => row.PublishedAt == null && row.DeadLetteredAt == null);

    public async Task<int> PruneAsync(DateTime publishedBefore, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Replay can turn a published row back into a pending one.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(106, 1)", ct);
        var count = await db.ReviewOutboxEvents.Where(row => row.PublishedAt < publishedBefore)
            .OrderBy(row => row.PublishedAt).ThenBy(row => row.Sequence).Take(1000).ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct);
        return count;
    }

    public async Task<ReviewOutboxStats> GetStatsAsync(CancellationToken ct)
    {
        var pending = await Pending().GroupBy(_ => 1)
            .Select(rows => new { Count = rows.LongCount(), Oldest = rows.Min(row => row.OccurredAt) })
            .SingleOrDefaultAsync(ct);
        var deadLetters = await db.ReviewOutboxEvents.LongCountAsync(row => row.DeadLetteredAt != null, ct);
        return new ReviewOutboxStats(pending?.Count ?? 0, deadLetters, pending?.Oldest);
    }

    public async Task<IReadOnlyList<ReviewDeadLetter>> ListDeadLettersAsync(long after, int limit, CancellationToken ct) =>
        await db.ReviewOutboxEvents.Where(row => row.DeadLetteredAt != null && row.Sequence > after)
            .OrderBy(row => row.Sequence).Take(limit)
            .Select(row => new ReviewDeadLetter(row.Sequence, row.Id, row.RunId == Guid.Empty ? null : row.RunId,
                row.Type, row.PartitionKey, row.OccurredAt, row.DeadLetteredAt!.Value, row.Attempts, row.LastError))
            .ToListAsync(ct);

    public async Task<bool> RetryDeadLetterAsync(Guid id, CancellationToken ct) =>
        await db.ReviewOutboxEvents.Where(row => row.Id == id && row.DeadLetteredAt != null)
            .ExecuteUpdateAsync(update => update
                .SetProperty(row => row.DeadLetteredAt, (DateTime?)null)
                .SetProperty(row => row.Attempts, 0)
                .SetProperty(row => row.LastError, (string?)null)
                .SetProperty(row => row.NextAttemptAt, (DateTime?)null), ct) != 0;

    private Task<ReviewArtifactLocation?> FindLocationAsync(Guid runId, Guid executionId, CancellationToken ct) =>
        (from node in db.ReviewNodeExecutions
         join run in db.ReviewRuns on node.RunId equals run.Id
         where run.Id == runId && node.Id == executionId
         select (ReviewArtifactLocation?)new ReviewArtifactLocation(run.Id, node.Id, node.Iteration, node.StartedAt,
             run.StartedAt, run.Subject.Repo, run.Subject.PrNumber, node.NodeId, node.ItemKey))
        .SingleOrDefaultAsync(ct);

    internal static async Task<string> AttachTranscriptLinksAsync(
        Guid runId, string type, string data, IReviewArtifactStore? artifacts,
        Func<Guid, Guid, CancellationToken, Task<ReviewArtifactLocation?>> findLocation, CancellationToken ct)
    {
        if (artifacts is not { Enabled: true } || type is not ("review.node.completed" or "review.node.failed"))
            return data;

        if (JsonNode.Parse(data) is not JsonObject payload ||
            payload["artifactsUrl"] is not JsonValue ||
            payload["id"] is not JsonValue id || !id.TryGetValue<Guid>(out var executionId) ||
            await findLocation(runId, executionId, ct) is not { } location)
            return data;

        IReadOnlyList<ReviewArtifactPart> parts;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            parts = await artifacts.ListAsync(location, budget.Token);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Artifact availability is optional metadata. An unavailable store must not stall the outbox.
            return data;
        }

        var links = new JsonArray();
        foreach (var part in parts.Where(part => ReviewArtifactParts.IsTranscript(part.Part))
                     .Distinct().OrderBy(part => part.Attempt).ThenBy(part => part.Part, StringComparer.Ordinal))
        {
            links.Add(new JsonObject
            {
                ["attempt"] = part.Attempt,
                ["url"] = $"/api/review-runs/{runId}/nodes/{executionId}/artifacts/{part.Part}?attempt={part.Attempt}",
            });
        }
        if (links.Count == 0)
            return data;

        payload["transcripts"] = links;
        return payload.ToJsonString();
    }
}
