using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class QueuedInputWatchdogStore(AppDbContext db) : IQueuedInputWatchdogStore
{
    private static readonly SessionStatus[] LiveSessionStatuses =
        [SessionStatus.Starting, SessionStatus.Running, SessionStatus.Stopping];

    public Task<List<Guid>> ListLiveSessionIdsAsync(CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => LiveSessionStatuses.Contains(s.Status))
            .Select(s => s.Id)
            .ToListAsync(ct);

    public Task<List<QueuedInputEnqueueHead>> ListLatestEnqueuesAsync(List<Guid> sessionIds, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => sessionIds.Contains(t.AgentSessionId) && t.Kind == TranscriptKinds.QueueEnqueue)
            .GroupBy(t => t.AgentSessionId)
            .Select(g => new QueuedInputEnqueueHead(g.Key, g.Max(t => t.Sequence)))
            .ToListAsync(ct);

    public Task<bool> IsEpisodeClosedAsync(Guid sessionId, long enqueueSequence, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking().AnyAsync(
            t => t.AgentSessionId == sessionId
                && t.Sequence > enqueueSequence
                && (t.Kind == TranscriptKinds.UserPrompt
                    || t.Kind == TranscriptKinds.QueuedUserPrompt
                    || t.Kind == TranscriptKinds.QueueDequeue
                    || t.Kind == TranscriptKinds.QueueRemove),
            ct);

    public Task<QueuedInputEnqueue?> ReadEnqueueAsync(Guid sessionId, long enqueueSequence, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && t.Sequence == enqueueSequence
                && t.Kind == TranscriptKinds.QueueEnqueue)
            .Select(t => new QueuedInputEnqueue(t.Timestamp, t.CreatedAt, t.Text))
            .FirstOrDefaultAsync(ct);

    public async Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct) =>
        (await TranscriptWorkingStateQuery.ReadAsync(db, [sessionId], ct, caller))[sessionId];

    public Task<AlertSeverity?> ReadLatestEpisodeSeverityAsync(Guid sessionId, string episodeKey, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking()
            .Where(i => i.SessionId == sessionId
                && i.Kind == AgentIncidentKind.QueuedInputNeverConverted
                && i.FailureReason == episodeKey)
            .OrderByDescending(i => i.CreatedAt)
            .Select(i => (AlertSeverity?)i.Severity)
            .FirstOrDefaultAsync(ct);

    /// <summary>Same shape as <c>ApiErrorRecoveryService.IsChannelBoundAsync</c>.</summary>
    public async Task<bool> IsChannelBoundAsync(Guid sessionId, CancellationToken ct)
    {
        var sessionIdText = sessionId.ToString("D");
        var agentId = await db.Agents
            .Where(a => a.PersistentSessionId == sessionIdText)
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(ct);
        if (agentId is not Guid id)
            return false;
        return await db.ChatChannels.AsNoTracking().AnyAsync(c => c.AgentId == id, ct);
    }

    public void AddIncident(AgentIncident incident) => db.AgentIncidents.Add(incident);
}
