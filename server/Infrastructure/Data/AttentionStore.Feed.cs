using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// Database projections for the attention feed.
/// </summary>
public sealed partial class AttentionStore
{
    public ICommitRecoveryObligationsStore CommitRecovery { get; } = new CommitRecoveryObligationsStore(db);

    public ITaskDeadlineStore TaskDeadlines { get; } = new TaskDeadlineStore(db);

    public ICeilingHoldFactsStore CeilingHolds { get; } = new CeilingHoldFactsStore(db);

    public ITaskProgressStore TaskProgress { get; } = new TaskProgressStore(db);

    public IProviderSignInIncidentStore ProviderSignIn { get; } = new ProviderSignInIncidentStore(db);

    public IQueuedInputWatchdogStore QueuedInput { get; } = new QueuedInputWatchdogStore(db);

    public IStandingBootAttentionStore StandingBoot { get; } = new StandingBootAttentionStore(db);

    public IBootReplyStore BootReplies { get; } = new BootReplyStore(db);

    public async Task<CardPublicationFacts> ReadCardPublicationsAsync(Guid? boardId, string[] automatedActors, CancellationToken ct)
    {
        var scope = db.Cards.AsNoTracking().Where(c => c.ArchivedAt == null);
        scope = boardId is Guid board
            ? scope.Where(c => c.BoardId == board && c.Status == CardStatus.Review)
            : scope.Where(c => c.Status == CardStatus.Review || c.Status == CardStatus.InProgress);
        var blockers = db.CardRelationships.Where(CardBlockers.IsOpenBlocker);
        var cards = await scope.Select(c => new PublicationCard(
            c.Id, c.BoardId, c.Identifier, c.Status, c.OwnerSessionId != null,
            blockers.Any(r => r.CardId == c.Id),
            c.Revisions.Where(r => (r.Kind == CardRevisionKind.Move || r.Kind == CardRevisionKind.Reopen)
                && (r.EditedBy == null || !automatedActors.Contains(r.EditedBy))).Max(r => (DateTime?)r.CreatedAt)))
            .ToListAsync(ct);
        if (cards.Count == 0) return new(cards, [], [], []);

        var cardIds = cards.Select(c => c.Id).ToArray();
        var tasks = await CardWorkTransitionStore.BoundTasks(db)
            .Where(t => cardIds.Contains(t.CardId!.Value))
            .Select(t => new PublicationTask(t.Id, t.CardId!.Value, t.Role, t.Workspace, t.Status,
                t.CompletedAt, t.NextStage, t.LandRequestedAt != null ||
                    db.AgentTaskLandRequests.Any(r => r.TaskId == t.Id && r.IsPending)))
            .ToListAsync(ct);
        var ids = tasks.Select(t => t.Id).ToArray();
        var operations = await db.AgentTaskLandings.AsNoTracking()
            .Where(o => ids.Contains(o.TaskId)).ToListAsync(ct);
        var reviews = await StageOutcomeStore.ActiveQuery(db.StageOutcomes.AsNoTracking(), db)
            .Where(r => r.Stage == OrchestrationStage.Review && r.StageTaskId != null && ids.Contains(r.StageTaskId.Value))
            .GroupBy(r => r.StageTaskId)
            .Select(g => g.OrderByDescending(r => r.RecordedAt).ThenByDescending(r => r.Id).First())
            .ToListAsync(ct);
        return new(cards, tasks, operations, reviews);
    }

