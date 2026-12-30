using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Poll-based backstop that reconciles DB session/agent status against the session runner — the
/// source of truth for "is there actually a process". The event pump keeps things honest in real
/// time, but events can be missed (runner restart, dropped SSE stream, a process the runner lost
/// track of); without this sweep those misses became permanent phantoms: sessions Running forever
/// on dead PIDs and agents badged Working in the UI with no process behind them.
///
/// Three passes per scan:
///  1. Sessions the DB thinks are live (Starting/Running/Stopping) but the runner either does not
///     know at all or reports as Exited → closed (Stopped/Failed) with an explanatory reason.
///  2. Working agents whose persistent session is no longer live in the DB → flipped to Failed
///     (interactive agents only — card-owned lifecycles belong to the orchestrator).
///  3. The MIRROR of pass 1 (CARD-0056): sessions the runner is still serving while the DB has
///     written them off. That direction was invisible forever — the query only ever asked about
///     DB-live rows — so a healthy session marked Failed by a launch-verification false positive
///     ran on unclaimed and billable for three days while the supervisor started a replacement.
///     It resolves by RE-ADOPTION on positive evidence, never by inferring a kill from "unclaimed":
///     the session that produced this card was the operator's own live conversation, and a pass
///     that killed what nothing claimed would have killed it mid-sentence.
/// </summary>
public sealed class SessionReconciliationService
{
    /// <summary>
    /// CARD-1149. Pass 1 writes this exact sentence when the owning runner does not list a live
    /// session. The absent-launch hold matches it with equality; a substring such as "launch" is not this reason.
    /// </summary>
    public const string RunnerUnknownSessionReason =
        "Session runner does not know this session (the launch failed, the runner restarted, or the server restarted before the launch reached the runner).";

    private static readonly SessionStatus[] LiveStatuses =
        [SessionStatus.Starting, SessionStatus.Running, SessionStatus.Stopping];

    private readonly ISessionReconciliationStore _store;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IRowLocks _rowLocks;
    private readonly ISessionRunnerClient _runnerClient;
    private readonly IEventBus _eventBus;
    private readonly IAlertService _alerts;
    private readonly RunnerReachabilityState _reachability;
    private readonly SessionReAdoptionState _reAdoptions;
    private readonly SessionGenerationCompatState _generationCompat;
    private readonly IPtyHostCensusProbe _census;
    private readonly PtyHostCensusAlertState _censusAlerts;
    private readonly SessionReconciliationSettings _settings;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SessionReconciliationService> _logger;
    private readonly ILaunchOwnership? _ownership;
    private readonly ISessionRunnerDirectory? _directory;
    private readonly WorkspaceUseAdmission? _workspaceAdmission;
    private readonly DispatchBriefRecoveryAdmission? _admission;
    private readonly IHerdrLane _herdr;

    public SessionReconciliationService(
        ISessionReconciliationStore store,
        IUnitOfWork unitOfWork,
        IRowLocks rowLocks,
        IHerdrLane herdrLane,
        ISessionRunnerClient runnerClient,
        IEventBus eventBus,
        IAlertService alerts,
        RunnerReachabilityState reachability,
        SessionReAdoptionState reAdoptions,
        SessionGenerationCompatState generationCompat,
        IPtyHostCensusProbe census,
        PtyHostCensusAlertState censusAlerts,
        IOptions<SessionReconciliationSettings> settings,
        TimeProvider timeProvider,
        ILogger<SessionReconciliationService> logger,
        ILaunchOwnership? ownership = null,
        ISessionRunnerDirectory? directory = null,
        WorkspaceUseAdmission? workspaceAdmission = null,
        DispatchBriefRecoveryAdmission? admission = null)
    {
        _store = store;
        _unitOfWork = unitOfWork;
        _rowLocks = rowLocks;
        _runnerClient = runnerClient;
        _eventBus = eventBus;
        _alerts = alerts;
        _reachability = reachability;
        _reAdoptions = reAdoptions;
        _generationCompat = generationCompat;
        _census = census;
        _censusAlerts = censusAlerts;
        _settings = settings.Value;
        _timeProvider = timeProvider;
        _logger = logger;
        _ownership = ownership;
        _directory = directory;
        _workspaceAdmission = workspaceAdmission;
        _admission = admission;
        _herdr = herdrLane;
    }

    /// <summary>Runs one reconciliation sweep. Returns the number of rows it had to correct.</summary>
    public async Task<int> ScanAsync(CancellationToken ct)
    {
        if (!_settings.Enabled)
            return 0;

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var corrections = 0;

        // Inventory failure stops this owner. A single session deadline only skips its own row.
        foreach (var runnerId in _directory?.KnownRunnerIds ?? [PhoneHomeProtocol.LocalRunnerId])
        {
            ct.ThrowIfCancellationRequested();
            var owner = runnerId == PhoneHomeProtocol.LocalRunnerId ? null : runnerId;
            var pass = new RunnerPass(_reachability.Position(runnerId));
            corrections += await ReconcileOwnerAsync(owner, now, pass, ct);
            _reachability.RecordPosition(runnerId, pass.Position);
            if (pass.Unavailable)
            {
                _logger.LogDebug("Runner {RunnerId} unavailable, deferring reconciliation", runnerId);
                _admission?.RunnerUnavailable(owner);
            }
        }

        corrections += await ReconcileAgentsAsync(now, ct);

        return corrections;
    }

    private async Task<int> ReconcileOwnerAsync(string? owner, DateTime now, RunnerPass pass, CancellationToken ct)
    {
        // Two stuck cancellation fences must not starve the ordinary refreshes on every tick.
        var refreshFirst = pass.RefreshFirst;
        var corrections = owner is null || refreshFirst ? 0 : await RetryDirectResumeCancellationsAsync(owner, now, pass, ct);
        if (pass.Unavailable) return corrections;
        var sessions = await TryListRunnerSessionsAsync(owner, ct);
        if (sessions is null)
        {
            pass.Unavailable = true;
            return corrections;
        }

        corrections += await ReconcileSessionsAsync(sessions, now, owner, pass, ct);
        if (owner is not null && refreshFirst && !pass.Unavailable)
            corrections += await RetryDirectResumeCancellationsAsync(owner, now, pass, ct);
        if (pass.Unavailable) return corrections;
        await ResumeInterruptedLaunchesAsync(sessions, now, ct, owner);
        if (owner is not null) return corrections;

        await RaiseHerdrPendingIncidentsAsync(sessions, now, ct);
        corrections += await ReconcileRunnerAliveSessionsAsync(sessions, now, pass, ct);
        if (!pass.Unavailable)
            await RaiseCensusAlertIfDivergedAsync(sessions, now, ct);
        return corrections;
    }

    /// <summary>
    /// The runner's view of the world, or null when it cannot be had — which is not evidence of
    /// anything and must never be treated as "nothing is running". A runner restart is the ordinary
    /// cause; the next sweep after it comes back settles state.
    /// </summary>
    private async Task<IReadOnlyList<SessionRunnerSessionDto>?> TryListRunnerSessionsAsync(
        string? owner, CancellationToken ct)
    {
        if (_directory is not null)
        {
            try
            {
                return (await _directory.GetInventoryAsync(owner, ct) as RunnerInventory.Available)?.Sessions;
            }
            catch (Exception ex) when (RunnerDeadline.Expired(ex, ct))
            {
                return null;
            }
        }

        IReadOnlyList<SessionRunnerSessionDto> sessions;
        try
        {
            sessions = await _runnerClient.ListAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || RunnerDeadline.Expired(ex, ct))
        {
            // Runner unreachable — could be a restart in progress. Don't guess; the next sweep
            // after it comes back will see its (empty) session list and close what's gone.
            _logger.LogDebug(ex, "Session reconciliation skipped: session runner unreachable");
            if (_reachability.MarkUnreachable())
            {
                await _alerts.RaiseAsync(
                    new AlertRaise(
                        AlertSeverity.Error, "runner", "Session runner unreachable",
                        Detail: ex.Message, DedupKey: "runner:reachability"),
                    ct);
            }

            return null;
        }

        if (_reachability.MarkReachable())
        {
            await _alerts.RaiseAsync(
                new AlertRaise(
                    AlertSeverity.Info, "runner", "Session runner reachable again",
                    DedupKey: "runner:reachability"),
                ct);
        }
        return sessions;
    }

