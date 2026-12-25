using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ReviewTriggerCoverageStore(AppDbContext db) : IReviewTriggerCoverageStore
{
    public async Task AddAsync(ReviewTriggerCoverageNote note, CancellationToken ct)
    {
        db.ReviewTriggerCoverageNotes.Add(new ReviewTriggerCoverageEntry
        {
            Id = note.Id, CreatedAt = note.CreatedAt.ToUniversalTime(), Kind = note.Kind, EventType = note.EventType,
            Action = note.Action, Repo = note.Repo, Pr = note.Pr, Reason = note.Reason, DeliveryId = note.DeliveryId,
            Details = note.Details.ValueKind == JsonValueKind.Undefined ? "{}" : note.Details.GetRawText(),
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<ReviewTriggerCoverageGroup>> ReportAsync(DateTimeOffset since, string? kind, CancellationToken ct)
    {
        var rows = await db.Database.SqlQuery<ReportRow>($"""
            WITH ranked AS (
                SELECT *, row_number() OVER (PARTITION BY kind, event_type, action, reason
                           ORDER BY (delivery_id IS NOT NULL OR pr IS NOT NULL) DESC, created_at DESC, id) AS rank
                FROM review_trigger_coverage_note
                WHERE created_at >= {since.ToUniversalTime()} AND ({kind ?? ""} = '' OR kind = {kind ?? ""})
            )
            SELECT kind AS "Kind", event_type AS "EventType", action AS "Action", reason AS "Reason",
                   count(*)::int AS "Count", min(created_at) AS "FirstSeen", max(created_at) AS "LastSeen",
                   CASE WHEN kind = 'fallback_poll' THEN
                       (count(*) FILTER (WHERE details -> 'changed' = 'true'::jsonb))::float8 / count(*)
                   END AS "FallbackChangedShare",
                   COALESCE(jsonb_agg(jsonb_build_object('DeliveryId', delivery_id, 'Pr', pr) ORDER BY rank)
                       FILTER (WHERE rank <= 3 AND (delivery_id IS NOT NULL OR pr IS NOT NULL)), '[]')::text AS "Samples"
            FROM ranked
            GROUP BY kind, event_type, action, reason
            ORDER BY count(*) DESC, kind, event_type, action, reason
            """).ToListAsync(ct);

        return rows.Select(row => new ReviewTriggerCoverageGroup(row.Kind, row.EventType, row.Action, row.Reason,
            row.Count, row.FirstSeen, row.LastSeen, row.FallbackChangedShare,
            JsonSerializer.Deserialize<ReviewTriggerCoverageSample[]>(row.Samples) ?? [])).ToArray();
    }

    public Task<int> PruneBatchAsync(DateTimeOffset before, CancellationToken ct) =>
        db.ReviewTriggerCoverageNotes.Where(note => db.ReviewTriggerCoverageNotes
            .Where(old => old.CreatedAt < before).OrderBy(old => old.CreatedAt).ThenBy(old => old.Id)
            .Take(1000).Select(old => old.Id).Contains(note.Id)).ExecuteDeleteAsync(ct);

    private sealed record ReportRow(string Kind, string? EventType, string? Action, string Reason, int Count,
        DateTimeOffset FirstSeen, DateTimeOffset LastSeen, double? FallbackChangedShare, string Samples);
}
