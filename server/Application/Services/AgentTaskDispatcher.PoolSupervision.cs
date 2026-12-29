using System.Globalization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

public sealed partial class AgentTaskDispatcher
{
    /// <summary>
    /// CARD-1610. One Warning incident per pooled session generation while that generation is
    /// Working, taskless, and older than the pool TTL. Later sweeps update the observation.
    /// A known turn younger than the TTL does not create one. Unknown turn start is the first
    /// observation, never a backdate from <see cref="Agent.PoolIdleSince"/>.
    /// </summary>
    private async Task<int> RecordPooledWorkingPastTtlAsync(
        IReadOnlyList<Agent> pool,
        IReadOnlyDictionary<Guid, DateTime> sessionStartedAt,
        IReadOnlySet<Guid> liveSessionIds,
        IReadOnlyDictionary<Guid, bool> workingSessions,
        IReadOnlySet<Guid> busyAgentIds,
        IReadOnlySet<Guid> failedLiveSessionIds,
        IReadOnlyDictionary<Guid, DateTime> lastTranscript,
        DateTime now,
        CancellationToken ct)
    {
        var ttl = TimeSpan.FromMinutes(Math.Max(1, _settings.PoolIdleRetireMinutes));
        var candidates = new List<(Agent Agent, Guid SessionId, DateTime StartedAt)>();
        foreach (var agent in pool)
        {
            if (busyAgentIds.Contains(agent.Id))
                continue;
            if (!Guid.TryParse(agent.PersistentSessionId, out var sessionId))
                continue;
            if (!liveSessionIds.Contains(sessionId) || !workingSessions.GetValueOrDefault(sessionId))
                continue;
            if (failedLiveSessionIds.Contains(sessionId))
                continue;
            if (!sessionStartedAt.TryGetValue(sessionId, out var startedAt))
                continue;
            candidates.Add((agent, sessionId, startedAt));
        }

        if (candidates.Count == 0)
            return 0;

        var turns = await ReadCurrentTurnStartsAsync(candidates.Select(c => c.SessionId).ToList(), ct);
        var acted = 0;
        foreach (var (agent, sessionId, startedAt) in candidates)
        {
            turns.TryGetValue(sessionId, out var turn);
            var knownYoung = turn is DateTime start && AsUtc(now) - AsUtc(start) < ttl;
            var prefix = PooledWorkingEpisodePrefix(sessionId, startedAt);
            var existing = await FindPooledWorkingIncidentAsync(sessionId, prefix, ct);
            if (knownYoung && existing is null)
                continue;

            var message = PooledWorkingMessage(agent, sessionId, startedAt, turn, existing?.CreatedAt ?? now,
                lastTranscript, now);
            var reason = prefix + "|turn=" + (turn is DateTime known
                ? AsUtc(known).ToString("O", CultureInfo.InvariantCulture)
                : "unknown");
            var clippedReason = ColumnText.Clip(reason, AgentIncident.FailureReasonMaxLength);
            if (existing is null)
            {
                _store.Tasks.AddIncident(new AgentIncident
                {
                    Id = Guid.NewGuid(),
                    AgentId = agent.Id,
                    SessionId = sessionId,
                    Kind = AgentIncidentKind.PooledSessionWorkingPastTtl,
                    Severity = AlertSeverity.Warning,
                    Message = ColumnText.Clip(message, AgentIncident.MessageMaxLength),
                    FailureReason = clippedReason,
                    CreatedAt = now,
                });
            }
            else if (!string.Equals(existing.FailureReason, clippedReason, StringComparison.Ordinal))
            {
                existing.Message = ColumnText.Clip(message, AgentIncident.MessageMaxLength);
                existing.FailureReason = clippedReason;
                existing.Severity = AlertSeverity.Warning;
            }
            else
            {
                continue;
            }

            acted++;
        }

        return acted;
    }

