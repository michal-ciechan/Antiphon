using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ReviewLayerEvidenceStore(AppDbContext db) : IReviewLayerEvidenceStore
{
    public async Task<IAsyncDisposable?> TryLockSourceAsync(string sourceName, CancellationToken ct)
    {
        var key = "review-layer-evidence:" + sourceName;
        await db.Database.OpenConnectionAsync(ct);
        var acquired = false;
        try
        {
            await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(hashtextextended(@key, 0))",
                (NpgsqlConnection)db.Database.GetDbConnection());
            command.Parameters.AddWithValue("key", key);
            acquired = await command.ExecuteScalarAsync(ct) is true;
            return acquired ? new SourceLock(db, key) : null;
        }
        finally
        {
            if (!acquired)
                await db.Database.CloseConnectionAsync();
        }
    }

    private sealed class SourceLock(AppDbContext db, string key) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtextextended(@key, 0))",
                    (NpgsqlConnection)db.Database.GetDbConnection());
                command.Parameters.AddWithValue("key", key);
                await command.ExecuteScalarAsync(CancellationToken.None);
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
    }

    public Task<ReviewLayerEvidenceRecord?> FindAsync(string proposalKey, CancellationToken ct) =>
        db.ReviewLayerEvidence.AsNoTracking().SingleOrDefaultAsync(row => row.ProposalKey == proposalKey, ct);

    public Task<ReviewLayerEvidenceRecord?> FindAsync(Guid id, CancellationToken ct) =>
        db.ReviewLayerEvidence.AsNoTracking().SingleOrDefaultAsync(row => row.Id == id, ct);

    public async Task<IReadOnlyList<ReviewLayerEvidenceRecord>> ReadBatchAsync(CancellationToken ct) =>
        await db.ReviewLayerEvidence.AsNoTracking()
            .Where(row => row.State < ReviewLayerEvidenceState.Held)
            .OrderBy(row => row.LastPolledAt).ThenBy(row => row.Version).ThenBy(row => row.Id)
            .Take(IReviewLayerEvidenceStore.BatchSize).ToListAsync(ct);

    public async Task<bool> TryCreateAsync(ReviewLayerEvidenceRecord row, CancellationToken ct)
    {
        // The unique proposal key also protects callers that observed absence in independent contexts.
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ReviewLayerEvidence"
                ("Id", "ProposalKey", "SourceIdentity", "SourceName", "ConfigSha", "FromSha", "ToSha",
                 "OriginalGate", "Suite", "Draft", "State", "Version", "CreatedAt", "LastPolledAt")
            VALUES ({row.Id}, {row.ProposalKey}, {row.SourceIdentity}, {row.SourceName}, {row.ConfigSha}, {row.FromSha}, {row.ToSha},
                    {row.OriginalGate}, {row.Suite}, {row.Draft}, {(int)row.State}, {row.Version}, {row.CreatedAt}, {row.LastPolledAt})
            ON CONFLICT ("ProposalKey") DO NOTHING
            """, ct) == 1;
    }

    public async Task<bool> TryUpdateAsync(ReviewLayerEvidenceRecord previous, ReviewLayerEvidenceRecord next, CancellationToken ct) =>
        await db.ReviewLayerEvidence.Where(row => row.Id == previous.Id && row.Version == previous.Version && row.State == previous.State)
            .ExecuteUpdateAsync(set => set
                .SetProperty(row => row.Version, previous.Version + 1)
                .SetProperty(row => row.State, next.State)
                .SetProperty(row => row.LastPolledAt, next.LastPolledAt)
                .SetProperty(row => row.Draft, next.Draft)
                .SetProperty(row => row.PullRequestNumber, next.PullRequestNumber)
                .SetProperty(row => row.RepositoryKey, next.RepositoryKey)
                .SetProperty(row => row.HeadSha, next.HeadSha)
                .SetProperty(row => row.BaselineEvalId, next.BaselineEvalId)
                .SetProperty(row => row.CandidateEvalId, next.CandidateEvalId)
                .SetProperty(row => row.Outcome, next.Outcome)
                .SetProperty(row => row.CommentBody, next.CommentBody)
                .SetProperty(row => row.CommentId, next.CommentId)
                .SetProperty(row => row.MergeSha, next.MergeSha), ct) == 1;

    public Task<bool> IsCurrentPinAsync(ReviewLayerEvidenceRecord row, CancellationToken ct)
    {
        var events = db.ReviewSourcePinEvents.Where(pin => pin.SourceName == row.SourceName);
        return db.ReviewLayerEvidence.AnyAsync(e => e.Id == row.Id
            && (events.Where(pin => pin.ConfigSha == row.ConfigSha && pin.Action == "Accepted")
                .OrderByDescending(pin => pin.At).ThenByDescending(pin => pin.Id).Select(pin => pin.ToSha).FirstOrDefault()
                ?? row.ConfigSha).ToLower() == row.FromSha.ToLower()
            && !events.Any(pin => pin.Action == "Rejected"
                && pin.FromSha.ToLower() == row.FromSha.ToLower() && pin.ToSha.ToLower() == row.ToSha.ToLower()), ct);
    }

    public Task<bool> HasUnresolvedMergeAsync(string sourceName, CancellationToken ct) =>
        db.ReviewLayerEvidence.AnyAsync(row => row.SourceName == sourceName &&
            (row.State == ReviewLayerEvidenceState.Merging || row.State == ReviewLayerEvidenceState.MergeConfirmed), ct);

    public async Task<bool> TryCompleteAsync(ReviewLayerEvidenceRecord previous, ReviewLayerEvidenceRecord next,
        ReviewSourcePinEvent audit, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await TryUpdateAsync(previous, next, ct))
            return false;
        db.ReviewSourcePinEvents.Add(audit);
        try
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return true;
        }
        finally
        {
            db.Entry(audit).State = EntityState.Detached;
        }
    }
}
