using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Npgsql;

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

    private IQueryable<SessionQueuedMessage> EligibleQueueRows(DateTime cutoff)
    {
        var unresolvedRecovery = CheckCompactionRecoveryStates.Unresolved;
        var outboundSources = ChannelOutboundEvidence.ProtectedSources(db);
        var supervision = UnresolvedSupervision(db);
        var resumeNotes = StandingResumeNote.CurrentUnresolved(db);
        return db.SessionQueuedMessages
            .Where(m => (m.Status == QueuedMessageStatus.Sent || m.Status == QueuedMessageStatus.Canceled)
                && m.CreatedAt < cutoff
                // A prune promises that its notes stay readable, and they are old already when it cancels them.
                && (m.CanceledAt == null || m.CanceledAt < cutoff)
                && !supervision.Any(n => n.Id == m.SourceTaskSupervisionNoticeId || n.QueueMessageId == m.Id)
                && !resumeNotes.Any(n => n.Id == m.Id)
                && !db.SessionRuntimeActions.Any(a => a.AgentSessionId == m.AgentSessionId)
                && m.MaintenanceResult != RemoteControlArmResult.ArmUnconfirmed
                && !m.MaintenanceSlotActive
                && m.DeferredFromRunAttemptId == null
                && (m.SourceLandNotificationId == null || db.AgentTaskLandNotifications.Any(n =>
                    n.Id == m.SourceLandNotificationId && (n.ConfirmedAt != null
                        // Attention still shows a note that the queue gave up, by this verdict.
                        || n.State == LandNotificationState.Canceled && m.DeliveryVerdict != DeliveryVerdict.SpillBodyMissing)))
                && (m.Origin != QueuedMessageOrigin.Channel || m.ChannelReplySettledAt != null)
                && (m.ReviewThreadId == null || m.ReviewReplyConsumedAt != null)
                && !outboundSources.Any(s => s.Id == m.Id)
                && !db.ChannelInbounds.Any(i => i.EnvelopeJson != null && i.QueueMessageId == m.Id)
                && !db.CheckCompactionRecoveries.Any(r => unresolvedRecovery.Contains(r.State)
                    && (r.SessionId == m.AgentSessionId || r.ResumeSessionId == m.AgentSessionId
                        || (r.OwningCheckTaskId != null && r.OwningCheckTaskId == m.SourceTaskId))));
    }

    public async Task<List<Guid>> ReadQueueSessionCandidatesAsync(DateTime cutoff, CancellationToken ct)
    {
        await CompletionNoteStamp.RecoverReceiptsAsync(db, db.SessionQueuedMessages.Where(m => m.CreatedAt < cutoff), ct);
        await CompletionNoteStamp.RepairFromAsync(
            db,
            db.SessionQueuedMessages.Where(m =>
                (m.Status == QueuedMessageStatus.Sent || m.Status == QueuedMessageStatus.Canceled)
                && m.CreatedAt < cutoff),
            ct);
        return await EligibleQueueRows(cutoff).Select(m => m.AgentSessionId).Distinct().ToListAsync(ct);
    }

    public Task<int> DeleteEligibleQueueRowsAsync(Guid sessionId, DateTime cutoff, CancellationToken ct)
    {
        return EligibleQueueRows(cutoff).Where(m => m.AgentSessionId == sessionId).ExecuteDeleteAsync(ct);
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

    public Task<List<Guid>> ReadTaskRootsAsync(DateTime cutoff, Guid? cursor, int batchSize, HashSet<Guid>? previewed, CancellationToken ct)
    {
        // DISTINCT ON streams the root index in cursor order. A hash distinct
        // followed by a sort would read the whole remaining backlog for each page.
        var counted = previewed?.ToArray() ?? [];
        return db.Database.SqlQuery<Guid>($"""
            SELECT DISTINCT ON ("RootTaskId") "RootTaskId" AS "Value"
            FROM "AgentTasks"
            WHERE COALESCE("CompletedAt", "CreatedAt") < {cutoff}
              AND ({cursor}::uuid IS NULL OR "RootTaskId" > {cursor})
              AND "RootTaskId" <> ALL({counted})
            ORDER BY "RootTaskId"
            LIMIT {batchSize}
            """).ToListAsync(ct);
    }

    public async Task<(int Trees, int Rows, bool More)> PreviewTaskTreesAsync(List<Guid> batch, DateTime cutoff,
        HashSet<Guid> outboundTaskIds, HashSet<Guid> previewed, CancellationToken ct)
    {
        var selection = await SelectTaskTreesAsync(batch.Except(previewed).ToList(), cutoff, outboundTaskIds, previewed, ct);
        previewed.UnionWith(selection.Roots.Keys);
        return (selection.Roots.Count, selection.Roots.Values.Sum(members => members.Length), selection.More);
    }

    private const int MaxTasksPerTransaction = 50;
    private sealed record TaskBatch(Dictionary<Guid, TaskMember[]> Roots, List<TaskNote> Notes, bool More = false);
    private sealed record TaskMember(Guid Root, Guid Id, int Depth);
    private sealed record TaskNote(Guid Root, Guid Id);

    private sealed record TaskReference(Guid OwnerId, Guid TargetId);
    private sealed record TaskIdentity(Guid Id, Guid RootTaskId, Guid? CardId, WorkspaceMode Workspace);
    private sealed record TaskTreeReference(Guid Owner, Guid Target);

    private async Task<TaskBatch> SelectTaskTreesAsync(List<Guid> batch, DateTime cutoff,
        HashSet<Guid> outboundTaskIds, HashSet<Guid>? previewed, CancellationToken ct)
    {
        var references = await ReadTaskTreeReferencesAsync(ct);
        if (previewed is not null)
            references.RemoveAll(edge => previewed.Contains(edge.Owner));

        // A target can go only with all of its still-present owners. Include owners
        // across page boundaries so a cursor boundary cannot strand a chain or cycle.
        var incoming = references.ToLookup(edge => edge.Target, edge => edge.Owner);
        var candidates = ReachableRoots(batch, incoming);
        var eligible = await EligibleTaskTreesAsync(candidates.ToList(), cutoff, outboundTaskIds, ct);

        // Only independently retained roots seed protection. Walking with a visited set
        // keeps an unrooted cycle collectible and propagates protection through rooted cycles.
        var outgoing = references.Where(edge => candidates.Contains(edge.Target))
            .ToLookup(edge => edge.Owner, edge => edge.Target);
        var kept = ReachableRoots(candidates.Except(eligible.Roots.Keys), outgoing);
        // Count members, not roots. Admit each target with all its remaining owners or
        // leave it intact. A tree or cycle larger than the cap cannot be split safely.
        var selected = new HashSet<Guid>();
        var remaining = MaxTasksPerTransaction;
        var more = false;
        foreach (var root in batch)
        {
            if (kept.Contains(root) || selected.Contains(root))
                continue;
            if (remaining == 0)
            {
                more = true;
                break;
            }
            // Even one member per root cannot fit past this point.
            var group = ReachableRoots([root], incoming, MaxTasksPerTransaction);
            group.ExceptWith(selected);
            var size = group.Sum(id => eligible.Roots[id].Length);
            if (size > remaining)
            {
                more = true;
                continue;
            }
            selected.UnionWith(group);
            remaining -= size;
        }
        return new(
            eligible.Roots.Where(tree => selected.Contains(tree.Key)).ToDictionary(),
            eligible.Notes.Where(note => selected.Contains(note.Root)).ToList(),
            more && selected.Count > 0);
    }

    private static HashSet<Guid> ReachableRoots(IEnumerable<Guid> starts, ILookup<Guid, Guid> edges, int limit = int.MaxValue)
    {
        var seen = starts.ToHashSet();
        var pending = new Queue<Guid>(seen);
        while (pending.TryDequeue(out var root))
        {
            foreach (var next in edges[root])
                if (seen.Add(next))
                {
                    if (seen.Count > limit) return seen;
                    pending.Enqueue(next);
                }
        }
        return seen;
    }

    private async Task<List<TaskTreeReference>> ReadTaskTreeReferencesAsync(CancellationToken ct)
    {
        // Project the references once. Resolving roots in a separate keyed read avoids
        // PostgreSQL replaying this scan inside a join, especially before auto-analyze.
        var references = await db.Database.SqlQuery<TaskReference>($"""
            SELECT owner."Id" AS "OwnerId", ref.id AS "TargetId"
            FROM "AgentTasks" owner
            CROSS JOIN LATERAL (VALUES
                (owner."FollowUpOfTaskId"),
                (owner."RepairSourceTaskId"),
                (owner."ReviewSubjectTaskId"),
                (owner."VerificationSubjectTaskId"),
                (owner."WorktreeBaseTaskId"),
                (owner."RequestedWorktreeBaseTaskId"),
                (CASE WHEN pg_input_is_valid(owner."WorktreeBasePreviewJson", 'jsonb')
                    THEN CASE WHEN pg_input_is_valid(owner."WorktreeBasePreviewJson"::jsonb -> 'decision' ->> 'SourceTaskId', 'uuid')
                        THEN (owner."WorktreeBasePreviewJson"::jsonb -> 'decision' ->> 'SourceTaskId')::uuid END END),
                (CASE WHEN pg_input_is_valid(owner."VerificationAdmissionJson", 'jsonb')
                    THEN CASE WHEN pg_input_is_valid(owner."VerificationAdmissionJson"::jsonb ->> 'subjectTaskId', 'uuid')
                        THEN (owner."VerificationAdmissionJson"::jsonb ->> 'subjectTaskId')::uuid END END)
            ) ref(id)
            WHERE ref.id IS NOT NULL
                AND (owner."FollowUpOfTaskId" IS NOT NULL OR owner."RepairSourceTaskId" IS NOT NULL
                    OR owner."ReviewSubjectTaskId" IS NOT NULL OR owner."VerificationSubjectTaskId" IS NOT NULL
                    OR owner."WorktreeBaseTaskId" IS NOT NULL OR owner."RequestedWorktreeBaseTaskId" IS NOT NULL
                    OR owner."WorktreeBasePreviewJson" IS NOT NULL OR owner."VerificationAdmissionJson" IS NOT NULL)
            UNION ALL
            SELECT "TaskId", "SelectedBaseTaskId" FROM "TaskRefWorkspaceBindings"
            WHERE "SelectedBaseTaskId" IS NOT NULL
            UNION ALL
            SELECT "TaskId", "RecoverySourceTaskId" FROM "AgentTaskLandRequests"
            WHERE "RecoverySourceTaskId" IS NOT NULL
            UNION ALL
            SELECT "TaskId", "HoldingTaskId" FROM "AgentTaskLandRequests"
            WHERE "IsPending" AND "HoldingTaskId" IS NOT NULL
            UNION ALL
            SELECT "TaskId", "RecoverySourceTaskId" FROM "AgentTaskLandings"
            WHERE "RecoverySourceTaskId" IS NOT NULL
            UNION ALL
            SELECT "PredecessorTaskId", "ChildTaskId" FROM "PipelineHandoffActions"
            WHERE "ChildTaskId" IS NOT NULL
            UNION ALL
            SELECT outcome."StageTaskId", outcome."SubjectTaskId"
            FROM "StageOutcomes" outcome
            WHERE outcome."StageTaskId" IS NOT NULL AND outcome."SubjectTaskId" IS NOT NULL
                AND NOT EXISTS (SELECT 1 FROM "StageOutcomes" successor WHERE successor."SupersedesId" = outcome."Id")
            UNION ALL
            SELECT correction."SubjectTaskId", correction."ReviewTaskId"
            FROM "ReviewEvidenceCorrections" correction
            WHERE correction."SuccessorOutcomeId" IS NOT NULL
                AND NOT EXISTS (SELECT 1 FROM "StageOutcomes" successor
                    WHERE successor."SupersedesId" = correction."SuccessorOutcomeId")
            UNION ALL
            SELECT note."TaskId",
                CASE WHEN pg_input_is_valid(subject.id, 'uuid') THEN subject.id::uuid END
            FROM "AgentTaskLandNotifications" note
            CROSS JOIN LATERAL (SELECT CASE WHEN pg_input_is_valid(note."CompletionSnapshotJson", 'jsonb')
                THEN note."CompletionSnapshotJson"::jsonb ->> 'subjectTaskId' END AS id) subject
            WHERE note."CompletionSnapshotJson" IS NOT NULL AND pg_input_is_valid(subject.id, 'uuid')
            """).ToListAsync(ct);
        var reports = await ReadStoredReviewReferencesAsync(ct);
        if (references.Count == 0 && reports.Count == 0)
            return [];

        var ids = references.Concat(reports.Select(report => report.Reference))
            .SelectMany(edge => new[] { edge.OwnerId, edge.TargetId }).Distinct().ToArray();
        // Keep a primary-key lookup per distinct endpoint. A large ANY array
        // makes PostgreSQL scan every task even for sparse references.
        var roots = await db.Database.SqlQuery<TaskIdentity>($"""
            SELECT task.* FROM unnest({ids}) AS endpoint(id)
            CROSS JOIN LATERAL (
                SELECT "Id", "RootTaskId", "CardId", "Workspace" FROM "AgentTasks"
                WHERE "Id" = endpoint.id LIMIT 1
            ) task
            """).ToDictionaryAsync(task => task.Id, ct);
        foreach (var report in reports)
        {
            if (roots.TryGetValue(report.Reference.TargetId, out var subject)
                && subject.CardId == report.CardId && subject.Workspace == WorkspaceMode.Worktree)
                references.Add(report.Reference);
        }

        var result = new List<TaskTreeReference>();
        foreach (var edge in references)
        {
            if (roots.TryGetValue(edge.OwnerId, out var owner) && roots.TryGetValue(edge.TargetId, out var target)
                && owner.RootTaskId != target.RootTaskId)
                result.Add(new(owner.RootTaskId, target.RootTaskId));
        }
        return result;
    }

    private async Task<List<(TaskReference Reference, Guid CardId)>> ReadStoredReviewReferencesAsync(CancellationToken ct)
    {
        // An unbound same-card Final can still recover the subject named in its
        // stored report. Declared and follow-up subjects are already projected.
        var reports = await db.AgentTasks.AsNoTracking()
            .Where(review => review.Role == AgentTaskRole.Review && review.Stage == OrchestrationStage.Review
                && review.Status == AgentTaskStatus.Succeeded && review.Workspace == WorkspaceMode.Worktree
                && review.VerificationProfileVersion == 1 && review.VerificationRound == VerificationRound.Final
                && review.CardId != null && review.ReviewSubjectTaskId == null && review.FollowUpOfTaskId == null
                && review.Result != null && review.Result.Contains(ReviewEvidence.Heading)
                && db.StageOutcomes.Any(outcome => outcome.StageTaskId == review.Id
                    && outcome.Stage == OrchestrationStage.Review && outcome.Source == StageOutcomeSource.Delegate
                    && outcome.Outcome == StageOutcomeKind.Clean
                    && outcome.ReviewedSourceSha == null && outcome.ReviewedSourceRef == null
                    && outcome.ReviewedRepositoryPath == null
                    && !db.StageOutcomes.Any(successor => successor.SupersedesId == outcome.Id)))
            .Select(review => new { review.Id, CardId = review.CardId!.Value, review.Result })
            .ToListAsync(ct);

        var result = new List<(TaskReference, Guid)>();
        foreach (var report in reports)
        {
            var evidence = ReviewEvidence.TryParseStoredBody(report.Result);
            if (evidence.Usable && evidence.ReviewedSourceClean == true && evidence.Scope == VerificationScope.Full
                && evidence.SubjectTaskId is Guid subject)
                result.Add((new(report.Id, subject), report.CardId));
        }
        return result;
    }

    private static readonly LandNotificationState[] FinishedNotes =
        [LandNotificationState.Confirmed, LandNotificationState.LegacyUnverified, LandNotificationState.NotRequired, LandNotificationState.Canceled];

    private async Task<TaskBatch> EligibleTaskTreesAsync(List<Guid> batch, DateTime cutoff,
        HashSet<Guid> outboundTaskIds, CancellationToken ct)
    {
        var unresolvedRecovery = CheckCompactionRecoveryStates.Unresolved;
        var supervision = UnresolvedSupervision(db);

        // Check each member once and admit the root only when none of them is held.
        // Keep the root-index restriction before grouping. Nested scans back through
        // AgentTasks for each obligation lose the page bound on a fresh backlog.
        var eligible = db.AgentTasks
            .Where(task => batch.Contains(task.RootTaskId))
            .GroupBy(task => task.RootTaskId)
            .Where(group => group.Count(member =>
                (member.CompletedAt ?? member.CreatedAt) >= cutoff
                || (member.Status != AgentTaskStatus.Succeeded
                    && member.Status != AgentTaskStatus.Failed && member.Status != AgentTaskStatus.Canceled)
                || outboundTaskIds.Contains(member.Id)
                || member.SourceLandingOperationId != null
                || supervision.Any(n => n.TaskId == member.Id)
                || db.AgentTaskLandings.Any(op => op.TaskId == member.Id)
                || db.AgentTaskLandRequests.Any(r => r.TaskId == member.Id)
                || db.AgentTaskDispatchWarningIntents.Any(i => i.TaskId == member.Id)
                || db.PipelineHandoffActions.Any(a => a.PredecessorTaskId == member.Id)
                || db.TaskWorktreeMirrorBindings.Any(b => b.TaskId == member.Id)
                || db.CardWorktreeCleanupTargets.Any(c => c.TaskId == member.Id)
                || db.VerificationExecutions.Any(e => e.TaskId == member.Id)
                || db.TaskWorktreeRetirements.Any(r => (r.TaskId == member.Id || r.CallerTaskId == member.Id)
                    && r.Active && r.State != WorktreeRetirementState.Complete && r.State != WorktreeRetirementState.Revoked)
                || db.CheckCompactionRecoveries.Any(r => unresolvedRecovery.Contains(r.State)
                    && (member.Id == r.OwningCheckTaskId
                        || member.Id == r.UsefulCheckTaskId
                        || member.AgentSessionId == r.SessionId
                        || (r.ResumeSessionId != null && member.AgentSessionId == r.ResumeSessionId)))
                || db.LegacyCheckNotePublications.Any(p =>
                    (member.Id == p.InterpretationTaskId || member.Id == p.CheckedTaskId)
                    && (p.State == LegacyCheckNoteState.Captured
                        || (p.State == LegacyCheckNoteState.Produced
                            && !db.AgentTaskLandNotifications.Any(n =>
                                n.Id == p.NotificationId && n.ConfirmedAt != null))))) == 0)
            .Select(group => group.Key);

        // Read each member's identity and depth once for both note lookup and deletion.
        var members = await db.AgentTasks.Where(t => eligible.Contains(t.RootTaskId))
            .Select(t => new TaskMember(t.RootTaskId, t.Id, t.Depth))
            .ToListAsync(ct);
        if (members.Count == 0) return new([], []);

        // Look up just this page by task id. A single outstanding note anywhere holds the whole tree.
        // Keep other history (including DispatchBase and legacy Check), even after confirmation.
        var rootByTask = members.ToDictionary(m => m.Id, m => m.Root);
        var taskIds = rootByTask.Keys.ToArray();
        var notes = await (from note in db.AgentTaskLandNotifications
                           where taskIds.Contains(note.TaskId)
                           select new
                           {
                               note.TaskId, note.Id, note.IsLegacy, note.Kind, note.State,
                               // Attention still shows a note that the queue gave up, by this verdict.
                               Lost = note.State == LandNotificationState.Canceled && db.SessionQueuedMessages.Any(m =>
                                   m.Id == note.QueueMessageId && m.DeliveryVerdict == DeliveryVerdict.SpillBodyMissing),
                           })
            .ToListAsync(ct);
        var roots = members.GroupBy(m => m.Root).ToDictionary(g => g.Key, g => g.ToArray());
        foreach (var note in notes)
        {
            if (note.IsLegacy || note.Lost || !FinishedNotes.Contains(note.State)
                || note.Kind is not (LandNotificationKind.TaskCompletion or LandNotificationKind.DeliveryFailure))
                roots.Remove(rootByTask[note.TaskId]);
        }

        return new(roots, notes.Where(n => roots.ContainsKey(rootByTask[n.TaskId]))
            .Select(n => new TaskNote(rootByTask[n.TaskId], n.Id)).ToList());
    }

    public async Task<(int Trees, int Rows, bool More)> DeleteTaskTreesAsync(List<Guid> batch, DateTime cutoff,
        HashSet<Guid> outboundTaskIds, CancellationToken ct)
    {
        // A co-deleted owner that reopens after the reference snapshot causes a
        // serialization failure at its DELETE. The existing batch retry chooses again.
        await using var tx = await work.BeginAsync(ct, IsolationLevel.RepeatableRead, joinExisting: false);
        var selection = await SelectTaskTreesAsync(batch, cutoff, outboundTaskIds, previewed: null, ct);
        if (selection.Roots.Count == 0)
            return (0, 0, false);

        // Children-first so Restrict on ParentTaskId never fires. One transaction so a
        // mid-loop failure cannot leave a half-deleted tree.
        var members = selection.Roots.Values.SelectMany(tree => tree).ToList();
        var eligibleTaskIds = members.Select(t => t.Id).ToList();
        var depths = members.Select(t => t.Depth).Distinct().OrderDescending().ToList();
        var retirementIds = await db.TaskWorktreeRetirements
            .Where(r => eligibleTaskIds.Contains(r.TaskId))
            .Select(r => r.Id)
            .ToListAsync(ct);

        await db.AgentTaskAdmissionAlerts.Where(r => eligibleTaskIds.Contains(r.TaskId)).ExecuteDeleteAsync(ct);
        await db.AgentTaskAdmissionRetries.Where(r => eligibleTaskIds.Contains(r.TaskId)).ExecuteDeleteAsync(ct);
        if (retirementIds.Count > 0)
        {
            await db.TaskWorktreeRetirementAttempts
                .Where(a => retirementIds.Contains(a.RetirementId))
                .ExecuteDeleteAsync(ct);
            await db.TaskWorktreeRetirements
                .Where(r => retirementIds.Contains(r.Id))
                .ExecuteDeleteAsync(ct);
        }

        if (selection.Notes.Count > 0)
        {
            // One round trip under the write locks. Only the selected ids go, and only while they are still
            // finished, so a new or reopened obligation restricts the event cascade and rolls the batch back.
            // Either side can hold the only message link.
            // Spill bytes in the row go too. Shared files stay with their workspace.
            var noteIds = selection.Notes.Select(note => note.Id).ToArray();
            var finished = FinishedNotes.Select(s => (int)s).ToArray();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH finished AS (
                    DELETE FROM "AgentTaskLandNotifications" WHERE "Id" = ANY({noteIds}) AND "State" = ANY({finished})
                    RETURNING "Id", "QueueMessageId", "TaskId"
                )
                DELETE FROM "SessionQueuedMessages" m USING finished n
                WHERE m."SourceLandNotificationId" = n."Id"
                    OR (m."SourceLandNotificationId" IS NULL
                        AND m."Id" = n."QueueMessageId" AND m."SourceTaskId" = n."TaskId")
                """, ct);
        }

        var removed = 0;
        foreach (var depth in depths)
        {
            removed += await db.AgentTasks
                .Where(t => eligibleTaskIds.Contains(t.Id) && t.Depth == depth
                    && (t.Status == AgentTaskStatus.Succeeded || t.Status == AgentTaskStatus.Failed || t.Status == AgentTaskStatus.Canceled))
                .ExecuteDeleteAsync(ct);
        }
        // A task that reopened after the choice keeps its whole tree. The next attempt chooses again.
        if (removed != eligibleTaskIds.Count)
            throw new InvalidOperationException("A task tree reopened during its deletion.");

        await tx.CommitAsync(ct);
        return (selection.Roots.Count, removed, selection.More);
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
            .Where(r => !unresolved.Contains(r.State) && r.DetectedAt < cutoff
                // A publication stays for ever as the tombstone of its note, and it names its recovery.
                && !db.LegacyCheckNotePublications.Any(p => p.RecoveryId == r.Id))
            .ExecuteDeleteAsync(ct);
    }

    /// <summary>GitHub #394. The queue record kinds that snapshot replays stored again before CARD-2395.</summary>
    private static readonly string[] DuplicateQueueKinds = ["QueueEnqueue", "QueueDequeue", "QueueRemove"];

    /// <summary>
    /// GitHub #394. The columns two copies of one record may differ in: the row's id, session and sequence, its uuid (null for
    /// every candidate) and when it was stored. Every other mapped column is content, so a column added later counts as content.
    /// </summary>
    private static readonly HashSet<string> NotContent =
    [
        nameof(TranscriptEntry.Id), nameof(TranscriptEntry.AgentSessionId), nameof(TranscriptEntry.Sequence),
        nameof(TranscriptEntry.Uuid), nameof(TranscriptEntry.CreatedAt),
    ];

    public Task<List<DuplicateQueueCandidate>> ReadDuplicateQueueCandidatesAsync(IReadOnlyCollection<Guid> skip, int limit,
        CancellationToken ct)
    {
        var skipped = skip.ToArray();
        return (
                from s in db.AgentSessions
                where (s.Status == SessionStatus.Stopped || s.Status == SessionStatus.Failed) && !skipped.Contains(s.Id)
                join c in db.TranscriptQueueDuplicateChecks on s.Id equals c.AgentSessionId into checks
                from c in checks.DefaultIfEmpty()
                where c == null || c.ReportedAt != null || c.CleanThroughSequence == null
                    || db.TranscriptEntries.Any(t => t.AgentSessionId == s.Id && t.Sequence > c.CleanThroughSequence)
                orderby c == null || c.ReportedAt == null, s.Id
                select new DuplicateQueueCandidate(s.Id, c == null ? null : c.ReportedAt))
            .Take(Math.Max(1, limit)).ToListAsync(ct);
    }

    public Task<long?> ReadLastSequenceAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId).MaxAsync(t => (long?)t.Sequence, ct);

    public async Task<DuplicateQueueRows> ReadDuplicateQueueRowsAsync(Guid sessionId, int limit, CancellationToken ct)
    {
        var rows = await db.Database.SqlQueryRaw<DuplicateQueueRow>(DuplicateQueueRowsSql(),
            new NpgsqlParameter("session", sessionId), new NpgsqlParameter("kinds", DuplicateQueueKinds),
            new NpgsqlParameter("limit", Math.Max(1, limit))).ToListAsync(ct);
        return new(rows.Count == 0 ? 0 : checked((int)rows[0].Total), rows.Select(r => new DuplicateQueueCopy(r.Id, r.FirstId)).ToList());
    }

    public Task<int> DeleteDuplicateQueueRowsAsync(Guid sessionId, IReadOnlyCollection<DuplicateQueueCopy> copies, CancellationToken ct)
    {
        // Each condition of the find again: the session may have resumed or been taken up as an agent's persistent session, a
        // runtime action may have named the row, or the row may have become the last one. The first copy is read by its key and
        // must still precede the row with the same content, so the check costs one index lookup per row.
        var same = string.Join(" AND ", ContentColumns().Select(c => $"k.\"{c}\" IS NOT DISTINCT FROM t.\"{c}\""));
        var sql = $"""
            DELETE FROM "TranscriptEntries" t
            USING unnest(@ids, @firsts) AS c("Id", "FirstId")
              JOIN "TranscriptEntries" k ON k."Id" = c."FirstId"
            WHERE t."Id" = c."Id" AND t."AgentSessionId" = @session AND t."Uuid" IS NULL AND t."Kind" = ANY(@kinds)
              AND k."AgentSessionId" = @session AND k."Uuid" IS NULL AND k."Sequence" < t."Sequence" AND {same}
              AND t."Sequence" < (SELECT max(m."Sequence") FROM "TranscriptEntries" m WHERE m."AgentSessionId" = @session)
              AND NOT EXISTS (SELECT 1 FROM "SessionRuntimeActions" a WHERE a."TranscriptEntryId" = t."Id")
              AND EXISTS (SELECT 1 FROM "AgentSessions" s WHERE s."Id" = @session AND s."Status" = ANY(@ended))
              AND NOT EXISTS (SELECT 1 FROM "Agents" g
                WHERE regexp_replace(lower(g."PersistentSessionId"), '[^0-9a-f]', '', 'g') = @sessionHex)
            """;
        return db.Database.ExecuteSqlRawAsync(sql, [
            new NpgsqlParameter("ids", copies.Select(c => c.Id).ToArray()),
            new NpgsqlParameter("firsts", copies.Select(c => c.FirstId).ToArray()),
            new NpgsqlParameter("session", sessionId), new NpgsqlParameter("kinds", DuplicateQueueKinds),
            new NpgsqlParameter("ended", new[] { (int)SessionStatus.Stopped, (int)SessionStatus.Failed }),
            new NpgsqlParameter("sessionHex", sessionId.ToString("N")),
        ], ct);
    }

    public Task ReportDuplicateQueueRowsAsync(Guid sessionId, int rows, DateTime now, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "TranscriptQueueDuplicateChecks" ("AgentSessionId", "ReportedAt", "ReportedRows", "CleanThroughSequence", "UpdatedAt")
            SELECT @session, @now, @rows, NULL::bigint, @now
            WHERE EXISTS (SELECT 1 FROM "AgentSessions" s WHERE s."Id" = @session)
            ON CONFLICT ("AgentSessionId") DO UPDATE SET
              "ReportedAt" = COALESCE("TranscriptQueueDuplicateChecks"."ReportedAt", EXCLUDED."ReportedAt"),
              "ReportedRows" = EXCLUDED."ReportedRows", "CleanThroughSequence" = NULL, "UpdatedAt" = EXCLUDED."UpdatedAt"
            """, [new NpgsqlParameter("session", sessionId), new NpgsqlParameter("now", now), new NpgsqlParameter("rows", rows)], ct);

    public Task MarkDuplicateQueueRowsCleanAsync(Guid sessionId, long cleanThroughSequence, DateTime now, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "TranscriptQueueDuplicateChecks" ("AgentSessionId", "ReportedAt", "ReportedRows", "CleanThroughSequence", "UpdatedAt")
            SELECT @session, NULL::timestamptz, 0, @through, @now
            WHERE EXISTS (SELECT 1 FROM "AgentSessions" s WHERE s."Id" = @session)
              AND NOT EXISTS (SELECT 1 FROM "SessionRuntimeActions" a JOIN "TranscriptEntries" t ON t."Id" = a."TranscriptEntryId"
                WHERE t."AgentSessionId" = @session AND t."Uuid" IS NULL AND t."Kind" = ANY(@kinds))
            ON CONFLICT ("AgentSessionId") DO UPDATE SET
              "ReportedAt" = NULL, "ReportedRows" = 0, "CleanThroughSequence" = EXCLUDED."CleanThroughSequence",
              "UpdatedAt" = EXCLUDED."UpdatedAt"
            """, [new NpgsqlParameter("session", sessionId), new NpgsqlParameter("through", cleanThroughSequence),
                new NpgsqlParameter("now", now), new NpgsqlParameter("kinds", DuplicateQueueKinds)], ct);

    /// <summary>
    /// GitHub #394. Numbers the copies of each record by sequence; the first copy is number 1, is never returned, and is named
    /// with each copy so the delete can check it by key. The window
    /// runs over the session's queue rows without a uuid only, on the (AgentSessionId, Kind, Sequence) index.
    /// </summary>
    private string DuplicateQueueRowsSql()
    {
        var content = string.Join(", ", ContentColumns().Select(c => "t.\"" + c + "\""));
        return $"""
            SELECT d."Id" AS "Id", d."FirstId" AS "FirstId", count(*) OVER () AS "Total"
            FROM (
              SELECT t."Id", t."Sequence", row_number() OVER w AS copy, first_value(t."Id") OVER w AS "FirstId"
              FROM "TranscriptEntries" t
              WHERE t."AgentSessionId" = @session AND t."Uuid" IS NULL AND t."Kind" = ANY(@kinds)
              WINDOW w AS (PARTITION BY {content} ORDER BY t."Sequence")
            ) d
            WHERE d.copy > 1
              AND d."Sequence" < (SELECT max(m."Sequence") FROM "TranscriptEntries" m WHERE m."AgentSessionId" = @session)
              AND NOT EXISTS (SELECT 1 FROM "SessionRuntimeActions" a WHERE a."TranscriptEntryId" = d."Id")
            ORDER BY d."Sequence"
            LIMIT @limit
            """;
    }

    /// <summary>GitHub #394. The stored content columns of a transcript row, from the EF model, in ordinal order.</summary>
    private IReadOnlyList<string> ContentColumns()
    {
        var entity = db.Model.FindEntityType(typeof(TranscriptEntry))!;
        var table = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
        return entity.GetProperties().Where(p => !NotContent.Contains(p.Name))
            .Select(p => p.GetColumnName(table)!).Order(StringComparer.Ordinal).ToList();
    }

    private sealed class DuplicateQueueRow
    {
        public Guid Id { get; set; }
        public Guid FirstId { get; set; }
        public long Total { get; set; }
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