    private async Task<AgentIncident?> FindPooledWorkingIncidentAsync(
        Guid sessionId, string prefix, CancellationToken ct)
    {
        return await _store.FindPooledWorkingIncidentAsync(sessionId, prefix + "|", ct);
    }

    private async Task<Dictionary<Guid, DateTime?>> ReadCurrentTurnStartsAsync(
        IReadOnlyCollection<Guid> sessionIds, CancellationToken ct)
    {
        var result = new Dictionary<Guid, DateTime?>();
        if (sessionIds.Count == 0)
            return result;
        var rows = await _store.ListTranscriptRowsAsync(sessionIds, ct);
        foreach (var group in rows.GroupBy(row => row.AgentSessionId))
        {
            long endSequence = 0;
            foreach (var row in group.OrderBy(row => row.Sequence))
            {
                if (IsTurnBoundary(row.Kind, row.Text))
                    endSequence = row.Sequence;
            }

            DateTime? start = null;
            foreach (var row in group.Where(row => row.Sequence > endSequence && IsTurnActivity(row.Kind, row.Text))
                         .OrderBy(row => row.CreatedAt))
            {
                start = row.CreatedAt;
                break;
            }

            result[group.Key] = start;
        }

        return result;
    }

    internal static string PooledWorkingEpisodePrefix(Guid sessionId, DateTime startedAt)
    {
        var generation = startedAt == default
            ? "unproved"
            : SessionGeneration.Normalize(startedAt).ToString("O", CultureInfo.InvariantCulture);
        return $"pooled-working:{sessionId:N}:{generation}";
    }

    private static string PooledWorkingMessage(
        Agent agent, Guid sessionId, DateTime startedAt, DateTime? turn, DateTime firstObserved,
        IReadOnlyDictionary<Guid, DateTime> lastTranscript, DateTime now)
    {
        var generation = startedAt == default
            ? "unproved"
            : SessionGeneration.Normalize(startedAt).ToString("O", CultureInfo.InvariantCulture);
        var turnText = turn is DateTime known
            ? AsUtc(known).ToString("O", CultureInfo.InvariantCulture)
            : "unknown";
        var age = turn is DateTime started ? AsUtc(now) - AsUtc(started) : AsUtc(now) - AsUtc(firstObserved);
        var activity = lastTranscript.TryGetValue(sessionId, out var at)
            ? AsUtc(at).ToString("O", CultureInfo.InvariantCulture)
            : "unknown";
        return "Pooled session working past TTL. Detection only; the session is never killed. "
            + $"agent={agent.Id:D} session={sessionId:D} name={agent.Name} generation={generation} "
            + $"turn={turnText} first={AsUtc(firstObserved):O} last={AsUtc(now):O} lastActivity={activity} "
            + $"age={age.TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture)}min "
            + "Custody stays with the pool row until the session is proved idle, an open owner appears, "
            + "or the session authoritatively exits.";
    }

    private static bool IsTurnBoundary(string kind, string? text)
    {
        if (kind is TranscriptKinds.TurnEnd or TranscriptKinds.SessionRestartBoundary)
            return true;
        if (kind == TranscriptKinds.CompactBoundary
            && text is not null
            && text.Contains("(manual)", StringComparison.Ordinal))
            return true;
        return kind == TranscriptKinds.UserPrompt
            && text is not null
            && text.StartsWith("[Request interrupted", StringComparison.Ordinal);
    }

    private static bool IsTurnActivity(string kind, string? text)
    {
        if (kind is TranscriptKinds.TurnEnd or TranscriptKinds.TurnTitle or TranscriptKinds.SessionRestartBoundary
            or TranscriptKinds.QueuedUserPrompt or TranscriptKinds.QueueEnqueue or TranscriptKinds.QueueDequeue
            or TranscriptKinds.QueueRemove or TranscriptKinds.CompactBoundary)
            return false;
        if (kind != TranscriptKinds.UserPrompt || text is null)
            return true;
        return !text.StartsWith("<command-name>", StringComparison.Ordinal)
            && !text.StartsWith("<local-command-stdout>", StringComparison.Ordinal)
            && !TranscriptKinds.IsStoredCompactionContinuationText(text)
            && !text.StartsWith("[Request interrupted", StringComparison.Ordinal);
    }

