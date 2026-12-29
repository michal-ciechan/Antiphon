using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Read-only board snapshot. Does not tick dispatch, run git, or touch a repository journal. CARD-1729 Phase 9: the
/// reads go through <see cref="IExpectationSnapshotStore"/>.
/// </summary>
public sealed class ExpectationSnapshotReader
{
    private readonly IExpectationSnapshotStore _store;
    private readonly DelegationSettings _delegation;
    private readonly SupervisionSettings _supervision;
    private readonly ExpectationTimingSettings _timing;
    private readonly RetentionSettings _retention;
    private readonly LandingSettings _landing;

    public ExpectationSnapshotReader(
        IExpectationSnapshotStore store, DelegationSettings? delegation = null, SupervisionSettings? supervision = null,
        ExpectationTimingSettings? timing = null, RetentionSettings? retention = null,
        LandingSettings? landing = null)
    {
        _store = store;
        _delegation = delegation ?? new DelegationSettings();
        _supervision = supervision ?? new SupervisionSettings();
        _timing = timing ?? new ExpectationTimingSettings();
        _retention = retention ?? new RetentionSettings();
        _landing = landing ?? new LandingSettings();
    }

    public async Task<ExpectationSnapshot> ReadAsync(
        ExpectationDirectiveSettings directive,
        string configDigest,
        DateTime asOf,
        ExpectationProbeInput probes,
        CancellationToken ct)
    {
        asOf = SpecifyUtc(asOf);
        var active = ExpectationDirectiveActivity.HasEffects(
            new ExpectationWatchdogSettings { Enabled = true, Directives = [directive] },
            directive,
            new DateTimeOffset(asOf, TimeSpan.Zero));
        if (probes.Unavailable)
        {
            return new ExpectationSnapshot
            {
                AsOf = asOf,
                DirectiveActive = active,
                ProbeUnknown = true,
                ProbeError = probes.Error ?? "probe unavailable",
            };
        }

        var board = await _store.FindBoardAsync(directive.BoardId, ct);
        if (board is null)
        {
            return new ExpectationSnapshot
            {
                AsOf = asOf,
                DirectiveActive = false,
                ProbeUnknown = true,
                ProbeError = "board not found",
            };
        }

        if (board.ArchivedAt is not null)
        {
            return new ExpectationSnapshot
            {
                AsOf = asOf,
                DirectiveActive = false,
            };
        }

        var scope = new ExpectationScopeContext(board.Id, board.ProjectId, directive.AgentId);
        var windowStart = asOf - TimeSpan.FromMinutes(_timing.QueuedMinutes);
        var cardBindings = await _store.ListCardBindingsAsync(board.Id, board.ProjectId, ct);
        var cardById = cardBindings.ToDictionary(card => card.Id);
        var cardIds = cardById.Keys.ToList();

        var loaded = await _store.ListScopedTasksAsync(cardIds, board.ProjectId, windowStart, asOf, ct);

        var parentIds = loaded
            .Where(task => task.CardId is null && task.ParentSessionId is not null)
            .Select(task => task.ParentSessionId!.Value)
            .Distinct()
            .ToList();
        var parents = parentIds.Count == 0
            ? new Dictionary<Guid, Guid?>()
            : await _store.MapStandingAgentsAsync(parentIds, ct);

        var included = new List<ScopedTask>();
        var ambiguous = 0;
        foreach (var task in loaded)
        {
            Guid? cardBoard = null;
            Guid? cardProject = null;
            if (task.CardId is Guid cardId && cardById.TryGetValue(cardId, out var binding))
            {
                cardBoard = binding.BoardId;
                cardProject = binding.ProjectId;
            }

            Guid? standing = null;
            var sessionKnown = false;
            if (task.ParentSessionId is Guid parentId && parents.TryGetValue(parentId, out var owner))
            {
                sessionKnown = true;
                standing = owner;
            }

            var decision = ExpectationScope.Decide(
                new ExpectationTaskScopeFacts(cardBoard, task.ProjectId, cardProject, standing, sessionKnown),
                scope);
            if (decision == ExpectationScopeDecision.AmbiguousUnbound)
                ambiguous++;
            if (decision != ExpectationScopeDecision.Included)
                continue;
            included.Add(new ScopedTask(task, ExpectationRepository.For(task.RepoPath, board.Id)));
        }

        var throughput = included.Where(task => !AgentTaskRoles.IsSpecialist(task.Row.Role)).ToList();
        var watchIds = throughput.Select(task => task.Row.Id).ToList();
        var events = watchIds.Count == 0
            ? []
            : await _store.ListStintEventsAsync(watchIds, asOf, ct);

        DateTime? lastDispatch = null;
        foreach (var row in events)
        {
            if (row.Type != AgentTaskEventType.Dispatched)
                continue;
            if (lastDispatch is null || row.At > lastDispatch)
                lastDispatch = row.At;
        }

        var queued = new List<ExpectationQueuedTask>();
        foreach (var task in throughput.Where(task => task.Row.Status == AgentTaskStatus.Queued))
        {
            var taskEvents = events.Where(row => row.TaskId == task.Row.Id).ToList();
            var stint = ExpectationQueueStint.Start(
                SpecifyUtc(task.Row.CreatedAt),
                taskEvents.Select(row => new ExpectationStintEvent(row.Type, SpecifyUtc(row.At))));
            var hold = taskEvents
                .Where(row =>
                    (row.Type is AgentTaskEventType.Held or AgentTaskEventType.HeldAged)
                    && SpecifyUtc(row.At) >= stint)
                .OrderByDescending(row => row.At)
                .ThenByDescending(row => row.Id)
                .FirstOrDefault();
            ExpectationHoldClass? holdClass = hold is null
                ? null
                : DispatchHoldDetails.Classify(
                    hold.Detail,
                    asOf,
                    DispatchHoldDetails.HealthyVerificationLimit(_landing.BuildSlotWaitMinutes)).Class;
            if (holdClass is null
                && probes.Runners.TryGetValue(ExpectationSubjects.RunnerKey(task.Row.RunnerId), out var runnerProbe))
            {
                holdClass = runnerProbe.Available switch
                {
                    null => ExpectationHoldClass.Unknown,
                    false => ExpectationHoldClass.RunnerUnavailable,
                    _ => null,
                };
            }

            var holdDetail = hold?.Detail;
            if (holdClass is ExpectationHoldClass.RepositoryFenced or ExpectationHoldClass.RepositoryOwnerUnknown)
            {
                var journalDetail = probes.Journals is { } journals
                    && journals.TryGetValue(task.RepositoryScope, out var journal)
                    ? $"journal read-only alive={journal.Alive} dead={journal.Dead} unknown={journal.Unknown} as-of={journal.AsOf:O}"
                    : "journal health unobserved; inspect read-only";
                holdDetail = string.IsNullOrWhiteSpace(holdDetail)
                    ? journalDetail : holdDetail + "; " + journalDetail;
            }

            queued.Add(new ExpectationQueuedTask
            {
                TaskId = task.Row.Id,
                RunnerId = task.Row.RunnerId,
                RepositoryScope = task.RepositoryScope,
                StintStartedAt = stint,
                HoldClass = holdClass,
                HoldDetail = holdDetail,
                HoldObservedAt = hold is null ? null : SpecifyUtc(hold.At),
                RemotePrepared = task.Row.RemotePrepared,
            });
        }

        var state = await _store.FindWatchStateAsync(directive.Id, ct);
        var configChanged = state is not null && !string.Equals(state.ConfigDigest, configDigest, StringComparison.Ordinal);
        var episodes = (await _store.ListOpenEpisodesAsync(directive.Id, configDigest, ct))
            .Select(row => new ExpectationOpenEpisode
            {
                Kind = row.Kind,
                SubjectKey = row.SubjectKey,
                FirstObservedAt = row.FirstObservedAt,
                Evidence = row.Evidence,
            })
            .ToList();

        var lanes = new List<ExpectationLaneSnapshot>();
        foreach (var target in directive.Targets ?? [])
        {
            var key = ExpectationSubjects.RunnerKey(target.RunnerId);
            var matching = throughput.Where(task =>
                ExpectationSubjects.SameRunner(task.Row.RunnerId, target.RunnerId)).ToList();
            var subject = ExpectationSubjects.Capacity(directive.Id, target.RunnerId);
            var deficit = episodes.FirstOrDefault(row =>
                row.Kind == ExpectationEpisodeKind.CapacityDeficit && row.SubjectKey == subject);
            lanes.Add(new ExpectationLaneSnapshot
            {
                RunnerId = string.IsNullOrWhiteSpace(target.RunnerId) ? null : target.RunnerId.Trim(),
                Target = target.InFlightTarget,
                Running = matching.Count(task =>
                    task.Row.Status is AgentTaskStatus.Dispatched or AgentTaskStatus.Working),
                Queued = matching.Count(task => task.Row.Status == AgentTaskStatus.Queued),
                Blocked = matching.Count(task => task.Row.Status == AgentTaskStatus.Blocked),
                ObservationKnown = !probes.Runners.TryGetValue(key, out var laneProbe)
                    || laneProbe.Available is not null,
                DeficitSince = configChanged ? null : deficit?.FirstObservedAt,
                RunningTaskIds = matching
                    .Where(task => task.Row.Status is AgentTaskStatus.Dispatched or AgentTaskStatus.Working)
                    .Select(task => task.Row.Id)
                    .ToList(),
                QueuedTaskIds = matching
                    .Where(task => task.Row.Status == AgentTaskStatus.Queued)
                    .Select(task => task.Row.Id)
                    .ToList(),
            });
        }

        var backlog = await ReadBacklogAsync(board.Id, ct);
        var inFlight = await ReadInFlightAsync(throughput.Select(task => task.Row).ToList(), asOf, probes, ct);
        var reasons = queued
            .Where(task => task.HoldClass == ExpectationHoldClass.OrdinaryWait)
            .Select(task => DispatchHoldDetails.Reason(task.HoldDetail))
            .ToList();
        var lands = reasons.Any(reason => DispatchHoldDetails.LandHolder(reason) is not null)
            ? await ReadLandsAsync(ct)
            : Array.Empty<ExpectationLandProgress>();
        var (capCount, capOccupants) = reasons.Any(reason => DispatchHoldDetails.ConcurrencyCapLimit(reason) is not null)
            ? await ReadCapOccupantsAsync(asOf, probes, ct)
            : (0, Array.Empty<ExpectationInFlightTask>());
        var notes = await ReadNotesAsync(directive.AgentId, configChanged ? null : state, asOf, ct);
        var unobservedNotes = await ReadUnobservedNoteSubjectsAsync(
            directive.Id, directive.AgentId, episodes, notes.CheckedIds, ct);
        return new ExpectationSnapshot
        {
            AsOf = asOf,
            DirectiveActive = active,
            ConfigChanged = configChanged,
            RepositoryScope = ExpectationRepository.For(null, board.Id),
            LastScopedDispatchAt = lastDispatch is null ? null : SpecifyUtc(lastDispatch.Value),
            EligibleBacklog = backlog.Count,
            BacklogCandidateIds = backlog,
            AmbiguousUnboundExcluded = ambiguous,
            IncludedTaskIds = throughput.Select(task => task.Row.Id).ToList(),
            Queued = queued,
            Lanes = lanes,
            Admission = Admission(directive, probes, asOf),
            OpenEpisodes = episodes,
            InFlight = inFlight,
            Notes = notes.Rows,
            NoteCoverageIncomplete = notes.Incomplete,
            CheckedNoteIds = notes.CheckedIds,
            UnobservedNoteSubjects = unobservedNotes,
            NextNoteOutboxCursorAt = notes.OutboxAt,
            NextNoteOutboxCursorId = notes.OutboxId,
            NextNoteQueueCursorAt = notes.QueueAt,
            NextNoteQueueCursorId = notes.QueueId,
            Lands = lands,
            LandProgressWindow = TimeSpan.FromSeconds(_delegation.LandWarningSeconds),
            CapOccupantCount = capCount,
            CapOccupants = capOccupants,
        };
    }

