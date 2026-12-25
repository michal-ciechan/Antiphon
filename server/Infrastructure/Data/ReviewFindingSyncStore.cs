using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9, round (d): <see cref="IReviewFindingSyncStore"/>, the sync's reads and thread reply receipts.</summary>
public sealed class ReviewFindingSyncStore(AppDbContext db) : IReviewFindingSyncStore
{
    public Task<List<Guid>> PendingFindingIdsAsync(CancellationToken ct) => PendingFindingIdsAsync(DateTime.MaxValue, ct);

    public Task<List<Guid>> PendingFindingIdsAsync(DateTime now, CancellationToken ct) =>
        db.ReviewFindingEvents
            .Where(e => e.SyncState == ReviewSyncState.Pending && (e.SyncNextAttemptAt == null || e.SyncNextAttemptAt <= now))
            .Join(db.ReviewFindings, e => e.FindingId, f => f.Id, (e, f) => new { Event = e, f.RunId })
            .Where(x => db.ReviewIterations.Any(i => i.RunId == x.RunId && i.HeadSha != null))
            .OrderBy(x => x.Event.CreatedAt)
            .Take(IReviewFindingSyncStore.MaxEventsPerPass)
            .Select(x => x.Event.FindingId)
            .Distinct()
            .ToListAsync(ct);

    public Task<List<ReviewFinding>> FailedFindingsAsync(Guid? runId, Guid? findingId, CancellationToken ct) =>
        db.ReviewFindings.Include(f => f.Events)
            .Where(f => (runId == null || f.RunId == runId) && (findingId == null || f.Id == findingId)
                && db.ReviewFindingEvents.Any(e => e.FindingId == f.Id && e.SyncState == ReviewSyncState.Failed))
            .ToListAsync(ct);

    public Task<List<ReviewFinding>> TrackedFindingsAsync(List<Guid> pending, CancellationToken ct) =>
        db.ReviewFindings.Include(f => f.Events).Where(f => pending.Contains(f.Id)).ToListAsync(ct);

    public Task<Dictionary<Guid, ReviewFindingSyncRun>> RunsAsync(List<Guid> runIds, CancellationToken ct) =>
        db.ReviewRuns.Where(r => runIds.Contains(r.Id)).Select(r => new ReviewFindingSyncRun(
                r.Id, r.Subject, r.EffectivePolicy,
                r.Iterations.OrderByDescending(i => i.Iteration).Select(i => i.HeadSha).FirstOrDefault()))
            .ToDictionaryAsync(r => r.Id, ct);

    // Commit before the send transaction. Leave Reply null so the PR command poller never delivers a thread reply.
    public async Task<bool> RecordThreadReplyAttemptAsync(string repositoryKey, string key, int prNumber, DateTime now, CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ReviewPollingCommandClaims" AS claim ("RepositoryKey", "CommentId", "PrNumber", "ClaimedAt", "AckAttempts")
            VALUES ({repositoryKey}, {key}, {prNumber}, {now}, 1)
            ON CONFLICT ("RepositoryKey", "CommentId") DO UPDATE SET "AckAttempts" = claim."AckAttempts" + 1
            WHERE claim."AcknowledgedAt" IS NULL
            """, ct) != 0;

    public async Task<int?> ClaimThreadReplyAsync(string repositoryKey, string key, DateTime now, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("A thread reply receipt needs the send transaction.");

        // The conditional update takes the row lock. The receipt becomes visible only on commit after delivery.
        var attempts = await db.Database.SqlQuery<int?>($"""
            UPDATE "ReviewPollingCommandClaims" SET "AcknowledgedAt" = {now}
            WHERE "RepositoryKey" = {repositoryKey} AND "CommentId" = {key} AND "AcknowledgedAt" IS NULL
            RETURNING "AckAttempts" AS "Value"
            """).ToListAsync(ct);
        return attempts.SingleOrDefault();
    }
}