    private async Task<int> RetryDirectResumeCancellationsAsync(
        string runnerId, DateTime now, RunnerPass pass, CancellationToken ct)
    {
        var pending = await _store.ListPendingCancellationsAsync(runnerId, ct);
        var finished = 0;
        foreach (var session in pass.Rotate(pending, pass.Position.AfterCancel, s => s.Id))
        {
            ct.ThrowIfCancellationRequested();
            if (_ownership?.OwnsGeneration(session.Id, session.StartedAt) == true) continue;

            try
            {
                if (now - session.LastSeenAt >= TimeSpan.FromMinutes(10))
                {
                    await using var step = await LockedStep.BeginAsync(_unitOfWork, ct);
                    if (await _store.DeferCancellationAsync(session, ct) != 1) continue;
                    await RunnerSlotService.RecordDeferredKillAsync(_store.RunnerSlots, _unitOfWork, runnerId,
                        session.Id, session.StartedAt, DirectResumeCancellation.DeferredReason, ct);
                    await step.SaveAndCommitAsync(ct);
                    finished++;
                    continue;
                }
                if (session.RunnerStoreId is not Guid storeId) continue;
                try
                {
                    if (!await _directory!.Resolve(runnerId).CancelLaunchGenerationAsync(session.Id, session.StartedAt, storeId, ct))
                        continue;
                }
                catch (Exception ex) when (RunnerDeadline.Expired(ex, ct))
                {
                    pass.Missed(session.Id, cancel: true);
                    if (pass.Unavailable) break;
                    continue;
                }
                if (!await _store.CompleteCancellationAsync(session.Id, session.CardId, session.StartedAt, now, ct))
                    continue;

                if (_workspaceAdmission is not null)
                    await _workspaceAdmission.ReleaseSessionConsumersAsync(session.Id, ct);
                finished++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Cancellation of remote resume for session {SessionId} remains pending", session.Id);
            }
        }
        return finished;
    }

    private async Task<int> ReconcileSessionsAsync(
        IReadOnlyList<SessionRunnerSessionDto> runnerSessions, DateTime now, string? ownerRunnerId, RunnerPass pass, CancellationToken ct)
    {
        var liveSessions = await _store.ListLiveAsync(LiveStatuses, ownerRunnerId, ct);
        var runnerById = runnerSessions.ToDictionary(s => s.SessionId);
        var exitedIds = runnerSessions.Where(s => s.Status == "Exited").Select(s => s.SessionId).ToArray();
        // No Exited snapshot means nothing can match: skip the round trip (CARD-1149/1150 budgets).
        var evidence = exitedIds.Length == 0 ? [] : await _store.ListTerminalEvidenceAsync(exitedIds, ownerRunnerId, ct);
        // The runner keeps listing an ended session long after its evidence is stored. Only a row this snapshot would
        // change or contradict is locked, and what happens to it is decided below on the locked, reloaded row. A row
        // that changes after this read is compared again by the next pass, which reads it afresh.
        var changedIds = evidence.Where(e => runnerById.TryGetValue(e.Id, out var s)
                && SessionGeneration.Equal(s.AcceptedStartedAt, e.StartedAt)
                && SessionExitEvidence.NeedsApply(e, s.ExitCode, s.ExitSignal, s.ExitStopIntent))
            .Select(e => e.Id).ToArray();
        var terminal = changedIds.Length == 0 ? [] : await _store.ListTerminalAsync(changedIds, ownerRunnerId, ct);
        // Finish every runner read before reserving any session, even when joining a caller's transaction.
        var pending = new List<(SessionSelection Selection, SessionRunnerSessionDto? Exit)>();
        foreach (var row in terminal)
        {
            if (row.Status is SessionStatus.Stopped or SessionStatus.Failed
                && runnerById.TryGetValue(row.Id, out var exit) && GenerationMatches(row, exit))
                pending.Add((new SessionSelection(row), exit));
        }

        var startingGrace = TimeSpan.FromMilliseconds(Math.Max(0, _settings.StartingGraceMs));
        foreach (var session in pass.Rotate(liveSessions, pass.Position.AfterGet, s => s.Id))
        {
            ct.ThrowIfCancellationRequested();
            if (!LiveStatuses.Contains(session.Status) || DirectResumeCancellation.IsPending(session))
                continue;
            if (session.Status == SessionStatus.Starting && now - session.StartedAt < startingGrace)
                continue;

            var selection = new SessionSelection(session);
            if (runnerById.TryGetValue(session.Id, out var snapshot))
            {
                if (!string.Equals(snapshot.Status, "Exited", StringComparison.OrdinalIgnoreCase))
                    continue;
            }
            else
            {
                if (ownerRunnerId is not null && await TryListRunnerSessionsAsync(ownerRunnerId, ct) is null)
                {
                    pass.Unavailable = true;
                    break;
                }

                try
                {
                    snapshot = await _runnerClient.GetAsync(session.Id, ct);
                }
                catch (Exception ex) when (ex is KeyNotFoundException or RunnerProblemException { StatusCode: 404 }
                    or HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound })
                {
                    snapshot = null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || RunnerDeadline.Expired(ex, ct))
                {
                    // Preserve earlier confirmed decisions, but an unanswered GET never proves absence.
                    _logger.LogDebug(ex, "Runner {RunnerId} unavailable refreshing session {SessionId}",
                        ownerRunnerId ?? PhoneHomeProtocol.LocalRunnerId, session.Id);
                    // A deadline or a fault inside the runner for this one session skips that row and rotates.
                    // Any other failure is the runner itself, and it ends this owner's pass.
                    if (RunnerDeadline.Expired(ex, ct) || IsFaultInsideRunner(ex))
                        pass.Missed(session.Id);
                    else
                        pass.Unavailable = true;
                    if (pass.Unavailable) break;
                    continue;
                }

                if (snapshot is not null && string.Equals(snapshot.Status, "Running", StringComparison.OrdinalIgnoreCase)
                    && GenerationMatches(session, snapshot))
                    continue;
                if (!string.Equals(snapshot?.Status, "Exited", StringComparison.OrdinalIgnoreCase))
                    snapshot = null; // The refresh found no matching process.
            }

            if (snapshot is not null)
            {
                if (snapshot.AcceptedStartedAt is null)
                {
                    await ReportLegacyGenerationOnceAsync(session.Id, agent: null, ct);
                    continue;
                }
                if (!GenerationMatches(session, snapshot))
                    continue;
            }
            pending.Add((selection, snapshot));
        }

        // CARD-2868. Live closes and terminal enrichment compete with the same ordered stall scan.
        // Nothing ties their commits together. Release each lock before moving to the next session.
        var closed = 0;
        foreach (var (selection, exit) in pending.OrderBy(p => p.Selection.Row.Id))
        {
            if (!await ApplySessionAsync(selection, exit, ownerRunnerId, now, ct))
                continue;

            closed++;
            var sessionId = selection.Row.Id;
            await _eventBus.PublishToGroupAsync(
                AgentSessionGroups.Session(sessionId),
                "SessionExited",
                new { sessionId, status = "Exited", exitCode = (int?)null, exitReason = "Reconciled" },
                ct);
        }