    private async Task<IReadOnlyList<Guid>> ReadBacklogAsync(Guid boardId, CancellationToken ct)
    {
        var cards = await _store.ListBacklogCardsAsync(boardId, ct);
        if (cards.Count == 0)
            return [];

        var cardIds = cards.Select(card => card.Id).ToList();
        var liveCardIds = await _store.ListLiveSessionCardIdsAsync(cardIds, ct);
        var openCardIds = await _store.ListOpenTaskCardIdsAsync(cardIds, ct);
        var live = liveCardIds.ToHashSet();
        var open = openCardIds.ToHashSet();
        return cards
            .Where(card => card.AssignedAgentId is null
                && card.OwnerSessionId is null
                && card.AutoDispatchHeldAt is null
                && !BoardService.NeedsHumanReview(card)
                && !live.Contains(card.Id)
                && !open.Contains(card.Id))
            .Select(card => card.Id)
            .ToList();
    }

    /// <summary>
    /// Dispatched/Working scoped tasks with no report. A null binding, a missing row, or a runner
    /// answer that the session is gone is Missing; an unreachable runner is Unknown. Live sessions
    /// get the existing progress-stall verdict, with its thresholds, workspace arm and working rule.
    /// Watchdog Check events never count as activity.
    /// </summary>
    private async Task<IReadOnlyList<ExpectationInFlightTask>> ReadInFlightAsync(
        IReadOnlyList<ExpectationTaskRow> scoped,
        DateTime asOf,
        ExpectationProbeInput probes,
        CancellationToken ct)
    {
        var rows = scoped
            .Where(task => task.Status is AgentTaskStatus.Dispatched or AgentTaskStatus.Working
                && task.DispatchedAt is not null
                && !task.HasReport)
            .ToList();
        if (rows.Count == 0)
            return [];

        var taskIds = rows.Select(task => task.Id).ToList();
        var sessionIds = rows.Where(task => task.AgentSessionId is not null)
            .Select(task => task.AgentSessionId!.Value)
            .Distinct()
            .ToList();
        var sessions = sessionIds.Count == 0
            ? new Dictionary<Guid, SessionStatus>()
            : await _store.MapSessionStatusesAsync(sessionIds, ct);
        var taskActivity = await _store.MapLastTaskActivityAsync(taskIds, asOf, ct);
        var transcriptActivity = sessionIds.Count == 0
            ? new Dictionary<Guid, DateTime>()
            : await _store.MapLastTranscriptActivityAsync(sessionIds, ct);

        var results = new List<ExpectationInFlightTask>(rows.Count);
        foreach (var task in rows)
        {
            var dispatched = SpecifyUtc(task.DispatchedAt!.Value);
            var last = dispatched;
            if (taskActivity.TryGetValue(task.Id, out var eventAt) && SpecifyUtc(eventAt) > last)
                last = SpecifyUtc(eventAt);
            if (task.AgentSessionId is Guid bound
                && transcriptActivity.TryGetValue(bound, out var transcriptAt)
                && SpecifyUtc(transcriptAt) > last)
            {
                last = SpecifyUtc(transcriptAt);
            }

            var state = SessionState(task, sessions, probes);
            string? stall = null;
            if (state == ExpectationSessionState.Live)
            {
                WorkspaceProgressArmOrNull(probes, task.Id, out var arm);
                var verdict = await TaskProgressPolicy.EvaluateAsync(
                    _store.Progress,
                    new AgentTask { Id = task.Id, AgentSessionId = task.AgentSessionId, DispatchedAt = dispatched },
                    asOf,
                    _delegation,
                    ct,
                    arm);
                stall = verdict?.Summary;
            }

            results.Add(new ExpectationInFlightTask
            {
                TaskId = task.Id,
                AgentSessionId = task.AgentSessionId,
                RunnerId = task.RunnerId,
                DispatchedAt = dispatched,
                LastActivityAt = last,
                SessionState = state,
                ProgressStall = stall,
            });
        }

        return results;
    }

