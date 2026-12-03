using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed class ReviewOutboxDispatcher(AppDbContext db, IReviewArtifactStore? artifacts = null) : IReviewOutboxDispatcher
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task RecordHostIntentAsync(Guid? runId, CodeHostWriteIntent intent, CancellationToken ct)
    {
        var partition = runId is null ? "repo:" + (intent.RepositoryKey ?? intent.Repo.ToLowerInvariant()) : null;
        db.ReviewOutboxEvents.Add(new ReviewOutboxEvent
        {
            Id = intent.IdempotencyKey, Type = CodeHostWriteIntent.EventType, RunId = runId ?? Guid.Empty,
            Repo = intent.Repo, PrNumber = intent.Pr, PartitionKey = partition, OccurredAt = DateTime.UtcNow,
            Data = JsonSerializer.Serialize(intent, Json),
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task RecordHostOutcomeAsync(Guid? runId, CodeHostWriteIntent intent, object data, CancellationToken ct)
    {
        var partition = runId is null ? "repo:" + (intent.RepositoryKey ?? intent.Repo.ToLowerInvariant()) : null;
        var payload = JsonSerializer.SerializeToNode(data, Json)!.AsObject();
        payload["idempotencyKey"] = intent.IdempotencyKey;
        if (intent.Finding is { } finding)
        {
            payload["findingId"] = finding.FindingId;
            payload["responseId"] = finding.ResponseId;
            payload["externalThreadId"] = finding.ExternalThreadId;
            payload["externalCommentId"] = finding.ExternalCommentId;
            payload["externalThreadUrl"] = finding.ExternalThreadUrl;
        }
        // The live writer and reconciler share a unique outcome id. Only the first receipt commits.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ReviewOutboxEvents" ("Id", "RunId", "Type", "OccurredAt", "Data", "PartitionKey", "Repo", "PrNumber", "Attempts")
            VALUES ({intent.OutcomeId}, {runId ?? Guid.Empty}, {intent.OutcomeType}, {DateTime.UtcNow},
                    CAST({payload.ToJsonString()} AS jsonb), {partition}, {intent.Repo}, {intent.Pr}, 0)
            ON CONFLICT ("Id") DO NOTHING
            """, ct);
    }

    public async Task<IReadOnlyList<PendingCodeHostWrite>> ListPendingHostWritesAsync(DateTime before, CancellationToken ct)
    {
        var rows = await db.ReviewOutboxEvents.FromSqlInterpolated($"""
            SELECT intent.* FROM "ReviewOutboxEvents" intent
            WHERE intent."Type" = {CodeHostWriteIntent.EventType} AND intent."OccurredAt" < {before}
              AND NOT EXISTS (SELECT 1 FROM "ReviewOutboxEvents" receipt
                              WHERE receipt."Id" = (intent."Data"->>'outcomeId')::uuid)
            ORDER BY intent."Sequence"
            LIMIT 20
            """).AsNoTracking().ToListAsync(ct);
        return rows.Select(row => new PendingCodeHostWrite(row.RunId == Guid.Empty ? null : row.RunId,
            JsonSerializer.Deserialize<CodeHostWriteIntent>(row.Data, Json)!)).ToList();
    }

    public async Task CaptureModelCallAsync(Guid runId, Guid? callId, object data, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(data, Json);
        // A delegated reviewer can be polled repeatedly after its task has finished.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ReviewOutboxEvents" ("Id", "RunId", "Type", "OccurredAt", "Data", "Attempts")
            VALUES ({callId ?? Guid.NewGuid()}, {runId}, 'review.model.call_captured', {DateTime.UtcNow}, CAST({payload} AS jsonb), 0)
            ON CONFLICT ("Id") DO NOTHING
            """, ct);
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
        var count = await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM "ReviewOutboxEvents" WHERE "Sequence" IN (
                SELECT candidate."Sequence" FROM "ReviewOutboxEvents" candidate
                WHERE candidate."PublishedAt" < {publishedBefore}
                  AND (candidate."Type" <> {CodeHostWriteIntent.EventType} OR EXISTS (
                       SELECT 1 FROM "ReviewOutboxEvents" receipt
                       WHERE receipt."Id" = (candidate."Data"->>'outcomeId')::uuid))
                  AND (candidate."Type" = {CodeHostWriteIntent.EventType} OR NOT EXISTS (
                       SELECT 1 FROM "ReviewOutboxEvents" intent
                       WHERE intent."Id" = (candidate."Data"->>'idempotencyKey')::uuid
                         AND intent."Type" = {CodeHostWriteIntent.EventType}))
                ORDER BY candidate."PublishedAt", candidate."Sequence" LIMIT 1000)
            """, ct);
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
