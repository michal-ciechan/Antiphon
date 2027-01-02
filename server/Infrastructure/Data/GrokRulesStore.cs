using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class GrokRulesStore(AppDbContext db) : IGrokRulesStore
{
    public Task<List<Guid>> ReadRecoverableSessionIdsAsync(CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.AgentKind == AgentKind.Grok
            && s.GrokRulesGeneration != null && (s.Status == SessionStatus.Running || s.Status == SessionStatus.Starting))
            .Select(s => s.Id).ToListAsync(ct);

    public Task<AgentSession> GetSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.SingleAsync(s => s.Id == sessionId, ct);

    public Task ReloadSessionAsync(AgentSession session, CancellationToken ct) =>
        db.Entry(session).ReloadAsync(ct);

    public Task<bool> IsRefreshMessageAsync(Guid sessionId, Guid id, CancellationToken ct) =>
        db.SessionQueuedMessages.AnyAsync(m => m.Id == id && m.AgentSessionId == sessionId
            && m.Origin == QueuedMessageOrigin.System && m.RulesRefreshKey != null, ct);

    public async Task<long> ReadTranscriptFloorAsync(Guid sessionId, CancellationToken ct) =>
        await db.TranscriptEntries.Where(e => e.AgentSessionId == sessionId)
            .MaxAsync(e => (long?)e.Sequence, ct) ?? 0;

    public Task<bool> HasUncertainDeliveryAsync(Guid sessionId, string launchKey, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().AnyAsync(m =>
                m.AgentSessionId == sessionId && m.RulesRefreshKey == launchKey
                && (m.Status == QueuedMessageStatus.Sent || m.Status == QueuedMessageStatus.Pending) && m.DeliveryAttempts > 0
                && m.DeliveryVerdict == null && m.RulesAcknowledgedAt == null, ct);

    public Task LockLaunchBriefAsync(string lockKey, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);

    public Task<AgentTask?> FindActiveTaskAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.SingleOrDefaultAsync(t => t.AgentSessionId == sessionId
            && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working), ct);

    public Task<List<SessionQueuedMessage>> ReadBriefCandidatesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == sessionId
            && m.Origin == QueuedMessageOrigin.Delegation && (m.ExecutionTaskId == taskId || m.SourceTaskId == taskId))
            .ToListAsync(ct);

    public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.SingleOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<List<SessionQueuedMessage>> ReadRefreshRowsAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages.Where(m => m.AgentSessionId == sessionId && m.RulesRefreshKey != null)
            .OrderBy(m => m.Sequence).ToListAsync(ct);

    public Task<List<GrokRulesTurnRow>> ReadTranscriptAsync(Guid sessionId, long floor, CancellationToken ct) =>
        db.TranscriptEntries.Where(e => e.AgentSessionId == sessionId && e.Sequence > floor
                && (e.Kind == TranscriptKinds.UserPrompt || e.Kind == TranscriptKinds.AssistantText
                    || e.Kind == TranscriptKinds.TurnEnd || e.Kind == TranscriptKinds.CompactBoundary
                    || e.IsApiError == true))
            .OrderBy(e => e.Sequence)
            .Select(e => new GrokRulesTurnRow(e.Id, e.Sequence, e.Kind, e.Text, e.StopReason, e.IsApiError, e.CreatedAt))
            .ToListAsync(ct);

    public async Task<bool> IsSettledAsync(Guid sessionId, string launchKey, long floor, CancellationToken ct)
    {
        var reads = db.SessionQueuedMessages.Where(m => m.AgentSessionId == sessionId && m.RulesRefreshKey != null);
        // A compaction's key is "compact:" and its row id without dashes.
        return await db.AgentSessions.Where(s => s.Id == sessionId)
            .Select(s => reads.Any(m => m.RulesRefreshKey == launchKey)
                && !reads.Any(m => m.RulesAcknowledgedAt == null)
                && !db.TranscriptEntries.Any(e => e.AgentSessionId == sessionId
                    && e.Kind == TranscriptKinds.CompactBoundary && e.Sequence > floor
                    && !reads.Any(m => m.RulesRefreshKey == "compact:" + e.Id.ToString().Replace("-", ""))))
            .FirstOrDefaultAsync(ct);
    }

    public Task<bool> LacksLaunchBriefAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AnyAsync(t => t.AgentSessionId == sessionId
            && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working)
            && !db.SessionQueuedMessages.Any(m => m.AgentSessionId == sessionId
                && m.SourceTaskId == t.Id && m.Origin == QueuedMessageOrigin.Delegation), ct);

    public async Task<long> ReadQueueSequenceAsync(Guid sessionId, CancellationToken ct) =>
        await db.SessionQueuedMessages.Where(m => m.AgentSessionId == sessionId).MaxAsync(m => (long?)m.Sequence, ct) ?? 0;

    public Task<Guid?> FindAgentIdAsync(string sessionText, CancellationToken ct) =>
        db.Agents.Where(a => a.PersistentSessionId == sessionText)
                .Select(a => (Guid?)a.Id).FirstOrDefaultAsync(ct);

    public async Task<GrokRulesWait> ReadWaitAsync(Guid sessionId, CancellationToken ct)
    {
        var task = await db.AgentTasks.Where(t => t.AgentSessionId == sessionId
                && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working))
            .OrderByDescending(t => t.DispatchedAt).Select(t => (Guid?)t.Id).FirstOrDefaultAsync(ct);
        var working = (await TranscriptWorkingStateQuery.ReadAsync(db, [sessionId], ct, "grokrulesstore.readwait"))[sessionId];
        var replies = new AgentTaskReplyStore(db);
        var question = await replies.FindLiveQuestionAsync(sessionId, ct) is not null;
        var standing = task is null && working && !question ? await replies.FindStandingGrokAsync(sessionId, ct) : null;
        return new(task, working, question, standing?.Id);
    }

    public Task<bool> HasIncidentAsync(Guid id, CancellationToken ct) =>
        db.AgentIncidents.AnyAsync(i => i.Id == id, ct);

    public void AddIncident(AgentIncident incident) =>
        db.AgentIncidents.Add(incident);

    public void AddRefreshRow(SessionQueuedMessage row) =>
        db.SessionQueuedMessages.Add(row);
}