    /// <summary>Every pending land request with its own progress clock. Few rows; matched in the policy.</summary>
    private async Task<IReadOnlyList<ExpectationLandProgress>> ReadLandsAsync(CancellationToken ct)
    {
        var rows = await _store.ListPendingLandsAsync(ct);
        return rows
            .Select(request => new ExpectationLandProgress
            {
                RequestId = request.Id,
                TaskId = request.TaskId,
                State = request.State,
                LastProgressAt = SpecifyUtc(request.LastProgressAt),
            })
            .ToList();
    }

    /// <summary>
    /// The dispatcher's counted local cap population (AgentTaskDispatcher's <c>active</c> query),
    /// board-wide because the cap is, with the same progress facts as scoped in-flight work.
    /// </summary>
    private async Task<(int Count, IReadOnlyList<ExpectationInFlightTask> Occupants)> ReadCapOccupantsAsync(
        DateTime asOf, ExpectationProbeInput probes, CancellationToken ct)
    {
        var rows = await _store.ListCapOccupantsAsync(ct);
        return (rows.Count, await ReadInFlightAsync(rows, asOf, probes, ct));
    }

    private static void WorkspaceProgressArmOrNull(
        ExpectationProbeInput probes, Guid taskId, out Dtos.WorkspaceProgressArm? arm)
    {
        arm = null;
        if (probes.Workspace is { } workspace && workspace.TryGetValue(taskId, out var found))
            arm = found;
    }

