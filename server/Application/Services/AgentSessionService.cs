using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Domain.StateMachine;
using Antiphon.Server.Domain.ValueObjects;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

public sealed class AgentSessionService : IDelegateSessionStopper
{
    internal SessionMessageQueueService MessageQueue => _messageQueue;
    private const string MemoryKilledFailureReason = "MemoryKilled: agent exceeded the configured memory limit.";
    public const string ClaudeSessionNotFoundFailureReason = ResumeTargetMissingException.ClaudeSessionNotFound;
    private const string ClaudeSessionNotFoundNeedle = "No conversation found with session ID:";

    private readonly AppDbContext _db;
    private readonly IWorktreeManager _worktreeManager;
    private readonly WorkspaceHookService _hookService;
    private readonly IAgentProtocolAdapterFactory _adapterFactory;
    private readonly AgentSessionRuntime _runtime;
    private readonly IEventBus _eventBus;
    private readonly SessionMessageQueueService _messageQueue;
    // Incidents are recorded through AgentSupervisorService, which reaches back to this service via
    // AgentControlService — so it can only be resolved from a scope of its own, not injected.
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AgentSessionSettings _settings;
    // Boot-prompt retry + transcript late-confirm knobs live with the queue's delivery verification
    // (CARD-0056 slice 3): both answer "did the body we typed actually reach the composer", and the
    // late-confirm reuses the queue's matcher outright.
    private readonly DeliveryVerificationSettings _verification;
    private readonly DelegationSettings _delegationSettings;
    private readonly ContextWindowSettings _contextWindow;
    private readonly PtyDeliveryProfile? _ptyProfile;
    // CARD-0292 S1: optional the way _ptyProfile is — production DI supplies the singleton probe;
    // a hand-built harness without one simply never skips the /remote-control send.
    private readonly IRcBridgeProbe? _rcProbe;
    private readonly ILaunchOwnership? _launchOwnership;
    // CARD-0679 D-8: the eligibility probe for a remote launch that lost its connection. Null in a
    // local-only world, where the launch keeps today's single attempt.
    private readonly ISessionRunnerDirectory? _directory;
    private readonly PhoneHomeRunnerSettings _phoneHome;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AgentSessionService> _logger;
    private readonly ChannelInboundWakeSignal? _channelInboundWake;
    private readonly IHerdrLane _herdr;
    private readonly IAgentKindIntegrations _kindIntegrations;
    private readonly DispatchBriefRecoveryAdmission? _briefRecovery;

    /// <summary>
    /// Provenance of the kill <see cref="LaunchInteractiveProcessAsync"/> just issued for the
    /// catch below. Scoped to this service instance; cleared when that catch reads it.
    /// </summary>
    private LaunchCleanupKill? _pendingCleanupKill;

    /// <summary>
    /// CARD-1508. Copied off the adapter before dispose. Null leaves the process-exit sentence unchanged.
    /// </summary>
    private string? _pendingStartupFailureOutcome;

    private readonly record struct LaunchCleanupKill(
        bool KilledThisGeneration,
        DateTime Generation,
        DateTime IssuedAt,
        AgentExitReason? ObservedReason,
        int? ObservedExitCode,
        int? ObservedExitSignal);

    public AgentSessionService(
        AppDbContext db,
        IWorktreeManager worktreeManager,
        WorkspaceHookService hookService,
        IAgentProtocolAdapterFactory adapterFactory,
        AgentSessionRuntime runtime,
        IEventBus eventBus,
        SessionMessageQueueService messageQueue,
        IServiceScopeFactory scopeFactory,
        IOptions<AgentSessionSettings> settings,
        IOptions<SupervisionSettings> supervision,
        TimeProvider timeProvider,
        ILogger<AgentSessionService> logger,
        IOptions<DelegationSettings>? delegationSettings = null,
        PtyDeliveryProfile? ptyProfile = null,
        IRcBridgeProbe? rcProbe = null,
        ILaunchOwnership? launchOwnership = null,
        // CARD-0312 S3: configuration only, so a ready-failure message can name the context
        // fullness that explains it. Optional; absent, the message is exactly today's.
        IOptions<ContextWindowSettings>? contextWindow = null,
        ISessionRunnerDirectory? directory = null,
        IOptions<PhoneHomeRunnerSettings>? phoneHome = null,
        ChannelInboundWakeSignal? channelInboundWake = null,
        // Herdr boundary: optional for hand-built harnesses, which get a lane over this service's own context.
        IHerdrLane? herdrLane = null,
        // Codex boundary: optional for hand-built harnesses, which get the launch-only default.
        IAgentKindIntegrations? kindIntegrations = null,
        DispatchBriefRecoveryAdmission? briefRecovery = null)
    {
        _db = db;
        _kindIntegrations = kindIntegrations ?? AgentKindIntegrations.Default;
        _briefRecovery = briefRecovery;
        _worktreeManager = worktreeManager;
        _hookService = hookService;
        _adapterFactory = adapterFactory;
        _runtime = runtime;
        _eventBus = eventBus;
        _messageQueue = messageQueue;
        _channelInboundWake = channelInboundWake;
        _herdr = herdrLane ?? HerdrLane.ForContext(new HerdrLaneStore(db));
        _scopeFactory = scopeFactory;
        _settings = settings.Value;
        _verification = supervision.Value.DeliveryVerification;
        _timeProvider = timeProvider;
        _logger = logger;
        _delegationSettings = delegationSettings?.Value ?? new DelegationSettings();
        _ptyProfile = ptyProfile;
        _rcProbe = rcProbe;
        _launchOwnership = launchOwnership;
        _contextWindow = contextWindow?.Value ?? new ContextWindowSettings();
        _directory = directory;
        _phoneHome = phoneHome?.Value ?? new PhoneHomeRunnerSettings();
    }

    /// <summary>
    /// Same conservative default as <see cref="SessionMessageQueueService"/>: tests (and any
    /// construction that forgets the profile) get the inbox conhost ceilings.
    /// </summary>
    private PtyDeliveryCeilings Ceilings =>
        _ptyProfile?.Ceilings
        ?? _delegationSettings.CeilingsFor(PtyBackend.InboxConhost, "no pty profile — assuming the default backend");