    private static DateTime AsUtc(DateTime value) => FailedTaskSessionFacts.AsUtc(value);

    /// <summary>
    /// CARD-2767. Stop an unused generation, or apply CARD-1719 to a Failed seat
    /// whose recorded mirror is clean and equal to origin.
    /// The qualified coordinator, when it owns the task, has already taken the agent out of
    /// the pool; OwnsAutomaticPath is the second fence and a hold there is not force-released.
    /// A runner that cannot be released is kept. This never calls KillAsync.
    /// </summary>
    private async Task<int> ReleaseTerminalPoolSeatsAsync(
        List<(Agent Agent, Guid? SessionId)> parsed,
        IReadOnlyDictionary<Guid, FailedTaskSessionOwnership.Binding> owners,
        IReadOnlyDictionary<Guid, SessionStatus> sessionStatus,
        IReadOnlyDictionary<Guid, string?> sessionRunnerIds,
        IReadOnlyDictionary<Guid, DateTime> sessionStartedAt,
        IReadOnlySet<Guid> uncertainSessionIds,
        IReadOnlySet<Guid> missingTurnBoundary,
        IReadOnlyDictionary<Guid, bool> workingSessions,
        IReadOnlySet<Guid> busyAgentIds,
        IReadOnlySet<Guid> sourcedOwnerIds,
        HashSet<Agent> retire,
        HashSet<Agent> protectedAgents,
        DateTime now,
        CancellationToken ct)
    {
        var ownerIds = owners.Values.Select(owner => owner.Id).ToList();
        var tasks = ownerIds.Count == 0 ? [] : await _store.ListTasksByIdsAsync(ownerIds, ct);
        var released = 0;
        var attempts = 0;
        var probedDesktop = false;
        IEnumerable<(Agent Agent, Guid? SessionId)> candidates = parsed;
        if (parsed.Count > 1 && _runtime is not null)
            candidates = parsed.OrderBy(p => _runtime.TerminalProbes.GetValueOrDefault(p.SessionId ?? Guid.Empty).LastProbe);
        foreach (var row in candidates)
        {
            if (row.SessionId is not Guid sessionId || !sessionStartedAt.TryGetValue(sessionId, out var generation))
                continue;
            var owner = owners.GetValueOrDefault(sessionId);
            var task = tasks.GetValueOrDefault(owner.Id);
            var desktopWorktree = sessionRunnerIds[sessionId] is null
                && (task?.Workspace == WorkspaceMode.Worktree || IsWorktreeWorkingDirectory(row.Agent.WorkingDirectory));
            // Retry and usage-wall blocking clear both links even when the kill fails. Ordinary TTL then applies.
            if (desktopWorktree && !owners.ContainsKey(sessionId) && !protectedAgents.Contains(row.Agent)
                && !await _store.HasTaskOnSeatAsync(row.Agent.Id, sessionId, ct))
                continue;
            var aged = desktopWorktree && generation <= now - FinishedIdleLimit;
            // Unknown ownership must not fall back to TTL or capacity retirement.
            if (aged || desktopWorktree && task?.AgentId != row.Agent.Id)
                protectedAgents.Add(row.Agent);
            if (task is null || _runners is null && _runnerClient is null || task.Status != owner.Status
                || !aged && task.Status == AgentTaskStatus.Succeeded)
                continue;
            if (busyAgentIds.Contains(row.Agent.Id) || sourcedOwnerIds.Contains(row.Agent.Id))
                continue;
            if (workingSessions.GetValueOrDefault(sessionId) || uncertainSessionIds.Contains(sessionId))
                continue;
            if (row.Agent.Status != AgentStatus.Idle || row.Agent.PoolIdleSince is null)
                continue;
            if (sessionStatus.GetValueOrDefault(sessionId) != SessionStatus.Running)
                continue;
            if (_terminalSeatRelease?.OwnsAutomaticPath(task) == true)
                continue;

            // A previous Blocked report can survive a reply and the subsequent deadline.
            // Only a report for this failure needs a caller receipt.
            var remote = sessionRunnerIds[sessionId];
            var failedRemote = remote is not null && task.RunnerId == remote && task.DispatchedAt == generation
                && FailedWithoutProgressCheck(task) && !missingTurnBoundary.Contains(sessionId);
            if (aged || failedRemote)
            {
                if (aged && probedDesktop || task.Workspace != WorkspaceMode.Worktree || missingTurnBoundary.Contains(sessionId)
                    || attempts >= GhostSeatRelease.MaxReleaseAttemptsPerSweep
                    || task.CompletedAt is not DateTime completed || row.Agent.PoolReservedForRootTaskId is not null
                    || aged && (completed >= now - FinishedIdleLimit || task.RepliedAt >= now - FinishedIdleLimit)
                    || _runtime?.TerminalProbes.GetValueOrDefault(sessionId).LastProbe >
                        (aged ? now.AddMinutes(-30) : now.AddSeconds(-30)))
                    continue;
                probedDesktop |= aged;
                attempts++;
                try
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    budget.CancelAfter(TimeSpan.FromSeconds(15));
                    if (await ReleaseFinishedSeatAsync(task, row.Agent, sessionId, generation, remote, now, budget.Token))
                    {
                        retire.Remove(row.Agent);
                        released++;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Deferred idle release of session {SessionId} for task {TaskId}", sessionId, task.Id);
                    // The commit can have landed although its answer was lost: a stopped agent gets no fresh idle time.
                    if (row.Agent.Status == AgentStatus.Stopped)
                        retire.Remove(row.Agent);
                }
                continue;
            }

            // Choose one release path before pulling. A completed turn can qualify for
            // CARD-1719 even when the provider reports no prompt or reader progress.
            if (task.Status != AgentTaskStatus.Failed || _runners is null || missingTurnBoundary.Contains(sessionId)
                || attempts >= GhostSeatRelease.MaxReleaseAttemptsPerSweep
                || !GhostSeatRelease.IdleElapsed(task.CompletedAt ?? row.Agent.PoolIdleSince, now)
                || GhostSeatRelease.Read(TaskProgressJson.TryReadEvidence(task.CompletionProgressEvidenceJson)?.RemoteSync)
                    != GhostSeatRelease.MirrorDisposition.CleanEqual)
            {
                if (owner.AgentId != row.Agent.Id || task.Kind != AgentTaskKind.Worker
                    || task.DispatchedAt != generation || task.AgentSessionId != sessionId)
                    continue;
                try
                {
                    var result = await RecoverMissingBriefAsync(task, row.Agent, sessionId, generation, ct);
                    if (result == MissingBriefResult.Released)
                    {
                        retire.Remove(row.Agent);
                        released++;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Release of unused session {SessionId} for task {TaskId} deferred", sessionId, task.Id);
                }
                continue;
            }

            // The candidate snapshot is not release authority. Pull missed transcript activity,
            // then re-read custody and activity before the final settlement-record read.
            if (_runtime is null || _launchQueue.Owns(sessionId)
                || !await _runtime.CatchUpForCeilingAsync(sessionId, generation, ct, allowHistoryWithoutReadiness: true))
                continue;
            var session = await _store.Tasks.FindSessionUntrackedSingleOrDefaultAsync(sessionId, ct);
            if (session is null || session.Status != SessionStatus.Running
                || !SessionGeneration.Equal(session.StartedAt, sessionStartedAt.GetValueOrDefault(sessionId))
                || session.RunnerId != sessionRunnerIds.GetValueOrDefault(sessionId)
                || _runtime.RemoteInventoryPending(session.RunnerId))
                continue;
            var agent = await _store.SingleAgentUntrackedAsync(row.Agent.Id, ct);
            if (agent is null || !PoolDelegateRelease.CanRelease(agent)
                || agent.Status != AgentStatus.Idle || agent.PoolIdleSince is null
                || !Guid.TryParse(agent.PersistentSessionId, out var boundSession) || boundSession != sessionId
                || await _store.Tasks.HasPoolReservationAsync(agent.Id, ct))
                continue;
            if (await _store.GhostSeatHasOpenWorkAsync(agent.Id, sessionId, ct))
                continue;
            var currentOwners = await FailedTaskSessionOwnership.CurrentOwnersAsync(_store.Tasks.FailedOwnership,
                new Dictionary<Guid, (SessionStatus Status, DateTime StartedAt)>
                {
                    [sessionId] = (session.Status, session.StartedAt),
                }, ct);
            if (!currentOwners.TryGetValue(sessionId, out var currentOwner) || currentOwner.Id != task.Id)
                continue;
            var working = await _store.IsWorkingBatchAsync([sessionId], ct);
            if (working.GetValueOrDefault(sessionId)
                || (await SessionsWithoutTurnBoundaryAsync([sessionId], ct)).Contains(sessionId))
                continue;
            var activity = await _store.ReadGhostSeatActivityAsync(
                sessionId, session.StartedAt, session.RunnerId, session.RunnerStoreId, ct);
            if (activity?.LastTranscript is null)
                continue;

            var current = await _store.Tasks.FindTaskUntrackedSingleOrDefaultAsync(task.Id, ct);
            if (current is null || current.Status != AgentTaskStatus.Failed || current.Attempt != task.Attempt
                || current.AgentId != agent.Id || current.AgentSessionId != sessionId
                || current.SourceLandingOperationId is not null
                || _terminalSeatRelease?.OwnsAutomaticPath(current) == true
                || GhostSeatRelease.Read(TaskProgressJson.TryReadEvidence(current.CompletionProgressEvidenceJson)?.RemoteSync)
                    != GhostSeatRelease.MirrorDisposition.CleanEqual)
                continue;
            // PoolIdleSince is only the fallback for an absent completion. The protected TTL
            // loop can refresh it, so taking max(completion, PoolIdleSince) would postpone forever.
            var since = new DateTime?[] { current.CompletedAt ?? agent.PoolIdleSince,
                activity.LastTranscript, activity.LastSeenAt, activity.CodexTokenCountAt }.Max();
            if (!GhostSeatRelease.IdleElapsed(since, UtcNow()) || _runtime.HasPendingTerminalInput(sessionId))
                continue;

            var runnerId = session.RunnerId;
            if (string.IsNullOrWhiteSpace(runnerId))
                runnerId = current.RunnerId;
            if (string.IsNullOrWhiteSpace(runnerId))
                continue;

            var reason =
                $"Failed task {DelegationReportFormatter.Short(task.Id)} mirror clean and equal to origin, idle since {since:O}.";
            attempts++; // Failed runner calls also consume the per-sweep API budget.
            try
            {
                await RunnerSlotService.ReleaseForGhostSweepAsync(_runners, _store.Sessions.RunnerSlots, _store.UnitOfWork, runnerId, sessionId, reason, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _runtime.TerminalProbes[sessionId] = (now, null);
                _logger.LogWarning(ex,
                    "Ghost seat release kept session {SessionId} for Failed task {TaskId}", sessionId, task.Id);
                continue;
            }

            retire.Remove(row.Agent);
            // Release already wrote the incident and proved the seat stopped. Retain its
            // audited agent, but never offer it to the warm-pool cap or a later raw stopper.
            FinishPoolRetire(row.Agent, hasIncident: true, UtcNow());
            await _store.SaveAsync(ct);
            released++;
        }

        return released;
    }

    private static readonly TimeSpan FinishedIdleLimit = TimeSpan.FromDays(1);

    private static bool FailedWithoutProgressCheck(AgentTask task) =>
        task is { Status: AgentTaskStatus.Failed, FailureCode: null, VerificationCustodyContractVersion: null,
            SourceLandingOperationId: null } && !AgentTaskRoles.IsSpecialist(task.Role)
        // A report alone has schema version zero. A progress evaluation stays with CARD-1719.
        && TaskProgressJson.TryReadEvidence(task.CompletionProgressEvidenceJson) is null;

    private async Task<bool> ReleaseFinishedSeatAsync(
        AgentTask task, Agent agent, Guid id, DateTime generation, string? remote, DateTime now, CancellationToken ct)
    {
        var cutoff = remote is null ? now - FinishedIdleLimit : now.AddMinutes(-2);
        if (_runtime is null || _runners is null) return false;
        var hint = _runtime.TerminalProbes.GetValueOrDefault(id).Binding;
        _runtime.TerminalProbes[id] = (now, hint);
        if (!task.Ephemeral || task.Kind != AgentTaskKind.Worker || task.AgentSessionId != id
            || task.AgentId != agent.Id || task.DispatchedAt is null || task.DispatchedAt < generation)
            return false;

        var runner = _runners.Resolve(remote);
        if (remote is null)
        {
            if (_progressGit is null || !RunnerRequestIntent.IsDesktopBinding(task.RunnerId)
                || task.WorktreePath is null || task.RepoPath is null || task.WorktreeBranch is null
                || (await runner.GetAsync(id, ct)).TaskConversations is not [.., var owner] || owner.TaskId != task.Id
                || owner.Attempt != task.Attempt || !SessionGeneration.Equal(owner.LaunchGeneration, generation))
                return false;
        }
        if (await runner.GetCapabilitiesAsync(ct) is not { RunnerStoreId: Guid store, Features: { } features }
            || store == Guid.Empty || !features.Contains(RunnerCapabilityFeatures.TerminalSeatReleaseV1)
            || remote is not null && !features.Contains(RunnerCapabilityFeatures.TerminalSeatDeliveryEvidenceV1))
            return false;

        // A fresh remote dispatch has a pre-write capture. Never synthesize a floor for it.
        var request = remote is null ? new TerminalSeatObservationRequest(store, generation, hint ?? "", 0)
            : new TerminalSeatObservationRequest(store, generation, "", -1, UseCapturedDeliveryEvidence: true);
        var observed = await runner.ObserveTerminalSeatAsync(id, request, ct);
        if (observed.Transcript.BindingIdentity is { Length: > 0 } binding && binding != hint)
            _runtime.TerminalProbes[id] = (now, binding);
        if (observed.Status != TerminalSeatQualificationStatus.Qualified || string.IsNullOrEmpty(observed.Token)
            || remote is not null && (observed.StableFor < TimeSpan.FromMinutes(2)
                || observed.Transcript is not { Status: TerminalTranscriptReadStatus.Success, Verdict: TerminalTranscriptVerdict.Idle })
            || !await _runtime.CatchUpForCeilingAsync(id, generation, ct, allowHistoryWithoutReadiness: true))
            return false;

        bool? publication = null;
        if (remote is null)
        {
            publication = await CheckPublicationAsync(task, _progressGit!, ct);
            if (publication is null) return false;
        }

        // Requeue and delivery take the queue gate. Reuse takes the previous task,
        // session and physical agent in this order. Keep Git outside those locks.
        var gate = _queue.GetLock(id);
        await gate.WaitAsync(ct);
        try
        {
            await using var tx = await _store.BeginAsync(ct);
            if (!await _store.RowLocks.LockAsync<AgentTask>(task.Id, ct)) return false;
            await _store.Sessions.LockSessionRowAsync(id, ct);
            await LockPhysicalAgentAsync(agent.Id, ct);
            await _store.ReloadAsync(agent, ct);
            if (!PoolDelegateRelease.CanRelease(agent) || !StillWarm(agent, id) || agent.PoolReservedForRootTaskId is not null
                || await _store.ReadAdmissionRevisionAsync(task.Id, task.ConcurrencyToken, task.Status, ct) is not { } current
                || current.Attempt != task.Attempt || current.AgentSessionId != id || current.AgentId != agent.Id
                || current.DispatchedAt != task.DispatchedAt || remote is not null && !FailedWithoutProgressCheck(current))
                return false;

            Guid? reportEventId = null;
            if (remote is not null && current.CompletionProgressEvidenceJson is { } json)
            {
                var report = TaskProgressJson.TryReadReportSettlement(json);
                if (report is null || report.Attempt != current.Attempt) return false;
                reportEventId = report.EventId;
            }
            if (await _store.HasSeatHoldAsync(agent.Id, id, current, reportEventId, cutoff, ct))
                return false;

            var session = await _store.FindTrackedSessionAsync(id, ct);
            if (session is not { Status: SessionStatus.Running, EndedAt: null, StandingAgentId: null,
                    CardId: null, WorktreeId: null, SessionBackend: SessionBackend.PtyHost }
                || session.StartedAt != generation || session.RunnerId != remote || session.AgentKind != task.AgentKind
                || remote is null && (session.RunnerCwd is not null || session.Cwd != task.WorktreePath)
                || remote is not null && (session.RunnerStoreId != store || _runners.GetLiveStoreId(remote) != store)
                || session.LastSeenAt == default || session.LastSeenAt >= cutoff || session.CodexTokenCountAt >= cutoff
                || await _store.Tasks.LatestTranscriptAtAsync(id, ct) is not DateTime last || last >= cutoff
                || await _store.IsWorkingAsync(id, ct) || await AgentTaskReplyService.HasOpenQuestionToolAsync(_store.Replies, id, ct)
                || _runtime.HasPendingTerminalInput(id) || _launchQueue.Owns(id))
                return false;

            if (publication == false)
            {
                await RecordUnpublishedAsync(task, session, agent, now, ct);
                await tx.CommitAsync(ct);
                return false;
            }

            var action = Guid.NewGuid();
            var result = await runner.ReleaseTerminalSeatAsync(id, new(action, request, observed.Token), ct);
            if (!result.ConfirmsExit || result.ActionId != action || result.SessionId != id
                || !SessionGeneration.Equal(result.AcceptedStartedAt, generation)) return false;
            var ended = UtcNow();
            var addedBefore = _store.CaptureAddedEntities();
            try
            {
                if (remote is not null)
                {
                    var since = new DateTime?[] { current.CompletedAt, current.RepliedAt, last, session.LastSeenAt,
                        session.CodexTokenCountAt }.Max()!.Value;
                    RecordSeatRelease(current, session, now - since, ended);
                }
                SessionTermination.Record(session, SessionTerminationSource.SystemRequest);
                session.Status = SessionStatus.Stopped;
                session.EndedAt = session.LastSeenAt = ended;
                FinishPoolRetire(agent, hasIncident: true, session.LastSeenAt);
                // The process has ended: neither the budget nor a stop of the server may cut its record.
                await _store.SaveAsync(CancellationToken.None);
                await tx.CommitAsync(CancellationToken.None);
                return true;
            }
            catch
            {
                // CARD-2870: the sweep saves once more at its end, without these locks. It would write a stopped agent with a
                // fresh idle time, which holds its worktree for good. Session reconciliation records the ended process.
                await tx.DisposeAsync();
                await _store.DiscardUncommittedHoldAsync(session, addedBefore);
                await _store.DiscardUncommittedHoldAsync(agent, addedBefore);
                throw;
            }
        }
        finally { gate.Release(); }
    }

    private void RecordSeatRelease(AgentTask task, AgentSession session, TimeSpan idle, DateTime ended)
    {
        var checkout = (task.RemoteWorktreePath ?? session.RunnerCwd ?? session.Cwd).ReplaceLineEndings(" ");
        // CARD-0837 can supply the stopped mirror inspection here when available.
        var detail = $"Task {DelegationReportFormatter.Short(task.Id)} ended session {session.Id:D} after "
            + $"{(long)idle.TotalSeconds} seconds idle. Kept checkout {checkout} on {session.RunnerId}. Unpushed work was not inspected.";
        var audit = new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Warning, At = ended, Detail = detail,
        };
        _store.Tasks.AddTaskEvent(audit);
        if (task.ReplyTo == AgentTaskReplyTo.Session && task.ParentSessionId is Guid caller)
            _store.Add(new AgentTaskLandNotification
            {
                Id = Guid.NewGuid(), TaskId = task.Id, SourceEventId = audit.Id, Kind = LandNotificationKind.SeatRelease,
                ParentSessionId = caller, ReplyTo = task.ReplyTo, Body = detail, ContentDigest = DelegationNoteDigest.Compute(detail),
                State = LandNotificationState.Queued, CreatedAt = ended, NextAttemptAt = ended,
            });
    }

    // Local trouble needs attention. An unavailable origin (null) only defers the probe.
    private async Task<bool?> CheckPublicationAsync(AgentTask task, ITaskProgressGit git, CancellationToken ct)
    {
        var path = task.WorktreePath!;
        var repo = task.RepoPath!;
        var branch = TaskCompletionProgressService.FullRef(task.WorktreeBranch);
        var local = await git.RevParseCommitAsync(repo, branch, ct);
        if (!local.Succeeded || !GitObjectId.IsFull(local.Sha)) return false;
        try
        {
            bool populated;
            try { populated = Directory.EnumerateFileSystemEntries(path).Any(); }
            catch (DirectoryNotFoundException) { populated = false; }
            if (populated)
            {
                if (await git.SymbolicHeadAsync(path, ct) is not { Succeeded: true } head || head.FullRef != branch
                    || !WorkspaceReservationKey.PathsEqual(await git.CommonDirectoryAsync(path, ct),
                        await git.CommonDirectoryAsync(repo, ct))) return false;
                var status = await git.RunAsync(path, ["status", "--porcelain", "--untracked-files=normal", "--ignore-submodules=none"], ct);
                if (!status.Succeeded || status.Output.Length != 0) return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }

        var remote = await git.ObserveExactRefAsync(repo, branch, null, task.Id, ct);
        if (remote.State == ProgressRemoteState.Missing)
        {
            // No-progress tasks need never have pushed a branch. Prove containment on
            // the actual target instead of trusting an old remote-tracking ref.
            var target = task.MergeTargetRef ?? await _worktrees.ChooseConfiguredDefaultAsync(task, ct);
            remote = await git.ObserveExactRefAsync(repo, TaskCompletionProgressService.FullRef(target),
                remote.EndpointFingerprint, task.Id, ct);
        }
        if (remote.State != ProgressRemoteState.Present || !GitObjectId.IsFull(remote.Sha)) return null;
        return local.Sha == remote.Sha ? true : await git.IsAncestorAsync(repo, local.Sha!, remote.Sha!, ct);
    }

    private async Task RecordUnpublishedAsync(AgentTask task, AgentSession session, Agent agent, DateTime now, CancellationToken ct)
    {
        if (await _store.HasUnpublishedSeatIncidentAsync(session.Id, session.StartedAt, ct)) return;
        _store.Tasks.AddIncident(new AgentIncident
        {
            Id = Guid.NewGuid(), AgentId = agent.Id, SessionId = session.Id, CreatedAt = now,
            Kind = AgentIncidentKind.DelegateReleaseUnresolved, Severity = AlertSeverity.Warning,
            FailureReason = IAgentTaskDispatcherStore.UnpublishedSeat,
            Message = $"Check task {DelegationReportFormatter.Short(task.Id)} for unpublished work in {task.WorktreePath}. "
                + "Verify the checkout and local branch before retiring the session.",
        });
        await _store.SaveAsync(ct);
    }
}