    private static ExpectationSessionState SessionState(
        ExpectationTaskRow task, IReadOnlyDictionary<Guid, SessionStatus> sessions, ExpectationProbeInput probes)
    {
        if (task.AgentSessionId is not Guid sessionId)
            return ExpectationSessionState.Missing;
        if (probes.Runners.TryGetValue(ExpectationSubjects.RunnerKey(task.RunnerId), out var availability)
            && availability.Available is null)
            return ExpectationSessionState.Unknown;
        if (!sessions.TryGetValue(sessionId, out var status))
            return ExpectationSessionState.Missing;
        if (status is SessionStatus.Stopped or SessionStatus.Failed)
            return ExpectationSessionState.Terminal;
        if (probes.Sessions is { } answers && answers.TryGetValue(sessionId, out var answer))
        {
            return answer.Live switch
            {
                null => ExpectationSessionState.Unknown,
                false => ExpectationSessionState.Missing,
                true => ExpectationSessionState.Live,
            };
        }

        if (probes.Runners.TryGetValue(ExpectationSubjects.RunnerKey(task.RunnerId), out var runner)
            && runner.Available is null)
        {
            return ExpectationSessionState.Unknown;
        }

        return ExpectationSessionState.Live;
    }

    /// <summary>
    /// Non-legacy caller notes to sessions the standing agent owns, not yet Confirmed or
    /// NotRequired. A note is excluded only by CARD-0641's own receipt (<c>LandNoteReceipt</c>):
    /// its keyed queue row was typed into the same destination, and a prompt above that row's
    /// delivery floor carries the complete expected text. A prompt that merely quotes the body,
    /// before or without that delivery, leaves the debt open. This read never settles or resends
    /// the note (CARD-0641 owns that).
    /// </summary>
    private sealed record NotePage(IReadOnlyList<ExpectationNoteDebt> Rows, bool Incomplete,
        IReadOnlySet<Guid> CheckedIds,
        DateTime? OutboxAt, Guid? OutboxId, DateTime? QueueAt, Guid? QueueId);

