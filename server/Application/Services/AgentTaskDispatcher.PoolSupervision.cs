using System.Globalization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Caching.Memory;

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
            && !text.StartsWith("This session is being continued from a previous conversation", StringComparison.Ordinal)
            && !text.StartsWith("[Request interrupted", StringComparison.Ordinal);
    }

    private static DateTime AsUtc(DateTime value) => FailedTaskSessionFacts.AsUtc(value);

    /// <summary>
    /// CARD-1719/2094. Release a Failed seat whose mirror is proved clean and equal to origin.
    /// The qualified coordinator, when it owns the task, has already taken the agent out of
    /// the pool; OwnsAutomaticPath is the second fence and a hold there is not force-released.
    /// A runner that cannot be released is kept. This never calls KillAsync.
    /// </summary>
    private async Task<int> ReleaseCleanGhostSeatsAsync(
        List<(Agent Agent, Guid? SessionId)> parsed,
        IReadOnlyDictionary<Guid, FailedTaskSessionOwnership.Binding> failedOwners,
        IReadOnlyDictionary<Guid, SessionStatus> sessionStatus,
        IReadOnlyDictionary<Guid, string?> sessionRunnerIds,
        IReadOnlyDictionary<Guid, DateTime> sessionStartedAt,
        IReadOnlySet<Guid> uncertainSessionIds,
        IReadOnlySet<Guid> missingTurnBoundary,
        IReadOnlyDictionary<Guid, bool> workingSessions,
        IReadOnlySet<Guid> busyAgentIds,
        IReadOnlySet<Guid> sourcedOwnerIds,
        HashSet<Agent> retire,
        DateTime now,
        CancellationToken ct)
    {
        if (failedOwners.Count == 0 || _runners is null || _progressGit is null || _runtime is null)
            return 0;

        var ownerIds = failedOwners.Values.Select(owner => owner.Id).ToList();
        var tasks = await _store.ListTasksByIdsAsync(ownerIds, ct);
        var released = 0;
        var inspections = 0;
        // The pool query has no stable order. Continue after the last inspected agent,
        // wrapping once, even when every read failed and every cooldown has expired.
        const string cursorKey = nameof(GhostSeatRelease) + ".LastInspectedAgent";
        var cursor = _mirrorProbeCooldown?.Get<Guid>(cursorKey) ?? Guid.Empty;
        foreach (var row in parsed.OrderBy(p => p.Agent.Id.CompareTo(cursor) <= 0).ThenBy(p => p.Agent.Id))
        {
            if (inspections >= GhostSeatRelease.MaxReleaseAttemptsPerSweep)
                break;
            if (row.SessionId is not Guid sessionId || !failedOwners.TryGetValue(sessionId, out var owner))
                continue;
            if (!tasks.TryGetValue(owner.Id, out var task) || task.Status != AgentTaskStatus.Failed)
                continue;
            if (busyAgentIds.Contains(row.Agent.Id) || sourcedOwnerIds.Contains(row.Agent.Id))
                continue;
            if (workingSessions.GetValueOrDefault(sessionId)
                || uncertainSessionIds.Contains(sessionId)
                || missingTurnBoundary.Contains(sessionId))
                continue;
            if (row.Agent.Status != AgentStatus.Idle || row.Agent.PoolIdleSince is null)
                continue;
            if (sessionStatus.GetValueOrDefault(sessionId) != SessionStatus.Running)
                continue;
            if (_terminalSeatRelease?.OwnsAutomaticPath(task) == true)
                continue;

            if (!GhostSeatRelease.IdleElapsed(task.CompletedAt ?? row.Agent.PoolIdleSince, now))
                continue;

            // Settlement may predate a Reply. Adverse evidence vetoes release, but even
            // a clean record needs a current observation from this recipient and checkout.
            var sync = TaskProgressJson.TryReadEvidence(task.CompletionProgressEvidenceJson)?.RemoteSync;
            var missing = sync is null or { MirrorDirty: null, MirrorRelation: null, MirrorInspection: null };
            if (!missing && GhostSeatRelease.Read(sync) != GhostSeatRelease.MirrorDisposition.CleanEqual)
                continue;
            if (!RemoteWorkspaceService.IsEligible(task) || task.VerificationCustodyContractVersion is not null
                || !sessionStartedAt.TryGetValue(sessionId, out var generation) || generation == default
                || generation > (task.CompletedAt ?? row.Agent.PoolIdleSince) || (missing && task.CompletedAt is null)
                || task.AgentId != row.Agent.Id || task.RunnerId != sessionRunnerIds.GetValueOrDefault(sessionId)
                || string.IsNullOrWhiteSpace(task.RemoteWorktreePath) || task.ProgressBaselineJson is null)
                continue;

            var key = (nameof(GhostSeatRelease), task.Id, task.Attempt);
            if (_mirrorProbeCooldown?.TryGetValue(key, out _) == true) continue;

            // Same lock order as conditional release. Never wait behind a delivery, and
            // retain ownership from the unresolved-attempt check through the audited stop.
            var gate = _queue.GetLock(sessionId);
            if (!await gate.WaitAsync(0, ct)) continue;
            try
            {
                if (await _store.HasPendingDeliveryAsync(sessionId, ct))
                    continue;
                var session = await _store.Tasks.FindSessionUntrackedSingleOrDefaultAsync(sessionId, ct);
                if (session is null || session.Status != SessionStatus.Running
                    || !SessionGeneration.Equal(session.StartedAt, generation)
                    || session.RunnerId != task.RunnerId || string.IsNullOrWhiteSpace(session.RunnerId)
                    || session.RunnerCwd != task.RemoteWorktreePath || session.RunnerStoreId is not Guid storeId
                    || storeId == Guid.Empty || storeId != _runners.GetLiveStoreId(session.RunnerId)
                    || _runtime.RemoteInventoryPending(session.RunnerId))
                    continue;

                var seat = new GhostSeatBinding(sessionId, task.Id, task.RemoteWorktreePath, storeId, generation);
                // Missing settlement observations are expensive to recover. Pace every
                // attempt, including incomplete transcript pulls. Never cache a positive.
                if (missing) _mirrorProbeCooldown?.Set(key, true, TimeSpan.FromMinutes(1));
                if (++inspections == GhostSeatRelease.MaxReleaseAttemptsPerSweep)
                    _mirrorProbeCooldown?.Set(cursorKey, row.Agent.Id);
                DateTime? heartbeat;
                try
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    budget.CancelAfter(TimeSpan.FromSeconds(5));
                    var mirror = new PhoneHomeRunnerMirrorPublisher(_runners);
                    var revision = await mirror.InspectCleanAtOriginAsync(task, seat, _progressGit, budget.Token);
                    if (revision is null)
                    {
                        if (!missing) _mirrorProbeCooldown?.Set(key, true, TimeSpan.FromMinutes(1));
                        continue;
                    }
                    seat = seat with { Revision = revision };
                    var observation = await _runtime.PullForDecisionAsync(sessionId, generation, revision, budget.Token);
                    if (!observation.Complete)
                        continue;
                    heartbeat = observation.CodexTokenCountAt;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _logger.LogDebug("Failed task {TaskId} seat inspection unavailable ({Type})", task.Id, ex.GetType().Name);
                    continue;
                }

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
                    sessionId, session.StartedAt, session.RunnerId, storeId, seat.Path, ct);
                if (activity?.LastTranscript is null)
                    continue;

                var current = await _store.Tasks.FindTaskUntrackedSingleOrDefaultAsync(task.Id, ct);
                if (current is null || current.Status != AgentTaskStatus.Failed || current.Attempt != task.Attempt
                    || current.AgentId != agent.Id || current.AgentSessionId != sessionId
                    || current.SourceLandingOperationId is not null
                    || _terminalSeatRelease?.OwnsAutomaticPath(current) == true
                    || current.CompletionProgressEvidenceJson != task.CompletionProgressEvidenceJson
                    || current.ConcurrencyToken != task.ConcurrencyToken || current.RunnerId != task.RunnerId
                    || current.RemoteWorktreePath != task.RemoteWorktreePath || current.WorktreeBranch != task.WorktreeBranch
                    || current.ProgressBaselineJson != task.ProgressBaselineJson)
                    continue;
                // PoolIdleSince is only the fallback for an absent completion. The protected TTL
                // loop can refresh it, so taking max(completion, PoolIdleSince) would postpone forever.
                var since = new DateTime?[] { current.CompletedAt ?? agent.PoolIdleSince,
                    activity.LastTranscript, activity.LastSeenAt, activity.CodexTokenCountAt, heartbeat }.Max();
                if (!GhostSeatRelease.IdleElapsed(since, UtcNow()))
                    continue;

                var reason =
                    $"Failed task {DelegationReportFormatter.Short(task.Id)} mirror clean and equal to origin, idle since {since:O}.";
                try
                {
                    if (!await RunnerSlotService.ReleaseForGhostSweepAsync(_runners, _store.Sessions.RunnerSlots,
                            _store.UnitOfWork, session.RunnerId, seat, reason, ct))
                        continue;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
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
            finally { gate.Release(); }
        }

        return released;
    }
}
