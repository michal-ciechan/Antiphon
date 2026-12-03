using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed class ReviewOutboxDispatcher(AppDbContext db, IReviewArtifactStore? artifacts = null) : IReviewOutboxDispatcher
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
        var data = await AttachTranscriptLinksAsync(row.RunId, row.Type, row.Data, artifacts, FindLocationAsync, ct);
        await publish(new ReviewOutboxMessage(row.Id, row.RunId, row.Type, row.OccurredAt, data,
            subject?.Repo, subject?.PrNumber, subject?.Url), ct);

        row.PublishedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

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