    private async Task<IReadOnlySet<string>> ReadUnobservedNoteSubjectsAsync(
        string directiveId, Guid agentId, IReadOnlyList<ExpectationOpenEpisode> episodes,
        IReadOnlySet<Guid> checkedIds, CancellationToken ct)
    {
        var prefix = "note:" + directiveId.Trim() + ":";
        var candidates = episodes
            .Where(episode => episode.Kind == ExpectationEpisodeKind.UndeliveredNote
                && episode.SubjectKey.StartsWith(prefix, StringComparison.Ordinal)
                && Guid.TryParse(episode.SubjectKey.AsSpan(prefix.Length), out _))
            .Select(episode => (episode.SubjectKey, Id: Guid.Parse(episode.SubjectKey.AsSpan(prefix.Length))))
            .Where(episode => !checkedIds.Contains(episode.Id))
            .ToList();
        if (candidates.Count == 0)
            return new HashSet<string>(StringComparer.Ordinal);

        var ids = candidates.Select(episode => episode.Id).ToList();
        // A missing page row is only unknown while it still belongs to a debt-eligible source.
        // Confirmed or canceled outbox notes, and canceled queue notes, must be allowed through the clear gap.
        var outboxIds = await _store.ListEligibleOutboxNoteIdsAsync(ids, agentId, ct);
        var queueIds = await _store.ListEligibleQueueNoteIdsAsync(ids, agentId, ct);
        var eligibleIds = outboxIds.Concat(queueIds).ToHashSet();
        return candidates.Where(episode => eligibleIds.Contains(episode.Id))
            .Select(episode => episode.SubjectKey).ToHashSet(StringComparer.Ordinal);
    }

