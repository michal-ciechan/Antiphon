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

    public async Task<List<SilentPrompt>> ListSilentPromptsAsync(
        DateTime cutoff, bool notified, Guid? sessionId, CancellationToken ct)
    {
        var sessions = db.AgentSessions.AsNoTracking()
            .Where(s => s.Status == SessionStatus.Running && s.AgentKind == AgentKind.ClaudeCode);
        if (sessionId.HasValue) sessions = sessions.Where(s => s.Id == sessionId);

        // Seek the last substantive row per running seat. Any answer, end, restart or
        // compaction supersedes the prompt. Queue traffic and titles do not answer it.
        var rows = db.TranscriptEntries.AsNoTracking();
        var substantive = rows.Where(t => t.Kind != TranscriptKinds.QueueEnqueue && t.Kind != TranscriptKinds.QueueDequeue
            && t.Kind != TranscriptKinds.QueueRemove && t.Kind != TranscriptKinds.QueuedUserPrompt
            && t.Kind != TranscriptKinds.TurnTitle);
        var candidates = await (
            from s in sessions
            join p in rows on substantive.Where(t => t.AgentSessionId == s.Id)
                .OrderByDescending(t => t.Sequence).Select(t => t.Id).FirstOrDefault() equals p.Id
            join i in db.AgentIncidents on p.Id equals i.Id into notices
            from notice in notices.DefaultIfEmpty()
            let at = p.Timestamp ?? p.CreatedAt
            where p.Kind == TranscriptKinds.UserPrompt && at <= cutoff && at >= s.StartedAt
                && (s.LaunchResumedAt == null || at >= s.LaunchResumedAt)
                && (notified ? notice != null && notice.Kind == AgentIncidentKind.LivenessProbeFailed : notice == null)
                && p.Text != null && !p.Text.StartsWith(TranscriptKinds.InterruptedPromptPrefix)
                && !p.Text.StartsWith(TranscriptKinds.LocalCommandPrefix)
                && !p.Text.StartsWith(TranscriptKinds.LocalCommandStdoutPrefix)
                // Desktop Claude can put a preamble before the synthetic continuation.
                && !p.Text.Contains(TranscriptKinds.CompactionContinuationPromptPrefix)
                && !substantive.Where(t => t.AgentSessionId == s.Id && t.Sequence < p.Sequence)
                    .OrderByDescending(t => t.Sequence)
                    .Select(t => t.Kind == TranscriptKinds.CompactBoundary && t.Text != null
                        && t.Text.Contains(TranscriptKinds.AutoCompactMarker)).FirstOrDefault()
            let end = rows.Where(t => t.AgentSessionId == s.Id && (t.Kind == TranscriptKinds.TurnEnd
                    || t.Kind == TranscriptKinds.SessionRestartBoundary))
                .OrderByDescending(t => t.Sequence).Select(t => t.Sequence).FirstOrDefault()
            where !rows.Any(call => call.AgentSessionId == s.Id && call.Kind == TranscriptKinds.ToolCall
                && call.Sequence > end && (call.Timestamp ?? call.CreatedAt) >= s.StartedAt
                && (string.IsNullOrEmpty(call.ToolUseId)
                    || !rows.Any(result => result.AgentSessionId == s.Id && result.Kind == TranscriptKinds.ToolResult
                        && result.Sequence > call.Sequence && result.ToolUseId == call.ToolUseId)))
            select new { p.Id, SessionId = s.Id, s.StartedAt, s.LaunchResumedAt, p.Sequence, At = at,
                AgentId = notice == null ? null : notice.AgentId }).ToListAsync(ct);

        // The existing boot watchdog owns the first reply on a launch.
        var answered = await new BootReplyStore(db).FindAnsweredAsync(candidates.Select(p =>
            (p.SessionId, p.LaunchResumedAt > p.StartedAt ? p.LaunchResumedAt.Value : p.StartedAt)).ToArray(), ct);
        return candidates.Where(p => answered.Contains(p.SessionId))
            .Select(p => new SilentPrompt(p.Id, p.SessionId, p.StartedAt, p.Sequence, p.At, p.AgentId)).ToList();
    }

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
