using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// GitHub #303: cap notices. Opening one takes a transaction-scoped advisory lock on the cap, so two refusals at once open one notice
/// (the filtered unique index backs it up); the event is an outbox row written with the notice, so it goes out exactly when the notice
/// is stored. Inside a caller's transaction (the trigger decision) the notice commits or rolls back with it.
/// </summary>
public sealed class ReviewCapNoticeStore(AppDbContext db, IOptions<ReviewKafkaEventSettings> kafka) : IReviewCapNoticeStore
{
    public const string ReachedEvent = "review.cap.reached";
    public const string WarningEvent = "review.cap.warning";
    public const string ResetEvent = "review.cap.reset";

    public async Task<ReviewCapNotice?> OpenAsync(ReviewCapHit hit, CancellationToken ct)
    {
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({$"review-cap:{hit.CapKind}:{hit.Scope}:{hit.Key}"}, 0))", ct);
        var open = await db.ReviewCapNotices.FirstOrDefaultAsync(n => n.ClosedAt == null && n.CapKind == hit.CapKind && n.Scope == hit.Scope
            && n.Key == hit.Key && n.Window == hit.Window && n.Event == hit.Event && n.Threshold == hit.Threshold, ct);
        ReviewCapNotice? opened = null;
        if (open is not null)
        {
            if (hit.Blocked)
            {
                open.Blocked++;
                open.Used = Math.Max(open.Used, hit.Used);
            }
        }
        else
        {
            opened = new ReviewCapNotice
            {
                Id = Guid.NewGuid(), CapKind = hit.CapKind, Scope = hit.Scope, Key = hit.Key, Label = hit.Label, Event = hit.Event,
                Threshold = hit.Threshold, Window = hit.Window, WindowStart = hit.WindowStart, WindowEnd = hit.WindowEnd, Limit = hit.Limit,
                Used = hit.Used, FirstRepo = hit.Repo, FirstPr = hit.Pr, FirstRunId = hit.RunId, Blocked = hit.Blocked ? 1 : 0, CreatedAt = hit.At,
            };
            db.ReviewCapNotices.Add(opened);
            Enqueue(opened.Event == ReviewCapNotice.Reached ? ReachedEvent : WarningEvent, Payload(opened, hit.At), opened, hit.Repo, hit.Pr);
        }

        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        // Another context counts on the same notice: a tracked copy here would go stale, so none is kept.
        Detach(open);
        Detach(opened);
        return opened;
    }

    public async Task<IReadOnlyList<ReviewCapNotice>> OpenNoticesAsync(CancellationToken ct) =>
        await db.ReviewCapNotices.AsNoTracking().Where(n => n.ClosedAt == null).OrderBy(n => n.CreatedAt).ToListAsync(ct);

    public Task<ReviewCapNotice?> FindAsync(Guid id, CancellationToken ct) =>
        db.ReviewCapNotices.AsNoTracking().FirstOrDefaultAsync(n => n.Id == id, ct);

    public async Task CloseAsync(Guid id, DateTime at, ReviewCapReset? reset, CancellationToken ct)
    {
        var notice = await db.ReviewCapNotices.FirstOrDefaultAsync(n => n.Id == id && n.ClosedAt == null, ct);
        if (notice is null)
            return;
        notice.ClosedAt = at;
        if (reset is not null)
        {
            Enqueue(ResetEvent, new
            {
                notice.Id, notice.CapKind, notice.Scope, notice.Key, notice.Label, notice.Limit, window = Window(notice), reachedAt = notice.CreatedAt,
                notice.Blocked, skipped = reset.Skipped.Count,
                skippedPrs = reset.Skipped.Select(s => new { s.Repo, s.Pr, s.HeadSha, s.At }), at = reset.At,
            }, notice, null, null);
        }

        await db.SaveChangesAsync(ct);
        Detach(notice);
    }

    private void Detach(ReviewCapNotice? notice)
    {
        if (notice is not null)
            db.Entry(notice).State = EntityState.Detached;
    }

    public Task MarkNotifiedAsync(Guid id, DateTime at, CancellationToken ct) =>
        db.ReviewCapNotices.Where(n => n.Id == id).ExecuteUpdateAsync(s => s.SetProperty(n => n.NotifiedAt, at), ct);

    public async Task<IReadOnlyList<ReviewCapSkippedPr>> SkippedAsync(string scope, string key, DateOnly day, CancellationToken ct)
    {
        var auditKey = $"daily-budget:{day:yyyy-MM-dd}";
        var rows = await db.Set<ReviewTriggerStore.AuditDecisionRow>().AsNoTracking().Where(r => r.AuditKey == auditKey)
            .OrderByDescending(r => r.CreatedAt).Take(2000).ToListAsync(ct);
        var skipped = new List<ReviewCapSkippedPr>();
        foreach (var row in rows)
        {
            using var decision = JsonDocument.Parse(row.Decision);
            var root = decision.RootElement;
            if (Text(root, "decidingScope") != scope || Text(root, "decidingKey") != key)
                continue;
            skipped.Add(new ReviewCapSkippedPr(row.RepositoryId, Text(root, "repo") ?? row.RepositoryId, row.Pr, row.HeadSha, row.CreatedAt));
        }

        // A PR refused on several heads is listed once, at its latest head. Refusals at the same instant list by repo and PR number, so
        // the order does not depend on how the database returns a tie.
        return skipped.GroupBy(s => (s.RepositoryId, s.Pr)).Select(g => g.MaxBy(s => s.At)!)
            .OrderBy(s => s.At).ThenBy(s => s.Repo, StringComparer.Ordinal).ThenBy(s => s.Pr).ToList();

        static string? Text(JsonElement root, string name) =>
            root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    /// <summary>The <c>review.cap.reached</c> and <c>review.cap.warning</c> payload.</summary>
    internal static object Payload(ReviewCapNotice notice, DateTime at) => new
    {
        notice.Id, notice.CapKind, notice.Scope, notice.Key, notice.Label,
        threshold = notice.Event == ReviewCapNotice.Warning ? notice.Threshold : null,
        notice.Limit, notice.Used, window = Window(notice), resetsAt = notice.WindowEnd,
        firstBlocked = notice.FirstRepo is null && notice.FirstRunId is null ? null : new { repo = notice.FirstRepo, pr = notice.FirstPr, runId = notice.FirstRunId },
        notice.Blocked, at,
    };

    private static object Window(ReviewCapNotice notice) => new
    {
        kind = notice.Window == ReviewCapNotice.Rolling ? "rolling" : "utcDay", day = notice.Window == ReviewCapNotice.Rolling ? null : notice.Window,
        start = notice.WindowStart, end = notice.WindowEnd,
    };

    private void Enqueue(string type, object data, ReviewCapNotice notice, string? repo, int? pr)
    {
        if (kafka.Value.Enabled)
            ReviewOutboxCapture.Enqueue(db, Guid.Empty, type, data, $"cap:{notice.Scope}:{notice.Key}", repo, pr);
    }
}