    private async Task<NotePage> ReadNotesAsync(Guid agentId, ExpectationWatchState? state, DateTime asOf, CancellationToken ct)
    {
        const int pageSize = IExpectationSnapshotStore.NotePageSize;
        var outboxCursor = state?.NoteOutboxCursorAt;
        var outboxCursorId = state?.NoteOutboxCursorId;
        var rows = await _store.ListOutboxNotesAsync(agentId, outboxCursor, outboxCursorId, ct);
        var outboxMore = rows.Count > pageSize;
        if (outboxMore) rows.RemoveAt(pageSize);
        var queueIds = rows.Where(row => row.QueueMessageId is not null)
            .Select(row => row.QueueMessageId!.Value)
            .ToList();
        var queue = queueIds.Count == 0
            ? new Dictionary<Guid, ExpectationQueueRow>()
            : await _store.MapQueueRowsAsync(queueIds, ct);

        var results = new List<ExpectationNoteDebt>(rows.Count);
        foreach (var row in rows)
        {
            ExpectationQueueRow? keyed = row.QueueMessageId is Guid queueId && queue.TryGetValue(queueId, out var found)
                ? found
                : null;
            if (await IsReceivedAsync(row, keyed, ct))
                continue;
            results.Add(new ExpectationNoteDebt
            {
                NotificationId = row.Id,
                TaskId = row.TaskId,
                Kind = row.Kind,
                State = row.State,
                CreatedAt = SpecifyUtc(row.CreatedAt),
                ParentSessionId = row.ParentSessionId,
                LastErrorCode = row.LastErrorCode,
                QueueStatus = keyed?.Status,
            });
        }

        // Older completion/question and Check producers can own a caller obligation directly in
        // SessionQueuedMessages. A linked land row remains one obligation under its outbox ID.
        var linkedIds = rows.Select(row => row.Id).ToHashSet();
        var linkedQueueIds = rows.Where(row => row.QueueMessageId is not null)
            .Select(row => row.QueueMessageId!.Value).ToHashSet();
        foreach (var row in rows.Where(row => row.HasCompletionSnapshot))
        {
            var delivery = TaskCompletionNotification.TryReadDelivery(row.CompletionDeliveryJson);
            if (delivery is not null)
                linkedQueueIds.UnionWith(delivery.MemberQueueIds);
        }
        var queueCursor = state?.NoteQueueCursorAt;
        var queueCursorId = state?.NoteQueueCursorId;
        var queueOnly = await _store.ListQueueNotesAsync(agentId, queueCursor, queueCursorId, ct);
        var queueMore = queueOnly.Count > pageSize;
        if (queueMore) queueOnly.RemoveAt(pageSize);
        var checkedIds = rows.Select(row => row.Id).Concat(queueOnly.Select(row => row.Id)).ToHashSet();
        var pruneCutoff = asOf.AddDays(-_retention.TranscriptRetentionDays);
        var oldSentSessions = queueOnly.Where(message => _retention.TranscriptRetentionDays > 0
                && message.Status == QueuedMessageStatus.Sent
                && message.LastDeliveryStartedAt < pruneCutoff)
            .Select(message => message.AgentSessionId).Distinct().ToList();
        var prunedSessions = oldSentSessions.Count == 0 ? new HashSet<Guid>()
            : (await _store.ListPrunedSessionIdsAsync(oldSentSessions, pruneCutoff, ct)).ToHashSet();
        // Completion producers can link several queue members through their delivery snapshot.
        // Deduplicate against those links even when the outbox cursor is on a different page.
        var pageTaskIds = queueOnly.Where(message => message.SourceTaskId is not null)
            .Select(message => message.SourceTaskId!.Value).Distinct().ToList();
        if (pageTaskIds.Count > 0)
        {
            var completionLinks = await _store.ListCompletionDeliveryJsonAsync(pageTaskIds, ct);
            foreach (var json in completionLinks)
            {
                var delivery = TaskCompletionNotification.TryReadDelivery(json);
                if (delivery is not null)
                    linkedQueueIds.UnionWith(delivery.MemberQueueIds);
            }
        }
        foreach (var message in queueOnly)
        {
            if (linkedQueueIds.Contains(message.Id))
                continue;
            if (message.SourceLandNotificationId is Guid linked && linkedIds.Contains(linked))
                continue;
            if (message.SourceLandNotificationId is not null)
                continue;
            if (message.Origin == QueuedMessageOrigin.Delegation
                && string.IsNullOrWhiteSpace(message.NoteHeader))
                continue;
            if (message.Origin == QueuedMessageOrigin.Check
                && (!AgentTaskCheckService.TryParseCheckConversationKey(message.ConversationKey, out var checkTask)
                    || checkTask != message.SourceTaskId))
                continue;
            // LateConfirmed is persisted only after a complete UserPrompt matched this keyed
            // attempt. It remains proof after retention removes a stopped session's transcript.
            if (message.Status == QueuedMessageStatus.Sent
                && (message.DeliveryVerdict == DeliveryVerdict.LateConfirmed
                    || prunedSessions.Contains(message.AgentSessionId)))
                continue;
            if (message.DeliveryAttempts > 0)
            {
                var typed = Antiphon.Agents.Pty.PtyInputEncoding.NormalizeBody(message.Body.Trim());
                var prompts = await _store.ListReceiptPromptTextsAsync(new ExpectationReceiptQuery(
                    message.AgentSessionId, true, LandNotificationKind.TaskCompletion,
                    message.LastDeliveryBaselineSequence, message.LastDeliveryStartedAt,
                    _supervision.DeliveryVerification.UnobservableBaselineConfirmClockToleranceSeconds), ct);
                if (prompts is not null && prompts
                    .Any(body => body is not null && LandNoteReceiptMatch.IsReceipt(typed, body)))
                    continue;
            }

            results.Add(new ExpectationNoteDebt
            {
                NotificationId = message.Id,
                TaskId = message.SourceTaskId!.Value,
                Kind = message.Origin == QueuedMessageOrigin.Check
                    ? LandNotificationKind.LegacyCheckNote : LandNotificationKind.TaskCompletion,
                State = message.Status == QueuedMessageStatus.Sent
                    ? LandNotificationState.AwaitingReceipt : LandNotificationState.Queued,
                CreatedAt = SpecifyUtc(message.CreatedAt),
                ParentSessionId = message.AgentSessionId,
                QueueStatus = message.Status,
            });
        }

        return new NotePage(results, outboxMore || queueMore || outboxCursor is not null || queueCursor is not null,
            checkedIds,
            outboxMore ? rows.LastOrDefault()?.CreatedAt : null,
            outboxMore ? rows.LastOrDefault()?.Id : null,
            queueMore ? queueOnly.LastOrDefault()?.CreatedAt : null,
            queueMore ? queueOnly.LastOrDefault()?.Id : null);
    }