        if (closed == 0) return 0;
        await _alerts.RaiseAsync(
            new AlertRaise(
                AlertSeverity.Warning, "reconciler", "Reconciliation closed phantom session(s)",
                Detail: $"{closed} DB-live session(s) had no real process behind them and were closed.",
                DedupKey: "reconciler:sessions"),
            ct);
        return closed;
    }

    // Reload updates the tracked instance in place. Keep the identity and state we asked about separately.
    private readonly struct SessionSelection(AgentSession row)
    {
        public AgentSession Row { get; } = row;
        public DateTime Generation { get; } = row.StartedAt;
        public SessionStatus Status { get; } = row.Status;
        public Guid? StoreId { get; } = row.RunnerStoreId;
    }

    /// <returns>True only for a committed transition from live to closed.</returns>
    private async Task<bool> ApplySessionAsync(SessionSelection selection, SessionRunnerSessionDto? exit,
        string? ownerRunnerId, DateTime now, CancellationToken ct)
    {
        var session = selection.Row;
        await using var step = await LockedStep.BeginAsync(_unitOfWork, ct);
        if (!await TryLockAndReloadAsync(session, ct)
            || !SessionGeneration.Equal(session.StartedAt, selection.Generation)
            || session.Status != selection.Status || session.RunnerId != ownerRunnerId
            || session.RunnerStoreId != selection.StoreId || DirectResumeCancellation.IsPending(session))
            return false;

        if (exit is not null && session.Status is SessionStatus.Stopped or SessionStatus.Failed)
        {
            if (!SessionExitEvidence.Apply(session, exit.ExitCode, exit.ExitSignal, exit.ExitStopIntent))
                _logger.LogWarning("Conflicting terminal exit snapshot for session {SessionId}; retaining first evidence", session.Id);
            // A no-op save would spend an interceptor intended for a later write.
            if (_store.HasChanges())
                await step.SaveAndCommitAsync(ct);
            return false;
        }

        if (exit is not null)
            ApplyExitedSnapshot(session, exit, now);
        else
        {
            // Launch ownership can change during the refresh. It protects only an absent Starting generation.
            if (session.Status == SessionStatus.Starting && _ownership?.OwnsGeneration(session.Id, session.StartedAt) == true)
                return false;

            session.Status = SessionStatus.Failed;
            session.FailureReason = RunnerUnknownSessionReason;
            session.EndedAt ??= now;
            session.LastSeenAt = now;
            SessionTermination.Record(session, SessionTerminationSource.SystemRequest);
            _logger.LogWarning(
                "Reconciliation closed session {SessionId}: unknown to the session runner", session.Id);
        }
        await step.SaveAndCommitAsync(ct);
        return true;
    }

    /// <summary>
    /// CARD-2866. One locked write of a pass that goes on after a failure. The whole scan shares one unit of work, and a
    /// rollback undoes the database only: the changes stay tracked, and the next save, of the alert service or a later
    /// pass, would write them without this step's row lock and generation check. So a step that ends without its commit
    /// (a failed save or commit, a cancellation, an early return) forgets everything tracked. The rows the pass read
    /// before are then detached, and <see cref="TryLockAndReloadAsync"/> tracks the next one again before it is changed.
    /// </summary>
    private sealed class LockedStep : IAsyncDisposable
    {
        private readonly IUnitOfWork _unitOfWork;
        private readonly ITransactionScope _transaction;
        private bool _committed;

        private LockedStep(IUnitOfWork unitOfWork, ITransactionScope transaction) =>
            (_unitOfWork, _transaction) = (unitOfWork, transaction);

        public static async Task<LockedStep> BeginAsync(IUnitOfWork unitOfWork, CancellationToken ct) =>
            new(unitOfWork, await unitOfWork.BeginAsync(ct));

        public async Task SaveAndCommitAsync(CancellationToken ct)
        {
            await _unitOfWork.SaveAsync(ct);
            await _transaction.CommitAsync(ct);
            _committed = true;
        }

        public ValueTask DisposeAsync()
        {
            if (!_committed)
                _unitOfWork.Discard();
            return _transaction.DisposeAsync();
        }
    }

    private async Task<bool> TryLockAndReloadAsync(AgentSession session, CancellationToken ct)
    {
        if (!await _rowLocks.LockForNoKeyUpdateAsync<AgentSession>(session.Id, ct))
            return false;
        await _store.ReloadAsync(session, ct);
        return true;
    }

    /// <summary>
    /// Pass 1c (CARD-0340): a DB <c>Starting</c> row the runner still serves that no launch in
    /// this process owns is an interrupted launch. Detection only — the resume method owns every
    /// write. No timeout: the liveness argument is exact.
    /// </summary>
    private async Task ResumeInterruptedLaunchesAsync(
        IReadOnlyList<SessionRunnerSessionDto> runnerSessions, DateTime now, CancellationToken ct, string? owner)
    {
        if (!_settings.LaunchResumeEnabled || _ownership is null)
            return;

        // A null owner is the local runner (RunnerId IS NULL). A captured null compared with ==
        // becomes "= @p" and matches nothing, so the two arms stay separate.
        // CARD-1150: the same query also admits a Running session whose current Dispatched task
        // still owes a brief (none, or one Pending row that was never attempted). Receipts,
        // attempted rows and canceled rows stay out of this select. One round trip, no second sweep.
        var rows = await _store.ListInterruptedLaunchCandidatesAsync(owner, ct);
        if (rows.Count == 0)
            return;

        var runnerById = runnerSessions.ToDictionary(s => s.SessionId);
        foreach (var (session, hasDispatchedCheck) in rows)
        {
            if (!runnerById.TryGetValue(session.Id, out var runnerSession))
                continue;
            if (!string.Equals(runnerSession.Status, "Running", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.IsNullOrEmpty(runnerSession.Pending))
                continue;
            if (!GenerationMatches(session, runnerSession))
                continue;
            if (_ownership.Owns(session.Id))
                continue;
            if (await _store.BlocksLaunchResumeAsync(session.Id, session.StartedAt, ct))
                continue;

            if (session.Status == SessionStatus.Starting)
            {
                var startingSeconds = Math.Max(0, (int)(now - session.StartedAt).TotalSeconds);
                _logger.LogInformation(
                    "Interrupted launch: session {SessionId} has been Starting for {StartingSeconds}s; "
                    + "the runner still serves it and this process does not own the launch (runner {RunnerId})",
                    session.Id, startingSeconds, owner ?? "local");
            }
            else
            {
                _logger.LogInformation(
                    "Interrupted brief: session {SessionId} is Running with dispatch brief debt; "
                    + "the runner still serves it and this process does not own the launch (runner {RunnerId})",
                    session.Id, owner ?? "local");
            }

            // Only a session with a Dispatched Check can hold a settled-subject Check (CARD-2400, 77caaa92a);
            // every other interrupted session skips that lookup, as the dispatcher watchdog does by role.
            if (hasDispatchedCheck && await _store.CancelSettledSubjectCheckAsync(session.Id, now, ct))
            {
                _logger.LogInformation(
                    "Interrupted brief: session {SessionId} check subject is already settled; not resuming",
                    session.Id);
                continue;
            }

            if (_admission is not null)
            {
                var debt = await _store.FindUndeliveredDispatchAsync(session.Id, ct);
                if (debt is { } owed)
                {
                    var decision = _admission.Decide(session.Id, owed.TaskId, owed.DispatchedAt, now);
                    if (decision is DispatchBriefRecoveryDecision.Backoff or DispatchBriefRecoveryDecision.Capped)
                    {
                        _logger.LogInformation(
                            "Interrupted brief: session {SessionId} handoff is {Decision}; the watchdog owns the delivery deadline",
                            session.Id, decision);
                        continue;
                    }
                }
            }

            var agent = await FindOwningAgentAsync(session.Id, ct);
            _ownership.ResumeInterrupted(session.Id, agent?.Id ?? Guid.Empty);
        }
    }

    /// <summary>
    /// Pass 1b (CARD-0186 S3): a runner session with <c>Pending != null</c> is Starting, so pass 1
    /// correctly leaves it alone. After <see cref="SessionReconciliationSettings.HerdrPendingAlertMinutes"/>
    /// raise <see cref="AgentIncidentKind.HerdrUnreachable"/> — Warning, Critical when channel-bound.
    /// Dedup key <c>herdr:pending:{sessionId}</c>. Never kills.
    /// </summary>
    private async Task RaiseHerdrPendingIncidentsAsync(
        IReadOnlyList<SessionRunnerSessionDto> runnerSessions, DateTime now, CancellationToken ct)
    {
        var pending = runnerSessions
            .Where(s => !string.IsNullOrEmpty(s.Pending))
            .ToList();
        _herdr.RetainPendingAlerts(pending.Select(s => s.SessionId).ToHashSet());

        foreach (var runnerSession in pending)
        {
            var alertAfter = TimeSpan.FromMinutes(Math.Max(0, _settings.HerdrPendingAlertMinutes));
            if (!_herdr.TryRaisePendingAlert(runnerSession.SessionId, now, alertAfter, alertAfter))
                continue;

            var agent = await FindOwningAgentAsync(runnerSession.SessionId, ct);
            var channelBound = agent is not null
                && await IsChannelBoundAsync(agent.Id, ct);
            var severity = channelBound ? AlertSeverity.Critical : AlertSeverity.Warning;
            // CARD-2785: a pty session that is held has no Herdr to look at.
            var ptyHost = runnerSession.Pending!.StartsWith("pty_host_", StringComparison.Ordinal);
            var detail = ptyHost
                ? $"Session {runnerSession.SessionId} has been held for at least {_settings.HerdrPendingAlertMinutes} "
                + $"minute(s) (Pending={runnerSession.Pending}). Input is deferred with no delivery attempt charged. "
                + (PtyHostHold.Describe(runnerSession.Pending, runnerSession.HostPid)
                    ?? $"Host PID {runnerSession.HostPid} does not answer. The runner retries once a minute while the host lives. You can stop the session to end it.")
                : $"Herdr has been unreachable for session {runnerSession.SessionId} for at least "
                + $"{_settings.HerdrPendingAlertMinutes} minute(s) (Pending={runnerSession.Pending}). "
                + "Input is deferred with no delivery attempt charged; the session was not killed "
                + "and will not be relaunched while herdr is down.";

            if (agent is not null)
            {
                _store.AddIncident(new AgentIncident
                {
                    Id = Guid.NewGuid(),
                    AgentId = agent.Id,
                    SessionId = runnerSession.SessionId,
                    Kind = AgentIncidentKind.HerdrUnreachable,
                    Severity = severity,
                    Message = detail,
                    FailureReason = runnerSession.Pending,
                    CreatedAt = now,
                });
                await _unitOfWork.SaveAsync(ct);
            }

            await _alerts.RaiseAsync(
                new AlertRaise(
                    severity,
                    Source: agent is null ? "reconciler" : "supervisor",
                    Title: (ptyHost, agent) switch
                    {
                        (true, _) => "Terminal host unreachable (session held)",
                        (_, null) => "Herdr unreachable (pending adoption)",
                        _ => $"{AgentIncidentKind.HerdrUnreachable}: agent supervision",
                    },
                    Detail: detail,
                    DedupKey: $"herdr:pending:{runnerSession.SessionId}",
                    AgentId: agent?.Id,
                    SessionId: runnerSession.SessionId),
                ct);
        }

    }

    private Task<bool> IsChannelBoundAsync(Guid agentId, CancellationToken ct) =>
        _store.HasChannelAsync(agentId, ct);

    /// <summary>
    /// Pass 3 (CARD-0056) — the mirror of pass 1: the runner is still serving a session the DB has
    /// written off. Each arm is chosen by what the DB row says, and only one of them can end a
    /// process:
    ///
    /// <list type="bullet">
    /// <item><b>No row at all</b> — alert, never kill. Nothing here knows why the row is gone
    /// (cascade delete, a manual reap), and a session nobody can name is still somebody's work.</item>
    /// <item><b>Failed</b> — RE-ADOPT, on positive evidence. This is the default because the case
    /// that created the pass was a healthy session wrongly declared dead.</item>
    /// <item><b>Stopped</b> — an auto-kill arm: an operator already expressed stop intent and
    /// the kill evidently did not take, so retry it for the generation that row still holds
    /// (CARD-2144). A mismatch or a runner without <c>sessionGenerationV1</c> is skipped.</item>
    /// <item><b>Stopping</b> — the same stop intent, with a kill that threw or has not landed (CARD-0691
    /// D-4): once the row is older than <c>StoppingRetryAfterSeconds</c>, retry it the same way.</item>
    /// <item><b>Starting/Running</b> — pass 1's business; the DB and the runner agree the
    /// session is live.</item>
    /// </list>
    /// </summary>
    private async Task<int> ReconcileRunnerAliveSessionsAsync(
        IReadOnlyList<SessionRunnerSessionDto> runnerSessions, DateTime now, RunnerPass pass, CancellationToken ct)
    {
        var running = runnerSessions
            .Where(s => string.Equals(s.Status, "Running", StringComparison.OrdinalIgnoreCase)
                        && string.IsNullOrEmpty(s.Pending))
            .ToList();
        if (running.Count == 0)
            return 0;

        var ids = running.Select(s => s.SessionId).ToList();
        var rows = await _store.FindSessionsAsync(ids, ct);

        var corrections = 0;
        var orphans = new List<Guid>();
        foreach (var runnerSession in pass.Rotate(running, pass.Position.AfterGet, s => s.SessionId))
        {
            if (!rows.TryGetValue(runnerSession.SessionId, out var row))
            {
                orphans.Add(runnerSession.SessionId);
                continue;
            }

            corrections += row.Status switch
            {
                SessionStatus.Failed => await TryReAdoptAsync(row, runnerSession, now, pass, ct),
                SessionStatus.Stopped => await RetryFailedKillAsync(row, runnerSession, now, pass, ct),
                // CARD-0691 D-4: a Stopping row is the same prior stop intent whose kill threw or did
                // not take; after the retry window it gets the same generation-qualified retry.
                SessionStatus.Stopping when StoppingRetryIsDue(row, now) =>
                    await RetryFailedKillAsync(row, runnerSession, now, pass, ct),
                _ => 0,
            };
            if (pass.Unavailable) break;
        }

        if (orphans.Count > 0)
        {
            var named = DescribeOrphans(orphans);
            _logger.LogWarning(
                "Session runner is serving {Count} session(s) with no DB row at all: {SessionIds}",
                orphans.Count, named);
            await _alerts.RaiseAsync(
                new AlertRaise(
                    AlertSeverity.Warning, "reconciler", "Runner session(s) with no database row",
                    Detail: $"{orphans.Count} running session(s) are unknown to the database: "
                        + $"{named}. They are left alone — nothing here knows what "
                        + "they are, and a session nobody can name is still somebody's work.",
                    DedupKey: "reconciler:orphans"),
                ct);
        }

        return corrections;
    }

    /// <summary>
    /// The ids, bounded. CARD-0205: this list was unbounded, and on the day CARD-0204's leak peaked
    /// it rendered 190 guids — 7.4 KB, which overflowed <c>Alerts.Detail</c>'s varchar(4000) and
    /// killed the insert on every 15-second sweep for four days. The COUNT is the signal here and
    /// it is stated exactly; the ids are a sample to start from, and the runner's own session list
    /// is the place to get all of them. Bounding the log line too is not incidental tidying — it
    /// was the same 7.4 KB, written every 15 seconds.
    /// </summary>
    private static string DescribeOrphans(IReadOnlyList<Guid> orphans)
    {
        const int shown = 20;
        if (orphans.Count <= shown)
            return string.Join(", ", orphans);

        return string.Join(", ", orphans.Take(shown))
            + $" (and {orphans.Count - shown} more)";
    }

    /// <summary>
    /// Writes a Failed row back to Running when the runner proves the process is alive.
    ///
    /// <para>Evidence is PRESENCE of health, not absence of bad news: the runner must report a real
    /// process (a Pid or the detached pty-host's HostPid) AND a per-session probe must answer, which
    /// proves the pty-host's pipe is alive and serving rather than merely listed. An idle session's
    /// sequence does not advance, so advancement is deliberately NOT required — requiring it would
    /// declare every quiet session dead, which is the shape of false positive that started all
    /// this. No evidence ⇒ change nothing and alert: unresponsive-but-running is a state for a
    /// human, not something to resolve by guessing.</para>
    ///
    /// <para>The agent pointer is restored only if it still names this session. Otherwise the
    /// session stays unclaimed but Running and VISIBLE, and the operator decides — the constraint
    /// that outranks everything here is that unclaimed must never imply kill.</para>
    /// </summary>
    private async Task<int> TryReAdoptAsync(
        AgentSession row, SessionRunnerSessionDto runnerSession, DateTime now, RunnerPass pass, CancellationToken ct)
    {
        if (_reAdoptions.IsLatched(row.Id))
            return 0;

        var agent = await FindOwningAgentAsync(row.Id, ct);

        if (runnerSession.AcceptedStartedAt is null)
        {
            await ReportLegacyGenerationOnceAsync(row.Id, agent, ct);
            return 0;
        }

        if (!SessionGeneration.Equal(runnerSession.AcceptedStartedAt, row.StartedAt))
            return 0;

        if (!_settings.ReAdoptEnabled)
        {
            await AlertAndIncidentAsync(
                AlertSeverity.Warning, agent, row.Id,
                $"Session {row.Id} reads Failed but the session runner is still running it "
                + $"(pid {Describe(runnerSession)}). Re-adoption is disabled, so nothing was changed.",
                "ReAdoptDisabled", ct);
            return 0;
        }

        if (runnerSession.Pid is null && runnerSession.HostPid is null)
        {
            await AlertAndIncidentAsync(
                AlertSeverity.Error, agent, row.Id,
                $"Session {row.Id} reads Failed and the session runner reports it Running, but names no "
                + "process behind it. Nothing was changed: re-adoption needs positive evidence of a live "
                + "process, and this is a state for a human.",
                "ReAdoptNoProcess", ct);
            return 0;
        }

        var cap = Math.Max(0, _settings.MaxReAdoptionsPerSession);
        var herdr = string.Equals(runnerSession.Backend, SessionBackends.Herdr, StringComparison.OrdinalIgnoreCase);
        DateTime? verified = null;
        try
        {
            if (herdr)
                verified = (await _runnerClient.GetAsync(row.Id, ct)).HerdrVerifiedAtUtc;
            else
                await _runnerClient.GetBufferAsync(row.Id, ct);
        }
        catch (Exception ex) when (RunnerDeadline.Expired(ex, ct))
        {
            pass.Missed(row.Id);
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex,
                "Session {SessionId} reads Failed and the runner reports it Running, but the buffer probe "
                + "failed; leaving it alone", row.Id);
            await AlertAndIncidentAsync(
                AlertSeverity.Error, agent, row.Id,
                $"Session {row.Id} reads Failed and the session runner reports it Running, but its buffer "
                + $"probe failed ({ex.Message}). Nothing was changed — unresponsive-but-running is a state "
                + "for a human.",
                "ReAdoptProbeFailed", ct);
            return 0;
        }

        if (herdr && (verified is null || verified < now))
        {
            await AlertAndIncidentAsync(
                AlertSeverity.Error, agent, row.Id,
                $"Session {row.Id} reads Failed and the session runner reports it Running on herdr, "
                + "but HerdrVerifiedAtUtc is absent or stale. Nothing was changed — unresponsive-but-"
                + "running is a state for a human.",
                "ReAdoptProbeFailed", ct);
            return 0;
        }

        await using var lease = await _reAdoptions.TryReserveAsync(row.Id, cap, ct);
        if (lease.AlreadyLatched)
            return 0;

        if (!lease.Allowed)
        {
            if (lease.EscalationEligible)
                await EmitCapEscalationAsync(lease, row, agent, now, ct);
            return 0;
        }

        var probedGeneration = row.StartedAt;
        await using var step = await LockedStep.BeginAsync(_unitOfWork, ct);
        if (!await TryLockAndReloadAsync(row, ct)
            || row.Status != SessionStatus.Failed
            || !SessionGeneration.Equal(row.StartedAt, probedGeneration)
            || await RunnerSlotService.DesktopStopRequestedAsync(_store.RunnerSlots, row, ct))
        {
            return 0;
        }

        var wasFailedBecause = row.FailureReason;
        row.Status = SessionStatus.Running;
        row.EndedAt = null;
        row.ExitCode = null;
        row.ExitSignal = null;
        row.ExitStopIntentJson = null;
        row.FailureReason = null;
        row.LastSeenAt = now;

        var claimed = agent is not null;
        if (agent is { Status: AgentStatus.Failed })
        {
            await _store.ReloadAsync(agent, ct);
            if (string.Equals(agent.PersistentSessionId, row.Id.ToString("D"), StringComparison.OrdinalIgnoreCase)
                && agent.Status == AgentStatus.Failed)
            {
                agent.Status = AgentStatus.Running;
                agent.UpdatedAt = now;
            }
            else
            {
                claimed = false;
            }
        }

        var nextCount = lease.SuccessfulReAdoptions + 1;
        var detail =
            $"Session {row.Id} read Failed while the session runner was still running it "
            + $"(pid {Describe(runnerSession)}); the buffer probe answered, so the row is back to Running "
            + $"(re-adoption {nextCount} of {cap}). "
            + (claimed
                ? "Its agent still points at it and has been restored."
                : "No agent claims it, so it stays unclaimed but visible — stopping it is the operator's "
                  + "call, never this sweep's.")
            + (string.IsNullOrWhiteSpace(wasFailedBecause)
                ? string.Empty
                : $" It had been failed with: {wasFailedBecause}");

        if (agent is not null && claimed)
        {
            _store.AddIncident(new AgentIncident
            {
                Id = Guid.NewGuid(),
                AgentId = agent.Id,
                SessionId = row.Id,
                Kind = AgentIncidentKind.SessionReAdopted,
                Severity = AlertSeverity.Warning,
                Message = ColumnText.Clip(detail, AgentIncident.MessageMaxLength),
                FailureReason = ColumnText.Clip("SessionReAdopted", AgentIncident.FailureReasonMaxLength),
                CreatedAt = now,
            });
        }

        try
        {
            await step.SaveAndCommitAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Re-adoption of session {SessionId} failed to commit", row.Id);
            return 0;
        }

        lease.Commit();

        _logger.LogWarning(
            "Reconciliation re-adopted session {SessionId} ({Claimed}): it was Failed but the runner is "
            + "still serving it. Previous failure reason: {FailureReason}",
            row.Id, claimed ? "agent restored" : "unclaimed", wasFailedBecause ?? "(none)");

        try
        {
            await _alerts.RaiseAsync(
                new AlertRaise(
                    AlertSeverity.Warning,
                    Source: agent is null ? "reconciler" : "supervisor",
                    Title: agent is null
                        ? "Runner session the database had written off"
                        : $"{AgentIncidentKind.SessionReAdopted}: agent supervision",
                    Detail: detail,
                    DedupKey: agent is null
                        ? $"reconciler:readopt:{row.Id}"
                        : $"supervisor:{AgentIncidentKind.SessionReAdopted}:{agent.Id}",
                    AgentId: agent?.Id,
                    SessionId: row.Id),
                ct);
            await _eventBus.PublishToGroupAsync(
                AgentSessionGroups.Session(row.Id),
                "SessionStarted",
                new { sessionId = row.Id, cardId = row.CardId },
                ct);
            if (agent is not null)
                await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agent.Id), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Re-adoption of session {SessionId} committed but publish/alert failed", row.Id);
        }

        return 1;
    }

    private void ApplyExitedSnapshot(AgentSession session, SessionRunnerSessionDto runnerSession, DateTime now)
    {
        _herdr.RecordExitEvidence(session, runnerSession.ExitReason);
        if (!SessionExitEvidence.Apply(session, runnerSession.ExitCode, runnerSession.ExitSignal, runnerSession.ExitStopIntent))
            _logger.LogWarning("Conflicting exit snapshot for session {SessionId}; retaining first evidence", session.Id);
        if (session.Status == SessionStatus.Stopping && SessionStopGuidance.IsRefusal(session.FailureReason))
            session.FailureReason = null;
        session.Status = SessionExitPolicy.IsCleanStop(session.ExitCode, session.ExitSignal,
            runnerSession.ExitReason, session.TerminationSource) ? SessionStatus.Stopped : SessionStatus.Failed;
        if (session.Status == SessionStatus.Failed && string.IsNullOrEmpty(session.FailureReason))
        {
            session.FailureReason =
                $"Reconciliation found the runner exited while the database session was still live ({runnerSession.ExitReason}, "
                + $"code {session.ExitCode?.ToString() ?? "unknown"}). "
                + SessionExitPolicy.Describe(session.ExitCode, session.ExitSignal, session.TerminationSource,
                    SessionExitEvidence.ReadIntent(session.ExitStopIntentJson));
        }
        SessionExitEvidence.RecordEnd(session, runnerSession.ExitReason);
        SessionTermination.Record(session, SessionTermination.FromExitReason(runnerSession.ExitReason, session.ExitSignal, SessionExitEvidence.ReadIntent(session.ExitStopIntentJson)));
        session.EndedAt ??= now;
        session.LastSeenAt = now;
        _logger.LogWarning(
            "Reconciliation closed session {SessionId}: runner reported unobserved exit ({ExitReason})",
            session.Id, runnerSession.ExitReason);
    }

    private static bool GenerationMatches(AgentSession session, SessionRunnerSessionDto runnerSession) =>
        SessionGeneration.Equal(runnerSession.AcceptedStartedAt, session.StartedAt);

    private async Task ReportLegacyGenerationOnceAsync(Guid sessionId, Agent? agent, CancellationToken ct)
    {
        if (!_generationCompat.TryReport(sessionId))
            return;

        _logger.LogWarning(
            "Session {SessionId} has no accepted generation on the runner; automatic exit close and re-adoption are declined.",
            sessionId);
        await _alerts.RaiseAsync(
            new AlertRaise(
                AlertSeverity.Warning,
                Source: "reconciler",
                Title: "Legacy session without generation identity",
                Detail: $"Session {sessionId} produced runner evidence without an accepted generation. "
                    + "Automatic exit mutation and re-adoption are declined until it is launched with a bound generation.",
                DedupKey: $"compat:generation:{sessionId}",
                AgentId: agent?.Id,
                SessionId: sessionId),
            ct);
    }

    private async Task EmitCapEscalationAsync(
        SessionReAdoptionState.ReAdoptionLease lease,
        AgentSession row,
        Agent? agent,
        DateTime now,
        CancellationToken ct)
    {
        var escalation = lease.GetOrCreateEscalation(now, Guid.NewGuid());
        var cap = escalation.Cap;
        var count = escalation.Count;
        var detail =
            $"Re-adopted this session {count} times during this server uptime (cap {cap}). "
            + "A further Failed/runner-Running mismatch was observed; automatic re-adoption is stopped.";

        if (!escalation.IncidentPersisted && agent is not null)
        {
            try
            {
                await _store.PersistEscalationIncidentAsync(new AgentIncident
                {
                    Id = escalation.IncidentId,
                    AgentId = agent.Id,
                    SessionId = row.Id,
                    Kind = AgentIncidentKind.SessionReAdopted,
                    Severity = AlertSeverity.Critical,
                    Message = ColumnText.Clip(detail, AgentIncident.MessageMaxLength),
                    FailureReason = ColumnText.Clip("ReAdoptCapReached", AgentIncident.FailureReasonMaxLength),
                    CreatedAt = escalation.OriginalAt,
                }, ct);

                escalation.IncidentPersisted = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Cap escalation incident persist failed for session {SessionId}", row.Id);
            }
        }
        else if (agent is null)
        {
            escalation.IncidentPersisted = true;
        }

        if (!escalation.AlertSubmitted && (escalation.IncidentPersisted || agent is null))
        {
            try
            {
                await _alerts.RaiseAsync(
                    new AlertRaise(
                        AlertSeverity.Critical,
                        Source: agent is null ? "reconciler" : "supervisor",
                        Title: agent is null
                            ? "Runner session the database had written off"
                            : $"{AgentIncidentKind.SessionReAdopted}: agent supervision",
                        Detail: detail,
                        DedupKey: agent is null
                            ? $"reconciler:readopt-cap:{row.Id}"
                            : $"supervisor:{AgentIncidentKind.SessionReAdopted}:{agent.Id}:cap",
                        AgentId: agent?.Id,
                        SessionId: row.Id),
                    ct);
                escalation.AlertSubmitted = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Cap escalation alert failed for session {SessionId}", row.Id);
            }
        }

        if (escalation.Reported)
        {
            _logger.LogError(
                "Re-adopted this session {Count} times during this server uptime (cap {Cap}). A further Failed/runner-Running mismatch was observed; automatic re-adoption is stopped. Session {SessionId}",
                count, cap, row.Id);
        }
    }

    /// <summary>
    /// The one arm that may end a process: the row says Stopped (or has said Stopping past the retry
    /// window, CARD-0691), so a stop was already asked for this session, and the kill evidently did
    /// not take. Retrying that kill enacts a decision that was already made — it never infers one.
    /// CARD-2144: the retry posts <c>kill-generation</c> for the <c>StartedAt</c> snapshotted before
    /// any runner call. A list or result generation that does not match, or a runner that does not
    /// advertise <c>sessionGenerationV1</c>, is skipped and never falls back to an id kill.
    /// </summary>
    private bool StoppingRetryIsDue(AgentSession row, DateTime now) =>
        _settings.StoppingRetryAfterSeconds > 0
        && now - row.LastSeenAt > TimeSpan.FromSeconds(_settings.StoppingRetryAfterSeconds);

    private async Task<int> RetryFailedKillAsync(
        AgentSession row, SessionRunnerSessionDto runnerSession, DateTime now, RunnerPass pass,
        CancellationToken ct)
    {
        var observedGeneration = row.StartedAt;

        if (!await PassAdvertisesSessionGenerationAsync(pass, ct))
        {
            if (!pass.Unavailable) await ReportKillLegacyOnceAsync(row.Id, ct);
            return 0;
        }

        if (runnerSession.AcceptedStartedAt is null
            || !SessionGeneration.Equal(runnerSession.AcceptedStartedAt, observedGeneration))
        {
            await ReportKillSupersededOnceAsync(row.Id, SessionStopGuidance.Mismatch, ct);
            return 0;
        }

        if (!await RecheckStopRetrySelectionAsync(row, observedGeneration, now, ct))
        {
            await ReportKillSupersededOnceAsync(row.Id, SessionStopGuidance.UnconfirmedStop, ct);
            return 0;
        }

        RunnerKillGenerationResult result;
        try
        {
            result = await _runnerClient.KillGenerationAsync(row.Id, observedGeneration, ct);
        }
        catch (Exception ex) when (RunnerDeadline.Expired(ex, ct))
        {
            pass.Missed(row.Id);
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Re-issuing the kill for {Status} session {SessionId} failed", row.Status, row.Id);
            await _alerts.RaiseAsync(
                new AlertRaise(
                    AlertSeverity.Error, "reconciler", "A stopped session is still running",
                    Detail: $"Session {row.Id} is {row.Status} in the database but the session runner is still "
                        + $"running it, and re-issuing the kill failed: {ex.Message}",
                    DedupKey: $"reconciler:kill:{row.Id}",
                    SessionId: row.Id),
                ct);
            return 0;
        }

        if ((result.Outcome is KillGenerationOutcomes.Killed or KillGenerationOutcomes.AlreadyExited)
            && SessionGeneration.Equal(result.AcceptedStartedAt, observedGeneration))
        {
            _logger.LogWarning(
                "Reconciliation re-issued the kill for session {SessionId}: the DB says {Status} but the "
                + "runner was still running it (pid {Pid})", row.Id, row.Status, Describe(runnerSession));
            return 1;
        }

        await ReportKillSupersededOnceAsync(row.Id,
            result.Outcome == KillGenerationOutcomes.Mismatch
                ? SessionStopGuidance.Mismatch
                : SessionStopGuidance.UnconfirmedStop, ct);
        return 0;
    }

    private async Task<bool> PassAdvertisesSessionGenerationAsync(RunnerPass pass, CancellationToken ct)
    {
        if (pass.GenerationAdvertised is { } known)
            return known;

        bool advertised;
        try
        {
            var capabilities = await _runnerClient.GetCapabilitiesAsync(ct);
            var features = capabilities?.Features;
            advertised = features is not null
                && features.Contains(RunnerCapabilityFeatures.SessionGenerationV1, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (RunnerDeadline.Expired(ex, ct))
        {
            pass.Unavailable = true;
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Session generation capability read failed; the local stop retry is refused for this pass");
            advertised = false;
        }

        pass.GenerationAdvertised = advertised;
        return advertised;
    }

    /// <summary>
    /// The row must still be the selected stop, at the same generation, before the runner call.
    /// The transaction ends here so the row lock does not cover that call.
    /// </summary>
    private async Task<bool> RecheckStopRetrySelectionAsync(
        AgentSession row, DateTime observedGeneration, DateTime now, CancellationToken ct)
    {
        try
        {
            await using var transaction = await _unitOfWork.BeginAsync(ct, joinExisting: false);
            if (!await TryLockAndReloadAsync(row, ct)) return false;
            var stillSelected = row.Status switch
            {
                SessionStatus.Stopped => SessionGeneration.Equal(row.StartedAt, observedGeneration),
                SessionStatus.Stopping => StoppingRetryIsDue(row, now)
                    && SessionGeneration.Equal(row.StartedAt, observedGeneration),
                _ => false,
            };
            await transaction.CommitAsync(ct);
            return stillSelected;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Stop retry recheck failed for session {SessionId}; the kill is skipped", row.Id);
            return false;
        }
    }

    private async Task ReportKillSupersededOnceAsync(Guid sessionId, string guidance, CancellationToken ct)
    {
        if (!_generationCompat.TryReportKillSuperseded(sessionId))
            return;

        _logger.LogWarning(
            "Reconciliation skipped the stop retry for session {SessionId}: the observed generation no longer matches.",
            sessionId);
        await _alerts.RaiseAsync(
            new AlertRaise(
                AlertSeverity.Warning,
                Source: "reconciler",
                Title: "Antiphon could not safely retry the stop",
                Detail: $"Session {sessionId}. {guidance}",
                DedupKey: $"reconciler:kill-superseded:{sessionId:D}",
                SessionId: sessionId),
            ct);
    }

    private async Task ReportKillLegacyOnceAsync(Guid sessionId, CancellationToken ct)
    {
        if (!_generationCompat.TryReportKillLegacy(sessionId))
            return;

        _logger.LogWarning(
            "Reconciliation skipped the stop retry for session {SessionId}: the runner does not advertise sessionGenerationV1.",
            sessionId);
        await _alerts.RaiseAsync(
            new AlertRaise(
                AlertSeverity.Warning,
                Source: "reconciler",
                Title: "Antiphon could not safely retry the stop",
                Detail: $"Session {sessionId}. {SessionStopGuidance.LegacyRunner}",
                DedupKey: $"reconciler:kill-legacy:{sessionId:D}",
                SessionId: sessionId),
            ct);
    }

    /// <summary>The runner answered a GET with 500. A phone-home runner's 500 arrives as a conflict with its own code.</summary>
    private static bool IsFaultInsideRunner(Exception ex) =>
        ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.InternalServerError }
            or ConflictException { Code: PhoneHomeProblemTypes.RunnerInternalError };

    /// <summary>Scoped to one owner and one scan. The next scan probes a silent owner again.</summary>
    private sealed class RunnerPass(RunnerReachabilityState.Cursor start)
    {
        private int _deadlines;
        public RunnerReachabilityState.Cursor Position { get; private set; } = start with { RefreshFirst = false };
        public bool RefreshFirst => start.RefreshFirst;
        public bool Unavailable { get; set; }
        public bool? GenerationAdvertised { get; set; }

        // Only the probe order rotates. Confirmed changes still take locks in session ID order.
        // If a full turn exhausts the budget, resume after the first miss to change the lead.
        private Guid? _firstMiss;
        private int _remaining;

        public IEnumerable<T> Rotate<T>(List<T> sessions, Guid? after, Func<T, Guid> id)
        {
            _firstMiss = null;
            _remaining = sessions.Count;
            foreach (var item in sessions.OrderBy(s => after is Guid last && id(s).CompareTo(last) <= 0).ThenBy(id))
            {
                _remaining--;
                yield return item;
            }
        }

        public void Missed(Guid sessionId, bool cancel = false)
        {
            Unavailable = ++_deadlines >= 2;
            _firstMiss ??= sessionId;
            var after = _remaining == 0 ? _firstMiss.Value : sessionId;
            Position = cancel
                ? Position with { AfterCancel = after, RefreshFirst = Unavailable && !RefreshFirst }
                : Position with { AfterGet = after };
        }
    }

    private Task<Agent?> FindOwningAgentAsync(Guid sessionId, CancellationToken ct) =>
        _store.FindClaimantAsync(sessionId, ct);

    /// <summary>
    /// Raises the alert, and hangs an incident off the owning agent when there is one. The incident
    /// row is written the same way <see cref="AgentSupervisorService.RecordIncidentAsync"/> writes
    /// it — same 1:1 alert, same dedup key — rather than calling that service, which would drag the
    /// whole launch graph (AgentControlService → AgentSessionService → worktrees) into a sweep that
    /// must stay cheap and independent of it. An unclaimed session gets the alert alone: incidents
    /// need an agent to belong to, and that is precisely the session this pass must not lose sight
    /// of, so the alert is not optional.
    /// </summary>
    private async Task AlertAndIncidentAsync(
        AlertSeverity severity, Agent? agent, Guid sessionId, string detail, string failureReason,
        CancellationToken ct)
    {
        if (agent is not null)
        {
            _store.AddIncident(new AgentIncident
            {
                Id = Guid.NewGuid(),
                AgentId = agent.Id,
                SessionId = sessionId,
                Kind = AgentIncidentKind.SessionReAdopted,
                Severity = severity,
                // Clipped for the same reason the alert is (CARD-0205): an incident that cannot be
                // written records nothing, and this one shares AlertAndIncidentAsync's SaveChanges.
                Message = ColumnText.Clip(detail, AgentIncident.MessageMaxLength),
                FailureReason = ColumnText.Clip(failureReason, AgentIncident.FailureReasonMaxLength),
                CreatedAt = _timeProvider.GetUtcNow().UtcDateTime,
            });
            await _unitOfWork.SaveAsync(ct);
        }

        await _alerts.RaiseAsync(
            new AlertRaise(
                severity,
                Source: agent is null ? "reconciler" : "supervisor",
                Title: agent is null
                    ? "Runner session the database had written off"
                    : $"{AgentIncidentKind.SessionReAdopted}: agent supervision",
                Detail: detail,
                DedupKey: agent is null
                    ? $"reconciler:readopt:{sessionId}"
                    : $"supervisor:{AgentIncidentKind.SessionReAdopted}:{agent.Id}",
                AgentId: agent?.Id,
                SessionId: sessionId),
            ct);
    }

    private static string Describe(SessionRunnerSessionDto runnerSession) =>
        $"{runnerSession.Pid?.ToString() ?? "?"}, host {runnerSession.HostPid?.ToString() ?? "?"}";

    private async Task<int> ReconcileAgentsAsync(DateTime now, CancellationToken ct)
    {
        var agentGrace = TimeSpan.FromMilliseconds(Math.Max(0, _settings.AgentGraceMs));
        var workingAgents = await _store.ListRunningAgentsAsync(ct);

        var changedAgentIds = new List<Guid>();
        foreach (var agent in workingAgents)
        {
            // Card-owned agents transition via the orchestrator; interfering here would race it.
            if (agent.CurrentCardId is not null)
                continue;
            // Give normal flows (launch queue lag, session hand-over) time to settle.
            if (now - agent.UpdatedAt < agentGrace)
                continue;

            var hasLiveSession = Guid.TryParse(agent.PersistentSessionId, out var sessionId)
                && await _store.HasLiveSessionAsync(sessionId, LiveStatuses, ct);
            if (hasLiveSession)
                continue;

            agent.Status = AgentStatus.Failed;
            agent.UpdatedAt = now;
            changedAgentIds.Add(agent.Id);
            _logger.LogWarning(
                "Reconciliation flipped agent {AgentId} ({AgentName}) from Working to Failed: no live session",
                agent.Id, agent.Name);
        }

        if (changedAgentIds.Count == 0)
            return 0;

        await _unitOfWork.SaveAsync(ct);
        await _alerts.RaiseAsync(
            new AlertRaise(
                AlertSeverity.Warning, "reconciler", "Reconciliation failed phantom Working agent(s)",
                Detail: $"{changedAgentIds.Count} Working agent(s) had no live session and were flipped to Failed.",
                DedupKey: "reconciler:agents"),
            ct);
        foreach (var agentId in changedAgentIds)
            await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agentId), ct);

        return changedAgentIds.Count;
    }

    /// <summary>
    /// Pass 4 (CARD-0102 / coverage plan P0-3) — REPORT the census this sweep already collects.
    ///
    /// <para>Nothing new is fetched from the runner: pass 3 has fetched its full session list
    /// unconditionally since CARD-0056, and on 2026-08-20 the server log already read
    /// <c>"46 runner sessions with no DB row at all"</c> — four hours before a human found 39
    /// orphaned pty-hosts by hand, during triage of an unrelated incident they had been actively
    /// confusing. The data existed; nobody was told. All this pass adds is the process table and a
    /// threshold.</para>
    ///
    /// <para><b>It raises. It never reaps.</b> That is inherited from CARD-0056 and it outranks
    /// every other consideration here: the false positive that created that card fired on a
    /// perfectly healthy session, and the unclaimed session was the operator's own live
    /// conversation. A pass that resolved this divergence by killing would have killed it
    /// mid-sentence. Two arms, either of which is enough:</para>
    /// <list type="bullet">
    /// <item><b>Unclaimed runner sessions</b> past <c>UnclaimedSessionAlertThreshold</c> — the
    /// database has no row for them at all.</item>
    /// <item><b>Pty-host surplus</b> past <c>PtyHostSurplusAlertThreshold</c> — live
    /// <c>Antiphon.PtyHost</c> processes minus runner sessions that name a child pid which is
    /// actually alive. This is the arm that catches the shape CARD-0102 had: hosts holding
    /// interactive <c>cmd.exe</c> children that never exit, which no linger TTL can ever collect
    /// (<c>HostSession</c> starts the linger clock only AFTER the child exits).</item>
    /// </list>
    ///
    /// <para>An unavailable census (the probe could not read the process table) suppresses the
    /// surplus arm entirely rather than reading as a surplus of zero — "I could not look" must
    /// never be reported as "nothing is there", which is the same rule that makes an unreachable
    /// runner mean nothing rather than "no sessions".</para>
    ///
    /// <para>Deduped by <see cref="PtyHostCensusAlertState"/>, not raised per sweep: at 15 seconds
    /// a tick that alerted every time would write 240 rows an hour, and §6.5 of the plan is
    /// explicit that any incident added without a dedup key AND an escalation path becomes noise
    /// that proves nothing by its absence.</para>
    ///
    /// <para>Deliberately NOT hung off <c>AgentSupervisorHostedService</c> beside the CARD-0067 and
    /// CARD-0082 sweeps: those exist because nothing else has a clock. This one's inputs are
    /// already in this method's hands, once per sweep, and a second timer would take the census
    /// twice and race the first one's dedup window.</para>
    /// </summary>
    private async Task RaiseCensusAlertIfDivergedAsync(
        IReadOnlyList<SessionRunnerSessionDto> runnerSessions, DateTime now, CancellationToken ct)
    {
        if (!_settings.CensusAlertEnabled)
            return;

        var running = runnerSessions
            .Where(s => string.Equals(s.Status, "Running", StringComparison.OrdinalIgnoreCase)
                        && string.IsNullOrEmpty(s.Pending))
            .ToList();

        var runningIds = running.Select(s => s.SessionId).ToList();
        var knownIds = await _store.ListKnownIdsAsync(runningIds, ct);
        var known = knownIds.ToHashSet();
        var unclaimed = running.Where(s => !known.Contains(s.SessionId)).ToList();

        var census = _census.Take();
        // A runner session "has a live agent child" when the runner names a pid AND that pid is in
        // the process table. Trusting the runner's report alone would count a session whose child
        // died but whose host is still standing — which is half of what this pass is looking for.
        var withLiveChild = census.IsUnavailable
            ? 0
            : running.Count(s => s.Pid is int pid && census.LivePids.Contains(pid));
        var surplus = census.IsUnavailable ? 0 : census.PtyHostProcesses - withLiveChild;

        var unclaimedBreach = unclaimed.Count > _settings.UnclaimedSessionAlertThreshold;
        var surplusBreach = !census.IsUnavailable && surplus > _settings.PtyHostSurplusAlertThreshold;
        if (!unclaimedBreach && !surplusBreach)
        {
            _censusAlerts.Clear();
            return;
        }

        var critical =
            unclaimed.Count > _settings.UnclaimedSessionCriticalThreshold
            || (!census.IsUnavailable && surplus > _settings.PtyHostSurplusCriticalThreshold);
        var severity = critical ? AlertSeverity.Critical : AlertSeverity.Warning;

        var liveDbRows = await _store.CountLiveAsync(LiveStatuses, ct);
        var oldestUnclaimed = unclaimed.Count == 0
            ? (TimeSpan?)null
            : now - unclaimed.Min(s => s.StartedAt);

        var detail =
            $"Session census diverged. Runner sessions Running: {running.Count} "
            + $"(with a live agent child: {withLiveChild}, unclaimed by the database: {unclaimed.Count}"
            + (oldestUnclaimed is TimeSpan oldest ? $", oldest unclaimed {Describe(oldest)}" : string.Empty)
            + "). "
            + (census.IsUnavailable
                ? "Process census UNAVAILABLE (the process table could not be read), so the pty-host "
                  + "surplus arm was not evaluated. "
                : $"Live Antiphon.PtyHost processes: {census.PtyHostProcesses} "
                  + $"(surplus over sessions with a live child: {surplus}); live claude processes: "
                  + $"{census.ClaudeProcesses}. ")
            + $"Database sessions in a live status: {liveDbRows}. "
            + "NOTHING WAS KILLED and nothing here ever will be — unclaimed does not imply dead "
            + "(CARD-0056: the session nobody claimed was the operator's own conversation). "
            + "Usual cause is a test suite or a caller that starts sessions on the shared runner and "
            + "does not stop them (CARD-0102).";

        if (!_censusAlerts.ShouldRaise(
                now, (int)severity, TimeSpan.FromMinutes(Math.Max(1, _settings.CensusAlertRepeatMinutes))))
        {
            return;
        }

        _logger.Log(
            critical ? LogLevel.Error : LogLevel.Warning,
            "{Kind}: {Detail}", AgentIncidentKind.PtyHostCensusDiverged, detail);

        // Alert only, with no incident row: an AgentIncident belongs to an agent, and this condition
        // is about the machine rather than any one of them. Same shape the unclaimed-session arm of
        // AlertAndIncidentAsync already takes, and for the same reason.
        await _alerts.RaiseAsync(
            new AlertRaise(
                severity,
                Source: "reconciler",
                Title: $"{AgentIncidentKind.PtyHostCensusDiverged}: session census",
                Detail: detail,
                DedupKey: $"reconciler:{AgentIncidentKind.PtyHostCensusDiverged}"),
            ct);
    }

    private static string Describe(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{span.TotalHours:0.#}h"
        : span.TotalMinutes >= 1 ? $"{span.TotalMinutes:0}m"
        : $"{span.TotalSeconds:0}s";
}
