using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ExpectationWatchdogStore(AppDbContext db) : IExpectationWatchdogStore
{
    public Task<Dictionary<string, DateTime?>> ReadScanCursorsAsync(List<string> ids, CancellationToken ct) =>
        db.ExpectationWatchStates.AsNoTracking().Where(state => ids.Contains(state.DirectiveId))
            .ToDictionaryAsync(state => state.DirectiveId, state => state.LastSuccessfulScanAt, ct);

    public Task<DateTime?> ReadLastScanAsync(string directiveId, CancellationToken ct) =>
        db.ExpectationWatchStates.AsNoTracking().Where(state => state.DirectiveId == directiveId)
            .Select(state => state.LastSuccessfulScanAt).SingleOrDefaultAsync(ct);

    public Task<string> ResolveConfigDigestAsync(ExpectationDirectiveSettings directive, ExpectationTimingSettings timing,
        CancellationToken ct) => ExpectationConfigIdentity.ResolveAsync(db, directive, timing, ct);

    public Task<List<WatchdogOpenEpisode>> ReadOpenEpisodesAsync(string directiveId, string digest,
        List<string> subjects, CancellationToken ct) =>
        db.ExpectationEpisodes.AsNoTracking()
            .Where(row => row.DirectiveId == directiveId && row.ResolvedAt == null
                && row.ConfigDigest == digest && subjects.Contains(row.SubjectKey))
            .Select(row => new WatchdogOpenEpisode(row.Id, row.SubjectKey, row.FirstObservedAt)).ToListAsync(ct);

    public Task<List<WatchdogNudgeHistory>> ReadHistoryAsync(string directiveId, DateTime since, CancellationToken ct) =>
        db.ExpectationNudges.AsNoTracking().Where(row => row.DirectiveId == directiveId && row.CreatedAt >= since)
            .Select(row => new WatchdogNudgeHistory(row.EpisodeIdsJson, row.CreatedAt, row.AnsweredAt)).ToListAsync(ct);

    public Task<List<WatchdogRecentNudge>> ReadRecentNudgesAsync(string directiveId, CancellationToken ct) =>
        db.ExpectationNudges.AsNoTracking().Where(row => row.DirectiveId == directiveId)
            .OrderByDescending(row => row.Ordinal)
            .Select(row => new WatchdogRecentNudge(row.Id, row.CreatedAt)).Take(2).ToListAsync(ct);

    public Task<string?> ReadSessionPointerAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(agent => agent.Id == agentId)
            .Select(agent => agent.PersistentSessionId).SingleOrDefaultAsync(ct);

    public Task<List<Guid>> ReadTaskSessionIdsAsync(List<Guid> taskIds, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(task => taskIds.Contains(task.Id) && task.AgentSessionId != null)
            .Select(task => task.AgentSessionId!.Value).ToListAsync(ct);

    public Task<List<Guid>> ReadLiveOwnerSessionIdsAsync(Guid agentId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(session => session.StandingAgentId == agentId
                && (session.Status == SessionStatus.Starting
                    || session.Status == SessionStatus.Running
                    || session.Status == SessionStatus.Stopping))
            .Select(session => session.Id).ToListAsync(ct);

    public async Task AddNudgeAuditAsync(Guid nudgeId, string text, string author, DateTime now, CancellationToken ct)
    {
        var audit = await db.ExpectationNudges.AsNoTracking().Where(n => n.Id == nudgeId)
            .Select(n => new { n.AuditCommentId, n.CheckEventIdsJson }).SingleAsync(ct);
        await ExpectationAuditWriter.AddAsync(db, audit.AuditCommentId, audit.CheckEventIdsJson, text, author, now, ct);
    }
}