    /// <summary>
    /// CARD-0641's receipt, read-only: the reconciler's expected text (the frozen wire rendering
    /// for a profiled completion, else the immutable body), destination, kinds and floor.
    /// </summary>
    private async Task<bool> IsReceivedAsync(ExpectationNoteRow row, ExpectationQueueRow? keyed, CancellationToken ct)
    {
        if (row.ParentSessionId is not Guid session
            || keyed is null
            || keyed.AgentSessionId != session
            || keyed.DeliveryAttempts <= 0)
            return false;

        if (row.Kind == LandNotificationKind.ProviderInputWait)
        {
            var generation = await _store.FindSessionStartedAtAsync(session, ct);
            if (keyed.LastDeliveryGeneration is not DateTime delivered || generation is not DateTime current
                || !SessionGeneration.Equal(delivered, current)) return false;
        }
        var expected = row.Body;
        TaskCompletionNotification.Delivery? rendering = null;
        if (row.Kind == LandNotificationKind.TaskCompletion && row.HasCompletionSnapshot)
        {
            rendering = TaskCompletionNotification.TryReadDelivery(row.CompletionDeliveryJson);
            if (rendering is null || !rendering.MemberQueueIds.Contains(keyed.Id))
                return false;
            expected = rendering.WireText;
        }

        var texts = await _store.ListReceiptPromptTextsInOrderAsync(new ExpectationReceiptQuery(
            session,
            row.IsLegacy,
            row.Kind,
            keyed.LastDeliveryBaselineSequence,
            keyed.LastDeliveryStartedAt,
            _supervision.DeliveryVerification.UnobservableBaselineConfirmClockToleranceSeconds), ct);
        if (texts is null)
            return false;
        if (!texts.Any(text => LandNoteReceiptMatch.IsReceipt(expected, text))
            && (rendering is not null || !await IsPointerReceivedAsync(row, keyed.Id, session, texts, ct)))
            return false;
        return rendering?.SpillPath is not { } spillPath
            || await AgentTaskLandNotificationService.FileHasSha256Async(spillPath, rendering.SpillSha256, ct);
    }

