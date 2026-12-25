using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ExpectationLedgerStore(AppDbContext db) : IExpectationLedgerStore
{
    public Task<Guid?> LatestNudgeIdAsync(string directiveId, CancellationToken ct) =>
        db.ExpectationNudges.AsNoTracking()
            .Where(nudge => nudge.DirectiveId == directiveId)
            .OrderByDescending(nudge => nudge.Ordinal)
            .Select(nudge => (Guid?)nudge.Id)
            .FirstOrDefaultAsync(ct);

    public Task<List<Guid>> OpenEpisodeIdsAsync(string directiveId, List<Guid> wanted, CancellationToken ct) =>
        db.ExpectationEpisodes.AsNoTracking()
            .Where(row => wanted.Contains(row.Id) && row.DirectiveId == directiveId && row.ResolvedAt == null)
            .Select(row => row.Id)
            .ToListAsync(ct);

    public Task<ExpectationWatchState> GetStateAsync(string directiveId, CancellationToken ct) =>
        db.ExpectationWatchStates
            .SingleAsync(row => row.DirectiveId == directiveId, ct);

    public Task<List<ExpectationEpisode>> LockOpenEpisodesForDigestAsync(string id, string digest, CancellationToken ct) =>
        db.ExpectationEpisodes
            .FromSqlInterpolated($"""
                SELECT * FROM "ExpectationEpisodes"
                WHERE "DirectiveId" = {id}
                  AND "ResolvedAt" IS NULL
                  AND "ConfigDigest" = {digest}
                FOR UPDATE
                """)
            .AsTracking()
            .ToListAsync(ct);

    public Task<List<ExpectationEpisode>> LockOpenEpisodesOutsideDigestAsync(string id, string digest, CancellationToken ct) =>
        db.ExpectationEpisodes
            .FromSqlInterpolated($"""
                SELECT * FROM "ExpectationEpisodes"
                WHERE "DirectiveId" = {id}
                  AND "ResolvedAt" IS NULL
                  AND "ConfigDigest" <> {digest}
                FOR UPDATE
                """)
            .AsTracking()
            .ToListAsync(ct);

    public Task<ExpectationWatchState?> LockStateAsync(string directiveId, CancellationToken ct) =>
        db.ExpectationWatchStates
            .FromSqlInterpolated($"SELECT * FROM \"ExpectationWatchStates\" WHERE \"DirectiveId\" = {directiveId} FOR UPDATE")
            .AsTracking()
            .SingleOrDefaultAsync(ct);

    public Task<ExpectationEpisode?> LockOpenEpisodeAsync(string directiveId, int kindValue, string subjectKey, CancellationToken ct) =>
        db.ExpectationEpisodes
            .FromSqlInterpolated($"""
                SELECT * FROM "ExpectationEpisodes"
                WHERE "DirectiveId" = {directiveId}
                  AND "Kind" = {kindValue}
                  AND "SubjectKey" = {subjectKey}
                  AND "ResolvedAt" IS NULL
                FOR UPDATE
                """)
            .AsTracking()
            .SingleOrDefaultAsync(ct);

    public Task<int?> MaxNudgeOrdinalAsync(string directiveId, CancellationToken ct) =>
        db.ExpectationNudges
            .Where(nudge => nudge.DirectiveId == directiveId)
            .MaxAsync(nudge => (int?)nudge.Ordinal, ct);

    public void Add(AgentTaskEvent row) => db.AgentTaskEvents.Add(row);
    public void Add(CardComment row) => db.CardComments.Add(row);
    public void Add(ExpectationNudge row) => db.ExpectationNudges.Add(row);
    public void Add(ExpectationEpisode row) => db.ExpectationEpisodes.Add(row);
    public void Add(ExpectationWatchState row) => db.ExpectationWatchStates.Add(row);
}
