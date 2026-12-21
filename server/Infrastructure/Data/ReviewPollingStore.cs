using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed class ReviewPollingStore(AppDbContext db) : IReviewPollingStore
{
    private AppDbContext Context => db;

    /// <summary>
    /// Each pull request's run, for commands, polling and reconciliation: its latest live run. GitHub #359: a dry run or an eval run gets
    /// its own subject with the pull request's repository key and number, so it is left out here, as the trigger policy's tracked runs
    /// leave it out; else a newer one (Closed at its first gate) would take commands and hide the live run from refresh and reconcile.
    /// </summary>
    public async Task<Dictionary<int, ReviewPollingRunHead>> LatestRunsAsync(ReviewHost host, string repositoryKey, CancellationToken ct)
    {
        var rows = await RepositoryRuns(host, repositoryKey).AsNoTracking()
            .Where(run => run.Subject.PrNumber != null && !run.DryRun && run.EvalId == null)
            .Select(run => new ReviewPollingRunHead(run.Id, run.Subject.PrNumber!.Value, run.Status,
                run.Subject.HeadSha, run.StartedAt, run.Iterations.Any(i => i.HeadSha != null),
                run.Status == ReviewRunStatus.AtGate || run.Status == ReviewRunStatus.Approved || run.Status == ReviewRunStatus.AwaitingMerge
                    ? run.ChecksJson : null,
                run.Iterations.Max(i => (DateTime?)i.StartedAt), run.BehindHeadSha))
            .ToListAsync(ct);
        return rows.GroupBy(run => run.PrNumber).ToDictionary(group => group.Key, group => group.MaxBy(run => run.StartedAt)!);
    }

    public Task<List<Guid>> UnboundRunIdsAsync(ReviewHost host, string repo, CancellationToken ct)
    {
        var lower = repo.ToLowerInvariant();
        return db.ReviewRuns.Where(run => run.Subject.Host == host && run.Subject.PrNumber != null
                && run.Subject.ProviderRepositoryKey == null && EF.Functions.Collate(run.Subject.Repo, "C").ToLower() == lower)
            .Select(run => run.Id).ToListAsync(ct);
    }

    public async Task<bool> HasHandledCommandAsync(ReviewHost host, string repositoryKey, string marker, CancellationToken ct)
    {
        var runs = RepositoryRuns(host, repositoryKey);
        var token = $"({marker})";
        return await runs.AnyAsync(run => run.Iterations.Any(i => i.Trigger == marker), ct)
            || await runs.AnyAsync(run => run.Nodes.Any(n => n.Kind == ReviewNodeKind.Wait
                && n.Summary != null && n.Summary.Contains(token)), ct);
    }

    public async Task<bool> TryClaimAsync(string repositoryKey, string commentId, int prNumber, DateTime now, CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ReviewPollingCommandClaims" ("RepositoryKey", "CommentId", "PrNumber", "ClaimedAt", "AckAttempts")
            VALUES ({repositoryKey}, {commentId}, {prNumber}, {now}, 0) ON CONFLICT DO NOTHING
            """, ct) != 0;

    public Task SetReplyAsync(string repositoryKey, string commentId, string reply, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "ReviewPollingCommandClaims" SET "Reply" = {reply}
            WHERE "RepositoryKey" = {repositoryKey} AND "CommentId" = {commentId}
            """, ct);

    public Task<List<ReviewPollingCommandClaim>> PendingAcknowledgementsAsync(string repositoryKey, int maxAttempts,
        int limit, CancellationToken ct) => PendingCommands(repositoryKey, maxAttempts)
        .Where(c => !c.Reply!.StartsWith(IReviewPollingStore.FixSummaryHeading)).Take(limit).ToListAsync(ct);

    public Task<List<ReviewPollingCommandClaim>> PendingCommandSummariesAsync(string repositoryKey, int maxAttempts,
        int limit, CancellationToken ct) => PendingCommands(repositoryKey, maxAttempts)
        .Where(c => c.Reply!.StartsWith(IReviewPollingStore.FixSummaryHeading)).Take(limit).ToListAsync(ct);

    private IQueryable<ReviewPollingCommandClaim> PendingCommands(string repositoryKey, int maxAttempts) =>
        Pending(maxAttempts).Where(c => c.RepositoryKey == repositoryKey && !c.CommentId.StartsWith(IReviewPollingStore.FixSummaryPrefix));

    public Task<List<ReviewPollingCommandClaim>> PendingFixSummariesAsync(int maxAttempts, int limit, CancellationToken ct) =>
        Pending(maxAttempts).Where(claim => claim.CommentId.StartsWith(IReviewPollingStore.FixSummaryPrefix))
            .Take(limit).ToListAsync(ct);

    // Include completed commands and verdict keys across heads. Omitting either can
    // make an ambiguous pre-tag association look unique.
    public Task<List<ReviewPollingCommandClaim>> SummaryClaimsAsync(string repositoryKey, int prNumber, CancellationToken ct) =>
        db.Set<ReviewPollingCommandClaim>().AsNoTracking()
            .Where(c => c.RepositoryKey == repositoryKey && c.PrNumber == prNumber
                && (c.CommentId.StartsWith(IReviewPollingStore.FixSummaryPrefix)
                    || c.Reply != null && c.Reply.StartsWith(IReviewPollingStore.FixSummaryHeading)))
            .ToListAsync(ct);

    // A separate null-reply claim records read failures, never a send. Move each failed
    // read behind already waiting work and stop selecting it once its own budget is spent.
    private const string ReadFailurePrefix = "fix-read:";

    private IQueryable<ReviewPollingCommandClaim> Pending(int maxAttempts)
    {
        var claims = db.Set<ReviewPollingCommandClaim>().AsNoTracking();
        return from claim in claims
               join failure in claims on new { claim.RepositoryKey, CommentId = ReadFailurePrefix + claim.CommentId }
                   equals new { failure.RepositoryKey, failure.CommentId } into failures
               from read in failures.DefaultIfEmpty()
               where claim.Reply != null && claim.AcknowledgedAt == null && claim.PrNumber != null && claim.AckAttempts < maxAttempts
                   && (read == null || read.AckAttempts < IReviewPollingStore.MaxSummaryReadFailures)
               orderby read!.ClaimedAt ?? claim.ClaimedAt, claim.CommentId
               select claim;
    }

    public Task<bool> SummaryReadsExhaustedAsync(string repositoryKey, string commentId, CancellationToken ct) =>
        db.Set<ReviewPollingCommandClaim>().AnyAsync(c => c.RepositoryKey == repositoryKey
            && c.CommentId == ReadFailurePrefix + commentId && c.AckAttempts >= IReviewPollingStore.MaxSummaryReadFailures, ct);

    public async Task<int> RecordSummaryReadFailureAsync(string repositoryKey, string commentId, DateTime now, CancellationToken ct)
    {
        // The sender still holds the delivery lock. Refund its tentative post attempt
        // and persist the separate read count in the same transaction.
        var counts = await db.Database.SqlQuery<int>($"""
            WITH failed AS (
                UPDATE "ReviewPollingCommandClaims" SET "AckAttempts" = "AckAttempts" - 1
                WHERE "RepositoryKey" = {repositoryKey} AND "CommentId" = {commentId}
                RETURNING "RepositoryKey", "PrNumber"
            )
            INSERT INTO "ReviewPollingCommandClaims" AS counter ("RepositoryKey", "CommentId", "PrNumber", "ClaimedAt", "AckAttempts")
            SELECT "RepositoryKey", {ReadFailurePrefix + commentId}, "PrNumber", {now}, 1 FROM failed
            ON CONFLICT ("RepositoryKey", "CommentId") DO UPDATE
                SET "AckAttempts" = counter."AckAttempts" + 1, "ClaimedAt" = EXCLUDED."ClaimedAt"
            RETURNING "AckAttempts" AS "Value"
            """).ToListAsync(ct);
        return counts.Single();
    }

    public async Task<bool> TryBeginAcknowledgementAsync(string repositoryKey, string commentId, int maxAttempts, CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "ReviewPollingCommandClaims" SET "AckAttempts" = "AckAttempts" + 1
            WHERE "RepositoryKey" = {repositoryKey} AND "CommentId" = {commentId} AND "Reply" IS NOT NULL
              AND "AcknowledgedAt" IS NULL AND "AckAttempts" < {maxAttempts}
            """, ct) != 0;

    public Task<int> AcknowledgementAttemptsAsync(string repositoryKey, string commentId, CancellationToken ct) =>
        db.Set<ReviewPollingCommandClaim>().AsNoTracking()
            .Where(claim => claim.RepositoryKey == repositoryKey && claim.CommentId == commentId)
            .Select(claim => claim.AckAttempts).SingleAsync(ct);

    public Task MarkAcknowledgedAsync(string repositoryKey, string commentId, DateTime now, bool onlyPending, CancellationToken ct) =>
        onlyPending
            ? db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ReviewPollingCommandClaims" SET "AcknowledgedAt" = {now}
                WHERE "RepositoryKey" = {repositoryKey} AND "CommentId" = {commentId} AND "AcknowledgedAt" IS NULL
                """, ct)
            : db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ReviewPollingCommandClaims" SET "AcknowledgedAt" = {now}
                WHERE "RepositoryKey" = {repositoryKey} AND "CommentId" = {commentId}
                """, ct);

    public async Task JoinClaimAsync(IReviewPollingStore owner, CancellationToken ct)
    {
        var source = ((ReviewPollingStore)owner).Context;
        var claim = source.Database.CurrentTransaction
            ?? throw new InvalidOperationException("A polling command's review write needs its open claim transaction.");
        db.Database.SetDbConnection(source.Database.GetDbConnection(), contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(claim.GetDbTransaction(), ct);
    }

    private IQueryable<ReviewRun> RepositoryRuns(ReviewHost host, string repositoryKey) =>
        db.ReviewRuns.Where(run => run.Subject.Host == host && run.Subject.ProviderRepositoryKey == repositoryKey);
}