    /// <summary>CARD-2871: over the typing limit the queue typed a pointer to the note's inbox file, not the note.</summary>
    private async Task<bool> IsPointerReceivedAsync(
        ExpectationNoteRow note, Guid queueId, Guid session, List<string> texts, CancellationToken ct)
    {
        if (texts.Count == 0 || await _store.FindQueuedMessageAsync(queueId, ct) is not { } typed
            || !OwnedSpillPointer.Is(typed)
            || !texts.Any(text => LandNoteReceiptMatch.IsReceipt(typed.Body, text)))
            return false;
        return await OwnedSpillPointer.LeadsToAsync(typed, note.Body, note.ContentDigest,
            await _store.FindSessionAsync(session, ct), ct);
    }

    private static List<ExpectationAdmissionCandidate> Admission(
        ExpectationDirectiveSettings directive, ExpectationProbeInput probes, DateTime asOf)
    {
        var settings = probes.QuotaSettings ?? new SubscriptionQuotaGateSettings();
        var results = new List<ExpectationAdmissionCandidate>();
        foreach (var target in directive.Targets ?? [])
        {
            foreach (var candidate in target.Candidates ?? [])
            {
                var probe = probes.Candidates.FirstOrDefault(row =>
                    ExpectationSubjects.SameRunner(row.RunnerId, target.RunnerId)
                    && row.AgentKind == candidate.AgentKind
                    && row.ModelLevel == candidate.ModelLevel
                    && string.Equals(
                        (row.SubscriptionKey ?? string.Empty).Trim(),
                        (candidate.SubscriptionKey ?? string.Empty).Trim(),
                        StringComparison.Ordinal));
                var state = probe is null
                    ? ExpectationAdmissionState.Unknown
                    : ExpectationAdmission.Classify(probe.Sample, probe.SampleKnown, probe.ModelHeld, settings, asOf);
                results.Add(new ExpectationAdmissionCandidate
                {
                    RunnerId = target.RunnerId,
                    AgentKind = candidate.AgentKind,
                    ModelLevel = candidate.ModelLevel,
                    SubscriptionKey = candidate.SubscriptionKey,
                    State = state,
                });
            }
        }

        return results;
    }

    private static DateTime SpecifyUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private sealed record ScopedTask(ExpectationTaskRow Row, string RepositoryScope);
}