    public async Task<AgentSessionStartResult> StartAsync(
        StartAgentSessionRequest request,
        AgentLaunchSpec launchSpec,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt))
            throw new ValidationException(nameof(request.Prompt), "Prompt must not be empty.");

        var card = await LoadCardAsync(request.CardId, ct);
        var hasActiveSession = await _db.AgentSessions.AnyAsync(
            s => s.CardId == card.Id
                && (s.Status == SessionStatus.Starting
                    || s.Status == SessionStatus.Running
                    || s.Status == SessionStatus.Stopping)
                && (request.PreclaimedSessionId == null || s.Id != request.PreclaimedSessionId.Value),
            ct);
        if (hasActiveSession)
            throw new ConflictException($"Card '{card.Identifier}' already has an active agent session.");

        var now = UtcNow();
        var activeDefinition = card.Board.WorkflowDefinitions
            .FirstOrDefault(d => request.BoardWorkflowDefinitionId is not null && d.Id == request.BoardWorkflowDefinitionId)
            ?? card.Board.WorkflowDefinitions
                .Where(d => d.IsActive)
                .OrderByDescending(d => d.Version)
                .FirstOrDefault();
        if (request.BoardWorkflowDefinitionId is not null && activeDefinition?.Id != request.BoardWorkflowDefinitionId)
        {
            throw new ValidationException(
                nameof(request.BoardWorkflowDefinitionId),
                "Pinned board workflow definition does not belong to this card's board.");
        }
        var hooks = ParseHooks(activeDefinition);
        var prompt = request.Prompt;

        var attempt = new RunAttempt
        {
            Id = Guid.NewGuid(),
            CardId = card.Id,
            BoardWorkflowDefinitionId = activeDefinition?.Id,
            AttemptNumber = await NextAttemptNumberAsync(card.Id, ct),
            Phase = RunPhase.PreparingWorkspace,
            CreatedAt = now,
            StartedAt = now,
            LastEventAt = now,
            PhaseStartedAt = now,
            Prompt = prompt,
            Card = card
        };
        _db.RunAttempts.Add(attempt);
        await _db.SaveChangesAsync(ct);

        AgentSession? session = null;
        IAgentProtocolAdapter? adapter = null;
        var claimedLaunch = false;
        var enrichReadinessFailure = false;
        DateTime? bootWriteStartedAt = null;
        var bootWriteInFlight = false;
        long? bootWriteBaseline = null;

        try
        {
            var (worktree, createdWorktree) = await ResolveOrCreateWorktreeAsync(card, attempt, ct);

            var hookContext = new WorkspaceHookContext(
                worktree.Path,
                CardId: card.Identifier,
                WorktreePath: worktree.Path);
            if (createdWorktree)
                await _hookService.RunAfterCreateAsync(hookContext, hooks, ct);

            RunAttemptStateMachine.Transition(attempt, RunPhase.BuildingPrompt, UtcNow());
            prompt = BuildLaunchPrompt(request, card, worktree, activeDefinition);
            attempt.Prompt = prompt;
            await _db.SaveChangesAsync(ct);

            await _hookService.RunBeforeRunAsync(hookContext, hooks, ct);

            RunAttemptStateMachine.Transition(attempt, RunPhase.LaunchingAgent, UtcNow());
            await _db.SaveChangesAsync(ct);

            session = await ResolveSessionAsync(request, card, worktree, ct);
            card.OwnerSessionId = session.Id;
            attempt.AgentSessionId = session.Id;
            attempt.AgentSession = session;
            await _db.SaveChangesAsync(ct);

            adapter = _adapterFactory.Create(request.AgentKind, session.RunnerId);
            var spec = await BuildRuntimeLaunchSpecAsync(launchSpec, session, worktree.Path, resumeMode: null, ct);
            EnsureHerdrLaunchAllowed(session, spec);
            claimedLaunch = _launchOwnership?.TryRegister(session.Id, session.StartedAt) ?? false;
            await AdmitWorkspaceAsync(session, ct);
            await adapter.StartAsync(spec, ct);

            RunAttemptStateMachine.Transition(attempt, RunPhase.InitializingSession, UtcNow());
            await _db.SaveChangesAsync(ct);

            await CaptureGrokRulesReceiptAsync(session, ct);
            await WaitForReadyOrThrowAsync(adapter, ct);
            session.Status = SessionStatus.Running;
            session.LastSeenAt = UtcNow();
            await _db.SaveChangesAsync(ct);

            RunAttemptStateMachine.Transition(attempt, RunPhase.StreamingTurn, UtcNow());
            await InitializeGrokRulesAsync(session, ct);
            await _db.SaveChangesAsync(ct);

            await _eventBus.PublishToGroupAsync(
                AgentSessionGroups.Session(session.Id),
                "SessionStarted",
                new { sessionId = session.Id, cardId = card.Id, runAttemptId = attempt.Id },
                ct);
            await _eventBus.PublishToAllAsync(
                "CardChanged",
                new { boardId = card.BoardId, cardId = card.Id },
                ct);

            // Best-effort (it is monitoring here too); the WORK prompt below stays fatal on failure
            // — that prompt is the session's whole purpose. Pass the card's assigned agent so an
            // RcDegraded Warning has something to hang on; card spawn with no assigned agent still
            // degrades (log only), matching the unclaimed-session path.
            await SendRemoteControlCommandsAsync(
                adapter, request.RemoteControlName, session, card.AssignedAgentId, resumeMode: null, ct);

            if (await _messageQueue.IsModalBlockedAsync(session.Id, ct))
            {
                await PersistDeferredOriginalWorkAsync(session, attempt, prompt, ct);
                session.Status = SessionStatus.Running;
                session.LastSeenAt = UtcNow();
                attempt.LastEventAt = UtcNow();
                await _db.SaveChangesAsync(ct);
                return new AgentSessionStartResult(session.Id, attempt.Id, worktree.Id, false);
            }

            bootWriteBaseline = await CaptureBootConfirmBaselineAsync(session.Id, ct);
            bootWriteStartedAt = UtcNow();
            bootWriteInFlight = true;
            await SendBootPromptWithRetryAsync(adapter, prompt, session.Id, ct);
            bootWriteInFlight = false;
            var firstDeltaReceived = await adapter.WaitForFirstPromptOutputAsync(
                TimeSpan.FromMilliseconds(Math.Max(100, _settings.FirstDeltaTimeoutMs)),
                ct);

            attempt.LastEventAt = UtcNow();
            session.LastSeenAt = UtcNow();
            if (!firstDeltaReceived)
            {
                if (!await TryMarkMemoryKilledAsync(session, attempt, adapter))
                {
                    RunAttemptStateMachine.Transition(attempt, RunPhase.TimedOut, UtcNow());
                    session.Status = SessionStatus.Failed;
                    session.FailureReason = "Timed out waiting for first agent output.";
                    session.EndedAt = UtcNow();
                    SessionTermination.Record(session, SessionTerminationSource.SystemRequest);
                    await adapter.KillAsync(TimeSpan.FromMilliseconds(Math.Max(100, _settings.KillGraceMs)), ct);
                    await adapter.DisposeAsync();
                }
            }
            else
            {
                var turn = await adapter.WaitForTurnCompleteAsync(ct);
                if (await TryMarkMemoryKilledAsync(session, attempt, adapter))
                {
                    // Persisted below.
                }
                else if (turn.StopReason == TranscriptKinds.StopReasons.Cancelled)
                {
                    // Retain the Running session and unfinished attempt without leaving it in
                    // the stall scanner's StreamingTurn set. A timestamp refresh alone would
                    // only postpone the automatic kill of a session waiting for operator input.
                    // The ceiling is the launch turn. A later follow-up has a higher sequence
                    // even when ending a provisional arm moves PhaseStartedAt past its CreatedAt.
                    RunAttemptStateMachine.RememberLaunchPromptCeiling(
                        attempt, await ReadLaunchPromptCeilingAsync(session.Id, ct));
                    RunAttemptStateMachine.Transition(attempt, RunPhase.AwaitingInput, UtcNow());
                    _logger.LogInformation(
                        "Agent turn interrupted for session {SessionId}; retaining run attempt {RunAttemptId}",
                        session.Id, attempt.Id);
                }
                else if (turn.TurnCompleted)
                {
                    RunAttemptStateMachine.Transition(attempt, RunPhase.Finishing, UtcNow());
                    await _db.SaveChangesAsync(ct);

                    await _hookService.RunAfterRunAsync(hookContext, hooks, ct);

                    RunAttemptStateMachine.Transition(attempt, RunPhase.Succeeded, UtcNow());
                }
                else
                {
                    RunAttemptStateMachine.Transition(attempt, RunPhase.TimedOut, UtcNow());
                    session.Status = SessionStatus.Failed;
                    session.FailureReason = "Timed out waiting for the agent turn to complete.";
                    session.EndedAt = UtcNow();
                    SessionTermination.Record(session, SessionTerminationSource.SystemRequest);
                    await adapter.KillAsync(TimeSpan.FromMilliseconds(Math.Max(100, _settings.KillGraceMs)), ct);
                    await adapter.DisposeAsync();
                }
            }

            await _db.SaveChangesAsync(ct);

            return new AgentSessionStartResult(session.Id, attempt.Id, worktree.Id, firstDeltaReceived);
        }
        catch (Exception ex) when (session?.Status == SessionStatus.Running
            && (ex is InputDeliveryUncertainException || bootWriteInFlight && InputDeliveryUncertainException.Is(ex)))
        {
            _logger.LogWarning("Input delivery unknown during card launch for session {SessionId}; retaining the process", session.Id);
            await PersistDeferredOriginalWorkAsync(session, attempt, prompt, CancellationToken.None);
            if (bootWriteStartedAt is { } writtenAt)
            {
                var row = await _db.SessionQueuedMessages.SingleAsync(m => m.DeferredFromRunAttemptId == attempt.Id, CancellationToken.None);
                row.Status = QueuedMessageStatus.Sent;
                row.SentAt = writtenAt;
                row.DeliveryAttempts = 1;
                row.LastDeliveryStartedAt = writtenAt;
                row.LastDeliveryGeneration = SessionGeneration.Normalize(session.StartedAt);
                row.LastDeliveryBaselineSequence = bootWriteBaseline;
            }
            RunAttemptStateMachine.Transition(attempt, RunPhase.AwaitingInput, UtcNow());
            await _db.SaveChangesAsync(CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            return new AgentSessionStartResult(session.Id, attempt.Id, attempt.WorktreeId!.Value, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to start agent session for card {CardId}", card.Id);

            if (ex is RunnerCapabilityMismatchException && session is not null)
                await RecordRunnerBuildStaleAsync(session.Id, ex.Message, CancellationToken.None);

            // FIRST, before any bookkeeping: kill what this launch started. Anything thrown outside
            // the two timeout branches above (WaitForReadyOrThrowAsync, the remote-control commands,
            // a SaveChanges) used to reach only DisposeAsync — which leaks the process (see
            // KillAndDisposeAsync). Teardown must not depend on the DB write below succeeding.
            if (adapter is not null)
                await KillAndDisposeAsync(adapter);

            attempt.ErrorDetails = ColumnText.Clip(ex.Message, 4000);
            if (!RunAttemptStateMachine.IsTerminal(attempt.Phase))
                RunAttemptStateMachine.Transition(attempt, RunPhase.Failed, UtcNow());

            if (session is not null)
            {
                session.Status = SessionStatus.Failed;
                session.FailureReason = ColumnText.Clip(ex.Message, 2000);
                session.EndedAt = UtcNow();
                // CARD-0056: teardown already ran (KillAndDisposeAsync above). Stamp after the kill
                // on this catch because that order outranks the CARD-0256 stamp-before-kill rule;
                // the DB write is what carries the source, and the exit-event scope only writes
                // when it still sees Unknown.
                SessionTermination.Record(session, SessionTerminationSource.SystemRequest);
                if (ex is AgentLaunchBlockedException blocked)
                {
                    session.LaunchBlock = GrokSignInIncident.ToSessionBlock(blocked.Block.Kind);
                    if (blocked.Block.Kind == AgentLaunchBlockKind.ProviderSignInRequired)
                        await RecordProviderSignInRequiredAsync(session.Id, blocked, CancellationToken.None);
                }
            }

            await _db.SaveChangesAsync(CancellationToken.None);

            enrichReadinessFailure = ex is AgentNotReadyException;
            throw;
        }
        finally
        {
            if (claimedLaunch && session is not null)
                _launchOwnership?.Unregister(session.Id);
            if (enrichReadinessFailure && session is not null)
                await EnrichReadinessFailureAsync(session.Id, session.StartedAt, session.FailureReason, ct);
        }
    }

    /// <summary>
    /// Launches a cardless, human-driven interactive session that was pre-created in Starting state.
    /// Unlike <see cref="StartAsync"/> there is no card, worktree, workflow or run attempt: the agent
    /// process is spawned in the session's Cwd and left Running for the user to drive via the web
    /// terminal. No work prompt is sent unless <paramref name="initialPrompt"/> is supplied
    /// (optionally the remote-control commands are, if requested). Agent.Details is standing-job
    /// metadata and is never used as this body (CARD-0283).
    /// With <paramref name="resume"/> the agent's previous Claude conversation (same session id) is
    /// resumed strictly; unavailable continuity is held for an explicit operator decision.
    /// </summary>
    public async Task LaunchInteractiveAsync(
        Guid sessionId,
        Guid agentId,
        AgentLaunchSpec launchSpec,
        string? remoteControlName,
        bool resume,
        LaunchNotes? notes,
        CancellationToken ct,
        string? initialPrompt = null,
        DateTime? acceptedGeneration = null,
        Action? releaseLaunchOwnership = null)
    {
        var session = await _db.AgentSessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct)
            ?? throw new NotFoundException(nameof(AgentSession), sessionId);

        // Queued work carries the generation accepted by its caller. Direct launches capture
        // it here. PostgreSQL timestamps persist microseconds, rather than .NET's 100ns ticks.
        var generation = acceptedGeneration ?? session.StartedAt;
        generation = new DateTime(generation.Ticks - generation.Ticks % 10, generation.Kind);
        if (session.StartedAt.Ticks / 10 != generation.Ticks / 10) return;

        try
        {
            await LaunchInteractiveProcessAsync(
                session, agentId, launchSpec, remoteControlName,
                resume ? AgentSessionResumeMode.Resume : null, notes, initialPrompt, generation, ct);
        }
        catch (Exception ex) when (ex is not WorkspaceAdmissionBusyException
            && (!ct.IsCancellationRequested || ex is AgentNotReadyException))
        {
            _logger.LogWarning(ex, "Failed to start interactive agent session {SessionId}", sessionId);
            await using var evidenceTransaction = _db.Database.CurrentTransaction is null
                ? await _db.Database.BeginTransactionAsync(CancellationToken.None) : null;
            // Session before agent, matching CloseSessionOnExitAsync. The opposite order
            // deadlocks that observer (40P01) and drops this not-ready error (CARD-1190).
            await _db.AgentSessions.FromSqlInterpolated(
                $"""SELECT * FROM "AgentSessions" WHERE "Id" = {sessionId} FOR UPDATE""").AsNoTracking().SingleAsync(CancellationToken.None);
            // Serialize status/pointer writers and deletion, while allowing the independent
            // incident writer's FK KEY SHARE lock. FOR UPDATE makes that awaited insert wait
            // for this transaction, which cannot commit until the incident writer returns.
            await _db.Agents.FromSqlInterpolated($"SELECT * FROM \"Agents\" WHERE \"Id\" = {agentId} FOR NO KEY UPDATE")
                .AsNoTracking().SingleOrDefaultAsync(CancellationToken.None);
            // Cleanup's exit observer has its own context. Re-read before merging typed
            // evidence so an unrelated catch cannot overwrite its proven timeout.
            await _db.Entry(session).ReloadAsync(CancellationToken.None);
            // Superseded work has settled. Do not turn its failure into evidence or
            // a queued-launch alert attached to the newer generation.
            var cleanupKill = _pendingCleanupKill;
            _pendingCleanupKill = null;
            var startupFailure = _pendingStartupFailureOutcome;
            _pendingStartupFailureOutcome = null;
            if (session.StartedAt != generation) return;
            session.RestartFailureKind = new RestartFailurePolicy().Classify(ex);
            _herdr.RecordLaunchFailureEvidence(session, ex);
            var stoppedCheck = session.TerminationSource == SessionTerminationSource.OperatorRequest;
            // CARD-1190: clear ProcessExit only when it is the exit this cleanup's kill produced.
            // A stamp from another generation, one whose time predates the kill, or a natural
            // ProcessExited cause must not become SystemRequest / "did not become ready".
            var boundToThisKill = LaunchKillOwnsProcessExit(session, cleanupKill, generation);
            if (session.TerminationSource == SessionTerminationSource.ProcessExit && !boundToThisKill)
            {
                if (session.Status is SessionStatus.Starting or SessionStatus.Running or SessionStatus.Stopping)
                    session.Status = SessionStatus.Failed;
                session.LastSeenAt = UtcNow();
            }
            else
            {
                session.Status = stoppedCheck ? SessionStatus.Stopped : SessionStatus.Failed;
                session.FailureReason = ColumnText.Clip(ex.Message, 2000);
                session.EndedAt = UtcNow();
                session.LastSeenAt = session.EndedAt.Value;
                // R5 repair: the runner ran this generation and observed its exit; record that evidence
                // rather than a platform stop.
                if (ex is RemoteLaunchAlreadyExitedException exited)
                {
                    SessionExitEvidence.Apply(session, exited.ExitCode, exited.ExitSignal, exited.ExitStopIntent);
                    SessionTermination.Record(session, SessionTermination.FromExitReason(exited.ExitReason));
                }
                else if (boundToThisKill)
                    session.TerminationSource = SessionTerminationSource.Unknown;
                SessionTermination.Record(session, SessionTerminationSource.SystemRequest);
            }

            if (!string.IsNullOrWhiteSpace(startupFailure))
            {
                session.FailureReason = ColumnText.Clip(
                    // The adapter that reported the outcome was created for session.AgentKind.
                    _kindIntegrations.For(session.AgentKind)
                        .MergeStartupFailureReason(session.FailureReason, startupFailure, session.ExitCode),
                    2000);
            }

            if (ex is AgentLaunchBlockedException blocked)
            {
                session.LaunchBlock = GrokSignInIncident.ToSessionBlock(blocked.Block.Kind);
                if (blocked.Block.Kind == AgentLaunchBlockKind.ProviderSignInRequired)
                    await RecordProviderSignInRequiredAsync(session.Id, blocked, CancellationToken.None, agentId);
            }

            // The Start API already flipped the agent to Running before this background launch ran.
            // Without rolling that back the UI shows a phantom "Running" agent with no live session
            // and no error. Failed makes the outcome visible and re-enables the Start button.
            var agent = await _db.Agents.FirstOrDefaultAsync(a => a.Id == agentId, CancellationToken.None);
            if (agent is not null
                && agent.Status == AgentStatus.Running
                && string.Equals(agent.PersistentSessionId, sessionId.ToString("D"), StringComparison.OrdinalIgnoreCase))
            {
                agent.Status = stoppedCheck ? AgentStatus.Stopped : AgentStatus.Failed;
                agent.UpdatedAt = UtcNow();
            }

            if (!stoppedCheck && session.RestartFailureKind == RestartFailureKind.ContinuityUnavailable
                && agent?.PersistentSessionId == sessionId.ToString("D"))
                await new StandingContinuityState(new StandingContinuityStore(_db), new EfUnitOfWork(_db), _timeProvider).HoldAsync(agentId, sessionId,
                    StandingContinuityReason.NativeSessionMissing, CancellationToken.None);
            await _db.SaveChangesAsync(CancellationToken.None);
            // Commit the failure before releasing ownership or notifying clients.
            if (evidenceTransaction is not null)
                await evidenceTransaction.CommitAsync(CancellationToken.None);
            // CARD-0664 D-2: the ended status is committed unless a caller's transaction still holds it;
            // then the row is an orphan after grace and the reconcile releases it.
            if (_db.Database.CurrentTransaction is null)
                await ReleaseSessionConsumersAsync(sessionId);

            // A retry must be able to reserve the session as soon as the failed launch is announced.
            // The queue still observes the original failure after optional diagnostics settle.
            var enrichReadinessFailure = ex is AgentNotReadyException;
            if (enrichReadinessFailure)
                releaseLaunchOwnership?.Invoke();
            await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agentId), CancellationToken.None);

            if (enrichReadinessFailure)
                await EnrichReadinessFailureAsync(sessionId, generation, session.FailureReason, ct);
            throw;
        }
    }

    private async Task LaunchInteractiveProcessAsync(
        AgentSession session,
        Guid agentId,
        AgentLaunchSpec launchSpec,
        string? remoteControlName,
        AgentSessionResumeMode? resumeMode,
        LaunchNotes? notes,
        string? initialPrompt,
        DateTime acceptedGeneration,
        CancellationToken ct)
    {
        IAgentProtocolAdapter? adapter = null;
        try
        {
            await RequireCurrentCheckLaunchAsync(session, agentId, acceptedGeneration, ct);
            // Standing resume preserves native identity even when local storage cannot be inspected.
            if (session.CardId is not null || session.WorktreeId is not null)
                resumeMode = ApplyEffectiveResumeMode(session, launchSpec, resumeMode);
            var spec = await BuildRuntimeLaunchSpecAsync(launchSpec, session, session.Cwd, resumeMode, ct);
            spec = spec with { AcceptedStartedAt = acceptedGeneration };
            if (spec.VerificationBinding is { } binding
                && !SessionGeneration.Equal(binding.Generation.AcceptedStartedAt, acceptedGeneration))
            {
                throw new ConflictException(
                    $"Verification binding generation disagrees with the launch generation ({SessionGeneration.BindingMismatch}).",
                    SessionGeneration.BindingMismatch);
            }

            EnsureHerdrLaunchAllowed(session, spec);
            await RequireCurrentCheckLaunchAsync(session, agentId, acceptedGeneration, ct);
            await AdmitWorkspaceAsync(session, ct);
            adapter = _adapterFactory.Create(session.AgentKind, session.RunnerId);

            // CARD-0679 D-8: for a remote session the Start-to-ready segment survives a lost
            // phone-home connection. Nothing has been typed yet, so a loss after the runner
            // acknowledged the Launch re-attaches to the session it holds, and a loss before the ack
            // sends the same Launch (same generation fence) again. The row stays Starting throughout.
            var remoteRunnerId = _directory is not null && !string.IsNullOrWhiteSpace(session.RunnerId)
                ? session.RunnerId
                : null;
            var retries = Math.Max(0, _phoneHome.LaunchTransportRetries);
            var waited = TimeSpan.Zero;
            var reattach = false;
            var receiptCaptured = false;
            var launchMayHaveLanded = false;
            for (var attempt = 1; ; attempt++)
            {
                var acked = reattach;
                try
                {
                    adapter ??= _adapterFactory.Create(session.AgentKind, session.RunnerId);
                    if (reattach)
                    {
                        await ((IAttachableProtocolAdapter)adapter).AttachAsync(session.Id, ct);
                    }
                    else
                    {
                        await adapter.StartAsync(spec, ct);
                        acked = true;
                    }

                    if (!receiptCaptured)
                    {
                        await CaptureGrokRulesReceiptAsync(session, ct);
                        receiptCaptured = true;
                    }

                    // GitHub #74, #187: a resumed Herdr conversation already shows its history and composer, never
                    // the first-launch ready screen, so waiting for that screen only times out and kills the pane.
                    // Which check runs is decided per agent kind and backend.
                    await WaitForReadyOrThrowAsync(adapter,
                        LaunchReadinessPolicy.For(session.AgentKind, session.SessionBackend, resumeMode), ct);
                    break;
                }
                // R5 repair (review 137c1631): a re-sent Launch whose first send landed, ran and
                // exited. The launch happened and ended: no retry, no second start, and nothing left
                // on the runner to kill, so the adapter is released without the kill path.
                catch (RemoteLaunchAlreadyExitedException exited) when (remoteRunnerId is not null)
                {
                    _logger.LogWarning(
                        "Remote launch of session {SessionId} on runner {RunnerId} already ran and exited "
                        + "(exit code {ExitCode}, reason {ExitReason}) before its re-send on attempt {Attempt}",
                        session.Id, remoteRunnerId, exited.ExitCode, exited.ExitReason, attempt);
                    if (adapter is not null)
                        await adapter.DisposeAsync();
                    adapter = null;
                    throw;
                }
                // A re-attach wraps its Get failure ("Cannot attach: ..."), so its cause is read too.
                catch (Exception ex) when (remoteRunnerId is not null
                    && !ct.IsCancellationRequested
                    && (PhoneHomeTransportLoss.Is(ex)
                        || (reattach && ex.InnerException is { } cause && PhoneHomeTransportLoss.Is(cause))))
                {
                    var phase = acked ? RemoteLaunchTransportLostException.PostAck : RemoteLaunchTransportLostException.PreAck;
                    // The loss itself, not the attach wrapper, whose text says the runner does not
                    // know a session it does hold.
                    var loss = PhoneHomeTransportLoss.Is(ex) ? ex : ex.InnerException!;
                    launchMayHaveLanded |= acked
                        || loss is PhoneHomeTransportException { Code: PhoneHomeProblemTypes.ConnectionClosedInFlight };
                    // Never a kill: the session the runner holds is the one a retry re-attaches to.
                    var attachable = adapter is null or IAttachableProtocolAdapter;
                    if (adapter is not null)
                        await adapter.DisposeAsync();
                    adapter = null;
                    await RecordLaunchTransportLossAsync(session, remoteRunnerId, phase, attempt, loss, ct);

                    int? timedOutAfter = null;
                    if (attempt <= retries && (!acked || attachable))
                    {
                        var (eligible, spent) = await WaitForRunnerEligibleAsync(remoteRunnerId, ct);
                        waited += spent;
                        if (eligible)
                        {
                            reattach = acked;
                            continue;
                        }

                        timedOutAfter = Math.Max(1, _phoneHome.LaunchReattachWaitSeconds);
                    }

                    var lost = new RemoteLaunchTransportLostException(
                        remoteRunnerId, phase, attempt, retries, waited, timedOutAfter, loss);
                    // The runner holds (or may hold) the session under this generation and no
                    // connection can carry the kill now, so it is sent when the runner is back.
                    if (launchMayHaveLanded)
                        await RecordLaunchDeferredKillAsync(session, remoteRunnerId, acceptedGeneration, lost);
                    throw lost;
                }
            }

            await RequireCurrentCheckLaunchAsync(session, agentId, acceptedGeneration, ct);
            session.Status = SessionStatus.Running;
            session.LastSeenAt = UtcNow();
            await _db.SaveChangesAsync(ct);

            _channelInboundWake?.Signal(agentId);

            // Before anything types into the session: if the reused transcript still reads
            // mid-turn, the old process died before its TurnEnd — state the truth (boundary
            // record) so working/idle, the queue and the cards all read idle, not "Working"
            // forever (live miss 2026-08-08).
            await RequireCurrentCheckLaunchAsync(session, agentId, acceptedGeneration, ct);
            var interruptedTurn = await WriteRestartBoundaryIfInterruptedAsync(session.Id, ct);
            await InitializeGrokRulesAsync(session, ct);

            await _eventBus.PublishToGroupAsync(
                AgentSessionGroups.Session(session.Id),
                "SessionStarted",
                new { sessionId = session.Id, cardId = (Guid?)null },
                ct);
            // Nudge the agent UI to refetch so its live session flips Starting -> Running (enables input).
            await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agentId), ct);

            // Interactive: no work prompt — the human drives the agent via the terminal. We only push
            // the agent into remote-control mode if asked, so it can also be monitored from elsewhere.
            // Best-effort: this session has no purpose that a monitoring command's failure invalidates.
            await RequireCurrentCheckLaunchAsync(session, agentId, acceptedGeneration, ct);
            await SendRemoteControlCommandsAsync(adapter, remoteControlName, session, agentId, resumeMode, ct);

            // Channel-facing agents get the bootstrap note for explicit creation and the cheaper
            // restart note for strict resume. Missing history never falls through to creation.
            await RequireCurrentCheckLaunchAsync(session, agentId, acceptedGeneration, ct);
            var typedSomething = await DeliverLaunchNoteAsync(session.Id, resumeMode, notes, ct);

            // LAST, and only on a genuine --resume (a fresh conversation has nothing to continue):
            // queue the auto-continue for the interrupted turn. WhenIdle deliberately serialises it
            // AFTER the launch note's turn — enqueued any earlier it would race the remote-control
            // commands and the note into one garbled composer.
            var checkSeat = await _db.Agents.AsNoTracking().Where(a => a.Id == agentId)
                .AnyAsync(StandingSpecialistSeatPolicy.SeatOrSlug(_delegationSettings), ct);
            if (interruptedTurn && resumeMode == AgentSessionResumeMode.Resume && !checkSeat)
            {
                await RequireCurrentCheckLaunchAsync(session, agentId, acceptedGeneration, ct);
                typedSomething |= await EnqueueResumeContinueAsync(session.Id, ct);
            }

            // CARD-0283: optional cardless work body, after notes and the resume-continue so a
            // channel bootstrap / interrupted-turn continue still go first. WhenIdle: a live idle
            // session delivers immediately; a note that already started a turn (or a pending
            // channel row) keeps this Pending until that turn ends. Details is never this body —
            // callers that want work on start pass StartAgentRequest.Prompt.
            if (!string.IsNullOrWhiteSpace(initialPrompt))
            {
                await RequireCurrentCheckLaunchAsync(session, agentId, acceptedGeneration, ct);
                await _messageQueue.EnqueueAsync(
                    session.Id, initialPrompt.Trim(), MessageSendMode.WhenIdle, ct,
                    origin: QueuedMessageOrigin.Ui);
                typedSomething = true;
            }

            // Boot is complete — deliver anything queued while the session was Starting. The
            // enqueue path refuses to type into a booting TUI (the write would race the ready
            // probe, which then kills a healthy delegate — live miss 2026-08-09), so a delegation
            // brief enqueued at dispatch time is sitting Pending right now. If the launch note
            // above started a turn, this no-ops and the turn-end flush takes over.
            await RequireCurrentCheckLaunchAsync(session, agentId, acceptedGeneration, ct);
            if (spec.GrokRulesPayload is null)
                typedSomething |= await EnsureReviewerBriefAtReadyAsync(session, ct);
            if (resumeMode is not null && session.AgentKind == AgentKind.ClaudeCode
                && session.StandingAgentId is not null && !string.IsNullOrWhiteSpace(notes?.ResumeBody))
                await FlushContainedResumeAsync(session.Id, ct);
            else
                await _messageQueue.FlushSessionAsync(session.Id, ct);

            // CARD-0312 S2, LAST: the one launch shape that ends with Status=Running, an
            // AgentChanged event, and zero evidence that anything can be reached.
            await TryEnqueueBootProbeAsync(session, agentId, typedSomething, ct);
            await RequireCurrentCheckLaunchAsync(session, agentId, acceptedGeneration, ct);
            session.InteractiveLaunchCompletedAt = UtcNow();
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (session.Status == SessionStatus.Running && InputDeliveryUncertainException.Is(ex))
        {
            // Readiness already succeeded. Keep runtime ownership and the accepted
            // generation alive while the persisted attempt awaits transcript evidence.
            _logger.LogWarning("Input delivery unknown during launch for session {SessionId}; retaining the process", session.Id);
            ct.ThrowIfCancellationRequested();
        }
        catch (ProviderDialogInputRefusedException refused) when (session.Status == SessionStatus.Running && IsHerdrClaude(session))
        {
            // GitHub #74: a Herdr Claude pane cannot prove input custody, so automated startup input is withheld.
            // The pane is the seat: keep it Running for a person (or the queue, once custody is proven) to drive.
            _logger.LogWarning("Automated startup input withheld for Herdr Claude session {SessionId} ({Reason}); keeping the pane",
                session.Id, refused.Reason);
            ct.ThrowIfCancellationRequested();
            // CARD-2198 item 4: the kept pane is a completed interactive launch, as on the success path, so the
            // supervisor's healthy-uptime backoff reset can fire for this seat. Best effort: a failed stamp must not turn
            // the kept pane into a launch failure that leaves it running unowned.
            try
            {
                session.InteractiveLaunchCompletedAt = UtcNow();
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception stamp) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(stamp, "Could not stamp the launch completion of kept Herdr Claude session {SessionId}", session.Id);
            }
        }
        catch (Exception ex)
        {
            // Read the adapter's output BEFORE tearing it down — that is where the "No conversation
            // found with session ID:" evidence lives.
            var resumeTargetMissing = !ct.IsCancellationRequested
                && new RestartFailurePolicy().Classify(ex) != RestartFailureKind.Infrastructure
                && resumeMode == AgentSessionResumeMode.Resume
                && (IsClaudeSessionNotFound(adapter, ex)
                    || _herdr.IsNativeSessionMissing(ex));
            _pendingStartupFailureOutcome = adapter?.StartupFailureOutcome;
            if (adapter is not null)
                _pendingCleanupKill = await KillAndDisposeAsync(adapter, acceptedGeneration, session);

            if (resumeTargetMissing)
            {
                throw _herdr.IsNativeSessionMissing(ex)
                    ? new ResumeTargetMissingException(ex.Message)
                    : new ResumeTargetMissingException();
            }

            throw;
        }
    }

    private async Task<bool> EnsureReviewerBriefAtReadyAsync(AgentSession session, CancellationToken ct)
    {
        var request = await _db.AgentTasks.AsNoTracking()
            .Where(task => task.AgentSessionId == session.Id && task.ReviewerRunId != null
                && task.Status == AgentTaskStatus.Dispatched && task.DispatchedAt != null)
            .OrderByDescending(task => task.DispatchedAt)
            .Select(task => new DispatchBriefEnsureRequest(task.Id, task.Attempt, session.Id,
                task.DispatchedAt!.Value, session.StartedAt, false))
            .FirstOrDefaultAsync(ct);
        if (request is null)
            return false;

        // Dispatch and readiness can race. The same task/attempt/generation custody fence is the
        // authority for both, including when the first enqueue failed before committing its row.
        try
        {
            return (await _messageQueue.EnsureDispatchBriefAsync(request, ct)).InputDelivered;
        }
        catch (Exception ex) when (!InputDeliveryUncertainException.Is(ex))
        {
            _logger.LogWarning(ex, "Review brief enqueue deferred for ready session {SessionId}", session.Id);
            return false;
        }
    }

    private static readonly TimeSpan LaunchReattachPollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// CARD-0679 D-8: one lost connection inside a remote launch, as a Warning log line and, when the
    /// session serves a Dispatched task, a Warning event on that task.
    /// </summary>
    private async Task RecordLaunchTransportLossAsync(
        AgentSession session, string runnerId, string phase, int attempt, Exception loss, CancellationToken ct)
    {
        _logger.LogWarning(loss,
            "Remote launch of session {SessionId} on runner {RunnerId} lost its phone-home connection {Phase} "
            + "(attempt {Attempt})",
            session.Id, runnerId, phase, attempt);
        var task = await _db.AgentTasks
            .Where(t => t.AgentSessionId == session.Id && t.Status == AgentTaskStatus.Dispatched)
            .OrderByDescending(t => t.DispatchedAt)
            .FirstOrDefaultAsync(ct);
        if (task is null)
            return;
        _db.AgentTaskEvents.Add(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = task.Id,
            Type = AgentTaskEventType.Warning,
            Detail = $"remote launch on runner '{runnerId}' lost its phone-home connection {phase} (attempt {attempt}); "
                + (phase == RemoteLaunchTransportLostException.PostAck ? "re-attach" : "re-launch")
                + " is bounded by the transport retries",
            At = UtcNow(),
        });
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// CARD-0679 D-8: polls until the runner is dispatch-eligible with an open socket, up to
    /// <see cref="PhoneHomeRunnerSettings.LaunchReattachWaitSeconds"/> on this service's clock.
    /// </summary>
    private async Task<(bool Eligible, TimeSpan Waited)> WaitForRunnerEligibleAsync(string runnerId, CancellationToken ct)
    {
        var limit = TimeSpan.FromSeconds(Math.Max(1, _phoneHome.LaunchReattachWaitSeconds));
        var started = _timeProvider.GetTimestamp();
        while (true)
        {
            var waited = _timeProvider.GetElapsedTime(started);
            if (_directory!.DeclaredCapacity(runnerId) is not null)
                return (true, waited);
            if (waited >= limit)
                return (false, waited);
            var remaining = limit - waited;
            await Task.Delay(remaining < LaunchReattachPollInterval ? remaining : LaunchReattachPollInterval, _timeProvider, ct);
        }
    }

    private async Task RecordLaunchDeferredKillAsync(
        AgentSession session, string runnerId, DateTime acceptedGeneration, RemoteLaunchTransportLostException lost)
    {
        try
        {
            await RunnerSlotService.RecordDeferredKillAsync(
                new RunnerSlotStore(_db), new EfUnitOfWork(_db), runnerId, session.Id, acceptedGeneration,
                $"failed launch after transport loss: {lost.Message}", CancellationToken.None);
        }
        catch (Exception recordEx)
        {
            _logger.LogError(recordEx,
                "Recording the deferred kill for remote session {SessionId} failed", session.Id);
        }
    }

    private async Task RequireCurrentCheckLaunchAsync(AgentSession expected, Guid agentId, DateTime acceptedGeneration, CancellationToken ct)
    {
        var agent = await _db.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.Id == agentId, ct);
        if (agent is null) throw new NotFoundException(nameof(Agent), agentId);
        var check = StandingSpecialistSeatPolicy.IsCheck(agent, _delegationSettings);
        if (agent.IsPoolDelegate && !check) return;
        var current = await _db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == expected.Id, ct);
        if (agent.PersistentSessionId != expected.Id.ToString("D") || current?.StartedAt != acceptedGeneration
            || current.Status is not (SessionStatus.Starting or SessionStatus.Running)
            || current.TerminationSource == SessionTerminationSource.OperatorRequest
            || (check && await StandingSpecialistSeatPolicy.StartRefusalAsync(new StandingSpecialistSeatPolicyStore(_db), agent, _delegationSettings, true, ct) is not null))
            throw new ConflictException("The standing launch is no longer authorized for this generation.", "specialist_start_intent_revoked");
    }

    /// <summary>
    /// Tears down the process a failed launch started, in the only order that actually ends it:
    /// kill, THEN dispose. <see cref="IAsyncDisposable.DisposeAsync"/> is not teardown — on the
    /// production adapter it is literally <c>=&gt; ValueTask.CompletedTask</c>, because the agent
    /// lives in a detached pty-host that deliberately outlives this server (the pty-host split). So
    /// a catch that only disposed left a real, billable agent running while its row read Failed and
    /// the always-on supervisor started a replacement: two such sessions were found live on
    /// 2026-08-16, one of them three days old (CARD-0056).
    ///
    /// <see cref="CancellationToken.None"/> matches the cleanup posture of the callers' catches
    /// (their own token may already be cancelled). A kill failure is swallowed: it must never
    /// replace the launch failure the caller is about to rethrow, and an HttpClient timeout arrives
    /// here as a TaskCanceledException with nothing cancelled, so the catch is deliberately broad.
    /// Killing an already-killed session is harmless — the runner answers false for a session it no
    /// longer knows.
    /// </summary>
    private async Task<LaunchCleanupKill?> KillAndDisposeAsync(
        IAgentProtocolAdapter adapter, DateTime? acceptedGeneration = null, AgentSession? session = null)
    {
        var issuedAt = UtcNow();
        bool? killedGeneration = null;
        AdapterGenerationKill? generationKill = null;
        try
        {
            var grace = TimeSpan.FromMilliseconds(Math.Max(100, _settings.KillGraceMs));
            if (acceptedGeneration is { } generation)
                generationKill = await adapter.KillGenerationAsync(generation, grace, CancellationToken.None);
            else
                await adapter.KillAsync(grace, CancellationToken.None);
        }
        catch (Exception ex) when (acceptedGeneration is { } generation
            && !string.IsNullOrWhiteSpace(session?.RunnerId)
            && PhoneHomeTransportLoss.Is(ex))
        {
            // CARD-0679 D-7: no phone-home connection could carry the kill, and the runner may hold
            // the session. Record it as a generation-conditional kill intent; the reconcile sends it
            // when the runner is back, instead of leaving a live orphan behind a Failed row.
            _logger.LogWarning(ex,
                "Killing remote session {SessionId} on runner {RunnerId} after a failed launch could not be sent; "
                + "recording a deferred generation kill", session!.Id, session.RunnerId);
            try
            {
                await RunnerSlotService.RecordDeferredKillAsync(
                    new RunnerSlotStore(_db), new EfUnitOfWork(_db), session.RunnerId!, session.Id, generation,
                    $"failed launch clean-up: {ex.Message}", CancellationToken.None);
            }
            catch (Exception recordEx)
            {
                _logger.LogError(recordEx,
                    "Recording the deferred kill for remote session {SessionId} failed", session.Id);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Killing the agent process after a failed launch threw; disposing anyway");
        }

        AgentExitReason? observedReason = null;
        int? observedExitCode = null;
        int? observedExitSignal = null;
        if (generationKill is { } reported)
        {
            killedGeneration = reported.Killed;
            // The kill call's cause, not ExitReason: the watcher writes that later.
            observedReason = reported.Cause;
        }

        var completion = adapter.Completion;
        if (acceptedGeneration is not null && completion.IsCompletedSuccessfully)
        {
            observedExitCode = completion.Result.ExitCode;
            observedExitSignal = completion.Result.ExitSignal;
        }

        await adapter.DisposeAsync();
        return acceptedGeneration is { } killedGenerationId
            ? new LaunchCleanupKill(
                killedGeneration == true, killedGenerationId, issuedAt, observedReason, observedExitCode, observedExitSignal)
            : null;
    }

    /// <summary>
    /// True when <paramref name="session"/>'s <see cref="SessionTerminationSource.ProcessExit"/>
    /// is the observer stamp for the kill this cleanup issued. The kill result must name
    /// <see cref="AgentExitReason.KilledByRequest"/>. Unknown, a missing cause, and a natural
    /// ProcessExited stay ProcessExit: a real exit-code-0 event can land before the adapter
    /// watcher updates, and that stamp has no failure text. A stamp that predates the kill
    /// request stays a process exit too.
    /// </summary>
    private static bool LaunchKillOwnsProcessExit(
        AgentSession session, LaunchCleanupKill? kill, DateTime generation)
    {
        if (kill is not { KilledThisGeneration: true } owned) return false;
        if (session.TerminationSource != SessionTerminationSource.ProcessExit) return false;
        if (session.EndedAt is not DateTime stampedAt) return false;
        if (!SessionGeneration.Equal(session.StartedAt, owned.Generation)
            || !SessionGeneration.Equal(owned.Generation, generation)
            || SessionGeneration.Compare(stampedAt, owned.IssuedAt) < 0)
            return false;
        if (owned.ObservedReason is not AgentExitReason.KilledByRequest)
            return false;
        if (session.FailureReason?.Contains("ProcessExited", StringComparison.Ordinal) == true)
            return false;
        // Reject conflicting observations (including normal Unix exit versus a signal).
        // Matching no-signal Windows kills and legacy unknowns retain the cause/time/code guards.
        if (session.ExitSignal is int storedSignal && owned.ObservedExitSignal is int observedSignal
            && storedSignal != observedSignal) return false;
        if (owned.ObservedExitCode is int observedCode)
            return session.ExitCode == observedCode;
        return session.ExitCode is null or 0;
    }

    /// <summary>
    /// CARD-0340: re-run the tail of <see cref="LaunchInteractiveProcessAsync"/> on a runner
    /// session this process did not start. Attach, wait for the kind's own ready verdict, flip
    /// Running, then flush. Nothing types before ready. Delegate sessions (a Dispatched task,
    /// attachable adapter, not herdr) resume in place; everything else is failed loudly and
    /// killed so the supervisor can relaunch with durable notes.
    /// </summary>
    public async Task ResumeInterruptedLaunchAsync(Guid sessionId, Guid agentId, CancellationToken ct)
    {
        var session = await _db.AgentSessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct)
            ?? throw new NotFoundException(nameof(AgentSession), sessionId);

        // CARD-1150: a Running delegate whose current brief is absent or never attempted is
        // recovered here, before the Starting-only return. This branch never starts a process,
        // restamps the launch clocks, republishes SessionStarted, or replays rules bootstrap,
        // and a fault here does not enter the kill below.
        if (session.Status == SessionStatus.Running)
        {
            try
            {
                await RecoverRunningDispatchBriefAsync(session, agentId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex,
                    "Running brief recovery deferred for session {SessionId}; the process was not stopped",
                    sessionId);
            }

            return;
        }

        if (session.Status != SessionStatus.Starting)
            return;

        // CARD-0574 D-9: capture the attached generation before attach. A replacement that
        // restamps StartedAt must not be the kill target if this resume later fails.
        var resumedGeneration = SessionGeneration.Normalize(session.StartedAt);
        var now = UtcNow();
        var startingSeconds = Math.Max(0, (int)(now - session.StartedAt).TotalSeconds);
        // A later pass over the same Starting row must not move the delivery-watchdog clock.
        if (session.LaunchResumedAt is null)
        {
            session.LaunchResumedAt = now;
            await _db.SaveChangesAsync(ct);
        }

        IAgentProtocolAdapter? adapter = null;
        var attached = false;
        try
        {
            adapter = _adapterFactory.Create(session.AgentKind, session.RunnerId);
            var hasDispatchedTask = await _db.AgentTasks.AnyAsync(
                t => t.AgentSessionId == session.Id && t.Status == AgentTaskStatus.Dispatched, ct);
            var resumable = hasDispatchedTask
                && adapter is IAttachableProtocolAdapter
                && session.SessionBackend != SessionBackend.Herdr;

            if (!resumable)
            {
                // GitHub #74: a later launch of the same session id (a resume) may already be live on the runner.
                // Killing by session id would take that newer pane down; leave it to reconciliation instead.
                if (await NewerRunnerGenerationAsync(session, resumedGeneration, ct) is { } newer)
                {
                    _logger.LogWarning(
                        "Interrupted launch of session {SessionId} (generation {Generation:O}) is superseded by live generation {Newer:O} on the runner; not killing",
                        session.Id, resumedGeneration, newer);
                    await adapter.DisposeAsync();
                    adapter = null;
                    return;
                }

                await KillRunnerSessionAsync(session.Id);
                await adapter.DisposeAsync();
                adapter = null;
                await FailInterruptedLaunchAsync(
                    session,
                    agentId,
                    "Launch was interrupted by a server restart before the session became ready. "
                    + "Its launch notes, remote-control name and initial prompt are not durable, "
                    + "so the process was stopped for a clean relaunch.",
                    startingSeconds,
                    blocked: null,
                    ct);
                return;
            }

            await AdmitWorkspaceAsync(session, ct);
            await ((IAttachableProtocolAdapter)adapter).AttachAsync(session.Id, ct);
            attached = true;
            await CaptureGrokRulesReceiptAsync(session, ct);
            await WaitForReadyOrThrowAsync(adapter, ct);

            var task = await _db.AgentTasks
                .Where(t => t.AgentSessionId == session.Id && t.Status == AgentTaskStatus.Dispatched)
                .OrderByDescending(t => t.DispatchedAt)
                .FirstOrDefaultAsync(ct);
            // CARD-1150: durable brief acceptance lands before Running and SessionStarted, so a
            // crash in that publication leaves a row the Running arm can deliver. A fault here
            // keeps the Starting row and does not enter the kill below.
            var inputDelivered = false;
            var requeued = false;
            if (task is not null)
            {
                try
                {
                    (requeued, inputDelivered) = await AcceptDispatchBriefAsync(session, task, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    _logger.LogWarning(ex,
                        "Dispatch brief acceptance failed before Running for session {SessionId}; "
                        + "the obligation stays and the process was not stopped", session.Id);
                    return;
                }
            }

            session.Status = SessionStatus.Running;
            session.LastSeenAt = UtcNow();
            await _db.SaveChangesAsync(ct);

            _channelInboundWake?.Signal(agentId);

            await WriteRestartBoundaryIfInterruptedAsync(session.Id, ct);
            await InitializeGrokRulesAsync(session, ct);
            await _eventBus.PublishToGroupAsync(
                AgentSessionGroups.Session(session.Id),
                "SessionStarted",
                new { sessionId = session.Id, cardId = (Guid?)null },
                ct);
            await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agentId), ct);

            // AcceptDispatchBriefAsync committed the row while this session was still
            // Starting, and DeliverNext refuses to type until it is Running. A legacy
            // enqueue with no dispatch time still records the re-queue before any flush,
            // so that failure stays pre-input. A dispatch-window insert is typed by the
            // flush below; its re-queue event follows that delivery, and the contained
            // flush after the event keeps a bookkeeping fault off the kill path.
            var typedBeforeFlush = inputDelivered;
            if (requeued && task is not null && (typedBeforeFlush || task.DispatchedAt is null))
                await SaveRequeuedEventAsync(task, inputDelivered);

            if (!inputDelivered)
                inputDelivered = await _messageQueue.FlushSessionReportingDeliveryAsync(session.Id, ct);
            else
                await FlushContainedResumeAsync(session.Id, ct);

            if (requeued && task is not null && !typedBeforeFlush && task.DispatchedAt is not null)
            {
                await SaveRequeuedEventAsync(task, inputDelivered);
                if (inputDelivered)
                    await FlushContainedResumeAsync(session.Id, ct);
            }

            Task SaveRequeuedEventAsync(AgentTask requeuedTask, bool afterDelivery) =>
                SaveResumeEventAsync(new AgentTaskEvent
                {
                    Id = Guid.NewGuid(), AgentTaskId = requeuedTask.Id, Type = AgentTaskEventType.Warning,
                    Detail = "brief re-queued: the interrupted dispatch died before its brief row was persisted",
                    At = UtcNow(),
                }, afterDelivery, ct);

            if (task is not null)
            {
                await SaveResumeEventAsync(new AgentTaskEvent
                {
                    Id = Guid.NewGuid(),
                    AgentTaskId = task.Id,
                    Type = AgentTaskEventType.Warning,
                    Detail =
                        $"launch resumed after a server restart: the session sat Starting for {startingSeconds} s; ready re-verified",
                    At = UtcNow(),
                }, inputDelivered, ct);
            }

            await RecordLaunchInterruptedByRestartAsync(
                agentId,
                session.Id,
                AlertSeverity.Warning,
                $"Launch resumed after a server restart: the session sat Starting for {startingSeconds}s; ready re-verified.",
                ct);
        }
        // Rules initialization identifies uncertain Input explicitly, and the queue
        // retains its own ambiguous writes. Publication cancellation is not Input.
        catch (InputDeliveryUncertainException) when (session.Status == SessionStatus.Running)
        {
            _logger.LogWarning("Input delivery unknown during recovered launch for session {SessionId}; retaining the process", sessionId);
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Resumed launch after a server restart failed for session {SessionId}", sessionId);
            if (attached && adapter is not null)
                await KillAndDisposeAsync(adapter, resumedGeneration, session);
            else
            {
                if (await NewerRunnerGenerationAsync(session, resumedGeneration, CancellationToken.None) is null)
                    await KillRunnerSessionAsync(session.Id);
                if (adapter is not null)
                    await adapter.DisposeAsync();
            }

            await FailInterruptedLaunchAsync(
                session,
                agentId,
                "Resumed launch after a server restart failed: " + ex.Message,
                startingSeconds,
                ex as AgentLaunchBlockedException,
                CancellationToken.None);
            if (ex is AgentNotReadyException)
                await EnrichReadinessFailureAsync(session.Id, resumedGeneration, session.FailureReason, ct);
            throw;
        }
    }

    /// <summary>
    /// One current-attempt brief, under the queue gate. Returns whether a row was inserted and
    /// whether that call already completed a delivery. A missing dispatch window keeps the older
    /// direct enqueue; both producers still share the queue lock inside their own calls.
    /// </summary>
    private async Task<(bool Requeued, bool InputDelivered)> AcceptDispatchBriefAsync(
        AgentSession session, AgentTask task, CancellationToken ct)
    {
        var marker = DelegationReportFormatter.TaskMarker(task.Id);
        var related = await _db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == session.Id
            && m.Origin == QueuedMessageOrigin.Delegation
            && (m.ExecutionTaskId == task.Id || (m.SourceTaskId == task.Id && m.Body.Contains(marker)))).ToListAsync(ct);
        var request = task.DispatchedAt is DateTime dispatch
            ? new DispatchBriefEnsureRequest(task.Id, task.Attempt, session.Id, dispatch, session.StartedAt)
            : null;
        var hasBrief = related.Any(m => request is null || !DispatchRefocusIdentity.Matches(
            SessionMessageQueueService.ToBriefEvidence(m), request, session.AgentKind, task.Goal));
        var receivedBrief = !hasBrief && await _db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == session.Id
            && t.Kind == TranscriptKinds.UserPrompt && t.Text != null && t.Text.Contains(marker)
            && (task.DispatchedAt == null || (t.Timestamp ?? t.CreatedAt) > task.DispatchedAt), ct);
        if (hasBrief || receivedBrief)
            return (false, false);
        if (task.DispatchedAt is not DateTime dispatchedAt)
        {
            var reported = await RunnerBoundDelivery.ReportedBackendAsync(_directory, session.RunnerId, ct);
            var brief = AgentTaskDispatcher.FitBriefForTyping(task, _delegationSettings,
                AgentTaskDispatcher.CeilingsForBrief(
                    _ptyProfile?.Ceilings, session.RunnerCwd, _delegationSettings, reported),
                _logger, session.AgentKind, runnerCwd: session.RunnerCwd,
                stageRemoteSpill: string.IsNullOrWhiteSpace(session.RunnerCwd)
                    ? null
                    : spill => _messageQueue.StageRemoteSpill(session.Id, session.RunnerCwd, spill));
            await _messageQueue.EnqueueAsync(session.Id, brief, MessageSendMode.WhenIdle, ct,
                QueuedMessageOrigin.Delegation, deliverIfIdle: false,
                executionDeadlineAt: task.ExecutionDeadlineAt, executionTaskId: task.Id);
            return (true, false);
        }

        var ensured = await _messageQueue.EnsureDispatchBriefAsync(new DispatchBriefEnsureRequest(
            task.Id, task.Attempt, session.Id, dispatchedAt, session.StartedAt), ct);
        return (ensured.Inserted, ensured.InputDelivered);
    }

    /// <summary>
    /// CARD-1150. Running brief debt only. Every gate is re-read here so a watchdog handoff does
    /// not depend on a prior reconciliation tick. Anything unproven returns without a write other
    /// than the transcript catch-up, and without a process-control call.
    /// </summary>
    private async Task RecoverRunningDispatchBriefAsync(AgentSession session, Guid agentId, CancellationToken ct)
    {
        await _db.Entry(session).ReloadAsync(ct);
        if (session.Status != SessionStatus.Running)
            return;

        var task = await _db.AgentTasks
            .Where(t => t.AgentSessionId == session.Id && t.Status == AgentTaskStatus.Dispatched)
            .OrderByDescending(t => t.DispatchedAt)
            .FirstOrDefaultAsync(ct);
        if (task?.DispatchedAt is not DateTime dispatchedAt || task.AgentSessionId != session.Id)
            return;

        var resumedGeneration = SessionGeneration.Normalize(session.StartedAt);
        try
        {
            await _runtime.CatchUpTranscriptAsync(session.Id, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Transcript catch-up for session {SessionId} is unavailable; brief recovery defers", session.Id);
            return;
        }

        if (await SessionMessageQueueService.IsWorkingAsync(_db, session.Id, ct))
            return;

        var listed = await TryReadListedSessionAsync(session, ct);
        if (listed is null
            || !string.Equals(listed.Status, "Running", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(listed.Pending)
            || listed.AcceptedStartedAt is not DateTime accepted
            || !SessionGeneration.Equal(accepted, session.StartedAt))
            return;
        // The queue marks the session owned before it calls in. That registration is this handoff,
        // not a second owner. Any other owner defers without typing.
        if (_launchOwnership?.Owns(session.Id) == true
            && AgentSessionLaunchQueue.ResumeInProgress.Value != session.Id)
            return;
        if (await CheckCompactionAdmission.BlocksGenericLaunchResumeAsync(_db, session.Id, session.StartedAt, ct))
            return;

        await _db.Entry(session).ReloadAsync(ct);
        await _db.Entry(task).ReloadAsync(ct);
        if (session.Status != SessionStatus.Running
            || task.Status != AgentTaskStatus.Dispatched
            || task.AgentSessionId != session.Id
            || task.DispatchedAt != dispatchedAt
            || !SessionGeneration.Equal(SessionGeneration.Normalize(session.StartedAt), resumedGeneration))
            return;
        if (await SessionMessageQueueService.IsWorkingAsync(_db, session.Id, ct))
            return;

        var obligation = await ReadRunningObligationAsync(task, session, ct);
        if (obligation is not (RunningBriefObligation.Absent or RunningBriefObligation.Unattempted))
            return;

        IAgentProtocolAdapter? adapter = null;
        try
        {
            try
            {
                adapter = _adapterFactory.Create(session.AgentKind, session.RunnerId);
                if (adapter is not IAttachableProtocolAdapter attachable
                    || session.SessionBackend == SessionBackend.Herdr)
                    return;

                await attachable.AttachAsync(session.Id, ct);
                await WaitForReadyOrThrowAsync(adapter, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex,
                    "Running brief recovery could not attach session {SessionId}; the process was not stopped",
                    session.Id);
                if (ex is AgentNotReadyException)
                    LogReadinessFullnessSkipped(session.Id, resumedGeneration, "brief recovery leaves the session running");
                return;
            }

            // Nothing registers this adapter. AgentSessionRuntime.Register is the test-adapter
            // path, and the queue flush types through the runtime, not this recovery instance.
            // Dispose stops the exit watcher and does not kill the process.

            await _db.Entry(session).ReloadAsync(ct);
            await _db.Entry(task).ReloadAsync(ct);
            if (session.Status != SessionStatus.Running
                || task.Status != AgentTaskStatus.Dispatched
                || task.AgentSessionId != session.Id
                || task.DispatchedAt != dispatchedAt)
                return;

            SessionMessageQueueService.DispatchBriefEnsureResult ensured;
            try
            {
                ensured = await _messageQueue.EnsureDispatchBriefAsync(new DispatchBriefEnsureRequest(
                    task.Id, task.Attempt, session.Id, dispatchedAt, session.StartedAt), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex,
                    "Running brief ensure failed for session {SessionId}; the obligation stays", session.Id);
                return;
            }

            if (ensured.InputDelivered)
            {
                _briefRecovery?.RecordDelivered(session.Id, task.Id, dispatchedAt);
                return;
            }
            try
            {
                await _messageQueue.FlushIfIdleAsync(session.Id, ct);
                _briefRecovery?.RecordDelivered(session.Id, task.Id, dispatchedAt);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex,
                    "WhenIdle flush after running brief recovery failed for session {SessionId}; the row stays",
                    session.Id);
            }
        }
        finally
        {
            if (adapter is not null)
            {
                try
                {
                    await adapter.DisposeAsync();
                }
                catch (Exception disposeEx) when (disposeEx is not OperationCanceledException)
                {
                    _logger.LogDebug(disposeEx,
                        "Disposing the unready adapter for session {SessionId} failed", session.Id);
                }
            }
        }
    }

    private enum RunningBriefObligation
    {
        Absent,
        Unattempted,
        NotThis,
        Unknown,
    }

    private async Task<RunningBriefObligation> ReadRunningObligationAsync(
        AgentTask task, AgentSession session, CancellationToken ct)
    {
        if (task.DispatchedAt is not DateTime dispatchedAt)
            return RunningBriefObligation.NotThis;
        var marker = DelegationReportFormatter.TaskMarker(task.Id);
        try
        {
            var received = await _db.TranscriptEntries.AsNoTracking().AnyAsync(t =>
                t.AgentSessionId == session.Id
                && t.Kind == TranscriptKinds.UserPrompt
                && t.Text != null
                && t.Text.Contains(marker)
                && (t.Timestamp ?? t.CreatedAt) > dispatchedAt, ct);
            if (received)
                return RunningBriefObligation.NotThis;

            var rows = await _db.SessionQueuedMessages.AsNoTracking()
                .Where(m => m.AgentSessionId == session.Id
                    && m.Origin == QueuedMessageOrigin.Delegation
                    && (m.ExecutionTaskId == task.Id || m.SourceTaskId == task.Id)
                    && m.CreatedAt >= dispatchedAt)
                .ToListAsync(ct);
            var request = new DispatchBriefEnsureRequest(task.Id, task.Attempt, session.Id, dispatchedAt, session.StartedAt);
            rows.RemoveAll(m => DispatchRefocusIdentity.Matches(
                SessionMessageQueueService.ToBriefEvidence(m), request, session.AgentKind, task.Goal));
            if (rows.Count == 0)
                return RunningBriefObligation.Absent;
            if (rows.Count == 1
                && rows[0].ExecutionTaskId == task.Id
                && rows[0].Status == QueuedMessageStatus.Pending
                && rows[0].DeliveryAttempts == 0
                && rows[0].SentAt == null
                && rows[0].CanceledAt == null
                && rows[0].LastDeliveryStartedAt == null
                && rows[0].DeliveryVerdict == null)
                return RunningBriefObligation.Unattempted;
            return RunningBriefObligation.NotThis;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Brief obligation for task {TaskId} is unknown", task.Id);
            return RunningBriefObligation.Unknown;
        }
    }

    private async Task<SessionRunnerSessionDto?> TryReadListedSessionAsync(AgentSession session, CancellationToken ct)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(session.RunnerId) && _directory is not null)
            {
                var inventory = await _directory.GetInventoryAsync(session.RunnerId, ct);
                if (inventory is not RunnerInventory.Available available)
                    return null;
                for (var i = 0; i < available.Sessions.Count; i++)
                {
                    if (available.Sessions[i].SessionId == session.Id)
                        return available.Sessions[i];
                }

                return null;
            }

            return await _runtime.GetSessionAsync(session.Id, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Runner evidence for session {SessionId} is unavailable", session.Id);
            return null;
        }
    }

    /// <summary>
    /// A flush after a completed delivery. Its supervision read can fail once the re-queue
    /// event has been saved; that fault is logged and the session stays running.
    /// </summary>
    private async Task FlushContainedResumeAsync(Guid sessionId, CancellationToken ct)
    {
        try
        {
            await _messageQueue.FlushSessionAsync(sessionId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Flush after the resumed launch's completed delivery failed for session {SessionId}; "
                + "the session is left running", sessionId);
        }
    }

    /// <summary>
    /// CARD-1150 F10: an interrupted-launch event. Without a completed delivery, a failed save
    /// still fails the resumed launch. After one it is logged and the event detached, so the
    /// possibly Working recipient is not killed over bookkeeping and the next save does not retry.
    /// </summary>
    private async Task SaveResumeEventAsync(AgentTaskEvent taskEvent, bool afterDelivery, CancellationToken ct)
    {
        _db.AgentTaskEvents.Add(taskEvent);
        if (!afterDelivery)
        {
            await _db.SaveChangesAsync(ct);
            return;
        }

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _db.Entry(taskEvent).State = EntityState.Detached;
            _logger.LogWarning(ex,
                "Recording '{Detail}' for task {TaskId} after its resumed launch delivered input failed; "
                + "the session is left running", taskEvent.Detail, taskEvent.AgentTaskId);
        }
    }

    internal async Task FailRecoveredRulesStartupAsync(Guid sessionId, CancellationToken ct)
    {
        if (_launchOwnership?.Owns(sessionId) == true) return;
        var session = await _db.AgentSessions.SingleAsync(s => s.Id == sessionId, ct);
        await _db.Entry(session).ReloadAsync(ct);
        if (session.GrokRulesState != GrokRulesState.Failed || session.GrokRulesReadyAt is not null
            || session.Status is not (SessionStatus.Starting or SessionStatus.Running)) return;
        var sessionText = sessionId.ToString("D");
        var agentId = await _db.Agents.Where(a => a.PersistentSessionId == sessionText)
            .Select(a => a.Id).FirstOrDefaultAsync(ct);
        SessionTermination.Record(session, SessionTerminationSource.SystemRequest);
        await _db.SaveChangesAsync(ct);
        // A failed kill must remain eligible for the next recovery pass; do not strand a live
        // child behind a terminal session row that RecoverActive no longer scans.
        if (!await _runtime.KillAsync(sessionId,
                TimeSpan.FromMilliseconds(Math.Max(100, _settings.KillGraceMs)), ct)) return;
        await FailInterruptedLaunchAsync(session, agentId,
            session.GrokRulesFailure ?? "grok_rules_initialization_failed", 0, null, ct);
        foreach (var attempt in await _db.RunAttempts.Where(a => a.AgentSessionId == sessionId && a.CompletedAt == null).ToListAsync(ct))
            if (!RunAttemptStateMachine.IsTerminal(attempt.Phase))
            {
                RunAttemptStateMachine.Transition(attempt, RunPhase.Failed, UtcNow());
                attempt.ErrorDetails = session.FailureReason;
            }
        await _db.SaveChangesAsync(ct);
        // The existing dead-session task reconciler releases task claims after observing the exit.
    }

    private async Task FailInterruptedLaunchAsync(
        AgentSession session,
        Guid agentId,
        string reason,
        int startingSeconds,
        AgentLaunchBlockedException? blocked,
        CancellationToken ct)
    {
        session.Status = SessionStatus.Failed;
        session.FailureReason = reason;
        session.EndedAt = UtcNow();
        session.LastSeenAt = session.EndedAt.Value;
        SessionTermination.Record(session, SessionTerminationSource.SystemRequest);
        if (blocked is not null)
        {
            session.LaunchBlock = GrokSignInIncident.ToSessionBlock(blocked.Block.Kind);
            if (blocked.Block.Kind == AgentLaunchBlockKind.ProviderSignInRequired)
                await RecordProviderSignInRequiredAsync(session.Id, blocked, ct, agentId);
        }

        var agent = await _db.Agents.FirstOrDefaultAsync(a => a.Id == agentId, ct);
        if (agent is not null
            && agent.Status == AgentStatus.Running
            && string.Equals(agent.PersistentSessionId, session.Id.ToString("D"), StringComparison.OrdinalIgnoreCase))
        {
            agent.Status = AgentStatus.Failed;
            agent.UpdatedAt = UtcNow();
        }

        await _db.SaveChangesAsync(ct);
        await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agentId), ct);
        await RecordLaunchInterruptedByRestartAsync(
            agentId,
            session.Id,
            AlertSeverity.Error,
            $"Launch was interrupted by a server restart after {startingSeconds}s Starting: {reason}",
            ct);
    }

    /// <summary>The runner's accepted generation for the session when it is newer than <paramref name="generation"/>, else null.</summary>
    private async Task<DateTime?> NewerRunnerGenerationAsync(AgentSession session, DateTime generation, CancellationToken ct)
    {
        var listed = await TryReadListedSessionAsync(session, ct);
        if (listed?.AcceptedStartedAt is not { } accepted || SessionGeneration.Equal(accepted, generation))
            return null;
        return SessionGeneration.Normalize(accepted) > SessionGeneration.Normalize(generation) ? accepted : null;
    }

    private async Task KillRunnerSessionAsync(Guid sessionId)
    {
        try
        {
            await _runtime.KillAsync(
                sessionId,
                TimeSpan.FromMilliseconds(Math.Max(100, _settings.KillGraceMs)),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Killing interrupted-launch runner session {SessionId} threw", sessionId);
        }
    }

    private async Task RecordLaunchInterruptedByRestartAsync(
        Guid agentId,
        Guid sessionId,
        AlertSeverity severity,
        string message,
        CancellationToken ct)
    {
        if (agentId == Guid.Empty)
            return;

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var supervisor = scope.ServiceProvider.GetRequiredService<AgentSupervisorService>();
            await supervisor.RecordIncidentAsync(
                agentId,
                sessionId,
                AgentIncidentKind.LaunchInterruptedByRestart,
                severity,
                message,
                failureReason: message,
                ct: ct);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Could not record LaunchInterruptedByRestart for session {SessionId}", sessionId);
        }
    }

    /// <summary>
    /// The runner client knows the technical mismatch but not which delegate it was about to
    /// launch. Resolve that ownership here and make the refusal a Critical supervisor incident.
    /// This runs in a separate scope because the supervisor reaches the session-control graph.
    /// </summary>
    private async Task RecordRunnerBuildStaleAsync(Guid sessionId, string message, CancellationToken ct)
    {
        try
        {
            var agentId = await _db.AgentTasks
                .Where(t => t.AgentSessionId == sessionId && t.AgentId != null)
                .OrderByDescending(t => t.DispatchedAt)
                .Select(t => t.AgentId)
                .FirstOrDefaultAsync(ct);
            if (agentId is not Guid id)
            {
                // Cardless/interactive sessions may not have an Agent row to alert through. The
                // exception still preserves the actionable refusal for their caller.
                return;
            }

            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (await db.AgentIncidents.AnyAsync(
                    i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.RunnerBuildStale, ct))
                return;

            var supervisor = scope.ServiceProvider.GetRequiredService<AgentSupervisorService>();
            await supervisor.RecordIncidentAsync(
                id, sessionId, AgentIncidentKind.RunnerBuildStale, AlertSeverity.Critical,
                message, failureReason: message, ct: ct);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception incidentEx) when (incidentEx is not OperationCanceledException)
        {
            _logger.LogWarning(incidentEx,
                "Could not record stale-runner incident for failed launch of session {SessionId}", sessionId);
        }
    }

    /// <summary>
    /// CARD-0324: one Critical incident per <c>GROK_HOME</c>, not one per dead worker.
    /// </summary>
    private async Task RecordProviderSignInRequiredAsync(
        Guid sessionId, AgentLaunchBlockedException blocked, CancellationToken ct, Guid? agentId = null)
    {
        try
        {
            if (agentId is null)
            {
                agentId = await _db.AgentTasks
                    .Where(t => t.AgentSessionId == sessionId && t.AgentId != null)
                    .OrderByDescending(t => t.DispatchedAt)
                    .Select(t => t.AgentId)
                    .FirstOrDefaultAsync(ct);
            }

            var grokHome = blocked.Block.GrokHome
                ?? GrokCredentialStore.ResolveGrokHome();

            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var supervisor = scope.ServiceProvider.GetService<AgentSupervisorService>();
            await GrokSignInIncident.RecordAsync(
                new ProviderSignInIncidentStore(db), supervisor, agentId, sessionId, grokHome, blocked.Block.Reason, ct);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception incidentEx) when (incidentEx is not OperationCanceledException)
        {
            _logger.LogWarning(incidentEx,
                "Could not record provider-sign-in incident for failed launch of session {SessionId}", sessionId);
        }
    }

    /// <summary>
    /// How stale a <c>UserPrompt</c> record's own timestamp may be and still count as evidence that
    /// OUR boot prompt landed. This is the guard that keeps a resumed conversation's copied history
    /// from confirming us: <c>--resume</c> legitimately re-ingests records that predate the relaunch
    /// (which is exactly why CARD-0006's rule C3 waives its age check on resume), and that history
    /// contains the PREVIOUS boot's own <c>/remote-control</c> wrapper. Sequence alone cannot tell
    /// the two apart — backfill rebases unseen entries past the session max — but the record's own
    /// timestamp can, because the copy keeps the original's. The tolerance covers clock granularity
    /// between Claude's write and our baseline read, nothing more; it is minutes short of any
    /// history. A record with no timestamp at all is not evidence (falling back to the degraded
    /// path costs an incident, and a false "delivered" costs a silently unmonitored session).
    /// </summary>
    private static readonly TimeSpan BootConfirmClockTolerance = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Sends one BOOT prompt — a launch-time write that happens before the message queue exists —
    /// and retries the WHOLE verified submit when the terminal never showed evidence of it.
    ///
    /// <para>Why re-typing is safe here and nowhere else: the only failure this retries is
    /// <see cref="PromptDeliveryException"/>, which <c>VerifiedPromptSubmitter</c> throws when no
    /// composer evidence ever appeared. That is the same check that would gate the submitting
    /// Enter, so the exception is positive evidence that the composer does NOT hold the body and a
    /// second typing cannot double-submit. CARD-0055's Enter-only rule governs the phase after
    /// evidence; this is the phase before it.</para>
    ///
    /// <para><b>That justification does not hold for Codex</b> (CARD-0108 S1): its measured failure
    /// mode is a body that arrived in the composer perfectly and a CR that folded into a newline
    /// instead of submitting, so the composer may still be HOLDING the prompt when the exception is
    /// thrown. <c>CodexSubmitConfirmation</c> therefore LOOKS at the screen before it throws and
    /// sets <see cref="PromptDeliveryException.ComposerMayHoldBody"/>; when it is set this loop
    /// skips the re-type and goes straight to the late-confirm, because appending a second copy is
    /// how a body arrives spliced onto itself. Narrow on purpose — the general look-then-clear
    /// before any re-type is CARD-0103's, not this card's.</para>
    ///
    /// <para>Before declaring failure, one last look at ground truth: if this session already has an
    /// observable transcript, a <c>UserPrompt</c> record carrying this body proves the submit
    /// actually happened while the screen reads were blind. That gate is why this is not a general
    /// replacement for composer evidence — a FRESH boot has no transcript file at all (the first
    /// submit creates it), so CARD-0055's boot scope-out still stands there. The case it does cover
    /// is the one that produced CARD-0056: a resume-mode relaunch of a session with a full day of
    /// ingestion behind it.</para>
    /// </summary>
    private async Task SendBootPromptWithRetryAsync(
        IAgentProtocolAdapter adapter, string body, Guid sessionId, CancellationToken ct)
    {
        var attempts = Math.Max(1, _verification.BootPromptAttempts);
        var delay = TimeSpan.FromSeconds(Math.Max(0, _verification.BootPromptRetryDelaySeconds));
        var toType = await SpillBootPromptAsync(sessionId, body, ct);

        // Captured ONCE, before the first keystroke: every attempt is confirmed against the same
        // floor, so a record that landed during attempt 1 still counts after attempt 3.
        var baseline = await CaptureBootConfirmBaselineAsync(sessionId, ct);
        var confirmFrom = UtcNow() - BootConfirmClockTolerance;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await adapter.SendPromptAsync(toType, ct);
                return;
            }
            catch (PromptDeliveryException ex)
            {
                if (attempt < attempts && !ex.ComposerMayHoldBody)
                {
                    _logger.LogWarning(
                        "Boot prompt to session {SessionId} showed no composer evidence on attempt {Attempt} "
                        + "of {Attempts}: {Reason} Re-typing in {Delay}s — the missing evidence is itself proof "
                        + "the composer is not holding the body",
                        sessionId, attempt, attempts, ex.Message, delay.TotalSeconds);
                    if (delay > TimeSpan.Zero)
                        await Task.Delay(delay, _timeProvider, ct);
                    continue;
                }

                if (ex.ComposerMayHoldBody && attempt < attempts)
                {
                    _logger.LogWarning(
                        "Boot prompt to session {SessionId} failed on attempt {Attempt} of {Attempts} with "
                        + "the body STILL VISIBLE in the composer: {Reason} Skipping the remaining "
                        + "re-types — appending a second copy would splice the body onto itself "
                        + "(CARD-0108 S1)", sessionId, attempt, attempts, ex.Message);
                }

                if (await TryLateConfirmBootPromptAsync(sessionId, toType, baseline, confirmFrom, ct))
                    return;

                _logger.LogWarning(ex,
                    "Boot prompt to session {SessionId} failed after {Attempt} of {Attempts} attempt(s) "
                    + "and no transcript record confirms it", sessionId, attempt, attempts);
                throw;
            }
        }
    }

    /// <summary>
    /// CARD-0025 / CARD-0019 Delta 2: a spawn work prompt over the brief ceiling is written to
    /// <c>{cwd}/.antiphon/inbox/spawn-{sessionId:N8}.md</c> and typed as a pointer. File-write
    /// failure (or empty cwd) types the original so a filesystem problem cannot block the launch;
    /// if that original is past the single-write envelope the existing oversize incident still
    /// fires. <c>RunAttempt.Prompt</c> is the caller's body and is not rewritten.
    /// </summary>
    private async Task<string> SpillBootPromptAsync(Guid sessionId, string body, CancellationToken ct)
    {
        var ceilings = Ceilings;
        var bytes = System.Text.Encoding.UTF8.GetByteCount(body);
        if (bytes <= ceilings.BriefInlineMaxBytes)
            return body;

        var session = await _db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new { s.Cwd, s.AgentKind })
            .FirstOrDefaultAsync(ct);

        var fileStem = $"spawn-{sessionId.ToString("N")[..8]}";
        string? absolute = null;
        if (!string.IsNullOrWhiteSpace(session?.Cwd))
            absolute = TypedBodySpill.InboxAbsolutePath(session.Cwd, fileStem);

        var fit = TypedBodySpill.Fit(new TypedBodySpill.Request(
            Body: body,
            CeilingBytes: ceilings.BriefInlineMaxBytes,
            AbsoluteSpillPath: absolute,
            RelativeSpillPath: TypedBodySpill.InboxRelativePath(fileStem),
            AgentKind: session?.AgentKind ?? AgentKind.ClaudeCode,
            Logger: _logger));

        if (!fit.Spilled && bytes > ceilings.SingleWriteMaxBytes)
            await RecordBootOversizeAsync(sessionId, bytes, ceilings, ct);

        return fit.ToType;
    }

    private async Task RecordBootOversizeAsync(
        Guid sessionId, int length, PtyDeliveryCeilings ceilings, CancellationToken ct)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var agent = await db.Agents.FirstOrDefaultAsync(
                a => a.PersistentSessionId == sessionId.ToString("D"), ct);
            if (agent is null)
                return;

            var supervisor = scope.ServiceProvider.GetRequiredService<AgentSupervisorService>();
            await supervisor.RecordIncidentAsync(
                agent.Id, sessionId, AgentIncidentKind.OversizedTerminalDelivery, AlertSeverity.Warning,
                $"A {length:N0}-byte spawn prompt was written into this terminal, past the "
                + $"{ceilings.SingleWriteMaxBytes:N0} bytes measured to arrive whole on {ceilings.Backend}. "
                + "The spill file could not be written, so the body was typed anyway. Treat what the "
                + "agent read as unverified.",
                ct: ct);
            await db.SaveChangesAsync(ct);
            await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agent.Id), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to record oversized spawn prompt for session {SessionId}", sessionId);
        }
    }

    /// <summary>
    /// The transcript floor a boot-prompt confirmation is measured against, or null when this
    /// session has no observable transcript — a fresh conversation, whose JSONL file does not exist
    /// until the first submit creates it. Null means "no ground truth exists", not "nothing
    /// matched": without a floor, any record found would prove nothing at all.
    /// </summary>
    private async Task<long?> CaptureBootConfirmBaselineAsync(Guid sessionId, CancellationToken ct)
    {
        if (!_verification.TranscriptConfirmEnabled)
            return null;

        return await _db.TranscriptEntries
            .AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId)
            .MaxAsync(t => (long?)t.Sequence, ct);
    }

    /// <summary>
    /// Did the boot prompt reach Claude after all? Pulls the runner's own transcript first — the
    /// live event stream is not a reliable clock, and a decision made on "the transcript does not
    /// contain X" without asking the runner is the mistake CARD-0055 slice 6 was filed for — then
    /// looks for a <c>UserPrompt</c> record past the baseline that carries this body.
    ///
    /// <para>Two arms, both positive evidence: the record's <c>&lt;command-name&gt;</c> wrapper
    /// names the slash command we typed, or <see cref="PromptSubmissionMatch.IsConfirmedBy"/>
    /// matches the body's head window (which the wrapper also satisfies — <c>/remote-control</c>
    /// normalizes to 15 chars, past <see cref="PromptSubmissionMatch.MinMatchChars"/>). A body too
    /// short to identify by text takes NO weak arm here: unlike the queue's 30-second confirm
    /// window, a boot runs while a resumed conversation's history is still being ingested, so "some
    /// UserPrompt showed up" is not evidence of anything.</para>
    /// </summary>
    private async Task<bool> TryLateConfirmBootPromptAsync(
        Guid sessionId, string body, long? baseline, DateTime confirmFrom, CancellationToken ct)
    {
        if (baseline is not long floor)
            return false;
        if (!PromptSubmissionMatch.RequiresTextMatch(body))
            return false;

        await _runtime.CatchUpTranscriptAsync(sessionId, ct);

        var candidates = await _db.TranscriptEntries
            .AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && t.Kind == TranscriptKinds.UserPrompt
                && t.Sequence > floor
                && t.Timestamp != null
                && t.Timestamp >= confirmFrom)
            .OrderBy(t => t.Sequence)
            .Select(t => t.Text)
            .ToListAsync(ct);

        var command = ReadSlashCommandName(body);
        var confirmed = candidates.Any(text =>
            (command is not null && string.Equals(
                TranscriptKinds.TryReadLocalCommandName(TranscriptKinds.UserPrompt, text),
                command,
                StringComparison.OrdinalIgnoreCase))
            || PromptSubmissionMatch.IsConfirmedBy(body, text));
        if (!confirmed)
            return false;

        _logger.LogInformation(
            "Boot prompt to session {SessionId} is late-confirmed: it became a UserPrompt record past "
            + "sequence {Baseline} even though no composer evidence was ever seen, so it is treated as "
            + "delivered", sessionId, floor);
        return true;
    }

    /// <summary>
    /// The command a boot prompt invokes ("/remote-control", "/rename"), or null when the body is
    /// an ordinary prompt. Only the NAME is available as evidence: Claude's wrapper records the
    /// arguments in a separate tag, so a head-window text match cannot see "/rename &lt;name&gt;" as
    /// one string. The name alone is still positive, timestamped evidence that this command ran.
    /// </summary>
    private static string? ReadSlashCommandName(string body)
    {
        var trimmed = body.TrimStart();
        if (trimmed.Length < 2 || trimmed[0] != '/')
            return null;

        var end = trimmed.IndexOfAny([' ', '\t', '\r', '\n']);
        return end < 0 ? trimmed : trimmed[..end];
    }

    public Task KillAsync(Guid sessionId, CancellationToken ct) =>
        KillAsync(sessionId, SessionTerminationSource.SystemRequest, ct);

    /// <summary>
    /// CARD-0502: close and kill only if the row still holds <paramref name="expectedGeneration"/>.
    /// A mismatch or missing generation is a non-kill — never retried as <see cref="KillAsync"/>.
    /// </summary>
    public async Task<bool> KillGenerationAsync(
        Guid sessionId, DateTime expectedGeneration, SessionTerminationSource source, CancellationToken ct)
    {
        await using var isolated = CreateIsolatedDbContext();
        var session = await isolated.AgentSessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct);
        if (session is null || !SessionGeneration.Equal(session.StartedAt, expectedGeneration))
            return false;

        if (session.Status is SessionStatus.Created or SessionStatus.Starting
            or SessionStatus.Running or SessionStatus.Stopping)
        {
            SessionTermination.Record(session, source);
        }

        session.Status = SessionStatus.Stopping;
        session.LastSeenAt = UtcNow();
        await isolated.SaveChangesAsync(ct);

        var killed = false;
        try
        {
            killed = await _runtime.KillGenerationAsync(
                sessionId,
                expectedGeneration,
                TimeSpan.FromMilliseconds(Math.Max(100, _settings.KillGraceMs)),
                ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Generation-conditional kill of session {SessionId} threw", sessionId);
        }

        await isolated.Entry(session).ReloadAsync(ct);
        if (!SessionGeneration.Equal(session.StartedAt, expectedGeneration))
            return killed;

        var runnerSession = await _runtime.GetSessionAsync(sessionId, ct);
        SessionExitEvidence.Apply(session, runnerSession.ExitCode, runnerSession.ExitSignal, runnerSession.ExitStopIntent);
        await _runtime.DisposeSessionAsync(sessionId);
        session.Status = killed ? SessionStatus.Stopped : SessionStatus.Failed;
        session.EndedAt = UtcNow();
        session.LastSeenAt = session.EndedAt.Value;
        session.FailureReason = killed ? null : "Agent process did not exit within the configured grace period.";
        if (!killed && session.TerminationSource == SessionTerminationSource.Unknown)
            SessionTermination.Record(session, source);
        await isolated.SaveChangesAsync(ct);
        await SyncTrackedSessionAfterIsolatedKillAsync(sessionId, ct);
        return killed;
    }

    /// <summary>
    /// CARD-0691 D-4: the kill never reached (or never came back from) the runner. The row stays
    /// Stopping — the stop intent is real (CARD-0256), and Running would lose it while Failed is the
    /// reconciler's re-adopt arm — and says why, with <c>LastSeenAt</c> starting the reconciler's
    /// retry window (<c>SessionReconciliation:StoppingRetryAfterSeconds</c>). A runner-bound session
    /// also gets the CARD-0679 D-7 generation-conditional kill intent, which the slot reconcile sends
    /// once that runner is back, because the local reconciler pass cannot see a remote runner.
    /// Recording never replaces the kill failure the caller is about to see.
    /// </summary>
    private async Task RecordUndeliveredKillAsync(AppDbContext db, AgentSession session, Exception ex)
    {
        try
        {
            session.FailureReason = ColumnText.Clip("kill not delivered: " + ex.Message, 2000);
            session.LastSeenAt = UtcNow();
            await db.SaveChangesAsync(CancellationToken.None);
            if (!string.IsNullOrWhiteSpace(session.RunnerId))
            {
                await RunnerSlotService.RecordDeferredKillAsync(
                    new RunnerSlotStore(db), new EfUnitOfWork(db), session.RunnerId, session.Id, SessionGeneration.Normalize(session.StartedAt),
                    $"settlement/operator kill after transport loss: {ex.Message}", CancellationToken.None);
            }
        }
        catch (Exception recordEx)
        {
            _logger.LogError(recordEx, "Recording the undelivered kill of session {SessionId} failed", session.Id);
        }

        _logger.LogWarning(ex,
            "Kill of session {SessionId} was not delivered; the row stays Stopping for the reconciler's retry", session.Id);
    }

    public async Task KillAsync(Guid sessionId, SessionTerminationSource source, CancellationToken ct)
    {
        // CARD-0319: never flush a caller's still-dirty change tracker. Settlement used to mark
        // the task Succeeded on the scoped AppDbContext and then call KillAsync on that same
        // instance; the first SaveChanges here committed the task, the pool sweeper deleted the
        // agent, and SettleAsync's later save threw — skipping DeliverToParentAsync.
        await using var isolated = CreateIsolatedDbContext();
        await KillOnAsync(isolated, sessionId, source, ct);
        await SyncTrackedSessionAfterIsolatedKillAsync(sessionId, ct);
    }

    /// <summary>
    /// A fresh context with the same options as <see cref="_db"/> so this method's two
    /// <c>SaveChangesAsync</c> calls cannot commit a caller's uncommitted entities.
    /// </summary>
    private AppDbContext CreateIsolatedDbContext()
    {
        var options = _db.GetService<IDbContextOptions>() as DbContextOptions<AppDbContext>
            ?? throw new InvalidOperationException(
                "AppDbContext is not configured with DbContextOptions<AppDbContext>.");
        return new AppDbContext(options);
    }

    /// <summary>
    /// Isolated KillAsync leaves the caller's tracker holding a stale Running session and any
    /// still-StreamingTurn RunAttempt. Reload (or detach) so a later SaveChanges on that
    /// context cannot write the old status / phase back (CARD-0319 leftover, CARD-0336).
    /// </summary>
    private async Task SyncTrackedSessionAfterIsolatedKillAsync(Guid sessionId, CancellationToken ct)
    {
        var session = _db.ChangeTracker.Entries<AgentSession>()
            .FirstOrDefault(e => e.Entity.Id == sessionId);
        if (session is not null)
            await ReloadOrDetachAfterIsolatedKillAsync(session, sessionId, "session", ct);

        foreach (var attempt in _db.ChangeTracker.Entries<RunAttempt>()
            .Where(e => e.Entity.AgentSessionId == sessionId)
            .ToList())
        {
            await ReloadOrDetachAfterIsolatedKillAsync(attempt, sessionId, "run attempt", ct);
        }
    }

    private async Task ReloadOrDetachAfterIsolatedKillAsync<TEntity>(
        EntityEntry<TEntity> tracked,
        Guid sessionId,
        string what,
        CancellationToken ct)
        where TEntity : class
    {
        try
        {
            await tracked.ReloadAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Detaching stale {What} for session {SessionId} after isolated kill", what, sessionId);
            tracked.State = EntityState.Detached;
        }
    }

    /// <summary>
    /// CARD-1499: a phone-home kill is <c>ReleaseSlot</c>, which drops the runner's record once the
    /// process is gone, so the read after a kill the runner already answered as exited is its 404
    /// <c>not_found</c>. That is the release confirmed, not an undelivered kill. Any other read
    /// failure, or a 404 after a kill answer that was not an exit, still propagates.
    /// </summary>
    private async Task<SessionRunnerSessionDto> ReadAfterKillAsync(Guid sessionId, bool killed, CancellationToken ct)
    {
        try
        {
            return await _runtime.GetSessionAsync(sessionId, ct);
        }
        catch (RunnerProblemException ex) when (killed && ex is { StatusCode: 404, Code: "not_found" })
        {
            return new SessionRunnerSessionDto(sessionId, null, UtcNow(), "Exited", null, AgentExitReason.Unknown, 0);
        }
    }

    internal async Task<bool> TryStopTerminalCardGenerationAsync(Card card, DateTime observedAt, CancellationToken ct)
    {
        var owner = card.OwnerSession!;
        var sessionId = owner.Id;
        var generation = owner.StartedAt;
        var claimToken = card.ConcurrencyToken;
        await using var db = CreateIsolatedDbContext();
        var claim = db.Cards.Where(c => c.Id == card.Id && c.OwnerSessionId == sessionId
            && c.ConcurrencyToken == claimToken && c.BoardColumn.IsTerminal);
        var generationRow = db.AgentSessions.Where(s => s.Id == sessionId && s.StartedAt == generation
            && s.CardId == card.Id);

        // Publish intent only while the card still names the same claim and the session is
        // the generation the sweep read. Its status can change independently of the card.
        var changed = await generationRow.Where(s => s.Status == owner.Status && claim.Any()
                && s.FailureReason != DirectResumeCancellation.PendingReason)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, SessionStatus.Stopping)
                .SetProperty(s => s.LastSeenAt, observedAt)
                .SetProperty(s => s.TerminationSource, s => s.TerminationSource == SessionTerminationSource.Unknown
                    ? SessionTerminationSource.SystemRequest : s.TerminationSource), ct);
        if (changed != 1)
            return false;

        SessionRunnerSessionDto? exited = null;
        try
        {
            var result = await _runtime.RequestGenerationKillAsync(sessionId, generation,
                TimeSpan.FromMilliseconds(Math.Max(100, _settings.KillGraceMs)), ct);
            if (result is null || result.SessionId != sessionId)
                return false;

            if (result.Outcome != KillGenerationOutcomes.Missing)
            {
                if (result.Outcome is not (KillGenerationOutcomes.Killed or KillGenerationOutcomes.AlreadyExited)
                    || !SessionGeneration.Equal(result.AcceptedStartedAt, generation))
                    return false;

                exited = await ReadAfterKillAsync(sessionId, killed: true, ct);
                if (exited.AcceptedStartedAt is { } accepted && !SessionGeneration.Equal(accepted, generation))
                    return false;
                if (exited.Status != "Exited" && exited.ExitCode is null && exited.ExitSignal is not > 0)
                    return false;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Terminal card stop of session {SessionId} remains pending", sessionId);
            return false;
        }

        // Close the session and release its claim together. No runner call takes place under
        // these row locks, and a replacement between the intent and this write still wins.
        AgentSession? current;
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM \"AgentSessions\" WHERE \"Id\" = {sessionId} FOR UPDATE", ct);
            current = await generationRow.SingleOrDefaultAsync(ct);
            if (current is null)
                return false;

            changed = await claim.ExecuteUpdateAsync(u => u
                .SetProperty(c => c.OwnerSessionId, (Guid?)null)
                .SetProperty(c => c.ConcurrencyToken, Guid.NewGuid())
                .SetProperty(c => c.UpdatedAt, observedAt)
                .SetProperty(c => c.TerminalReason, c => c.TerminalReason
                    ?? "Card reached a terminal column while an agent session was active."), ct);
            if (changed != 1)
                return false;

            await RecordKillCompletionAsync(db, current, killed: exited is not null, exited, ct);
            await transaction.CommitAsync(ct);
        }
        await PublishKillCompletionAsync(db, current, exited, ct);
        return true;
    }

    private async Task KillOnAsync(
        AppDbContext db, Guid sessionId, SessionTerminationSource source, CancellationToken ct)
    {
        var session = await db.AgentSessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct)
            ?? throw new NotFoundException(nameof(AgentSession), sessionId);

        // Persist the request source BEFORE asking the runner to kill so an exit-event race
        // cannot record ProcessExit and erase operator/system intent (CARD-0256).
        if (session.Status is SessionStatus.Created or SessionStatus.Starting
            or SessionStatus.Running or SessionStatus.Stopping)
        {
            SessionTermination.Record(session, source);
        }

        session.Status = SessionStatus.Stopping;
        session.LastSeenAt = UtcNow();
        await db.SaveChangesAsync(ct);

        bool killed;
        SessionRunnerSessionDto runnerSession;
        try
        {
            killed = await _runtime.KillAsync(
                sessionId,
                TimeSpan.FromMilliseconds(Math.Max(100, _settings.KillGraceMs)),
                ct);
            runnerSession = await ReadAfterKillAsync(sessionId, killed, ct);
        }
        catch (Exception ex)
        {
            // Stopping is already durable. Caller cancellation cannot erase the outstanding kill:
            // remote reconciliation needs its generation intent just as it does after transport loss.
            await RecordUndeliveredKillAsync(db, session, ex);
            throw;
        }

        if (runnerSession.Status != "Exited" && runnerSession.ExitCode is null && runnerSession.ExitSignal is not > 0)
        {
            // A kill response is not an exit. Retain the adapter, attempt and workspace ownership
            // until a later retry or exit observer confirms the process is gone.
            await RecordUndeliveredKillAsync(db, session,
                new InvalidOperationException("Agent process did not exit within the configured grace period."));
            return;
        }

        await RecordKillCompletionAsync(db, session, killed, runnerSession, ct);
        await PublishKillCompletionAsync(db, session, runnerSession, ct);
    }

    internal const string MissingRuntimeReason = "Runtime session was not found during reconciliation.";

    private async Task RecordKillCompletionAsync(AppDbContext db, AgentSession session, bool killed,
        SessionRunnerSessionDto? runnerSession, CancellationToken ct)
    {
        var sessionId = session.Id;
        var exitReason = runnerSession?.ExitReason ?? AgentExitReason.Unknown;
        if (runnerSession is not null)
            SessionExitEvidence.Apply(session, runnerSession.ExitCode, runnerSession.ExitSignal, runnerSession.ExitStopIntent);
        await _runtime.DisposeSessionAsync(sessionId);

        var memoryKilled = exitReason == AgentExitReason.MemoryKilled;
        session.Status = memoryKilled
            ? SessionStatus.Failed
            : killed ? SessionStatus.Stopped : SessionStatus.Failed;

        session.EndedAt = UtcNow();
        session.LastSeenAt = session.EndedAt.Value;
        session.FailureReason = memoryKilled
            ? MemoryKilledFailureReason
            : runnerSession is null ? MissingRuntimeReason
            : killed ? null : "Agent process did not exit within the configured grace period.";

        var attempt = await db.RunAttempts
            .Where(a => a.AgentSessionId == sessionId && a.CompletedAt == null)
            .OrderByDescending(a => a.AttemptNumber)
            .FirstOrDefaultAsync(ct);
        if (attempt is not null && !RunAttemptStateMachine.IsTerminal(attempt.Phase))
        {
            RunAttemptStateMachine.Transition(
                attempt,
                memoryKilled ? RunPhase.Failed : killed || runnerSession is null ? RunPhase.Canceled : RunPhase.Failed,
                UtcNow());
            attempt.ExitCode = session.ExitCode;
            attempt.ExitSignal = session.ExitSignal;
            attempt.ErrorDetails = memoryKilled
                ? MemoryKilledFailureReason
                : killed ? "Agent session was killed by request."
                : session.FailureReason;
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task PublishKillCompletionAsync(AppDbContext db, AgentSession session,
        SessionRunnerSessionDto? runnerSession, CancellationToken ct)
    {
        var sessionId = session.Id;
        if (runnerSession?.ExitReason == AgentExitReason.HerdrPaneLeftOpen)
            await RaiseHerdrPaneLeftOpenAsync(sessionId, ct);
        // CARD-0664 D-2/D-3: the session is Stopped or Failed and committed; its Launch rows end with it.
        await ReleaseSessionConsumersAsync(sessionId);
        await _eventBus.PublishToGroupAsync(
            AgentSessionGroups.Session(sessionId),
            "SessionExited",
            new { sessionId, status = session.Status.ToString(), session.ExitCode, session.ExitSignal, exitStopIntent = SessionExitEvidence.ReadIntent(session.ExitStopIntentJson) },
            ct);
        // Cardless (interactive) sessions have nothing to notify a board about.
        if (session.CardId is Guid cardId)
        {
            var card = await db.Cards
                .AsNoTracking()
                .Where(c => c.Id == cardId)
                .Select(c => new { c.BoardId, c.Id })
                .FirstOrDefaultAsync(ct);
            if (card is not null)
            {
                await _eventBus.PublishToAllAsync(
                    "CardChanged",
                    new { boardId = card.BoardId, cardId = card.Id },
                    ct);
            }
        }
    }

    public async Task<AgentSessionResumeResult> ResumeAsync(
        Guid sessionId,
        AgentLaunchSpec launchSpec,
        AgentSessionResumeMode resumeMode,
        CancellationToken ct)
    {
        if (!Enum.IsDefined(resumeMode))
            throw new ValidationException(nameof(resumeMode), "Resume mode is not supported.");

        var session = await _db.AgentSessions
            .Include(s => s.Card)
            .Include(s => s.Worktree)
            .FirstOrDefaultAsync(s => s.Id == sessionId, ct)
            ?? throw new NotFoundException(nameof(AgentSession), sessionId);

        if (ProviderContractCatalog.For(session.AgentKind).SessionResume.State
            != AgentTuiCapabilityState.Supported)
            throw new ConflictException("Only Claude Code and Grok sessions can be resumed.");
        // Resume rebuilds a card's worktree-bound session; a cardless interactive session has neither.
        if (session.CardId is not Guid cardId)
            throw new ConflictException($"Agent session '{sessionId}' has no card and cannot be resumed.");
        if (session.Status is SessionStatus.Starting or SessionStatus.Running or SessionStatus.Stopping)
            throw new ConflictException($"Agent session '{sessionId}' is already active.");
        // CARD-0679: a runner that may still hold it (unknown) is not free to resume either.
        if (_runtime.IsLiveOrUnknown(sessionId, session.RunnerId))
            throw new ConflictException($"Agent session '{sessionId}' is already running.");

        var activeOtherSession = await _db.AgentSessions.AnyAsync(
            s => s.CardId == session.CardId
                && s.Id != session.Id
                && (s.Status == SessionStatus.Starting
                    || s.Status == SessionStatus.Running
                    || s.Status == SessionStatus.Stopping),
            ct);
        if (activeOtherSession)
            throw new ConflictException($"Card '{session.Card.Identifier}' already has an active agent session.");

        var cwd = !string.IsNullOrWhiteSpace(session.Worktree?.Path)
            ? session.Worktree.Path
            : session.Cwd;
        if (string.IsNullOrWhiteSpace(cwd) || !Directory.Exists(cwd))
            throw new ConflictException($"Agent session '{sessionId}' has no usable worktree path to resume.");

        var effectiveResumeMode = ApplyEffectiveResumeMode(session, launchSpec, resumeMode);

        GrokRulesLaunchValidation.Validate(launchSpec, new Antiphon.SessionRunner.Contracts.GrokRulesSettings());
        GrokRulesRefreshService.PreflightResume(session, launchSpec.GrokRulesPayload);

        var now = UtcNow();
        var generation = SessionGeneration.Next(session.StartedAt, now);
        if (_launchOwnership?.TryRegister(sessionId, generation) == false)
            throw new ConflictException($"Agent session '{sessionId}' is already launching.");

        IAgentProtocolAdapter? adapter = null;
        WorkspaceReservationSnapshot? reservation = null;
        var startingPublished = false;
        var runningPublished = false;
        var reservationOwnedByRuntime = false;
        var enrichReadinessFailure = false;
        try
        {
            // Reconciliation can see the row as soon as this save commits.
            session.Status = SessionStatus.Starting;
            session.StartedAt = generation;
            session.LastSeenAt = now;
            session.EndedAt = null;
            session.ExitCode = null;
            session.ExitSignal = null;
            session.ExitStopIntentJson = null;
            session.TerminationSource = SessionTerminationSource.Unknown;
            session.FailureReason = null;
            session.Cwd = cwd;
            session.Card.OwnerSessionId = session.Id;
            session.Card.ConcurrencyToken = Guid.NewGuid();
            session.Card.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            startingPublished = true;

            var spec = await BuildRuntimeLaunchSpecAsync(launchSpec with { AcceptedStartedAt = generation },
                session, cwd, effectiveResumeMode, ct);
            EnsureHerdrLaunchAllowed(session, spec);
            reservation = await AdmitWorkspaceAsync(session, ct);
            if (!await IsCurrentDirectResumeAsync(sessionId, generation, SessionStatus.Starting, ct))
                throw DirectResumeSuperseded(sessionId);

            adapter = _adapterFactory.Create(session.AgentKind, session.RunnerId);
            await adapter.StartAsync(spec, ct);
            await CaptureGrokRulesReceiptAsync(session, ct);
            await WaitForReadyOrThrowAsync(adapter, ct);

            // Let an exit or a replacement win over stale boot state in one conditional write.
            // Keep the write cancelable up to commit, then learn its outcome before relinquishing
            // launch ownership or tearing down the process.
            var runningAt = UtcNow();
            await using (var transaction = _db.Database.CurrentTransaction is null
                ? await _db.Database.BeginTransactionAsync(ct) : null)
            {
                var changed = await _db.AgentSessions
                    .Where(s => s.Id == sessionId && s.StartedAt == generation && s.Status == SessionStatus.Starting)
                    .ExecuteUpdateAsync(u => u
                        .SetProperty(s => s.Status, SessionStatus.Running)
                        .SetProperty(s => s.LastSeenAt, runningAt), ct);
                if (changed != 1)
                    throw DirectResumeSuperseded(sessionId);
                ct.ThrowIfCancellationRequested();
                if (transaction is not null)
                    await transaction.CommitAsync(CancellationToken.None);
                runningPublished = true;
                reservationOwnedByRuntime = true;
            }

            // Reflect the bulk update in the tracked entity without staging a second write.
            var entry = _db.Entry(session);
            entry.Property(s => s.Status).OriginalValue = session.Status = SessionStatus.Running;
            entry.Property(s => s.LastSeenAt).OriginalValue = session.LastSeenAt = runningAt;

            // Same truth-telling as the interactive relaunch path: a mid-turn transcript on a
            // freshly resumed process means the old turn died — record its end. No auto-continue
            // here: a human resumed this card session deliberately and will say what they want.
            await WriteRestartBoundaryIfInterruptedAsync(session.Id, ct);
            await InitializeGrokRulesAsync(session, ct);

            // Deliver anything queued while the session was Starting (the enqueue path refuses
            // to type into a booting TUI — see LaunchInteractiveProcessAsync).
            await _messageQueue.FlushSessionAsync(session.Id, ct);

            await _eventBus.PublishToGroupAsync(
                AgentSessionGroups.Session(session.Id),
                "SessionResumed",
                new { sessionId = session.Id, cardId = session.CardId },
                ct);
            await _eventBus.PublishToAllAsync(
                "CardChanged",
                new { boardId = session.Card.BoardId, cardId = session.CardId },
                ct);

            return new AgentSessionResumeResult(session.Id, cardId);
        }
        catch (Exception ex) when (runningPublished && InputDeliveryUncertainException.Is(ex))
        {
            _logger.LogWarning("Input delivery unknown during resume for session {SessionId}; retaining the process", session.Id);
            ct.ThrowIfCancellationRequested();
            return new AgentSessionResumeResult(session.Id, cardId);
        }
        catch (OperationCanceledException) when (!runningPublished)
        {
            try
            {
                if (adapter is not null && session.RunnerId is { Length: > 0 } runnerId
                    && runnerId != PhoneHomeProtocol.LocalRunnerId && session.RunnerStoreId is Guid runnerStoreId)
                {
                    // A canceled WebSocket waiter says nothing about runner admission. Transfer
                    // custody to a durable stop intent until the runner fences this generation.
                    reservationOwnedByRuntime = true;
                    try
                    {
                        await DirectResumeCancellationWrites.RecordAsync(_db, sessionId, cardId, generation, UtcNow(),
                            CancellationToken.None);
                        if (_directory is not null && await _directory.Resolve(runnerId)
                            .CancelLaunchGenerationAsync(sessionId, generation, runnerStoreId, CancellationToken.None))
                        {
                            reservationOwnedByRuntime = false;
                            if (!await DirectResumeCancellationWrites.CompleteAsync(_db, sessionId, cardId, generation,
                                    UtcNow(), CancellationToken.None))
                                await EndDirectResumeClaimAsync(session, cardId, generation, SessionStatus.Stopping,
                                    failureReason: null, CancellationToken.None);
                        }
                    }
                    finally
                    {
                        await adapter.DisposeAsync();
                    }
                }
                else
                {
                    try
                    {
                        if (adapter is not null)
                            await KillAndDisposeAsync(adapter, generation, session);
                    }
                    finally
                    {
                        // Even a canceled initial save can have committed. Inspect the durable
                        // claim and release it only if it belongs to this generation.
                        await EndDirectResumeClaimAsync(session, cardId, generation, SessionStatus.Starting,
                            failureReason: null, CancellationToken.None);
                    }
                }
            }
            catch (Exception cleanupError)
            {
                _logger.LogWarning(cleanupError, "Could not clean up canceled resume for session {SessionId}", sessionId);
            }
            throw;
        }
        catch (Exception ex) when (startingPublished && ex is not OperationCanceledException)
        {
            reservationOwnedByRuntime = false;
            _logger.LogWarning(ex, "Failed to resume agent session {SessionId}", session.Id);
            // Same evidence-then-teardown order as the interactive launch: read the adapter's output
            // for the not-found needle, then kill what this resume started (KillAndDisposeAsync —
            // disposing alone leaks the process).
            var sessionNotFound = IsClaudeSessionNotFound(adapter, ex);
            var cleanupKill = adapter is null ? null : await KillAndDisposeAsync(adapter, generation, session);
            var notReady = ex is AgentNotReadyException && !sessionNotFound;

            var publishedStatus = runningPublished ? SessionStatus.Running : SessionStatus.Starting;
            await EndDirectResumeClaimAsync(session, cardId, generation, publishedStatus,
                sessionNotFound ? ClaudeSessionNotFoundFailureReason : ex.Message, CancellationToken.None,
                notReady ? cleanupKill : null);

            if (sessionNotFound)
                throw new ConflictException(ClaudeSessionNotFoundFailureReason);

            enrichReadinessFailure = notReady;
            throw;
        }
        finally
        {
            try
            {
                if (!reservationOwnedByRuntime && reservation is not null)
                {
                    await using var scope = _scopeFactory.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<WorkspaceUseAdmission>()
                        .ReleaseAsync(reservation, CancellationToken.None);
                }
            }
            finally
            {
                _launchOwnership?.Unregister(sessionId);
            }
            if (enrichReadinessFailure)
                await EnrichReadinessFailureAsync(sessionId, generation, session.FailureReason, ct);
        }
    }

    private async Task EndDirectResumeClaimAsync(AgentSession session, Guid cardId, DateTime generation,
        SessionStatus expectedStatus, string? failureReason, CancellationToken ct, LaunchCleanupKill? cleanupKill = null)
    {
        await using var transaction = _db.Database.CurrentTransaction is null
            ? await _db.Database.BeginTransactionAsync(ct) : null;
        await LockDirectResumeSessionAsync(session.Id, ct);
        var entry = _db.Entry(session);
        await entry.ReloadAsync(ct);
        if (entry.State == EntityState.Detached || !SessionGeneration.Equal(session.StartedAt, generation)
            || session.CardId != cardId
            || (session.Status != expectedStatus && session.Status is not (SessionStatus.Stopped or SessionStatus.Failed)))
            return;

        var endedAt = UtcNow();
        var boundToThisKill = LaunchKillOwnsProcessExit(session, cleanupKill, generation);
        if (session.Status == expectedStatus || boundToThisKill)
        {
            session.Status = failureReason is null ? SessionStatus.Stopped : SessionStatus.Failed;
            session.FailureReason = failureReason;
            session.EndedAt = endedAt;
            session.LastSeenAt = endedAt;
            if (boundToThisKill)
                session.TerminationSource = SessionTerminationSource.Unknown;
            SessionTermination.Record(session, SessionTerminationSource.SystemRequest);
        }

        await _db.Entry(session.Card!).ReloadAsync(ct);
        if (session.Card!.OwnerSessionId == session.Id)
        {
            session.Card.OwnerSessionId = null;
            session.Card.ConcurrencyToken = Guid.NewGuid();
            session.Card.UpdatedAt = endedAt;
        }
        await _db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
    }

    private static ConflictException DirectResumeSuperseded(Guid sessionId) =>
        new($"Agent session '{sessionId}' changed before resume completed.", "session_resume_superseded");

    private Task<bool> IsCurrentDirectResumeAsync(Guid sessionId, DateTime generation, SessionStatus status, CancellationToken ct) =>
        _db.AgentSessions.AnyAsync(s => s.Id == sessionId && s.StartedAt == generation && s.Status == status, ct);

    private Task LockDirectResumeSessionAsync(Guid sessionId, CancellationToken ct) =>
        _db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"AgentSessions\" WHERE \"Id\" = {sessionId} FOR UPDATE", ct);

    public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) =>
        _runtime.SendInteractiveInputAsync(sessionId, input, ct);

    public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct)
    {
        if (cols <= 0 || rows <= 0)
            throw new ValidationException("size", "Terminal cols and rows must be positive.");

        return ResizeAndPersistAsync(sessionId, cols, rows, ct);
    }

    public string GetBuffer(Guid sessionId) => _runtime.GetBufferSnapshot(sessionId).Buffer;

    public async Task<AgentSessionBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct)
    {
        var exists = await _db.AgentSessions.AnyAsync(s => s.Id == sessionId, ct);
        if (!exists)
            throw new NotFoundException(nameof(AgentSession), sessionId);

        var snapshot = _runtime.GetBufferSnapshot(sessionId);
        return new AgentSessionBufferDto(sessionId, snapshot.Buffer, snapshot.LastSequence);
    }

    public async Task<SessionTranscriptDto> GetTranscriptAsync(Guid sessionId, long since, CancellationToken ct)
    {
        var exists = await _db.AgentSessions.AnyAsync(s => s.Id == sessionId, ct);
        if (!exists)
            throw new NotFoundException(nameof(AgentSession), sessionId);

        // Best-effort: fill any gaps from the live runner (no-op if the session isn't live) before reading.
        await _runtime.SyncTranscriptAsync(sessionId, ct);

        var entries = await _db.TranscriptEntries
            .AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Sequence > since)
            .OrderBy(t => t.Sequence)
            .Select(t => new TranscriptEntryDto(
                t.Sequence, t.Kind, t.Uuid, t.ParentUuid, t.Timestamp, t.Role, t.Text,
                t.ToolName, t.ToolInput, t.ToolUseId, t.ToolIsError, t.StopReason,
                t.ApiCallId, t.InputTokens, t.OutputTokens, t.CacheReadTokens, t.CacheCreationTokens,
                t.IsApiError, t.ApiErrorClass, t.ApiErrorStatus, t.Model, t.ApiErrorTimeZoneId))
            .ToListAsync(ct);

        var last = entries.Count > 0 ? entries[^1].Sequence : since;
        return new SessionTranscriptDto(sessionId, entries, last);
    }

    private async Task<Card> LoadCardAsync(Guid cardId, CancellationToken ct)
    {
        return await _db.Cards
            .Include(c => c.Board).ThenInclude(b => b.Project)
            .Include(c => c.Board).ThenInclude(b => b.WorkflowDefinitions)
            .Include(c => c.CurrentWorktree)
            .Include(c => c.ExternalIssueRef)
            .FirstOrDefaultAsync(c => c.Id == cardId, ct)
            ?? throw new NotFoundException(nameof(Card), cardId);
    }

    private async Task<AgentSession> ResolveSessionAsync(
        StartAgentSessionRequest request,
        Card card,
        Worktree worktree,
        CancellationToken ct)
    {
        var now = UtcNow();
        if (request.PreclaimedSessionId is Guid preclaimedSessionId)
        {
            var preclaimed = await _db.AgentSessions
                .FirstOrDefaultAsync(s => s.Id == preclaimedSessionId && s.CardId == card.Id, ct)
                ?? throw new NotFoundException(nameof(AgentSession), preclaimedSessionId);
            if (preclaimed.Status != SessionStatus.Starting)
                throw new ConflictException($"Preclaimed agent session '{preclaimedSessionId}' is not in Starting state.");

            preclaimed.WorktreeId = worktree.Id;
            preclaimed.DefinitionName = request.DefinitionName;
            preclaimed.AgentKind = request.AgentKind;
            preclaimed.Cwd = worktree.Path;
            preclaimed.Cols = request.Cols;
            preclaimed.Rows = request.Rows;
            preclaimed.LastSeenAt = now;
            preclaimed.Worktree = worktree;
            return preclaimed;
        }

        // CARD-0160: stamp the assigned agent's SessionBackend when one exists; otherwise PtyHost
        // (card spawn with no assigned agent has nowhere else to read it from).
        var sessionBackend = SessionBackend.PtyHost;
        if (card.AssignedAgentId is Guid assignedAgentId)
        {
            var assignedBackend = await _db.Agents.AsNoTracking()
                .Where(a => a.Id == assignedAgentId)
                .Select(a => (SessionBackend?)a.SessionBackend)
                .FirstOrDefaultAsync(ct);
            if (assignedBackend is { } backend)
                sessionBackend = backend;
        }

        var session = new AgentSession
        {
            Id = Guid.NewGuid(),
            CardId = card.Id,
            WorktreeId = worktree.Id,
            DefinitionName = request.DefinitionName,
            AgentKind = request.AgentKind,
            SessionBackend = sessionBackend,
            Status = SessionStatus.Starting,
            Cwd = worktree.Path,
            Cols = request.Cols,
            Rows = request.Rows,
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now,
            Card = card,
            Worktree = worktree
        };
        _db.AgentSessions.Add(session);
        return session;
    }

    private async Task<AgentLaunchSpec> BuildRuntimeLaunchSpecAsync(
        AgentLaunchSpec launchSpec,
        AgentSession session,
        string cwd,
        AgentSessionResumeMode? resumeMode,
        CancellationToken ct)
    {
        var args = UsesSessionIdentityArgs(session.AgentKind)
            ? BuildSessionIdentityArgs(launchSpec.Args, session.Id, resumeMode,
                WorkspaceSlotCodes.IsSlotPath(session.RunnerCwd))
            : launchSpec.Args;
        // Phone-home projection has already rewritten exe, cwd and env. ApplyOff runs after
        // that, so a runner-bound session must name the image file rather than the desktop
        // assembly directory. RunnerId and RunnerCwd are committed together.
        var runnerBound = !string.IsNullOrWhiteSpace(session.RunnerId)
            || !string.IsNullOrWhiteSpace(session.RunnerCwd);
        args = ClaudeRemoteControlLaunchArgs.ApplyOff(
            session.AgentKind,
            args,
            runnerBound ? ClaudeRemoteControlLaunchArgs.RunnerOffSettingsPath : null);

        // Read the SESSION snapshot, never the agent's live value — ceilings follow the lane
        // this process was actually launched on. A resume restamps the snapshot from the agent
        // first (CARD-0186), so a PATCH takes effect on the next crash-restart.
        var backend = session.SessionBackend;
        // The lane resolves workspace placement, herdr kind, slug, and keeps the queued pane
        // reuse and tab label (CARD-0160 / CARD-0211 / CARD-0224 / CARD-0384).
        var herdr = backend == SessionBackend.Herdr
            ? await _herdr.ResolveRunnerLaunchOptionsAsync(
                session, await ResolveOwningAgentAsync(session, ct), launchSpec.Herdr, ct)
            : null;

        // CARD-0490: a session bound to a remote runner launches in the runner's own filesystem.
        // The host path in session.Cwd names nothing inside the container, and the phone-home
        // dispatcher refuses any launch whose cwd is not its AllowedCwd. RunnerCwd is written
        // with RunnerId/RunnerStoreId under the all-or-none binding constraint, so a non-null
        // value here is the committed remote workspace, not a guess.
        var launchCwd = session.RunnerCwd ?? cwd;

        var spec = launchSpec with
        {
            Args = args,
            Cwd = launchCwd,
            Cols = session.Cols,
            Rows = session.Rows,
            MemoryLimitMb = _settings.MemoryLimitMb,
            SessionId = session.Id,
            Backend = backend,
            Herdr = herdr,
        };

        // THE API KEY TRIPWIRE (CARD-0106 S2). Every launch from every path — interactive, card,
        // resume — passes through this method on its way to one of the three adapter.StartAsync
        // sites, and nothing else in the server calls StartAsync at all. So a future path that
        // builds an Env and forgets to resolve it fails its FIRST launch naming the surviving
        // token, instead of exporting the literal {{key:...}} string into a real process where the
        // only symptom is an agent that authenticates as nobody — or, worse, being "fixed" later by
        // somebody deleting the placeholder. It refuses; it does not resolve (there is no database
        // here on purpose — a tripwire that could paper over the gap would stop being evidence of
        // it). It also refuses a placeholder in ARGUMENTS, which is the enforcement half of
        // "env values only": args are process-listing-visible and quoted into logs and failure
        // reasons, and --append-system-prompt text additionally lands in transcripts.
        ApiKeyPlaceholder.EnsureResolved(spec, session.Id);
        spec = spec with
        {
            AcceptedStartedAt = spec.AcceptedStartedAt ?? SessionGeneration.Normalize(session.StartedAt),
        };
        if (spec.VerificationBinding is { } binding
            && spec.AcceptedStartedAt is { } generation
            && !SessionGeneration.Equal(binding.Generation.AcceptedStartedAt, generation))
        {
            throw new ConflictException(
                $"Verification binding generation disagrees with the launch generation ({SessionGeneration.BindingMismatch}).",
                SessionGeneration.BindingMismatch);
        }

        await using (var verificationScope = _scopeFactory.CreateAsyncScope())
        {
            var verification = verificationScope.ServiceProvider.GetService<VerificationExecutionService>();
            if (verification is not null)
                spec = await verification.PrepareLaunchAsync(session, spec, ct);
            else if (spec.VerificationBinding is not null
                || await _db.AgentTasks.AsNoTracking().AnyAsync(t => t.AgentSessionId == session.Id && t.SourceLandingOperationId != null, ct)
                || await _db.VerificationExecutions.AsNoTracking().AnyAsync(e => e.SessionId == session.Id, ct))
                throw new ConflictException("verification_custody_unavailable");
        }
        // CARD-0382: last server-side scan of the resolved argv (profile/registry --rules that
        // never went through composition). Herdr expands $env:NAME with DollarEnvArg first;
        // PtyHost does not expand (D-T4).
        GrokLaunchArgs.EnsureWindowsRulesArgv(
            spec.Args,
            session.AgentKind,
            spec.Backend,
            spec.Env,
            $"Session {session.Id:D}");
        if (spec.GrokRulesPayload is not null)
        {
            using var rulesScope = _scopeFactory.CreateScope();
            await rulesScope.ServiceProvider.GetRequiredService<GrokRulesRefreshService>()
                .PrepareLaunchAsync(new GrokRulesStore(_db), new EfUnitOfWork(_db), session, spec, ct);
        }

        spec = spec with
        {
            AcceptedStartedAt = spec.AcceptedStartedAt ?? SessionGeneration.Normalize(session.StartedAt),
        };
        if (session.AgentKind == AgentKind.ClaudeCode &&
            (spec.Env.ContainsKey("ANTIPHON_ORCHESTRATOR") || spec.Env.GetValueOrDefault("ANTIPHON_TASK_KIND") == "Orchestrator"))
        {
            var env = new Dictionary<string, string>(spec.Env, StringComparer.OrdinalIgnoreCase)
            {
                ["ANTIPHON_SESSION_ID"] = session.Id.ToString("D"),
                ["ANTIPHON_SESSION_GENERATION"] = spec.AcceptedStartedAt.Value.ToString("O"),
            };
            spec = spec with { Env = env };
        }
        return spec;
    }

    private async Task CaptureGrokRulesReceiptAsync(AgentSession session, CancellationToken ct)
    {
        if (session.GrokRulesGeneration is null) return;
        using var scope = _scopeFactory.CreateScope();
        await scope.ServiceProvider.GetRequiredService<GrokRulesRefreshService>().CaptureReceiptAsync(session.Id, ct);
    }

    private async Task InitializeGrokRulesAsync(AgentSession session, CancellationToken ct)
    {
        if (session.GrokRulesGeneration is null) return;
        using var scope = _scopeFactory.CreateScope();
        await scope.ServiceProvider.GetRequiredService<GrokRulesRefreshService>().InitializeAsync(session.Id, ct);
        await _db.Entry(session).ReloadAsync(ct);
    }

    /// <summary>
    /// CARD-0160 / CARD-0187 launch-time backstop: Herdr AND Kind not in
    /// {ClaudeCode, Grok, Codex} → ConflictException. Defense in depth for drift between PATCH
    /// and launch. AlwaysOn / channel-bound arms lifted (CARD-0186).
    /// </summary>
    private void EnsureHerdrLaunchAllowed(AgentSession session, AgentLaunchSpec spec)
    {
        if (spec.Backend != SessionBackend.Herdr)
            return;

        var agentId = session.Card?.AssignedAgentId;
        Agent? agent = null;
        if (agentId is Guid id)
            agent = _db.Agents.AsNoTracking().FirstOrDefault(a => a.Id == id);

        agent ??= _db.Agents.AsNoTracking()
            .FirstOrDefault(a => a.PersistentSessionId == session.Id.ToString("D"));

        var kind = agent?.Kind ?? session.AgentKind;

        try
        {
            _herdr.ValidateSessionBackendPairing(SessionBackend.Herdr, kind);
        }
        catch (ConflictException)
        {
            session.Status = SessionStatus.Failed;
            session.FailureReason = $"Herdr launch refused: {kind} is not supported on herdr.";
            session.EndedAt = UtcNow();
            SessionTermination.Record(session, SessionTerminationSource.SystemRequest);
            throw;
        }

        if (spec.Herdr is null)
            throw new ConflictException(
                "Herdr launch requires HerdrLaunchOptions (server failed to resolve workspace context).",
                "herdr_refused");
    }

    private async Task<Agent?> ResolveOwningAgentAsync(AgentSession session, CancellationToken ct)
    {
        if (session.CardId is Guid cardId)
        {
            var assignedId = await _db.Cards.AsNoTracking()
                .Where(c => c.Id == cardId)
                .Select(c => c.AssignedAgentId)
                .FirstOrDefaultAsync(ct);
            if (assignedId is Guid id)
                return await _db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct);
        }

        var sessionKey = session.Id.ToString("D");
        return await _db.Agents.AsNoTracking()
            .FirstOrDefaultAsync(a => a.PersistentSessionId == sessionKey, ct);
    }

    /// <summary>
    /// Whether this kind's launch carries <c>--session-id</c>/<c>--resume</c> at all. Internal so
    /// <c>DelegateLaunchArgvIntegrityTests</c> can ask the real rule which kinds it must find that
    /// argument on, rather than encoding a list of kinds that would drift.
    /// </summary>
    internal static bool UsesSessionIdentityArgs(AgentKind kind) =>
        ProviderContractCatalog.For(kind).SessionResume.State == AgentTuiCapabilityState.Supported;

    /// <summary>
    /// Internal, not private, for CARD-0101's coverage gap (P0-1): <c>--session-id</c> is appended
    /// HERE, after <c>AgentTaskDispatcher.BuildLaunchSpec</c> has composed the bundles, so an argv
    /// integrity test that stopped at the spec would be testing a command line production never
    /// builds — and losing this argument is precisely what made the shred survive three days (an
    /// unbound transcript reads as a transcript-layer bug).
    /// </summary>
    internal static IReadOnlyList<string> BuildSessionIdentityArgs(
        IReadOnlyList<string> args,
        Guid sessionId,
        AgentSessionResumeMode? resumeMode,
        bool sharedWorkspace = false)
    {
        var filtered = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (IsClaudeSessionArg(arg))
            {
                if (ClaudeSessionArgConsumesValue(arg)
                    && i + 1 < args.Count
                    && !args[i + 1].StartsWith("-", StringComparison.Ordinal))
                {
                    i++;
                }
                continue;
            }

            filtered.Add(arg);
        }

        if (resumeMode == AgentSessionResumeMode.Continue)
        {
            // CARD-0824 S1 Q-1: --continue resumes the newest conversation in the cwd. In a reused
            // workspace slot that is the previous lessee's, so it is refused; --resume <id> is not.
            if (sharedWorkspace)
                throw new ConflictException(
                    "A Claude --continue cannot run in a shared workspace slot; resume by session id instead.",
                    WorkspaceSlotCodes.ContinueInSharedWorkspace);
            filtered.Add("--continue");
            return filtered.AsReadOnly();
        }

        filtered.Add(resumeMode == AgentSessionResumeMode.Resume ? "--resume" : "--session-id");
        filtered.Add(sessionId.ToString("D"));
        return filtered.AsReadOnly();
    }

    /// <summary>
    /// CARD-0383: a Grok <c>--resume</c> is typed only when <c>GROK_HOME/sessions/*/{id}/</c>
    /// exists. A row id is not a conversation — absent, the same row launches
    /// <c>--session-id</c> (create). Other kinds and modes are returned unchanged.
    /// </summary>
    internal static AgentSessionResumeMode? EffectiveResumeMode(
        AgentSession session,
        AgentLaunchSpec spec,
        AgentSessionResumeMode? requested)
    {
        if (session.AgentKind != AgentKind.Grok || requested != AgentSessionResumeMode.Resume)
            return requested;

        if (!string.IsNullOrWhiteSpace(session.RunnerId))
            throw new ConflictException(
                "Phone-home Grok resume cannot probe host history or start fresh.",
                "phone_home_resume_fresh_refused");

        var grokHome = GrokCredentialStore.ResolveGrokHome(spec.Env);
        return GrokNativeSessionStore.Exists(grokHome, session.Id)
            ? AgentSessionResumeMode.Resume
            : null;
    }

    private AgentSessionResumeMode? ApplyEffectiveResumeMode(
        AgentSession session,
        AgentLaunchSpec spec,
        AgentSessionResumeMode? requested)
    {
        var effective = EffectiveResumeMode(session, spec, requested);
        if (requested == AgentSessionResumeMode.Resume
            && effective is null
            && session.AgentKind == AgentKind.Grok)
        {
            var grokHome = GrokCredentialStore.ResolveGrokHome(spec.Env);
            _logger.LogWarning(
                "Grok session {SessionId}: no native session directory for {Id} under {SessionsRoot}; launching with --session-id (create) instead of --resume",
                session.Id,
                session.Id,
                Path.Combine(grokHome, "sessions"));
        }

        return effective;
    }

    private static bool ClaudeSessionArgConsumesValue(string arg) =>
        arg == "--session-id"
        || arg == "-s"
        || arg == "--resume"
        || arg == "-r";

    private static bool IsClaudeSessionArg(string arg) =>
        arg == "--session-id"
        || arg == "-s"
        || arg == "--resume"
        || arg == "-r"
        || arg == "--continue"
        || arg == "-c"
        || arg.StartsWith("--session-id=", StringComparison.Ordinal)
        || arg.StartsWith("--resume=", StringComparison.Ordinal)
        || arg.StartsWith("--continue=", StringComparison.Ordinal);

    /// <summary>
    /// Rung 1 of the delivery evidence ladder: did a process paint a composer and go quiet?
    ///
    /// A failed wait reports its base verdict so the caller can settle the generation first.
    /// </summary>
    private static Task WaitForReadyOrThrowAsync(IAgentProtocolAdapter adapter, CancellationToken ct) =>
        WaitForReadyOrThrowAsync(adapter, LaunchReadinessCheck.FirstLaunchScreen, ct);

    /// <summary>GitHub #187: <paramref name="check"/> comes from <see cref="LaunchReadinessPolicy"/>.</summary>
    private static async Task WaitForReadyOrThrowAsync(
        IAgentProtocolAdapter adapter, LaunchReadinessCheck check, CancellationToken ct)
    {
        var ready = check switch
        {
            LaunchReadinessCheck.None => true,
            LaunchReadinessCheck.ResumedConversation => await adapter.WaitForResumedReadyAsync(ct),
            _ => await adapter.WaitForReadyAsync(ct),
        };
        if (ready)
            return;

        if (adapter.LaunchBlock is { } block)
            throw new AgentLaunchBlockedException(block);

        throw new AgentNotReadyException();
    }

    internal const string NotReadyBase = "Agent process did not become ready.";
    private sealed class AgentNotReadyException() : InvalidOperationException(NotReadyBase) { }
    private static readonly TimeSpan ReadinessFullnessTimeout = TimeSpan.FromSeconds(1);

    internal static string NotReadyMessage(double? fullness) =>
        fullness is double value
            ? $"Agent process did not become ready (resuming a session at {value:P0} context)."
            : NotReadyBase;

    /// <summary>
    /// Best-effort evidence for a failure whose cleanup has already settled.
    /// </summary>
    private async Task EnrichReadinessFailureAsync(
        Guid sessionId, DateTime generation, string? failureReason, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            LogReadinessFullnessSkipped(sessionId, generation, "caller canceled");
            return;
        }
        if (_db.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null
            || failureReason is null || !failureReason.Contains(NotReadyBase, StringComparison.Ordinal))
        {
            LogReadinessFullnessSkipped(sessionId, generation, "readiness failure is not committed");
            return;
        }

        var scopeFactory = _scopeFactory;
        var settings = _contextWindow;
        var logger = _logger;
        var clock = _timeProvider;
        var started = clock.GetTimestamp();
        var lookupCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Separate scope and execution: even synchronously stalled reads stay outside launch cleanup.
        var lookup = Task.Run(AppendFullnessAsync);
        try
        {
            var remaining = ReadinessFullnessTimeout - clock.GetElapsedTime(started);
            if (!await lookup.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, clock, ct))
                LogReadinessFullnessSkipped(sessionId, generation, "no current context reading");
        }
        catch (Exception ex)
        {
            LogReadinessFullnessSkipped(sessionId, generation, ex switch
            {
                TimeoutException when clock.GetElapsedTime(started) >= ReadinessFullnessTimeout
                    => "one-second deadline elapsed",
                OperationCanceledException when ct.IsCancellationRequested => "caller canceled",
                _ => ex.GetType().Name
            });
        }
        finally
        {
            if (lookup.IsCompleted)
            {
                _ = lookup.Exception;
                lookupCancellation.Dispose();
            }
            else
                _ = CancelAndObserveReadinessLookupAsync(lookup, lookupCancellation);
        }

        async Task<bool> AppendFullnessAsync()
        {
            var token = lookupCancellation.Token;
            token.ThrowIfCancellationRequested();
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var failure = db.AgentSessions.Where(s => s.Id == sessionId && s.StartedAt == generation
                && s.Status == SessionStatus.Failed && s.FailureReason == failureReason);
            var session = await failure.AsNoTracking()
                .Select(s => new { s.Id, s.EffectiveModelId, s.AgentKind })
                .FirstOrDefaultAsync(token);
            if (session is null)
                return false;

            var usage = await SessionContextUsage.LoadFullnessAsync(
                new SessionContextUsageStore(db),
                [(session.Id, session.EffectiveModelId, session.AgentKind)],
                settings,
                logger,
                token);
            token.ThrowIfCancellationRequested();
            if (clock.GetElapsedTime(started) >= ReadinessFullnessTimeout)
                throw new TimeoutException();
            if (usage.GetValueOrDefault(session.Id).Fullness is not double fullness)
                return false;

            var enrichedReason = ColumnText.Clip(
                failureReason.Replace(NotReadyBase, NotReadyMessage(fullness), StringComparison.Ordinal), 2000);
            return await failure.ExecuteUpdateAsync(s => s.SetProperty(x => x.FailureReason, enrichedReason), token) == 1;
        }
    }

    private void LogReadinessFullnessSkipped(Guid sessionId, DateTime generation, string reason) =>
        _logger.LogInformation("Skipped readiness context fullness for session {SessionId} generation {Generation:O} ({Reason})",
            sessionId, generation, reason);

    private static async Task CancelAndObserveReadinessLookupAsync(Task lookup, CancellationTokenSource cancellation)
    {
        using (cancellation)
        {
            try
            {
                await Task.WhenAll(lookup, cancellation.CancelAsync());
            }
            catch (Exception)
            {
                // The readiness caller already recorded why it stopped waiting.
            }
        }
    }

    // Cap on how long we wait for each remote-control slash command to echo output before moving on.
    private static readonly TimeSpan RemoteControlCommandTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RemoteControlArmedPollInterval = TimeSpan.FromMilliseconds(250);

    // What the TUI prints once the remote-control bridge is genuinely connected.
    private const string RemoteControlArmedMarker = "remote-control is active";

    // When an agent is booted for remote monitoring, flip it into remote-control mode and THEN
    // rename it, before the work prompt lands. The order matters: claude.ai's session list only
    // picks up titles from /rename events that fire while the bridge is armed — titles set before
    // arming (--name at launch, or a pre-arm /rename) never sync, and the entry falls back to the
    // first message's text (verified live 2026-07-23: a post-arm /rename updated the claude.ai
    // entry immediately). The rename waits for the TUI's "remote-control is active" line, not
    // just for prompt echo: a 3s echo wait proved too short live — the rename fired before the
    // bridge finished connecting (title lost) and typing into the still-busy resume composer
    // jammed "/remote-control /rename <name>" into one submission that armed the bridge twice.
    //
    // BEST-EFFORT (CARD-0056 / CARD-0240). Remote control is MONITORING, not the session's purpose,
    // so nothing in here may fail a launch. The whole bootstrap is under one cancellable budget
    // (RemoteControlSetupTimeoutMs); the arm-marker wait is an inner bound inside that. A local
    // deadline expiry or an RC transport/read failure degrades and RETURNS — /rename is not sent
    // unless the bridge actually armed, because Claude only syncs a title while armed and a
    // connecting TUI must not receive another slash command. External cancellation of the launch
    // still propagates; it is never rewritten as RcDegraded.
    //
    // Both commands go through SendBootPromptWithRetryAsync (CARD-0056 slice 3), so "fails" here
    // now means all three typings showed no composer evidence AND no transcript record confirms
    // the command ran, OR the outer budget expired while they were still trying. Degrading is
    // what is left after retrying and after asking ground truth.
    //
    // CARD-0292: /remote-control is NOT idempotent — on a session whose bridge is already live it
    // opens a blocking management menu (Disconnect / Show QR / Continue) that swallows every
    // subsequent input into the TUI's own queue. Two guards, deliberately independent: on a
    // resume-mode relaunch the bridge probe skips the send entirely when Claude's own state file
    // already records an armed bridge (S1), and if the menu appears anyway it is recognized on the
    // rendered screen and dismissed with one Esc — the key the menu itself documents as "continue"
    // and a measured no-op on an idle empty composer (S2, ProviderContractCatalog).
    private async Task SendRemoteControlCommandsAsync(
        IAgentProtocolAdapter adapter,
        string? remoteControlName,
        AgentSession session,
        Guid? agentId,
        AgentSessionResumeMode? resumeMode,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(remoteControlName))
            return;

        var sessionId = session.Id;
        if (!RemoteControlPolicy.Permits(session.AgentKind))
        {
            _logger.LogWarning(
                "{Message}",
                RemoteControlPolicy.IgnoredMessage(session.AgentKind, $"session {sessionId}"));
            return;
        }

        var setupTimeoutMs = Math.Max(1, _settings.RemoteControlSetupTimeoutMs);
        using var setupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        setupCts.CancelAfter(setupTimeoutMs);
        var rcCt = setupCts.Token;
        var stage = "start";

        _logger.LogInformation(
            "Remote-control setup starting for session {SessionId} (budget {TimeoutMs}ms)",
            sessionId, setupTimeoutMs);

        try
        {
            await using var recoveryScope = _scopeFactory.CreateAsyncScope();
            var recovery = recoveryScope.ServiceProvider.GetService<RemoteControlRecoveryService>();
            var generation = SessionGeneration.Normalize(session.StartedAt);

            stage = "bridge-preflight";
            var pid = adapter.Pid;
            RemoteControlBridgeState bridge;
            if (recovery is not null)
            {
                bridge = recovery.ProbeBridge(pid);
            }
            else if (_rcProbe is null || pid is null)
            {
                bridge = RemoteControlBridgeState.Unknown;
            }
            else
            {
                try
                {
                    bridge = RemoteControlBridgeClassifier.Classify(
                        _rcProbe.Probe(pid.Value), pid, probeFailed: false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "RC bridge probe failed for session {SessionId}", sessionId);
                    bridge = RemoteControlBridgeState.Unknown;
                }
            }

            if (bridge == RemoteControlBridgeState.Unknown && recovery is not null)
            {
                await RaiseRemoteControlDegradedAsync(
                    sessionId, agentId,
                    "Remote-control preflight was Unknown (missing pid, state file, or probe). "
                    + "Automatic /remote-control was withheld. The session is running.",
                    "RemoteControlUnknown",
                    ct);
                return;
            }

            var observation = recovery is not null
                ? await recovery.ObserveAsync(sessionId, generation, rcCt)
                : new RemoteControlScreenObservation(
                    RemoteControlMenuScreen.Classify(adapter.SnapshotRenderedScreen()),
                    generation, true, 0, null);

            if (observation.Menu.IsPresent)
            {
                if (recovery is not null)
                    await recovery.DetectAsync(sessionId, generation, observation, null, ct);
                await RaiseRemoteControlDegradedAsync(
                    sessionId, agentId,
                    "Remote-control management menu is on screen; automatic arm was withheld.",
                    "RemoteControlMenuPresent",
                    ct);
                return;
            }

            if (bridge == RemoteControlBridgeState.Unarmed && recovery is not null)
            {
                stage = "remote-control-submit";
                var sem = _messageQueue.GetLock(sessionId);
                await sem.WaitAsync(rcCt);
                try
                {
                    var requestId = await recovery.ReserveAutomaticArmUnderLockAsync(
                        sessionId, generation, QueuedMessageOrigin.System, rcCt);
                    if (requestId is Guid q)
                        await recovery.ExecuteAutomaticArmUnderLockAsync(sessionId, q, rcCt);
                }
                finally
                {
                    sem.Release();
                }

                bridge = recovery.ProbeBridge(adapter.Pid);
                observation = await recovery.ObserveAsync(sessionId, generation, rcCt);
                if (observation.Menu.IsPresent)
                    await recovery.DetectAsync(sessionId, generation, observation, null, ct);
            }
            else if (bridge != RemoteControlBridgeState.Armed)
            {
                stage = "remote-control-submit";
                var baseline = (await adapter.SnapshotRawOutputAsync(rcCt)).Length;
                await SendBootPromptWithRetryAsync(adapter, "/remote-control", sessionId, rcCt);
                await adapter.WaitForFirstPromptOutputAsync(RemoteControlCommandTimeout, rcCt);
                if (await WaitForRemoteControlArmedAsync(adapter, baseline, rcCt, ct))
                    bridge = RemoteControlBridgeState.Armed;
            }

            if (bridge != RemoteControlBridgeState.Armed
                || observation.Menu.IsPresent
                || observation.Menu.HasRemnant)
            {
                _logger.LogWarning(
                    "Remote-control rename skipped for session {SessionId}: armed={Armed} menu={Menu} remnant={Remnant}",
                    sessionId, bridge, observation.Menu.IsPresent, observation.Menu.HasRemnant);
                if (bridge != RemoteControlBridgeState.Armed)
                {
                    await RaiseRemoteControlDegradedAsync(
                        sessionId, agentId,
                        "Remote control did not observe an armed bridge; /rename was skipped.",
                        "RemoteControlNotArmed",
                        ct);
                }

                return;
            }

            stage = "rename-submit";
            await SendBootPromptWithRetryAsync(adapter, $"/rename {remoteControlName.Trim()}", sessionId, rcCt);

            stage = "rename-first-output";
            await adapter.WaitForFirstPromptOutputAsync(RemoteControlCommandTimeout, rcCt);

            _logger.LogInformation("Remote-control setup completed for session {SessionId}", sessionId);

            try
            {
                await _messageQueue.CancelPendingRemoteControlAsync(sessionId, ct);
            }
            catch (Exception cancelEx) when (cancelEx is not OperationCanceledException)
            {
                _logger.LogDebug(cancelEx,
                    "Canceling leftover queued /remote-control for session {SessionId} failed", sessionId);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var timedOut = rcCt.IsCancellationRequested && !ct.IsCancellationRequested;
            var reason = timedOut ? "RemoteControlSetupTimeout" : "RemoteControlNotDelivered";
            var outcome = timedOut ? "timed out" : "degraded";
            _logger.LogWarning(ex,
                "Remote-control setup {Outcome} for session {SessionId} at stage {Stage}",
                outcome, sessionId, stage);

            // CARD-0292 S2: the retry-exhausted shape can be an attempt typed into an open
            // management menu — a modal produces exactly the "no composer evidence" this catch
            // sees. Clear the wedge before returning: still degrade (the composer state after
            // failed retries is unknown, so /rename stays skipped), but never leave the menu
            // standing. Own small budget because rcCt may already be spent; best-effort in every
            // direction — nothing here may fail the launch.
            var menuDismissed = false;
            try
            {
                using var dismissCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                dismissCts.CancelAfter(RemoteControlMenuDismissBudget);
                menuDismissed = await TryDismissRemoteControlMenuAsync(adapter, dismissCts.Token);
            }
            catch (Exception dismissEx)
            {
                _logger.LogDebug(dismissEx,
                    "Remote-control menu dismiss attempt failed for session {SessionId}", sessionId);
            }

            var menuNote = menuDismissed
                ? " The remote-control management menu was standing on screen (the bridge is already "
                  + "live); it was dismissed with Esc so the session is not wedged."
                : "";
            await RaiseRemoteControlDegradedAsync(
                sessionId,
                agentId,
                timedOut
                    ? $"Remote control setup timed out after {setupTimeoutMs}ms at stage {stage}: {ex.Message}{menuNote} "
                      + "The session is running and usable, but it is not reachable from claude.ai. "
                      + "A monitoring command's delivery must never fail a healthy session (CARD-0056), so the launch continued."
                    : $"Remote control could not be set up at stage {stage}: {ex.Message}{menuNote} The session is running and usable, but it "
                      + "is not reachable from claude.ai. A monitoring command's delivery must never fail a healthy session "
                      + "(CARD-0056), so the launch continued.",
                reason,
                ct);
        }
    }

    private async Task PersistDeferredOriginalWorkAsync(
        AgentSession session, RunAttempt attempt, string prompt, CancellationToken ct)
    {
        var generation = SessionGeneration.Normalize(session.StartedAt);
        var sem = _messageQueue.GetLock(session.Id);
        await sem.WaitAsync(ct);
        try
        {
            var existing = await _db.SessionQueuedMessages.AnyAsync(
                m => m.DeferredFromRunAttemptId == attempt.Id, ct);
            if (existing)
                return;

            var nextSequence = await _db.SessionQueuedMessages
                .Where(m => m.AgentSessionId == session.Id)
                .Select(m => (long?)m.Sequence)
                .MaxAsync(ct) ?? 0;
            _db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(),
                AgentSessionId = session.Id,
                Body = prompt,
                Status = QueuedMessageStatus.Pending,
                Sequence = nextSequence + 1,
                Origin = QueuedMessageOrigin.System,
                CreatedAt = UtcNow(),
                DeferredFromRunAttemptId = attempt.Id,
                MaintenanceAcceptedStartedAt = generation,
            });
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Unique deferred-work constraint: a competing worker already reserved W.
        }
        finally
        {
            sem.Release();
        }
    }

    // Polls the raw output (append-only — the rendered screen can scroll the line away) for the
    // armed marker appearing AFTER the baseline. Returns whether it arrived. A local RC-budget
    // expiry is an expected unarmed result, not an error; external cancellation still propagates.
    // On unarmed the caller degrades and returns — it does not send /rename (CARD-0240).
    private async Task<bool> WaitForRemoteControlArmedAsync(
        IAgentProtocolAdapter adapter,
        int baseline,
        CancellationToken rcCt,
        CancellationToken callerCt)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(_settings.RemoteControlArmTimeoutMs);
        var searchFrom = Math.Max(0, baseline - RemoteControlArmedMarker.Length);
        while (true)
        {
            if (callerCt.IsCancellationRequested)
                callerCt.ThrowIfCancellationRequested();

            var remainingArm = deadline - DateTime.UtcNow;
            if (remainingArm <= TimeSpan.Zero || rcCt.IsCancellationRequested)
            {
                _logger.LogWarning(
                    "Remote-control armed marker did not appear within {TimeoutMs}ms; skipping /rename",
                    _settings.RemoteControlArmTimeoutMs);
                return false;
            }

            string raw;
            try
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(rcCt);
                readCts.CancelAfter(remainingArm);
                raw = await adapter.SnapshotRawOutputAsync(readCts.Token);
            }
            catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning(
                    "Remote-control armed marker wait canceled after {TimeoutMs}ms; skipping /rename",
                    _settings.RemoteControlArmTimeoutMs);
                return false;
            }

            if (raw.IndexOf(RemoteControlArmedMarker, Math.Min(searchFrom, raw.Length), StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            remainingArm = deadline - DateTime.UtcNow;
            if (remainingArm <= TimeSpan.Zero)
            {
                _logger.LogWarning(
                    "Remote-control armed marker did not appear within {TimeoutMs}ms; skipping /rename",
                    _settings.RemoteControlArmTimeoutMs);
                return false;
            }

            var delay = remainingArm < RemoteControlArmedPollInterval
                ? remainingArm
                : RemoteControlArmedPollInterval;
            try
            {
                await Task.Delay(delay, rcCt);
            }
            catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning(
                    "Remote-control armed marker wait canceled after {TimeoutMs}ms; skipping /rename",
                    _settings.RemoteControlArmTimeoutMs);
                return false;
            }
        }
    }

    // CARD-0292 S2: settle after an Esc before re-snapshotting (same order as the queue's overlay
    // dismiss), and the whole in-catch dismiss attempt gets its own small budget because the RC
    // setup budget may already be spent when the catch runs.
    private static readonly TimeSpan RemoteControlMenuSettleDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan RemoteControlMenuDismissBudget = TimeSpan.FromSeconds(3);

    /// <summary>
    /// CARD-0292 S1: polls <see cref="IRcBridgeProbe"/> for the claude child's own armed flag
    /// after ready on a resume-mode relaunch. True = the bridge is live and /remote-control must
    /// NOT be typed (it would open the management menu). False covers every other outcome — no
    /// probe registered, no pid, window expired unarmed, or a probe failure — and degrades to the
    /// ordinary send path; nothing here may fail the launch (CARD-0056 posture). The pid is the
    /// claude.exe child (<c>adapter.Pid</c> carries the runner's child pid, not HostPid), the
    /// process that writes <c>~/.claude/sessions/&lt;pid&gt;.json</c>.
    /// </summary>
    private async Task<bool> WaitForResumeBridgeArmedAsync(
        IAgentProtocolAdapter adapter, Guid sessionId, CancellationToken rcCt)
    {
        if (_rcProbe is null)
            return false;
        if (adapter.Pid is not int childPid)
        {
            _logger.LogDebug(
                "Resume bridge probe skipped for session {SessionId}: adapter reports no pid", sessionId);
            return false;
        }

        var deadline = DateTime.UtcNow
            + TimeSpan.FromMilliseconds(Math.Max(1, _settings.RemoteControlResumeProbeTimeoutMs));
        while (true)
        {
            try
            {
                if (_rcProbe.Probe(childPid).Armed)
                {
                    _logger.LogInformation(
                        "Resume bridge already armed for session {SessionId} (pid {Pid}); skipping "
                        + "/remote-control and proceeding to the rename",
                        sessionId, childPid);
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex,
                    "Resume bridge probe failed for session {SessionId}; falling through to the "
                    + "/remote-control send", sessionId);
                return false;
            }

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero || rcCt.IsCancellationRequested)
                return false;

            try
            {
                var delay = remaining < RemoteControlArmedPollInterval
                    ? remaining
                    : RemoteControlArmedPollInterval;
                await Task.Delay(delay, rcCt);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// CARD-0292 S2: if the rendered screen shows the /remote-control management menu, send one
    /// Esc (retrying once), and report whether the menu is verifiably gone. Never Enter — Enter
    /// selects the highlighted row and Esc can never select "Disconnect". Snapshot failures read
    /// as "not dismissed": claiming a dismissal without seeing the menu gone would type /rename
    /// into an unknown screen.
    /// </summary>
    private async Task<bool> TryDismissRemoteControlMenuAsync(
        IAgentProtocolAdapter adapter, CancellationToken ct)
    {
        string screen;
        try
        {
            screen = adapter.SnapshotRenderedScreen();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Rendered-screen snapshot unavailable during remote-control menu check");
            return false;
        }

        if (!RemoteControlMenuScreen.IsPresent(screen))
            return false;

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            await adapter.DismissRemoteControlAsync(ct);
            await Task.Delay(RemoteControlMenuSettleDelay, ct);
            try
            {
                screen = adapter.SnapshotRenderedScreen();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Rendered-screen snapshot unavailable after remote-control menu Esc");
                return false;
            }

            if (!RemoteControlMenuScreen.IsPresent(screen))
                return true;
        }

        return false;
    }

    /// <summary>
    /// CARD-0186 S2: KillAsync refused pane.close because a foreign process was in the pane; our
    /// child is gone and the pane needs tidying. Warning, never Critical.
    /// </summary>
    private async Task RaiseHerdrPaneLeftOpenAsync(Guid sessionId, CancellationToken ct)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (await db.AgentIncidents.AnyAsync(
                    i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.HerdrPaneLeftOpen, ct))
                return;

            var owner = await db.Agents
                .Where(a => a.PersistentSessionId == sessionId.ToString("D"))
                .Select(a => (Guid?)a.Id)
                .FirstOrDefaultAsync(ct);
            if (owner is not Guid ownerId)
            {
                _logger.LogWarning(
                    "Herdr pane left open after kill for session {SessionId} but no agent claims it",
                    sessionId);
                return;
            }

            var supervisor = scope.ServiceProvider.GetRequiredService<AgentSupervisorService>();
            await supervisor.RecordIncidentAsync(
                ownerId,
                sessionId,
                AgentIncidentKind.HerdrPaneLeftOpen,
                AlertSeverity.Warning,
                "Herdr kill left the pane open: a foreign process was in the foreground. Our child was killed by pid; tidy the pane by hand.",
                failureReason: AgentExitReason.HerdrPaneLeftOpen.ToString(),
                ct: ct);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Recording HerdrPaneLeftOpen for session {SessionId} failed", sessionId);
        }
    }

    /// <summary>
    /// Records the degraded remote control as an <see cref="AgentIncidentKind.RcDegraded"/> incident
    /// (Warning, alert included — incidents are the supervisor's alerts 1:1). Best-effort in every
    /// direction: it runs in a scope of its own because <see cref="AgentSupervisorService"/> reaches
    /// back into this service through <see cref="AgentControlService"/>, and a failure to RECORD a
    /// degradation must never do what the degradation itself is no longer allowed to do — fail the
    /// launch. An incident needs an owning agent; a session nothing claims gets the log line only.
    /// </summary>
    private async Task RaiseRemoteControlDegradedAsync(
        Guid sessionId, Guid? agentId, string message, string failureReason, CancellationToken ct)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (await db.AgentIncidents.AnyAsync(
                    i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.RcDegraded, ct))
                return;

            var owner = agentId
                ?? await db.Agents
                    .Where(a => a.PersistentSessionId == sessionId.ToString("D"))
                    .Select(a => (Guid?)a.Id)
                    .FirstOrDefaultAsync(ct)
                ?? await db.AgentSessions
                    .AsNoTracking()
                    .Where(s => s.Id == sessionId && s.CardId != null)
                    .Join(db.Cards, s => s.CardId, c => c.Id, (_, c) => c.AssignedAgentId)
                    .FirstOrDefaultAsync(ct);
            if (owner is not Guid ownerId)
            {
                _logger.LogWarning(
                    "Remote control is degraded for session {SessionId} ({FailureReason}) but no agent claims "
                    + "it, so there is nothing to hang an incident on: {Message}",
                    sessionId, failureReason, message);
                return;
            }

            // RecordIncidentAsync adds the row without saving; this scope's SaveChanges commits it.
            var supervisor = scope.ServiceProvider.GetRequiredService<AgentSupervisorService>();
            await supervisor.RecordIncidentAsync(
                ownerId,
                sessionId,
                AgentIncidentKind.RcDegraded,
                AlertSeverity.Warning,
                message,
                failureReason: failureReason,
                ct: ct);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Recording the degraded remote control for session {SessionId} failed", sessionId);
        }
    }

    // Delivers the launch note (bootstrap on fresh/effective-fresh, restart note on resume) through
    // the queue's verified path. Now-mode, NOT WhenIdle: the session just reached Running and is
    // idle by construction, but on the resume paths the reused session row can carry a
    // stale mid-turn transcript that makes IsWorkingAsync read true — a WhenIdle enqueue would skip
    // the idle fast-path, no turn-end is coming, and the stranded watchdog only covers always-on
    // agents. CARD-0233: if a Channel-origin row is still owed a reply (Pending, or Sent with
    // ChannelReplySettledAt null), yield to it — WhenIdle / Origin=System — instead of typing
    // Mode.Now into a composer that is already answering a chat. Failure falls back to a WhenIdle
    // enqueue (watchdog / next turn-end recovery) and must never fail the launch. No reply
    // correlation is tracked — notes never route to a chat.
    /// <summary>
    /// CARD-0312 S2: the synthetic boot probe, for exactly one launch shape — an UNATTENDED launch
    /// that typed nothing at all.
    ///
    /// <para><b>Wherever a launch already types a real prompt, that prompt IS the probe.</b> The
    /// brief, the launch note, the resume-continue and a cardless initial prompt all exercise
    /// composer, submit, transcript and reply through the identical path, so a synthetic "reply
    /// OK" typed after one would be a second turn buying no evidence the first already carries.
    /// <b>Each of those four paths reports whether it typed</b>, and the queue is consulted only
    /// for a body enqueued BEFORE the launch (the delegate brief, queued at dispatch) — which is
    /// why POOL DELEGATES ARE STRUCTURALLY EXCLUDED and pay nothing, the direct answer to the
    /// card's cost worry. Inferring "typed nothing" from the queue ALONE would be wrong and was:
    /// a launch note goes out at <see cref="MessageSendMode.Now"/>, which leaves no queue row at
    /// all, so a channel-bound agent that received its whole bootstrap read as silent
    /// (<c>AgentSystemPromptLaunchTests</c> caught it).</para>
    ///
    /// <para><b>Unattended</b> is <c>AlwaysOn</c>, channel-bound, or the standing check
    /// interpreter — the same three the launch-note gate already knows about. An interactive
    /// session a human started and is watching gets nothing.</para>
    ///
    /// <para><b>This is not the periodic probe.</b> It fires at most once, inside a launch, never
    /// on a schedule and never against a session that is already up. <c>WhenIdle</c>, never
    /// <c>Now</c>, so it cannot race a channel bootstrap into one composer (the CARD-0233 trap).
    /// Failure to enqueue is logged and never fatal to the launch — the
    /// <see cref="DeliverLaunchNoteAsync"/> posture.</para>
    /// </summary>
    private async Task TryEnqueueBootProbeAsync(
        AgentSession session, Guid agentId, bool typedSomething, CancellationToken ct)
    {
        try
        {
            if (!_settings.BootProbeEnabled || string.IsNullOrWhiteSpace(_settings.BootProbeBody))
                return;
            if (typedSomething)
                return;

            // No transcript, no verdict. An OpenCode/Raw session has no ground truth to judge
            // silence against, and a screen-only verdict is what CARD-0055/CARD-0264 forbid —
            // better a session with no probe than a probe nobody can answer for.
            if (ProviderContractCatalog.For(session.AgentKind).DeliveryVerification.State
                != AgentTuiCapabilityState.Supported)
            {
                return;
            }

            if (await _db.SessionQueuedMessages.AsNoTracking()
                    .AnyAsync(m => m.AgentSessionId == session.Id, ct))
            {
                return;
            }

            var agent = await _db.Agents.AsNoTracking()
                .Where(a => a.Id == agentId)
                .FirstOrDefaultAsync(ct);
            if (agent is null)
                return;

            // Check has a no-tool standing contract; a generic liveness probe is neither
            // behavioral qualification nor authorized specialist work. Typed relation only:
            // an ordinary agent that merely carries the configured slug is a lookalike and
            // keeps CARD-0312 S2 rung 5, which is the only evidence anyone has for it.
            if (StandingSpecialistSeatPolicy.IsCheck(agent))
                return;

            var unattended = agent.AlwaysOn
                || string.Equals(
                    agent.Slug,
                    CheckInterpreterProvisioner.Slug(_delegationSettings),
                    StringComparison.OrdinalIgnoreCase)
                || await _db.ChatChannels.AsNoTracking().AnyAsync(c => c.AgentId == agent.Id, ct);
            if (!unattended)
                return;

            // deliverIfIdle: false — the LAUNCH must not be held by this. CARD-0312 rejects
            // blocking a launch on rung 5 for exactly this reason, and an inline delivery here
            // would run the whole verification budget on the launch's thread (measured: it timed
            // out the Herdr launch-parity suite). The row is durable; the turn-end flush or
            // FlushStrandedQueuesAsync types it within StrandedAgeSeconds. Every agent in this
            // population is always-on in practice — a channel-bound or standing agent that is not
            // would have typed a note and never reached here — which is exactly the population
            // that sweep covers.
            await _messageQueue.EnqueueAsync(
                session.Id, _settings.BootProbeBody.Trim(), MessageSendMode.WhenIdle, ct,
                origin: QueuedMessageOrigin.System, deliverIfIdle: false);
            _logger.LogInformation(
                "Session {SessionId} launched without typing anything on an unattended agent; "
                + "queued the one-line boot probe so rung 5 has something to watch",
                session.Id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex, "Boot probe enqueue failed for session {SessionId}; the launch stands",
                session.Id);
        }
    }

    /// <summary>
    /// Returns whether this launch actually put a body into the session — CARD-0312 S2's
    /// "did this launch type anything" signal. It cannot be inferred from the queue: a
    /// <see cref="MessageSendMode.Now"/> delivery leaves NO <c>SessionQueuedMessages</c> row, so a
    /// channel-bound agent that received its whole bootstrap would have looked silent.
    /// </summary>
    private async Task<bool> DeliverLaunchNoteAsync(
        Guid sessionId, AgentSessionResumeMode? resumeMode, LaunchNotes? notes, CancellationToken ct)
    {
        if (notes is null)
            return false;
        var body = resumeMode is null ? notes.FreshBody : notes.ResumeBody;
        if (string.IsNullOrWhiteSpace(body))
            return false;

        var launch = await _db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId, ct);
        if (resumeMode is not null && launch.AgentKind == AgentKind.ClaudeCode
            && launch.CardId is null && launch.WorktreeId is null && launch.StandingAgentId is { } standingOwner
            && await _db.Agents.AnyAsync(a => a.Id == standingOwner
                && a.PersistentSessionId == sessionId.ToString("D") && !a.IsPoolDelegate, ct))
        {
            var key = StandingResumeNote.Key(launch.StartedAt);
            // The full UserPrompt must contain this obligation's nonce as well as the
            // restart instructions. The persisted body is immutable across enqueue
            // acknowledgement loss and recovery, including rows written by older servers.
            var receiptBody = ChannelPreamble.WithSessionTag($"[resume-receipt:{Guid.NewGuid():N}] {body}", sessionId);
            // Both attempts address the SAME durable obligation, including a failed acknowledgement
            // after insert. No immediate send, unkeyed fallback, or inline verification on boot.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    await _messageQueue.EnqueueAsync(sessionId, receiptBody, MessageSendMode.WhenIdle, ct,
                        origin: QueuedMessageOrigin.System, deliverIfIdle: false, runtimeActionKey: key);
                    return true;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Durable resume note enqueue attempt {Attempt} failed for session {SessionId}",
                        attempt + 1, sessionId);
                }
            }
            return true; // A real input obligation; never add an unrelated boot probe.
        }

        body = ChannelPreamble.WithSessionTag(body, sessionId);
        var yieldToChannel = await _db.SessionQueuedMessages.AnyAsync(
            m => m.AgentSessionId == sessionId
                && m.Origin == QueuedMessageOrigin.Channel
                && m.ChannelReplySettledAt == null
                && (m.Status == QueuedMessageStatus.Pending
                    || m.Status == QueuedMessageStatus.Sent),
            ct);
        var mode = yieldToChannel ? MessageSendMode.WhenIdle : MessageSendMode.Now;

        try
        {
            await _messageQueue.EnqueueAsync(
                sessionId, body, mode, ct,
                origin: yieldToChannel ? QueuedMessageOrigin.System : QueuedMessageOrigin.Ui);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Launch note delivery failed for session {SessionId}; queueing for idle instead", sessionId);
            try
            {
                await _messageQueue.EnqueueAsync(
                    sessionId, body, MessageSendMode.WhenIdle, ct, origin: QueuedMessageOrigin.System);
                return true;
            }
            catch (Exception fallbackEx) when (fallbackEx is not OperationCanceledException)
            {
                _logger.LogWarning(fallbackEx,
                    "Launch note fallback enqueue failed for session {SessionId}; giving up (note lost)", sessionId);
            }
        }

        // The note was composed for this launch and could not be put anywhere. The launch is not
        // silent by design, so it is not the probe's population either.
        return true;
    }

    /// <summary>
    /// A relaunched session row can carry a transcript whose last turn never ended — the previous
    /// process died mid-turn (reboot, crash, kill) and no TurnEnd (nor interrupt marker) was ever
    /// written. Without intervention IsWorkingAsync reads true forever: the agent card badges
    /// "Working", WhenIdle deliveries strand, and the interrupted work silently never resumes
    /// (live miss 2026-08-08). The relaunch itself is proof nothing is running, so persist a
    /// SessionRestartBoundary — a turn END for the working rule — stating exactly that.
    /// Returns whether a boundary was written. Failures are logged, never fatal to the launch.
    /// </summary>
    private async Task<bool> WriteRestartBoundaryIfInterruptedAsync(Guid sessionId, CancellationToken ct)
    {
        try
        {
            if (!await _runtime.WriteRestartBoundaryIfInterruptedAsync(sessionId, ct))
                return false;

            _logger.LogInformation(
                "Session {SessionId} relaunched with a mid-turn transcript; wrote a restart boundary so it reads idle",
                sessionId);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Restart-boundary check failed for session {SessionId}", sessionId);
            return false;
        }
    }

    // Queues the interrupted-turn continue prompt (see AgentSessionSettings.ResumeAutoContinue).
    // WhenIdle: the restart boundary already makes the session read idle, so this flushes
    // immediately when nothing else is talking — and waits its turn when a launch note is.
    private async Task<bool> EnqueueResumeContinueAsync(Guid sessionId, CancellationToken ct)
    {
        if (!_settings.ResumeAutoContinue || string.IsNullOrWhiteSpace(_settings.ResumeContinuePrompt))
            return false;

        try
        {
            await _messageQueue.EnqueueAsync(
                sessionId, _settings.ResumeContinuePrompt, MessageSendMode.WhenIdle, ct,
                origin: QueuedMessageOrigin.System);
            _logger.LogInformation(
                "Session {SessionId} resumed an interrupted turn; queued the auto-continue prompt", sessionId);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Auto-continue enqueue failed for session {SessionId}", sessionId);
        }

        // The continue was composed for this launch and could not be put anywhere. Same reading as
        // the launch note's: a launch that MEANT to type is not the boot probe's population.
        return true;
    }

    /// <summary>A Claude session in a Herdr pane (GitHub #74): its resume and input-custody rules differ from pty-host.</summary>
    internal static bool IsHerdrClaude(AgentSession session) =>
        session.SessionBackend == SessionBackend.Herdr && session.AgentKind == AgentKind.ClaudeCode;

    private static bool IsClaudeSessionNotFound(IAgentProtocolAdapter? adapter, Exception ex)
    {
        if (ex.Message.Contains(ClaudeSessionNotFoundNeedle, StringComparison.OrdinalIgnoreCase))
            return true;

        if (adapter is null)
            return false;

        try
        {
            return adapter.SnapshotRawOutput().Contains(ClaudeSessionNotFoundNeedle, StringComparison.OrdinalIgnoreCase);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private async Task<(Worktree Worktree, bool Created)> ResolveOrCreateWorktreeAsync(
        Card card,
        RunAttempt attempt,
        CancellationToken ct)
    {
        var now = UtcNow();
        if (card.CurrentWorktree is { Status: WorktreeStatus.Active } existing
            && Directory.Exists(existing.Path))
        {
            existing.LastTouchedAt = now;
            attempt.WorktreeId = existing.Id;
            attempt.Worktree = existing;
            await _db.SaveChangesAsync(ct);
            try
            {
                await _worktreeManager.TouchAsync(existing.Path, ct);
            }
            catch (Exception ex) when (ex is NotFoundException or ValidationException)
            {
                // Older rows may predate sidecar metadata or the current worktree root. DB timestamp is still updated.
                _logger.LogDebug(ex, "Skipping optional touch for existing worktree {WorktreePath}", existing.Path);
            }
            return (existing, Created: false);
        }

        var repoPath = await ResolveRepoPathAsync(card.Board.Project, ct);
        WorktreeInfo worktreeInfo;
        try
        {
            worktreeInfo = await _worktreeManager.CreateAsync(
                repoPath,
                card.Identifier,
                card.Board.Project.BaseBranch,
                ct);
        }
        catch (ConflictException)
        {
            var orphanedWorktree = (await _worktreeManager.ListAsync(repoPath, ct))
                .FirstOrDefault(w => w.CardId == card.Identifier && !w.CreationIncomplete && Directory.Exists(w.Path));
            if (orphanedWorktree is null)
                throw;

            worktreeInfo = orphanedWorktree;
        }

        var worktree = new Worktree
        {
            Id = Guid.NewGuid(),
            CardId = card.Id,
            RepoPath = worktreeInfo.RepoPath,
            Path = worktreeInfo.Path,
            Branch = worktreeInfo.Branch,
            BaseRef = worktreeInfo.BaseRef,
            Status = WorktreeStatus.Active,
            CreatedAt = worktreeInfo.CreatedAt.UtcDateTime,
            LastTouchedAt = worktreeInfo.LastTouchedAt.UtcDateTime,
            Card = card
        };
        _db.Worktrees.Add(worktree);
        card.CurrentWorktreeId = worktree.Id;
        card.ConcurrencyToken = Guid.NewGuid();
        card.UpdatedAt = now;
        attempt.WorktreeId = worktree.Id;
        attempt.Worktree = worktree;
        await _db.SaveChangesAsync(ct);
        return (worktree, Created: true);
    }

    private async Task<int> NextAttemptNumberAsync(Guid cardId, CancellationToken ct)
    {
        var last = await _db.RunAttempts
            .Where(a => a.CardId == cardId)
            .MaxAsync(a => (int?)a.AttemptNumber, ct);
        return (last ?? 0) + 1;
    }

    private static Task<string> ResolveRepoPathAsync(Project project, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(project.LocalRepositoryPath))
            throw new ValidationException(nameof(Project.LocalRepositoryPath), "Project local repository path is required to start an agent session.");

        return Task.FromResult(project.LocalRepositoryPath);
    }

    /// <summary>
    /// The stored sequence of the cancelled TurnEnd that ended the launch turn. A follow-up
    /// stored after that row, even before this query ran, is above the ceiling and still
    /// re-arms (CARD-1402). When that row is not stored yet nothing after it is either, so
    /// the highest stored sequence is at or before it and stays the ceiling.
    /// </summary>
    private async Task<long> ReadLaunchPromptCeilingAsync(Guid sessionId, CancellationToken ct)
    {
        var rows = _db.TranscriptEntries.AsNoTracking().Where(t => t.AgentSessionId == sessionId);
        var cancelledEnd = await rows
            .Where(t => t.Kind == TranscriptKinds.TurnEnd && t.StopReason == TranscriptKinds.StopReasons.Cancelled)
            .MaxAsync(t => (long?)t.Sequence, ct);
        return cancelledEnd ?? await rows.MaxAsync(t => (long?)t.Sequence, ct) ?? 0L;
    }

    private static string BuildLaunchPrompt(
        StartAgentSessionRequest request,
        Card card,
        Worktree worktree,
        BoardWorkflowDefinition? activeDefinition)
    {
        if (!request.UseWorkflowPrompt
            || activeDefinition is null
            || !WorkflowDefinitionLoader.TryParseContent(activeDefinition.Content, out var definition, out _)
            || definition is null)
        {
            return request.Prompt;
        }

        return WorkflowDefinitionLoader.RenderPrompt(
            definition.PromptMarkdown,
            WorkflowDefinitionLoader.BuildPromptVariables(card, worktree));
    }

    private static WorkflowHooks ParseHooks(BoardWorkflowDefinition? activeDefinition)
    {
        if (activeDefinition is null
            || string.IsNullOrWhiteSpace(activeDefinition.Content)
            || !activeDefinition.Content.Contains("hooks:", StringComparison.Ordinal))
        {
            return WorkflowHooks.Empty;
        }

        if (WorkflowDefinitionLoader.TryParseContent(activeDefinition.Content, out var definition, out _) && definition is not null)
            return definition.Hooks;

        if (activeDefinition.Content.Contains("stages:", StringComparison.Ordinal))
            return WorkflowDefinitionParser.ParseYamlDefinition(activeDefinition.Content).Hooks;

        return WorkflowDefinitionParser.ParseYamlHooks(activeDefinition.Content);
    }

    /// <summary>CARD-0664 D-2/D-3: best-effort release of an ended session's Launch rows after its commit.</summary>
    private async Task ReleaseSessionConsumersAsync(Guid sessionId)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<WorkspaceUseAdmission>() is { } admission)
            await admission.ReleaseSessionConsumersAsync(sessionId, CancellationToken.None);
    }

    private async Task<WorkspaceReservationSnapshot?> AdmitWorkspaceAsync(AgentSession session, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var admission = scope.ServiceProvider.GetService<WorkspaceUseAdmission>();
        if (admission is null || string.IsNullOrWhiteSpace(session.Cwd)) return null;
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var path = session.Cwd;
        var branch = "";
        var repo = session.Cwd;
        if (session.WorktreeId is Guid worktreeId)
        {
            var worktree = await db.Worktrees.AsNoTracking().FirstOrDefaultAsync(w => w.Id == worktreeId, ct);
            if (worktree is not null)
            {
                if (!string.IsNullOrWhiteSpace(worktree.Path)) path = worktree.Path;
                branch = worktree.Branch ?? "";
                if (!string.IsNullOrWhiteSpace(worktree.RepoPath)) repo = worktree.RepoPath;
            }
        }

        if (string.IsNullOrWhiteSpace(branch) || WorkspaceReservationKey.PathsEqual(repo, path))
        {
            var task = await db.AgentTasks.AsNoTracking()
                .Where(t => t.AgentSessionId == session.Id
                    || (session.CardId != null && t.CardId == session.CardId)
                    || t.WorktreePath == path
                    || t.WorkingDirectory == path)
                .OrderByDescending(t => t.CreatedAt)
                .FirstOrDefaultAsync(ct);
            if (task is not null)
            {
                if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
                {
                    var context = await new TaskWorkspaceContextResolver(new TaskWorkspaceContextStore(db), new EfUnitOfWork(db), new EfRowLocks(db)).RequireRemoteExecutionAsync(task, ct);
                    if (task.AgentSessionId != session.Id || session.RunnerId != task.RunnerId
                        || session.RunnerCwd != context.ExecutionDirectory || session.RunnerStoreId is null)
                        throw new ConflictException("The session has no bound remote execution custody.",
                            "ref_only_execution_binding_required");
                }
                if (!string.IsNullOrWhiteSpace(task.WorktreePath ?? task.WorkingDirectory))
                    path = task.WorktreePath ?? task.WorkingDirectory!;
                if (!string.IsNullOrWhiteSpace(task.WorktreeBranch))
                    branch = task.WorktreeBranch;
                if (!string.IsNullOrWhiteSpace(task.RepoPath))
                    repo = task.RepoPath;
            }
        }

        return await admission.RequireConsumerAsync(new WorkspaceReservationCommand(
            WorkspaceReservationKey.For(path, branch, repo),
            WorkspaceReservationKind.Launch, null, session.Id), ct);
    }

    private DateTime UtcNow() => _timeProvider.GetUtcNow().UtcDateTime;

    private async Task<bool> TryMarkMemoryKilledAsync(
        AgentSession session,
        RunAttempt attempt,
        IAgentProtocolAdapter adapter)
    {
        if (adapter.ExitReason != AgentExitReason.MemoryKilled)
            return false;

        if (!RunAttemptStateMachine.IsTerminal(attempt.Phase))
            RunAttemptStateMachine.Transition(attempt, RunPhase.Failed, UtcNow());

        session.Status = SessionStatus.Failed;
        session.EndedAt = UtcNow();
        session.LastSeenAt = session.EndedAt.Value;
        session.FailureReason = MemoryKilledFailureReason;
        SessionTermination.Record(session, SessionTermination.FromExitReason(adapter.ExitReason));
        var completion = adapter.Completion;
        if (completion.IsCompletedSuccessfully)
            SessionExitEvidence.Apply(session, completion.Result.ExitCode, completion.Result.ExitSignal,
                completion.Result.ExitStopIntent);
        attempt.ExitCode = session.ExitCode;
        attempt.ExitSignal = session.ExitSignal;
        attempt.ErrorDetails = MemoryKilledFailureReason;
        await adapter.DisposeAsync();
        return true;
    }

    private async Task ResizeAndPersistAsync(Guid sessionId, int cols, int rows, CancellationToken ct)
    {
        await _runtime.ResizeAsync(sessionId, cols, rows, ct);

        var session = await _db.AgentSessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct)
            ?? throw new NotFoundException(nameof(AgentSession), sessionId);
        session.Cols = cols;
        session.Rows = rows;
        session.LastSeenAt = UtcNow();
        await _db.SaveChangesAsync(ct);
    }
}
