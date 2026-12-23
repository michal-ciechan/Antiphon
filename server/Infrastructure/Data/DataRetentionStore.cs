using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class DataRetentionStore(AppDbContext db, IUnitOfWork work) : IDataRetentionStore
{
    public Task<List<RetentionInboundCandidate>> ReadInboundPageAsync(long cursor, int pageSize, CancellationToken ct)
    {
        return db.ChannelInbounds.AsNoTracking()
            .Where(i => i.EnvelopeJson != null && i.AcceptanceSequence > cursor)
            .OrderBy(i => i.AcceptanceSequence)
            .Select(i => new RetentionInboundCandidate(i.Id, i.QueueMessageId, i.AcceptanceSequence))
            .Take(pageSize).ToListAsync(ct);
    }

    public Task<SessionQueuedMessage?> FindQueueOwnerAsync(Guid ownerId, CancellationToken ct)
    {
        return db.SessionQueuedMessages.AsNoTracking()
            .SingleOrDefaultAsync(q => q.Id == ownerId, ct);
    }

    public Task<List<TranscriptEntry>> ReadPromptPageAsync(Guid sessionId, long sequence, int pageSize, CancellationToken ct)
    {
        return db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && t.Kind == TranscriptKinds.UserPrompt
                && t.Sequence > sequence)
            .OrderBy(t => t.Sequence).Take(pageSize).ToListAsync(ct);
    }

    public Task<int> ClearInboundEnvelopeAsync(Guid id, Guid ownerId, CancellationToken ct)
    {
        return db.ChannelInbounds
            .Where(i => i.Id == id && i.EnvelopeJson != null
                && i.QueueMessageId == ownerId
                && db.SessionQueuedMessages.Any(q => q.Id == ownerId
                    && q.Origin == QueuedMessageOrigin.Channel
                    && q.Status == QueuedMessageStatus.Sent))
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.EnvelopeJson, (string?)null), ct);
    }

    private IQueryable<AgentSession> EligibleSessions(DateTime cutoff, HashSet<Guid> protectedIds)
    {
        var unresolvedRecovery = CheckCompactionRecoveryStates.Unresolved;
        var outboundSessions = ChannelOutboundEvidence.ProtectedSessions(db);
        var supervision = UnresolvedSupervision(db);

        // Terminal + stale LastSeenAt + not a PersistentSessionId + no surviving task
        // names this row via AgentSessionId OR ParentSessionId.
        var query = db.AgentSessions.Where(s =>
            (s.Status == SessionStatus.Stopped || s.Status == SessionStatus.Failed)
            && s.LastSeenAt < cutoff
            && !outboundSessions.Contains(s.Id)
            && !supervision.Any(n => n.SessionId == s.Id || n.RecipientSessionId == s.Id)
            && !db.SessionRuntimeActions.Any(a => a.AgentSessionId == s.Id)
            && !db.CheckCompactionRecoveries.Any(r => unresolvedRecovery.Contains(r.State)
                && (r.SessionId == s.Id || r.ResumeSessionId == s.Id))
            && !db.LegacyCheckNotePublications.Any(p =>
                p.InterpreterSessionId == s.Id
                && (p.State == LegacyCheckNoteState.Captured
                    || (p.State == LegacyCheckNoteState.Produced
                        && !db.AgentTaskLandNotifications.Any(n =>
                            n.Id == p.NotificationId && n.ConfirmedAt != null))))
            && !db.AgentTaskLandNotifications.Any(n => n.ParentSessionId == s.Id && n.ConfirmedAt == null
                && n.State != LandNotificationState.NotRequired)
            && !db.AgentTaskDispatchWarningIntents.Any(i => i.ParentSessionId == s.Id
                && i.MaterializedAt == null && i.InitialState != LandNotificationState.NotRequired)
            && !db.AgentTasks.Any(t => t.AgentSessionId == s.Id || t.ParentSessionId == s.Id)
            && !db.SessionQueuedMessages.Any(m => m.AgentSessionId == s.Id && m.DeferredFromRunAttemptId != null)
            && !db.ChannelInbounds.Any(i => i.EnvelopeJson != null && i.QueueMessageId != null
                && db.SessionQueuedMessages.Any(m => m.Id == i.QueueMessageId && m.AgentSessionId == s.Id))
            && !db.RemoteControlModalEpisodes.Any(e => e.SessionId == s.Id && e.ResolvedAt == null));

        if (protectedIds.Count > 0)
        {
            var protectedList = protectedIds.ToList();
            query = query.Where(s => !protectedList.Contains(s.Id));
        }
        return query;
    }

    public Task<List<Guid>> ReadSessionCandidatesAsync(DateTime cutoff, HashSet<Guid> protectedIds, CancellationToken ct)
    {
        return EligibleSessions(cutoff, protectedIds).Select(s => s.Id).ToListAsync(ct);
    }

    public Task<int> DeleteEligibleSessionAsync(Guid sessionId, DateTime cutoff, HashSet<Guid> protectedIds, CancellationToken ct)
    {
        return EligibleSessions(cutoff, protectedIds).Where(s => s.Id == sessionId).ExecuteDeleteAsync(ct);
    }

    public async Task<List<Guid>> ReadTranscriptCandidatesAsync(DateTime cutoff, HashSet<Guid> protectedIds, CancellationToken ct)
    {
        var unresolvedRecovery = CheckCompactionRecoveryStates.Unresolved;
        var outboundSessions = ChannelOutboundEvidence.ProtectedSessions(db);
        var supervision = UnresolvedSupervision(db);

        var candidates = await db.AgentSessions
            .Where(s => (s.Status == SessionStatus.Stopped || s.Status == SessionStatus.Failed)
                && s.LastSeenAt < cutoff
                && !outboundSessions.Contains(s.Id)
                && !supervision.Any(n => n.SessionId == s.Id || n.RecipientSessionId == s.Id)
                && !db.SessionRuntimeActions.Any(a => a.AgentSessionId == s.Id)
                && !db.CheckCompactionRecoveries.Any(r => unresolvedRecovery.Contains(r.State)
                    && (r.SessionId == s.Id || r.ResumeSessionId == s.Id))
                && !db.LegacyCheckNotePublications.Any(p =>
                    p.InterpreterSessionId == s.Id
                    && (p.State == LegacyCheckNoteState.Captured
                        || (p.State == LegacyCheckNoteState.Produced
                            && !db.AgentTaskLandNotifications.Any(n =>
                                n.Id == p.NotificationId && n.ConfirmedAt != null))))
                && !db.AgentTaskLandNotifications.Any(n => n.ParentSessionId == s.Id && n.ConfirmedAt == null
                    && n.State != LandNotificationState.NotRequired)
                && !db.AgentTaskDispatchWarningIntents.Any(i => i.ParentSessionId == s.Id
                    && i.MaterializedAt == null && i.InitialState != LandNotificationState.NotRequired)
                && !db.ChannelInbounds.Any(i => i.EnvelopeJson != null && i.QueueMessageId != null
                    && db.SessionQueuedMessages.Any(m => m.Id == i.QueueMessageId && m.AgentSessionId == s.Id)))
            .Select(s => s.Id)
            .ToListAsync(ct);
        candidates = candidates.Where(id => !protectedIds.Contains(id)).ToList();
        if (candidates.Count == 0)
            return [];

        var newestBySession = await db.TranscriptEntries
            .Where(t => candidates.Contains(t.AgentSessionId))
            .GroupBy(t => t.AgentSessionId)
            .Select(g => new { SessionId = g.Key, Newest = g.Max(t => t.CreatedAt) })
            .ToListAsync(ct);

        return newestBySession
            .Where(x => x.Newest < cutoff)
            .Select(x => x.SessionId)
            .ToList();
    }

    public async Task<int> DeleteEligibleTranscriptAsync(Guid sessionId, DateTime cutoff, CancellationToken ct)
    {
        // Recheck under the ingest gate: a catch-up may have committed after discovery.
        if (await db.SessionRuntimeActions.AnyAsync(a => a.AgentSessionId == sessionId, ct))
            return 0;
        if (await ChannelOutboundEvidence.ProtectedSessions(db).ContainsAsync(sessionId, ct))
            return 0;
        if (await db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == sessionId && t.CreatedAt >= cutoff, ct))
            return 0;
        if (await db.ChannelInbounds.AnyAsync(i => i.EnvelopeJson != null && i.QueueMessageId != null
            && db.SessionQueuedMessages.Any(m => m.Id == i.QueueMessageId && m.AgentSessionId == sessionId), ct))
            return 0;
        return await db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId).ExecuteDeleteAsync(ct);
    }

    private IQueryable<SessionQueuedMessage> EligibleQueueRows(DateTime cutoff, List<Guid> alternatePointerIds)
    {
        var unresolvedRecovery = CheckCompactionRecoveryStates.Unresolved;
        var outboundSources = ChannelOutboundEvidence.ProtectedSources(db);
        var supervision = UnresolvedSupervision(db);
        var resumeNotes = StandingResumeNote.CurrentUnresolved(db);
        return db.SessionQueuedMessages
            .Where(m => (m.Status == QueuedMessageStatus.Sent || m.Status == QueuedMessageStatus.Canceled)
                && m.CreatedAt < cutoff
                && !(m.Status == QueuedMessageStatus.Sent && m.DeliveryAttempts > 0 && m.DeliveryVerdict == null
                    && (alternatePointerIds.Contains(m.AgentSessionId)
                        || db.Agents.Any(a => !a.IsPoolDelegate && a.PersistentSessionId == m.AgentSessionId.ToString())))
                && !supervision.Any(n => n.Id == m.SourceTaskSupervisionNoticeId || n.QueueMessageId == m.Id)
                && !resumeNotes.Any(n => n.Id == m.Id)
                && !db.SessionRuntimeActions.Any(a => a.AgentSessionId == m.AgentSessionId)
                && m.MaintenanceResult != RemoteControlArmResult.ArmUnconfirmed
                && !m.MaintenanceSlotActive
                && m.DeferredFromRunAttemptId == null
                && (m.SourceLandNotificationId == null || db.AgentTaskLandNotifications.Any(n =>
                    n.Id == m.SourceLandNotificationId && n.ConfirmedAt != null))
                && (m.Origin != QueuedMessageOrigin.Channel || m.ChannelReplySettledAt != null)
                && (m.ReviewThreadId == null || m.ReviewReplyConsumedAt != null)
                && !outboundSources.Any(s => s.Id == m.Id)
                && !db.ChannelInbounds.Any(i => i.EnvelopeJson != null && i.QueueMessageId == m.Id)
                && !db.CheckCompactionRecoveries.Any(r => unresolvedRecovery.Contains(r.State)
                    && (r.SessionId == m.AgentSessionId || r.ResumeSessionId == m.AgentSessionId
                        || (r.OwningCheckTaskId != null && r.OwningCheckTaskId == m.SourceTaskId))));
    }

    public async Task<(List<Guid> SessionIds, List<Guid> AlternatePointerIds)> ReadQueueSessionCandidatesAsync(
        DateTime cutoff, CancellationToken ct)
    {
        await CompletionNoteStamp.RecoverReceiptsAsync(db, db.SessionQueuedMessages.Where(m => m.CreatedAt < cutoff), ct);
        await CompletionNoteStamp.RepairFromAsync(
            db,
            db.SessionQueuedMessages.Where(m =>
                (m.Status == QueuedMessageStatus.Sent || m.Status == QueuedMessageStatus.Canceled)
                && m.CreatedAt < cutoff),
            ct);

        // Fresh accepts any Guid.TryParse spelling. Parse older spellings once per sweep.
        // Current writers use D format, so keep the live match in the DELETE for concurrent switches.
        var pointers = await db.Agents.Where(a => !a.IsPoolDelegate && a.PersistentSessionId != null)
            .Select(a => a.PersistentSessionId).ToListAsync(ct);
        var alternatePointerIds = new List<Guid>();
        foreach (var pointer in pointers)
        {
            if (Guid.TryParse(pointer, out var id) && pointer != id.ToString("D"))
                alternatePointerIds.Add(id);
        }

        var sessionIds = await EligibleQueueRows(cutoff, alternatePointerIds)
            .Select(m => m.AgentSessionId).Distinct().ToListAsync(ct);
        return (sessionIds, alternatePointerIds);
    }

    public Task<int> DeleteEligibleQueueRowsAsync(Guid sessionId, DateTime cutoff, List<Guid> alternatePointerIds,
        CancellationToken ct)
    {
        return EligibleQueueRows(cutoff, alternatePointerIds).Where(m => m.AgentSessionId == sessionId).ExecuteDeleteAsync(ct);
    }

    public Task<int> DeleteResolvedModalEpisodesAsync(DateTime cutoff, CancellationToken ct)
    {
        return db.RemoteControlModalEpisodes
            .Where(e => e.ResolvedAt != null && e.ResolvedAt < cutoff)
            .ExecuteDeleteAsync(ct);
    }

    public IDisposable UseCommandTimeout(TimeSpan timeout)
    {
        var previous = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(timeout);
        return new TimeoutScope(db, previous);
    }

    public Task<List<Guid>> ReadTaskRootsAsync(DateTime cutoff, Guid? cursor, int batchSize, CancellationToken ct)
    {
        var candidates = db.AgentTasks.Where(t => (t.CompletedAt ?? t.CreatedAt) < cutoff);
        if (cursor is Guid after)
            candidates = candidates.Where(t => t.RootTaskId.CompareTo(after) > 0);
        return candidates.Select(t => t.RootTaskId).Distinct()
            .OrderBy(r => r).Take(batchSize).ToListAsync(ct);
    }

    public async Task<(int Trees, int Rows)> DeleteTaskTreesAsync(List<Guid> batch, DateTime cutoff, HashSet<Guid> outboundTaskIds, CancellationToken ct)
    {
        var unresolvedRecovery = CheckCompactionRecoveryStates.Unresolved;
        var supervision = UnresolvedSupervision(db);

        // A root is ineligible if ANY row in its tree is still live (Queued/Dispatched/Working/Blocked).
        var liveRootIds = db.AgentTasks
            .Where(t => t.Status != AgentTaskStatus.Succeeded
                && t.Status != AgentTaskStatus.Failed
                && t.Status != AgentTaskStatus.Canceled)
            .Select(t => t.RootTaskId);

        var eligibleRootIds = await db.AgentTasks
            .Where(t => batch.Contains(t.RootTaskId)
                && !liveRootIds.Contains(t.RootTaskId)
                && !supervision.Any(n => db.AgentTasks.Any(member => member.RootTaskId == t.RootTaskId && member.Id == n.TaskId))
                && !db.AgentTasks.Any(member => member.RootTaskId == t.RootTaskId
                    && outboundTaskIds.Contains(member.Id))
                && !db.AgentTasks.Any(member => member.RootTaskId == t.RootTaskId && member.SourceLandingOperationId != null)
                && !db.AgentTaskLandings.Any(op => db.AgentTasks.Any(member => member.RootTaskId == t.RootTaskId && member.Id == op.TaskId))
                && !db.AgentTaskLandRequests.Any(r => db.AgentTasks.Any(member => member.RootTaskId == t.RootTaskId && member.Id == r.TaskId))
                && !db.AgentTaskDispatchWarningIntents.Any(i => db.AgentTasks.Any(member => member.RootTaskId == t.RootTaskId && member.Id == i.TaskId))
                && !db.AgentTaskLandNotifications.Any(n => db.AgentTasks.Any(member => member.RootTaskId == t.RootTaskId && member.Id == n.TaskId))
                && !db.TaskWorktreeRetirements.Any(r => db.AgentTasks.Any(member => member.RootTaskId == t.RootTaskId && member.Id == r.TaskId)
                    && r.Active && r.State != WorktreeRetirementState.Complete && r.State != WorktreeRetirementState.Revoked)
                && !db.CheckCompactionRecoveries.Any(r => unresolvedRecovery.Contains(r.State)
                    && db.AgentTasks.Any(member => member.RootTaskId == t.RootTaskId
                        && (member.Id == r.OwningCheckTaskId
                            || member.Id == r.UsefulCheckTaskId
                            || member.AgentSessionId == r.SessionId
                            || (r.ResumeSessionId != null && member.AgentSessionId == r.ResumeSessionId))))
                && !db.LegacyCheckNotePublications.Any(p =>
                    p.InterpretationTaskId != null
                    && (p.State == LegacyCheckNoteState.Captured
                        || (p.State == LegacyCheckNoteState.Produced
                            && !db.AgentTaskLandNotifications.Any(n =>
                                n.Id == p.NotificationId && n.ConfirmedAt != null)))
                    && db.AgentTasks.Any(member =>
                        member.RootTaskId == t.RootTaskId && member.Id == p.InterpretationTaskId)))
            .GroupBy(t => t.RootTaskId)
            .Where(g => g.Max(t => t.CompletedAt ?? t.CreatedAt) < cutoff)
            .Select(g => g.Key)
            .ToListAsync(ct);

        if (eligibleRootIds.Count == 0)
            return (0, 0);

        // Children-first so Restrict on ParentTaskId never fires. One transaction so a
        // mid-loop failure cannot leave a half-deleted tree.
        var depths = await db.AgentTasks
            .Where(t => eligibleRootIds.Contains(t.RootTaskId))
            .Select(t => t.Depth)
            .Distinct()
            .OrderByDescending(d => d)
            .ToListAsync(ct);

        await using var tx = await work.BeginAsync(ct, joinExisting: false);
        var eligibleTaskIds = await db.AgentTasks
            .Where(t => eligibleRootIds.Contains(t.RootTaskId))
            .Select(t => t.Id)
            .ToListAsync(ct);
        await db.AgentTaskAdmissionAlerts.Where(r => eligibleTaskIds.Contains(r.TaskId)).ExecuteDeleteAsync(ct);
        await db.AgentTaskAdmissionRetries.Where(r => eligibleTaskIds.Contains(r.TaskId)).ExecuteDeleteAsync(ct);
        var retirementIds = await db.TaskWorktreeRetirements
            .Where(r => eligibleTaskIds.Contains(r.TaskId))
            .Select(r => r.Id)
            .ToListAsync(ct);
        if (retirementIds.Count > 0)
        {
            await db.TaskWorktreeRetirementAttempts
                .Where(a => retirementIds.Contains(a.RetirementId))
                .ExecuteDeleteAsync(ct);
            await db.TaskWorktreeRetirements
                .Where(r => retirementIds.Contains(r.Id))
                .ExecuteDeleteAsync(ct);
        }

        var removed = 0;
        foreach (var depth in depths)
        {
            removed += await db.AgentTasks
                .Where(t => eligibleRootIds.Contains(t.RootTaskId) && t.Depth == depth)
                .ExecuteDeleteAsync(ct);
        }

        await tx.CommitAsync(ct);
        return (eligibleRootIds.Count, removed);
    }

    public Task<int> RetainConfirmedPublicationIdentitiesAsync(CancellationToken ct)
    {
        return db.LegacyCheckNotePublications
            .Where(p => p.State == LegacyCheckNoteState.Produced
                && db.AgentTaskLandNotifications.Any(n => n.Id == p.NotificationId && n.ConfirmedAt != null))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(p => p.FactsSnapshotJson, "{}")
                .SetProperty(p => p.RenderContextJson, "{}"), ct);
    }

    public Task<int> DeleteTerminalCompactionRecoveriesAsync(DateTime cutoff, CheckCompactionRecoveryState[] unresolved, CancellationToken ct)
    {
        return db.CheckCompactionRecoveries
            .Where(r => !unresolved.Contains(r.State) && r.DetectedAt < cutoff)
            .ExecuteDeleteAsync(ct);
    }

    public Task<int> DeleteUsageSamplesAsync(DateTime cutoff, int size, CancellationToken ct)
    {
        return db.SubscriptionUsageSamples
            .Where(s => s.ObservedAt < cutoff)
            .OrderBy(s => s.Id).Take(size)
            .ExecuteDeleteAsync(ct);
    }

    public Task<int> DeleteQuotaObservationsAsync(DateTime cutoff, int size, CancellationToken ct)
    {
        return db.SubscriptionQuotaObservations
            .Where(o => o.SlotAt < cutoff)
            .OrderBy(o => o.SlotAt).ThenBy(o => o.BindingId).ThenBy(o => o.Generation)
            .Take(size)
            .ExecuteDeleteAsync(ct);
    }

    public Task<int> DeleteResidueCandidatesAsync(DateTime cutoff, int size, CancellationToken ct)
    {
        return db.WorktreeResidueRunCandidates
            .Where(c => (c.Outcome == nameof(WorktreeResidueCandidateOutcome.Held) || c.Outcome == nameof(WorktreeResidueCandidateOutcome.Preview)) && c.EvaluatedAt < cutoff)
            .OrderBy(c => c.Id).Take(size)
            .ExecuteDeleteAsync(ct);
    }

    public Task<List<string>> ReadPersistentSessionIdsAsync(CancellationToken ct)
    {
        return db.Agents
            .Where(a => a.PersistentSessionId != null)
            .Select(a => a.PersistentSessionId!)
            .ToListAsync(ct);
    }

    public Task<List<Guid>> ReadOutboundSourceTaskIdsAsync(CancellationToken ct)
    {
        return ChannelOutboundEvidence.ProtectedSources(db)
            .Where(m => m.SourceTaskId != null).Select(m => m.SourceTaskId!.Value).ToListAsync(ct);
    }

    public IAsyncEnumerable<ChannelOutboundDelivery> StreamProtectedDeliveries()
    {
        return ChannelOutboundEvidence.ProtectedDeliveries(db).AsNoTracking().AsAsyncEnumerable();
    }

    internal static IQueryable<TaskSupervisionNotice> UnresolvedSupervision(AppDbContext store) => store.TaskSupervisionNotices
        .Where(n => n.State == TaskSupervisionNoticeState.Pending
            || n.Purpose == TaskSupervisionNoticePurpose.LateFailedParent && n.State == TaskSupervisionNoticeState.Superseded
            || n.Purpose == TaskSupervisionNoticePurpose.FailureDelegate && n.ReportForwardedAt == null
                && n.ReportWatchClosedAt == null
                && n.SessionStartedAt != null && n.State != TaskSupervisionNoticeState.Superseded
                && n.ReasonCode != "report_attribution_superseded");

    private sealed class TimeoutScope(AppDbContext db, int? previous) : IDisposable
    {
        public void Dispose() => db.Database.SetCommandTimeout(previous);
    }
}