    public Task<List<AgentTask>> ListOpenAttentionTasksAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working)
            .ToListAsync(ct);

    public Task<List<AgentTask>> ListBlockedNonSpecialistTasksAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.Status == AgentTaskStatus.Blocked)
            .Where(AgentTaskRoles.NotSpecialist)
            .ToListAsync(ct);

    public Task<List<AgentTask>> ListUnacknowledgedFailuresAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.Status == AgentTaskStatus.Failed
                && t.DispatchedAt == null
                && t.NextCheckAt != null)
            .ToListAsync(ct);

    public Task<List<AgentTask>> ListRecentFailuresAsync(DateTime since, int cap, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.Status == AgentTaskStatus.Failed
                && t.CompletedAt != null
                && t.CompletedAt >= since
                && !(t.DispatchedAt == null && t.NextCheckAt != null))
            .OrderByDescending(t => t.CompletedAt)
            .Take(cap)
            .ToListAsync(ct);

    public Task<List<AttentionBlockEventRow>> ListBlockEventsAsync(List<Guid> ids, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => ids.Contains(e.AgentTaskId)
                && (e.Type == AgentTaskEventType.Blocked || e.Type == AgentTaskEventType.Conflicted
                    || e.Type == AgentTaskEventType.Retried || e.Type == AgentTaskEventType.Escalated
                    || e.Type == AgentTaskEventType.Rerouted
                    || e.Type == AgentTaskEventType.Warning && e.Detail.StartsWith("Runner sync ")))
            .OrderBy(e => e.At).ThenBy(e => e.Id)
            .Select(e => new AttentionBlockEventRow(e.AgentTaskId,
                new AgentTaskEventDto(e.Type, null, e.Detail, e.At, null, null, null, null) { EventId = e.Id }))
            .ToListAsync(ct);

    public Task<List<AttentionMergeChildRow>> ListOpenMergeChildrenAsync(List<Guid> ids, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.ParentTaskId != null && ids.Contains(t.ParentTaskId.Value)
                && t.Role == AgentTaskRole.Merge
                && (t.Status == AgentTaskStatus.Queued || t.Status == AgentTaskStatus.Dispatched
                    || t.Status == AgentTaskStatus.Working || t.Status == AgentTaskStatus.Blocked))
            .Select(t => new AttentionMergeChildRow(t.ParentTaskId, t.Id, t.CreatedAt))
            .ToListAsync(ct);

    public Task<string?> FindLatestQuotaAliasAsync(Guid taskId, CancellationToken ct) =>
        db.ModelAvailabilityHolds.AsNoTracking()
            .Where(h => h.SourceTaskId == taskId)
            .OrderByDescending(h => h.HitAt)
            .Select(h => h.ModelAlias)
            .FirstOrDefaultAsync(ct);

    public Task<Dictionary<Guid, Card>> LoadCardsByIdAsync(List<Guid> cardIds, CancellationToken ct) =>
        db.Cards.AsNoTracking().Where(c => cardIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);

    public Task<List<RoutingPin>> ListLiveRoutingPinsAsync(DateTime now, CancellationToken ct) =>
        db.RoutingPins.AsNoTracking()
            .Where(p => p.ClearedAt == null && (p.NotAfter == null || p.NotAfter > now))
            .ToListAsync(ct);

    public Task<List<AttentionComplexityCellRow>> ListLiveComplexityCellsAsync(
        List<TaskComplexity> complexities, DateTime now, CancellationToken ct) =>
        db.ComplexityChains.AsNoTracking()
            .Where(c => c.ClearedAt == null
                && c.Role != null
                && complexities.Contains(c.Complexity)
                && (c.NotAfter == null || c.NotAfter > now))
            .Select(c => new AttentionComplexityCellRow(c.Role, c.Complexity))
            .ToListAsync(ct);

    public Task<List<CardRevision>> ListNeedsDecisionMovesAsync(CancellationToken ct) =>
        db.CardRevisions.AsNoTracking()
            .Where(r => (r.Kind == CardRevisionKind.Move || r.Kind == CardRevisionKind.Reopen)
                && r.ToStatus == CardStatus.NeedsDecision)
            .Include(r => r.Card)
            .Where(r => r.Card.Status == CardStatus.NeedsDecision && r.Card.ArchivedAt == null)
            .ToListAsync(ct);

    public Task<List<ExternalIssueRef>> ListImportedIssueReviewsAsync(CancellationToken ct) =>
        db.ExternalIssueRefs.AsNoTracking()
            .Include(r => r.Card)
            .Where(r => r.Origin == ExternalIssueOrigin.ExternalImport
                && r.AuthorIsOperator == false
                && r.Card.ImportanceProvenance == CardImportanceProvenance.Auto
                && r.Card.Status == CardStatus.Backlog
                && r.Card.ArchivedAt == null)
            .ToListAsync(ct);

    public Task<List<ExternalIssueRef>> ListRefusedPushesAsync(CancellationToken ct) =>
        db.ExternalIssueRefs.AsNoTracking()
            .Include(r => r.Card).ThenInclude(c => c.BoardColumn)
            .Where(r => r.PushRefusedAt != null
                && r.Card.ArchivedAt == null
                && r.Card.Board.TrackerKind == r.TrackerKind
                // Card and issue differ: TrackerCardStatePushService.IsTerminal against the issue's last known state.
                && (r.Card.BoardColumn.IsTerminal || r.Card.Status == CardStatus.Done || r.Card.Status == CardStatus.Canceled)
                    != ((r.LastKnownExternalState ?? "").ToLower() == "closed"))
            .ToListAsync(ct);

    public Task<List<AttentionStalledCardRow>> ListStalledCardCandidatesAsync(CancellationToken ct) =>
        db.Cards.AsNoTracking()
            .Where(c => c.Status == CardStatus.InProgress
                && c.ArchivedAt == null
                && c.OwnerSessionId == null
                && !db.AgentTasks.Where(AgentTaskRoles.NotSpecialist).Any(t => t.CardId == c.Id
                    && (t.Status == AgentTaskStatus.Dispatched
                        || t.Status == AgentTaskStatus.Working
                        || t.Status == AgentTaskStatus.Blocked))
                && !db.AgentSessions.Any(s => s.CardId == c.Id
                    && (s.Status == SessionStatus.Created
                        || s.Status == SessionStatus.Starting
                        || s.Status == SessionStatus.Running
                        || s.Status == SessionStatus.Stopping)))
            .Select(c => new AttentionStalledCardRow(c.Id, c.BoardId, c.Identifier, c.Title, c.StartedAt, c.UpdatedAt))
            .ToListAsync(ct);

    public Task<List<AttentionCardEnteredRow>> ListInProgressEntriesAsync(List<Guid> cardIds, CancellationToken ct) =>
        db.CardRevisions.AsNoTracking()
            .Where(r => cardIds.Contains(r.CardId)
                && (r.Kind == CardRevisionKind.Move || r.Kind == CardRevisionKind.Reopen)
                && r.ToStatus == CardStatus.InProgress)
            .Select(r => new AttentionCardEnteredRow(r.CardId, r.CreatedAt))
            .ToListAsync(ct);

    public Task<List<AttentionCardLastTaskRow>> ListCardStallTasksAsync(List<Guid> cardIds, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.CardId != null && cardIds.Contains(t.CardId!.Value))
            .Where(AgentTaskRoles.NotSpecialist)
            .Select(t => new AttentionCardLastTaskRow(
                t.Id, t.CardId!.Value, t.Status, t.CompletedAt, t.DispatchedAt, t.CreatedAt, t.FailureReason))
            .ToListAsync(ct);

    public Task<List<AttentionOpenSessionRow>> ListOpenTaskSessionsAsync(List<Guid> sessionIds, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => sessionIds.Contains(s.Id))
            .Select(s => new AttentionOpenSessionRow(
                s.Id, s.Status, s.EndedAt, s.FailureReason, s.TerminationSource, s.ExitCode, s.LaunchBlock, s.ExitSignal,
                s.ExitStopIntentJson))
            .ToListAsync(ct);

    public Task<List<Guid>> ListSessionsWithAnyTranscriptAsync(List<Guid> sessionIds, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(e => sessionIds.Contains(e.AgentSessionId))
            .Select(e => e.AgentSessionId)
            .Distinct()
            .ToListAsync(ct);

    public Task<List<AttentionUncorrelatedReportRow>> ListUncorrelatedReportsAsync(
        List<Guid> sessionIds, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking()
            .Where(i => i.Kind == AgentIncidentKind.DelegateReportUncorrelated
                && i.SessionId != null
                && sessionIds.Contains(i.SessionId!.Value))
            .Select(i => new AttentionUncorrelatedReportRow(i.Id, i.SessionId, i.Message, i.CreatedAt))
            .ToListAsync(ct);

    public Task<List<AttentionDelegationBriefRow>> ListDelegationBriefsAsync(List<Guid> sessionIds, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.Origin == QueuedMessageOrigin.Delegation && sessionIds.Contains(m.AgentSessionId))
            .Select(m => new AttentionDelegationBriefRow(m.AgentSessionId, m.Body, m.Status, m.CreatedAt))
            .ToListAsync(ct);

    public Task<Dictionary<Guid, AttentionClosedCardRow>> LoadClosedCardsAsync(List<Guid> openCardIds, CancellationToken ct) =>
        db.Cards.AsNoTracking()
            .Where(c => openCardIds.Contains(c.Id)
                && (c.Status == CardStatus.Done || c.Status == CardStatus.Canceled || c.ArchivedAt != null))
            .Select(c => new AttentionClosedCardRow(
                c.Id, c.Identifier, c.BoardId, c.Status, c.CompletedAt, c.TerminalReason, c.ArchivedAt, c.ArchivedReason))
            .ToDictionaryAsync(c => c.Id, ct);

    public Task<List<AttentionTurnEndRow>> ListTurnEndsAsync(List<Guid> sessionIds, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(e => sessionIds.Contains(e.AgentSessionId) && e.Kind == TranscriptKinds.TurnEnd)
            .Select(e => new AttentionTurnEndRow(e.AgentSessionId, e.Sequence, e.CreatedAt, e.Kind, e.StopReason))
            .ToListAsync(ct);

    public Task<List<AttentionReportTextRow>> ListReportTextsAsync(List<Guid> sessionIds, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(e => sessionIds.Contains(e.AgentSessionId)
                && e.Kind == TranscriptKinds.AssistantText
                && e.Text != null
                && e.Text.Contains("[antiphon-report:"))
            .Select(e => new AttentionReportTextRow(e.AgentSessionId, e.Text))
            .ToListAsync(ct);

    public Task<List<AgentTask>> ListQueuedTasksAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.Status == AgentTaskStatus.Queued).ToListAsync(ct);

    public Task<List<AgentTaskAdmissionRetry>> ListAdmissionFaultsAsync(List<Guid> ids, CancellationToken ct) =>
        db.AgentTaskAdmissionRetries.AsNoTracking()
            .Where(r => ids.Contains(r.TaskId) && r.TerminalReason != null)
            .ToListAsync(ct);

    public Task<List<AttentionHoldEventRow>> ListHoldEventsAsync(List<Guid> holdIds, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => holdIds.Contains(e.AgentTaskId)
                && (e.Type == AgentTaskEventType.Held
                    || e.Type == AgentTaskEventType.HeldAged
                    || e.Type == AgentTaskEventType.Dispatched))
            .Select(e => new AttentionHoldEventRow(e.AgentTaskId, e.At, e.Id, e.Type, e.Detail))
            .ToListAsync(ct);

    public Task<List<AttentionLandTask<AgentTaskLandRequest>>> ListPendingLandRequestsAsync(CancellationToken ct) =>
        (from r in db.AgentTaskLandRequests.AsNoTracking()
         where r.IsPending
         join t in db.AgentTasks on r.TaskId equals t.Id
         select new AttentionLandTask<AgentTaskLandRequest>(r, t.AgentId, t.CardId, t.Title)).ToListAsync(ct);

    private static readonly AgentTaskStatus[] Settled = [AgentTaskStatus.Succeeded, AgentTaskStatus.Failed, AgentTaskStatus.Canceled];

    public Task<List<AttentionLandTask<AgentTaskDispatchWarningIntent>>> ListPendingDispatchWarningIntentsAsync(CancellationToken ct) =>
        (from i in db.AgentTaskDispatchWarningIntents.AsNoTracking()
         where i.MaterializedAt == null && i.ReplyTo != AgentTaskReplyTo.None
         join t in db.AgentTasks on i.TaskId equals t.Id
         where !Settled.Contains(t.Status)
         select new AttentionLandTask<AgentTaskDispatchWarningIntent>(i, t.AgentId, t.CardId, t.Title)).ToListAsync(ct);

    // A Blocked report can be read while its question and caller escalation are still open.
    private IQueryable<AgentTask> ReceivedReports => db.AgentTasks.Where(t =>
        Settled.Contains(t.Status)
        && t.CompletedAt != null && t.ReceivedReportCompletedAt == t.CompletedAt
        && t.ParentSessionId != null && t.ReceivedReportSessionId == t.ParentSessionId);

    public Task<List<AttentionLandNote>> ListUnconfirmedLandNotesAsync(int evidenceChars, int landHeaderChars, CancellationToken ct) =>
        (from n in db.AgentTaskLandNotifications.AsNoTracking()
         where !n.IsLegacy && n.ConfirmedAt == null && n.State != LandNotificationState.NotRequired
             && n.State != LandNotificationState.LegacyUnverified
         join t in db.AgentTasks on n.TaskId equals t.Id
         join message in db.SessionQueuedMessages on n.QueueMessageId equals message.Id into messages
         from m in messages.DefaultIfEmpty()
         // CARD-2878: a note that somebody canceled is closed. One that the queue gave up itself never reached its caller.
         where n.State != LandNotificationState.Canceled || m.DeliveryVerdict == DeliveryVerdict.SpillBodyMissing
         let received = n.Kind == LandNotificationKind.TaskCompletion && ReceivedReports.Any(r =>
             r.Id == n.TaskId && r.ParentSessionId == n.ParentSessionId && r.CompletedAt <= n.CreatedAt)
         let requestEnded = n.Kind == LandNotificationKind.Aged
             && db.AgentTaskLandRequests.Any(r => r.Id == n.RequestId && !r.IsPending)
         let taskEnded = (n.Kind == LandNotificationKind.DispatchBase || n.Kind == LandNotificationKind.LegacyCheckNote)
             && Settled.Contains(t.Status)
         // Pending keyed attempts have no separate ParkedMessage row. Keep their delivery evidence.
         where !(received || requestEnded || taskEnded)
             || (m != null && m.Status == QueuedMessageStatus.Pending && m.DeliveryAttempts > 0)
         select new AttentionLandNote(n.Id, n.TaskId, n.ParentSessionId, n.RequestId, n.QueueMessageId,
             n.Kind, n.State, n.CreatedAt, n.LastErrorCode,
             // Leave room for the land envelope, plus a CRLF pair per excerpt character and the truncation witness.
             n.Body.Substring(0, (n.RequestId == null ? 0 : landHeaderChars) + 2 * (evidenceChars + 1)),
             t.AgentId, t.CardId, t.Title, (int?)m.DeliveryAttempts)).ToListAsync(ct);

    public async Task<List<AttentionHistoricalLandGroup>> ListHistoricalLandGroupsAsync(
        AgentTaskEventType[] types, int visibleLines, CancellationToken ct)
    {
        // Include the representative plus enough events from each side for a mixed evidence tail.
        // A later publication or confirmed outcome resolves only a refusal, even on a newer request.
        var groups = await db.AgentTaskEvents.AsNoTracking().AsSingleQuery()
            .Where(e => e.LandRequestId == null && types.Contains(e.Type))
            .GroupBy(e => new { e.AgentTaskId, Refused = e.Type == AgentTaskEventType.LandRefused })
            .Select(g => new
            {
                Count = g.Count(),
                Recent = g.OrderByDescending(e => e.At).ThenByDescending(e => e.Id).Take(visibleLines + 1)
                    .Select(e => new AttentionHistoricalLandEvent(
                        e.Id, e.At, e.Detail, e.AgentTaskId, e.AgentTask.AgentId, e.AgentTask.CardId,
                        e.AgentTask.Title, e.AgentTask.ReplyTo, e.AgentTask.Status, e.Type == AgentTaskEventType.LandRefused,
                        db.AgentTaskLandNotifications.Any(n => n.SourceEventId == e.Id && n.ConfirmedAt != null)
                        || (e.Type == AgentTaskEventType.LandRefused && (
                            db.AgentTaskEvents.Any(later => later.AgentTaskId == e.AgentTaskId && later.At > e.At
                                && (later.LandingPublication == LandPublicationOutcome.Landed
                                    || later.LandingPublication == LandPublicationOutcome.AlreadyPresent))
                            || db.AgentTaskLandNotifications.Any(n => n.TaskId == e.AgentTaskId && n.ConfirmedAt != null
                                && n.Kind == LandNotificationKind.Outcome && n.SourceEventId != e.Id
                                && db.AgentTaskEvents.Any(later => later.Id == n.SourceEventId && later.At > e.At))))))
                    .ToList(),
            }).ToListAsync(ct);
        // The required task join can leave an orphan event group without a representative.
        return groups.Where(g => g.Recent.Count > 0).Select(g => new AttentionHistoricalLandGroup(g.Count, g.Recent)).ToList();
    }

    public async Task<AttentionParkedPage> ListParkedMessagesAsync(int maxAttempts, int skip, int limit, CancellationToken ct)
    {
        var eligible = from m in db.SessionQueuedMessages.AsNoTracking()
            join session in db.AgentSessions.AsNoTracking() on m.AgentSessionId equals session.Id
            let inboxFailure = m.Status == QueuedMessageStatus.Pending && (m.LastWithholdReason == ISessionMessageQueueStore.InboxFileUnwritable
                || m.LastWithholdReason != null && m.LastWithholdReason.StartsWith(ISessionMessageQueueStore.RecursiveInboxFile))
            where inboxFailure || (m.Status == QueuedMessageStatus.Pending && m.DeliveryAttempts >= maxAttempts && m.SourceLandNotificationId == null)
                || (m.Status == QueuedMessageStatus.Sent && m.DeliveryVerdict == null && m.DeliveryAttempts > 0)
                || (m.Status == QueuedMessageStatus.Canceled && m.RulesRefreshKey != null
                    && m.RulesAcknowledgedAt == null && m.RulesCoveredByMessageId == null
                    && session.AgentKind == AgentKind.Grok && session.GrokRulesGeneration != null
                    && (session.GrokRulesState == GrokRulesState.Pending || session.GrokRulesState == GrokRulesState.Failed)
                    && m.RulesReceiptJson != null
                    && EF.Functions.JsonContains(m.RulesReceiptJson,
                        "{\"Generation\":\"" + session.GrokRulesGeneration.Value.ToString() + "\"}"))
            select new { Message = m, Generation = session.GrokRulesGeneration, session.Status, inboxFailure };
        // Only the page projects message bodies. The census needs a single count row per session.
        var counts = await eligible.GroupBy(row => row.Message.AgentSessionId)
            .Select(g => new AttentionParkedSessionCount(g.Key, g.Count(),
                g.Count(row => row.Message.Status != QueuedMessageStatus.Canceled)))
            .ToListAsync(ct);
        var parked = await eligible
            .OrderBy(m => m.Message.AgentSessionId).ThenBy(m => m.Message.Sequence).ThenBy(m => m.Message.Id)
            .Skip(skip).Take(limit)
            .Select(row => new AttentionParkedMessageRow(
                row.Message.Id, row.Message.AgentSessionId, row.Message.Body, row.Message.Origin, row.Message.CreatedAt,
                row.Message.DeliveryAttempts, row.Message.LastDeliveryStartedAt, row.Generation,
                row.Message.Status == QueuedMessageStatus.Canceled,
                row.Message.Status == QueuedMessageStatus.Sent, row.Message.DeliveryVerdict, row.Status,
                row.inboxFailure ? row.Message.LastWithholdReason : null))
            .ToListAsync(ct);
        return new AttentionParkedPage(counts, parked);
    }

    public Task<List<Guid>> ListChannelBoundAgentIdsAsync(CancellationToken ct) =>
        db.ChatChannels.AsNoTracking()
            .Where(c => c.AgentId != null)
            .Select(c => c.AgentId!.Value)
            .Distinct()
            .ToListAsync(ct);

    public Task<List<PendingNotesAgedRow>> ListAgedPendingNotesAsync(DateTime cutoff, CancellationToken ct) =>
        PendingNotesAgedQuery.ListAsync(db, cutoff, ct);

    public Task<List<AttentionOwedReportGroup>> ListOwedReportGroupsAsync(DateTime cutoff, CancellationToken ct) =>
        // Running callers are filtered BEFORE grouping. Joined after it, the grouped tasks could be the inner side of a nested
        // loop over the running sessions, and Postgres then grouped every ended task again for each caller (the scale probe
        // measured 194 task visits for 129 tasks once AgentSessions had statistics). Below the grouping any loop is
        // parameterized, so each task is read at most once whatever the plan.
        CallerWakeStore.OwedReports(db, cutoff, callerId: null)
            .Where(t => db.AgentSessions.Any(s => s.Id == t.ParentSessionId && s.Status == SessionStatus.Running))
            .GroupBy(t => t.ParentSessionId!.Value)
            .Select(g => new AttentionOwedReportGroup(g.Key, g.Count(), g.Min(t => t.CompletedAt)))
            .ToListAsync(ct);

    public Task<List<AttentionCallerNoteRow>> ListPendingCallerNotesAsync(DateTime cutoff, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.Status == QueuedMessageStatus.Pending
                && m.SourceLandNotificationId == null
                && (m.Origin == QueuedMessageOrigin.Delegation || m.Origin == QueuedMessageOrigin.Check)
                && m.CreatedAt < cutoff)
            // Same caller-completion key as CompletionNoteStamp. A waiting note is a different obligation.
            .Where(m => m.Origin != QueuedMessageOrigin.Delegation || m.ConversationKey == null
                || !m.ConversationKey.StartsWith("task:")
                || !ReceivedReports.Any(r => r.Id == m.SourceTaskId && r.ParentSessionId == m.AgentSessionId
                    && r.CompletedAt <= m.CreatedAt))
            .Select(m => new AttentionCallerNoteRow(
                m.Id, m.AgentSessionId, m.Origin, m.SourceTaskId, m.ConversationKey, m.CreatedAt, m.DeliveryAttempts))
            .ToListAsync(ct);

    public Task<Dictionary<Guid, AttentionCallerNoteTaskRow>> LoadCallerNoteTasksAsync(
        List<Guid> taskIds, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => taskIds.Contains(t.Id))
            .Select(t => new AttentionCallerNoteTaskRow(t.Id, t.Title, t.ReplyTo, t.ParentSessionId, t.AgentId, t.Status))
            .ToDictionaryAsync(t => t.Id, ct);

    public Task<List<AttentionCardlessSessionRow>> ListCardlessRunningSessionsAsync(DateTime cutoff, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Status == SessionStatus.Running
                && s.CardId == null
                && s.StartedAt < cutoff
                && s.CreatedAt == s.StartedAt
                && s.ComposedBundleStamp != null)
            .Select(s => new AttentionCardlessSessionRow(s.Id, s.StartedAt))
            .ToListAsync(ct);

    public Task<List<AttentionStandingDetailsRow>> ListStandingAgentsBySessionKeysAsync(
        List<string> keys, CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.PersistentSessionId != null && keys.Contains(a.PersistentSessionId))
            .Select(a => new AttentionStandingDetailsRow(a.Id, a.Name, a.PersistentSessionId, a.Details))
            .ToListAsync(ct);

    public Task<List<Guid>> ListSessionsWithUiQueueAsync(List<Guid> ownedIds, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => ownedIds.Contains(m.AgentSessionId) && m.Origin == QueuedMessageOrigin.Ui)
            .Select(m => m.AgentSessionId)
            .Distinct()
            .ToListAsync(ct);

    public Task<List<StandingRecoveryCandidate>> ListStandingRecoveryCandidatesAsync(CancellationToken ct) =>
        StandingRecoveryQuery.ListAsync(db, ct);

    public Task<List<StandingAgentWait>> ListStandingWaitsAsync(CancellationToken ct) =>
        StandingAgentWaitQuery.ListAsync(db, ct);

    public Task<string?> FindHerdrHoldEvidenceAsync(Guid agentId, DateTime heldAt, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking()
            .Where(i => i.AgentId == agentId && i.Kind == AgentIncidentKind.HerdrSupervisionHeld
                && i.CreatedAt >= heldAt)
            .OrderByDescending(i => i.CreatedAt).Select(i => i.Message).FirstOrDefaultAsync(ct);

    public Task<List<AttentionRecentIncidentRow>> ListRecentCriticalIncidentsAsync(DateTime since, CancellationToken ct)
    {
        var resumeNotes = StandingResumeNote.CurrentUnresolved(db);
        return db.AgentIncidents.AsNoTracking()
            .Where(i => i.Severity >= AlertSeverity.Error
                && (i.CreatedAt >= since || i.FailureReason == StandingResumeNote.RefusalReason)
                && i.Kind != AgentIncidentKind.HerdrSupervisionHeld
                && i.Kind != AgentIncidentKind.StandingSpecialistHealth
                && i.Kind != AgentIncidentKind.StandingContinuityHeld)
            .Where(i => i.Kind != AgentIncidentKind.DeliveryTransportFailed
                || i.FailureReason != "input-delivery-unknown"
                || db.SessionQueuedMessages.Any(m => m.AgentSessionId == i.SessionId
                    && m.Status == QueuedMessageStatus.Sent && m.DeliveryVerdict == null
                    && m.DeliveryAttempts > 0 && m.MaintenanceKind == RemoteControlMaintenanceKind.None
                    && (m.LastDeliveryStartedAt ?? m.SentAt ?? m.CreatedAt) <= i.CreatedAt))
            // A rules read that waited is over once its queue row is typed, canceled or answered.
            .Where(i => i.FailureReason != GrokRulesWait.IncidentReason
                || db.SessionQueuedMessages.Any(m => m.Id == i.Id
                    && m.Status == QueuedMessageStatus.Pending && m.RulesAcknowledgedAt == null))
            .Where(i => i.FailureReason != StandingResumeNote.RefusalReason
                || resumeNotes.Any(m => m.AgentSessionId == i.SessionId && m.Id == i.Id))
            .Select(i => new AttentionRecentIncidentRow(
                i.Id, i.AgentId, i.SessionId, i.Kind, i.Severity, i.Message, i.CreatedAt, i.FailureReason,
                i.FailureReason == StandingResumeNote.RefusalReason ? null
                    : db.AgentTasks.Where(t => i.SessionId != null && t.AgentSessionId == i.SessionId
                        && t.CreatedAt <= i.CreatedAt)
                    .OrderByDescending(t => t.CreatedAt).Select(t => (Guid?)t.Id).FirstOrDefault()))
            .ToListAsync(ct);
    }

    public Task<List<AgentIncident>> ListRunnerForceRetiredIncidentsAsync(DateTime since, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking()
            .Where(i => i.Kind == AgentIncidentKind.RunnerForceRetired && i.CreatedAt >= since)
            .ToListAsync(ct);

    public Task<Dictionary<Guid, string>> LoadAgentNamesAsync(List<Guid> agentIds, CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => agentIds.Contains(a.Id))
            .Select(a => new { a.Id, a.Name })
            .ToDictionaryAsync(a => a.Id, a => a.Name, ct);

    public Task<List<ChannelIngressIncident>> ListIngressIncidentsSinceAsync(DateTimeOffset since, CancellationToken ct) =>
        db.ChannelIngressIncidents.AsNoTracking().Where(i => i.DetectedAt >= since).ToListAsync(ct);

    public Task<List<AttentionChannelBindingRow>> ListEnabledChannelBindingsAsync(CancellationToken ct) =>
        db.ChatChannels.AsNoTracking()
            .Where(c => c.Enabled)
            .Select(c => new AttentionChannelBindingRow(c.Provider, c.ExternalId, c.AgentId, c.Title))
            .ToListAsync(ct);

    public Task<List<AttentionOrchestratorIncidentRow>> ListOrchestratorInvestigationsAsync(
        DateTime since, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking()
            .Where(i => i.Kind == AgentIncidentKind.OrchestratorInvestigation
                && i.CreatedAt >= since
                && i.SessionId != null)
            .Select(i => new AttentionOrchestratorIncidentRow(i.Id, i.AgentId, i.SessionId, i.Message, i.CreatedAt, i.FailureReason))
            .ToListAsync(ct);

    public Task<List<AttentionOrchestratorWorkspaceRow>> ListOrchestratorWorkspaceIncidentsAsync(
        DateTime since, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking()
            .Where(i => i.Kind == AgentIncidentKind.OrchestratorWorkspaceUnconfigured
                && i.CreatedAt >= since
                && i.AgentId != null)
            .Select(i => new AttentionOrchestratorWorkspaceRow(i.AgentId, i.SessionId, i.Message, i.CreatedAt))
            .ToListAsync(ct);

    public Task<List<RemoteControlModalEpisode>> ListOpenRemoteControlModalsAsync(CancellationToken ct) =>
        db.RemoteControlModalEpisodes.AsNoTracking().Where(e => e.ResolvedAt == null).ToListAsync(ct);

    public Task<List<AttentionSessionStatusRow>> ListSessionStatusesAsync(List<Guid> sessionIds, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => sessionIds.Contains(s.Id))
            .Select(s => new AttentionSessionStatusRow(s.Id, s.Status))
            .ToListAsync(ct);

    public Task<List<AttentionPersistentAgentRow>> ListPersistentSessionAgentsAsync(CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.PersistentSessionId != null)
            .Select(a => new AttentionPersistentAgentRow(a.Id, a.Name, a.PersistentSessionId))
            .ToListAsync(ct);

    public Task<List<AttentionQueuedInputIncidentRow>> ListQueuedInputIncidentsAsync(DateTime since, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking()
            .Where(i => i.Kind == AgentIncidentKind.QueuedInputNeverConverted
                && i.CreatedAt >= since
                && i.SessionId != null)
            .Select(i => new AttentionQueuedInputIncidentRow(
                i.AgentId, i.SessionId, i.Severity, i.Message, i.CreatedAt, i.FailureReason))
            .ToListAsync(ct);

    public Task<List<Guid>> ListLiveSessionIdsAsync(List<Guid> sessionIds, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => sessionIds.Contains(s.Id)
                && (s.Status == SessionStatus.Starting
                    || s.Status == SessionStatus.Running
                    || s.Status == SessionStatus.Stopping))
            .Select(s => s.Id)
            .ToListAsync(ct);

    public Task<bool> HasOpenRemoteControlModalAsync(Guid sessionId, CancellationToken ct) =>
        db.RemoteControlModalEpisodes.AsNoTracking().AnyAsync(
            e => e.SessionId == sessionId && e.ResolvedAt == null, ct);

    public Task<List<AttentionBootProbeRow>> ListBootProbeIncidentsAsync(DateTime since, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking()
            .Where(i => i.Kind == AgentIncidentKind.LivenessProbeFailed
                && i.CreatedAt >= since
                && i.SessionId != null
                && i.FailureReason != null
                && i.FailureReason.StartsWith("bootSeq="))
            .Select(i => new AttentionBootProbeRow(
                i.Id, i.AgentId, i.SessionId, i.Severity, i.Message, i.CreatedAt, i.FailureReason))
            .ToListAsync(ct);

    public Task<List<AttentionLiveBootSessionRow>> ListLiveBootSessionsAsync(List<Guid> sessionIds, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => sessionIds.Contains(s.Id)
                && (s.Status == SessionStatus.Starting
                    || s.Status == SessionStatus.Running
                    || s.Status == SessionStatus.Stopping))
            .Select(s => new AttentionLiveBootSessionRow(
                s.Id,
                db.AgentTasks.Any(t => t.AgentSessionId == s.Id
                    && (t.Status == AgentTaskStatus.Queued
                        || t.Status == AgentTaskStatus.Dispatched
                        || t.Status == AgentTaskStatus.Working
                        || t.Status == AgentTaskStatus.Blocked))))
            .ToListAsync(ct);

    public Task<List<string>> ListTranscriptKindsAfterAsync(Guid sessionId, long bootSequence, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Sequence > bootSequence)
            .Select(t => t.Kind)
            .ToListAsync(ct);

    public Task<List<ModelAvailabilityHold>> ListActiveModelHoldsAsync(DateTime now, CancellationToken ct) =>
        db.ModelAvailabilityHolds.AsNoTracking()
            .Where(h => h.ClearedAt == null && (h.DisabledUntil == null || h.DisabledUntil > now))
            .OrderBy(h => h.HitAt)
            .ToListAsync(ct);

    public Task<List<SubscriptionUsageSample>> ListFreshUsageSamplesAsync(DateTime freshCutoff, CancellationToken ct) =>
        db.SubscriptionUsageSamples.AsNoTracking()
            .Where(s => s.ParseStatus == SubscriptionUsageParseStatus.Parsed
                && s.RemainingPercent != null
                && s.ObservedAt >= freshCutoff)
            .ToListAsync(ct);

    public Task<List<AttentionSpecialistBlock>> ListSpecialistBlocksAsync(CancellationToken ct) =>
        (from task in db.AgentTasks.AsNoTracking()
         join agent in db.Agents on task.AgentId equals agent.Id
         where task.Status == AgentTaskStatus.Blocked && task.AgentSessionId != null
            && AgentTaskRoles.Specialists.Contains(task.Role)
            && agent.PersistentSessionId == task.AgentSessionId.Value.ToString()
         let blocked = task.Events.Where(e => e.Type == AgentTaskEventType.Blocked).Max(e => (DateTime?)e.At)
         select new AttentionSpecialistBlock(task.Id, task.Role, agent.Id, agent.StandingSpecialistOwnerId ?? agent.Id,
             task.AgentSessionId!.Value, blocked ?? task.CompletedAt ?? task.DispatchedAt ?? task.CreatedAt))
        .ToListAsync(ct);

    public Task<List<AttentionCheckEventRow>> LatestChecksAsync(int count, string supersededMarker, CancellationToken ct) =>
        // The sweep archives canceled notes as Check events. Expectation audits use the same type.
        // Exclude both before Take so neither displaces a result, including a digest-only miss.
        db.AgentTaskEvents.AsNoTracking().Where(e => e.Type == AgentTaskEventType.Check
                && !e.Detail.StartsWith(supersededMarker)
                && !e.Detail.StartsWith("[expectation-"))
            .OrderByDescending(e => e.At).ThenByDescending(e => e.Id).Take(count)
            .Select(e => new AttentionCheckEventRow(e.AgentTaskId, e.Detail, e.At))
            .ToListAsync(ct);

    public Task<List<StandingSpecialistHealth>> ListUnhealthySpecialistsAsync(CancellationToken ct) =>
        db.StandingSpecialistHealths.AsNoTracking()
            .Where(h => h.Status != StandingSpecialistHealthStatus.Healthy
                && h.Status != StandingSpecialistHealthStatus.Disabled)
            .ToListAsync(ct);

    public Task<bool> AgentIsAlwaysOnAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AnyAsync(a => a.Id == agentId && a.AlwaysOn, ct);

    public Task<bool> SpecialistRoutingDisabledAsync(Guid agentId, CancellationToken ct) =>
        db.StandingSpecialistRoutings.AnyAsync(r => r.AgentId == agentId && !r.Enabled, ct);

    public Task<bool> SpecialistSupervisionBlockedAsync(Guid agentId, CancellationToken ct) =>
        db.AgentSupervisionStates.AnyAsync(s => s.AgentId == agentId
            && (s.Suspended || s.LivenessLatchedAt != null || s.HerdrFailureHeldAt != null), ct);

    public Task<List<CheckCompactionRecovery>> ListUnresolvedCompactionRecoveriesAsync(CancellationToken ct) =>
        db.CheckCompactionRecoveries.AsNoTracking()
            .Where(r => CheckCompactionRecoveryStates.Unresolved.Contains(r.State))
            .ToListAsync(ct);

    public Task<List<CapacityRecoveryWait>> ListExhaustedCapacityWaitsAsync(CancellationToken ct) =>
        db.CapacityRecoveryWaits.AsNoTracking()
            .Where(w => w.State == CapacityRecoveryWaitState.Exhausted)
            .ToListAsync(ct);

    public Task<List<Schedule>> ListMisfiredSchedulesAsync(
        DateTime stuckBefore, ScheduleFireOutcome[] misfireOutcomes, CancellationToken ct) =>
        db.Schedules.AsNoTracking()
            .Include(s => s.Agent)
            .Include(s => s.Card)
            .Where(s => s.Enabled
                && ((s.LastOutcome != null && misfireOutcomes.Contains(s.LastOutcome.Value))
                    || db.ScheduleFires.Any(f =>
                        f.ScheduleId == s.Id
                        && f.Outcome == ScheduleFireOutcome.Claimed
                        && f.CompletedAt == null
                        && f.ClaimedAt <= stuckBefore)))
            .ToListAsync(ct);

    public Task<ScheduleFire?> FindStuckScheduleFireAsync(Guid scheduleId, DateTime stuckBefore, CancellationToken ct) =>
        db.ScheduleFires.AsNoTracking()
            .Where(f => f.ScheduleId == scheduleId
                && f.Outcome == ScheduleFireOutcome.Claimed
                && f.CompletedAt == null
                && f.ClaimedAt <= stuckBefore)
            .OrderByDescending(f => f.FireNumber)
            .FirstOrDefaultAsync(ct);

    public Task<List<DelegationCapabilityEvent>> ListCapabilityEventsSinceAsync(DateTime since, CancellationToken ct) =>
        db.DelegationCapabilityEvents.AsNoTracking()
            .Where(e => e.At >= since)
            .OrderByDescending(e => e.At)
            .ToListAsync(ct);

    public Task<Dictionary<Guid, string>> LoadCapabilityNamesAsync(List<Guid> capabilityIds, CancellationToken ct) =>
        db.DelegationCapabilities.AsNoTracking()
            .Where(c => capabilityIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.Name, ct);

    public Task<List<AttentionOutlivedAgentRow>> ListOutlivedAgentCandidatesAsync(CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => !a.AlwaysOn
                && !a.IsPoolDelegate
                && (a.Status == AgentStatus.Running
                    || a.Status == AgentStatus.Idle
                    || a.Status == AgentStatus.Stopped
                    || a.Status == AgentStatus.Failed
                    || a.Status == AgentStatus.Disconnected)
                && !db.AgentTasks.Any(t => t.AgentId == a.Id
                    && (t.Status == AgentTaskStatus.Queued
                        || t.Status == AgentTaskStatus.Dispatched
                        || t.Status == AgentTaskStatus.Working
                        || t.Status == AgentTaskStatus.Blocked))
                && !db.ChatChannels.Any(ch => ch.AgentId == a.Id))
            .Select(a => new AttentionOutlivedAgentRow(
                a.Id, a.Name, a.Status, a.WorkingDirectory, a.BoardId, a.PersistentSessionId, a.CreatedAt, a.UpdatedAt))
            .ToListAsync(ct);

    public Task<List<AttentionProjectPathRow>> ListProjectPathsAsync(CancellationToken ct) =>
        db.Projects.AsNoTracking()
            .Select(p => new AttentionProjectPathRow(p.Id, p.LocalRepositoryPath))
            .ToListAsync(ct);

    public Task<List<Guid>> ListLiveCardProjectIdsAsync(CancellationToken ct) =>
        db.Cards.AsNoTracking()
            .Where(c => c.ArchivedAt == null)
            .Select(c => c.Board.ProjectId)
            .Distinct()
            .ToListAsync(ct);

    public Task<List<Guid>> ListRunningSessionIdsAsync(List<Guid> sessionIds, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => sessionIds.Contains(s.Id) && s.Status == SessionStatus.Running)
            .Select(s => s.Id)
            .ToListAsync(ct);

    public Task<List<AttentionNewestTranscriptRow>> ListNewestTranscriptAtAsync(List<Guid> idleIds, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(e => idleIds.Contains(e.AgentSessionId))
            .GroupBy(e => e.AgentSessionId)
            .Select(g => new AttentionNewestTranscriptRow(g.Key, g.Max(e => e.Timestamp ?? e.CreatedAt)))
            .ToListAsync(ct);

    public Task<Dictionary<Guid, string>> LoadBoardNamesAsync(List<Guid> boardIds, CancellationToken ct) =>
        db.Boards.AsNoTracking()
            .Where(b => boardIds.Contains(b.Id))
            .ToDictionaryAsync(b => b.Id, b => b.Name, ct);

    public Task<List<Guid>> ListBoardsWithLiveCardsAsync(List<Guid> boardIds, CancellationToken ct) =>
        db.Cards.AsNoTracking()
            .Where(c => boardIds.Contains(c.BoardId) && c.ArchivedAt == null)
            .Select(c => c.BoardId)
            .Distinct()
            .ToListAsync(ct);

    public Task<List<AttentionBoardAgentCountRow>> CountAgentsPerBoardAsync(List<Guid> boardIds, CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.BoardId != null && boardIds.Contains(a.BoardId.Value))
            .GroupBy(a => a.BoardId!.Value)
            .Select(g => new AttentionBoardAgentCountRow(g.Key, g.Count()))
            .ToListAsync(ct);

    public Task<List<AttentionDisagreementSessionRow>> ListDisagreementSessionsAsync(List<Guid> ids, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => ids.Contains(s.Id))
            .Select(s => new AttentionDisagreementSessionRow(
                s.Id, s.Status, s.Cwd, s.DefinitionName, s.EndedAt, s.FailureReason))
            .ToListAsync(ct);

    public Task<List<AttentionStandingOwnerRow>> ListStandingSessionOwnersAsync(List<string> keys, CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.PersistentSessionId != null && keys.Contains(a.PersistentSessionId))
            .Select(a => new AttentionStandingOwnerRow(a.Id, a.Name, a.PersistentSessionId))
            .ToListAsync(ct);

    public Task<List<AttentionDelegateOwnerRow>> ListDelegateSessionOwnersAsync(List<Guid> ids, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentSessionId != null && ids.Contains(t.AgentSessionId!.Value) && t.AgentId != null)
            .Select(t => new AttentionDelegateOwnerRow(t.AgentSessionId!.Value, t.AgentId!.Value, t.AgentName))
            .ToListAsync(ct);

    public Task<List<AgentTask>> ListFamilyTasksAsync(List<Guid> rootIds, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => rootIds.Contains(t.RootTaskId)).ToListAsync(ct);

    public Task<List<AttentionCheckEventRow>> ListCheckEventsAsync(List<Guid> ids, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => ids.Contains(e.AgentTaskId) && e.Type == AgentTaskEventType.Check)
            .Select(e => new AttentionCheckEventRow(e.AgentTaskId, e.Detail, e.At))
            .ToListAsync(ct);

    public Task<List<AgentTaskSyncDebt>> ListOpenSyncDebtsAsync(CancellationToken ct) =>
        db.AgentTaskSyncDebts.AsNoTracking()
            .Where(d => d.State == AgentTaskSyncDebtState.Held || d.State == AgentTaskSyncDebtState.Pending)
            .ToListAsync(ct);

    public async Task<List<AttentionUnboundReviewRow>> ListUnboundReviewsAsync(DateTime cardlessSince, CancellationToken ct)
    {
        // An override can belong to another task. Choose the latest active finding before
        // checking its verdict so a newer Found or a rebind clears the warning.
        var active = StageOutcomeStore.ActiveQuery(db.StageOutcomes.AsNoTracking(), db)
            .Where(o => o.Stage == OrchestrationStage.Review);
        var reviews = from task in db.AgentTasks.AsNoTracking()
                      where task.Status == AgentTaskStatus.Succeeded && task.Role == AgentTaskRole.Review
                          && task.Stage == OrchestrationStage.Review
                      from current in active.Where(o => o.StageTaskId == task.Id)
                          .OrderByDescending(o => o.RecordedAt).ThenByDescending(o => o.Id)
                          .Select(o => new { o.Id, o.RecordedAt, o.Source, o.Outcome, o.ReviewedSourceSha, o.SubjectTaskId }).Take(1)
                      select new
                      {
                          task.Id, task.CardId, task.CompletedAt, task.Title, Finding = current,
                          Subject = task.ReviewSubjectTaskId ?? current.SubjectTaskId ?? task.FollowUpOfTaskId,
                      };
        var unbound = await (from review in reviews
                let finding = review.Finding
                join linked in db.Cards.AsNoTracking() on review.CardId equals linked.Id into cards
                from card in cards.DefaultIfEmpty()
                where finding.Source == StageOutcomeSource.Delegate && finding.Outcome == StageOutcomeKind.Clean
                    && finding.ReviewedSourceSha == null
                where review.CardId == null
                    ? (review.CompletedAt ?? finding.RecordedAt) >= cardlessSince
                    : card != null && card.ArchivedAt == null
                        && card.Status != CardStatus.Done && card.Status != CardStatus.Canceled
                select new
                {
                    Row = new AttentionUnboundReviewRow(review.Id, finding.Id, review.CardId,
                        card == null ? null : card.BoardId, review.Title, finding.RecordedAt),
                    review.Subject,
                    At = review.CompletedAt ?? finding.RecordedAt,
                }).ToListAsync(ct);

        // A correlated Any ranks the entire outcome history once per warning. Rank once for the batch.
        var cardIds = unbound.Where(u => u.Row.CardId != null).Select(u => u.Row.CardId!.Value).Distinct().ToArray();
        if (cardIds.Length == 0) return unbound.Select(u => u.Row).ToList();
        var earliest = unbound.Min(u => u.At);
        var verdicts = await reviews
            .Where(r => r.CardId != null && cardIds.Contains(r.CardId.Value) && r.CompletedAt > earliest
                && r.Finding.ReviewedSourceSha != null
                && (r.Finding.Outcome == StageOutcomeKind.Clean || r.Finding.Outcome == StageOutcomeKind.Found))
            .GroupBy(r => new { Card = r.CardId!.Value, r.Subject })
            .Select(g => new { g.Key.Card, g.Key.Subject, At = g.Max(r => r.CompletedAt!.Value) })
            .ToListAsync(ct);

        // Legacy Reviews with no subject can match any subject on the card. Known subjects must agree.
        var byCard = verdicts.GroupBy(v => v.Card).ToDictionary(g => g.Key, g => g.Max(v => v.At));
        var bySubject = verdicts.ToDictionary(v => (v.Card, v.Subject), v => v.At);
        return unbound.Where(u => u.Row.CardId is not Guid card || (u.Subject == null
                ? byCard.GetValueOrDefault(card) <= u.At
                : bySubject.GetValueOrDefault((card, u.Subject)) <= u.At
                    && bySubject.GetValueOrDefault((card, null)) <= u.At))
            .Select(u => u.Row).ToList();
    }
}
