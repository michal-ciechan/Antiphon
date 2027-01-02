using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Domain.StateMachine;
using Antiphon.Server.Domain.ValueObjects;
using Antiphon.SessionRunner.Contracts;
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

    private readonly IAgentSessionStore _store;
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

    // Per invocation so concurrent launches cannot exchange cleanup obligations.
    private sealed class LaunchFailure : IAsyncDisposable
    {
        public bool DesktopPool { get; set; }
        public WorkspaceReservationSnapshot? Reservation { get; set; }
        public LaunchCleanupKill? Cleanup { get; set; }
        public string? StartupOutcome { get; set; }
        public IAgentProtocolAdapter? ExitWatcher { get; set; }
        public ValueTask DisposeAsync() => ExitWatcher?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    private readonly record struct LaunchCleanupKill(
        bool KilledThisGeneration,
        DateTime Generation,
        DateTime IssuedAt,
        AgentExitReason? ObservedReason,
        int? ObservedExitCode,
        int? ObservedExitSignal)
    {
        public static LaunchCleanupKill Unconfirmed(DateTime generation) =>
            new(false, generation, default, null, null, null);
    }

    public AgentSessionService(
        IAgentSessionStore store,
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
        _store = store;
        _kindIntegrations = kindIntegrations ?? AgentKindIntegrations.Default;
        _briefRecovery = briefRecovery;
        _worktreeManager = worktreeManager;
        _hookService = hookService;
        _adapterFactory = adapterFactory;
        _runtime = runtime;
        _eventBus = eventBus;
        _messageQueue = messageQueue;
        _channelInboundWake = channelInboundWake;
        _herdr = herdrLane ?? HerdrLane.ForContext(store.Herdr);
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
        var hasActiveSession = await _store.HasOtherActiveCardSessionAsync(card.Id, request.PreclaimedSessionId, ct);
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
        _store.AddRunAttempt(attempt);
        await _store.SaveAsync(ct);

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
            await _store.SaveAsync(ct);

            await _hookService.RunBeforeRunAsync(hookContext, hooks, ct);

            RunAttemptStateMachine.Transition(attempt, RunPhase.LaunchingAgent, UtcNow());
            await _store.SaveAsync(ct);

            session = await ResolveSessionAsync(request, card, worktree, ct);
            card.OwnerSessionId = session.Id;
            attempt.AgentSessionId = session.Id;
            attempt.AgentSession = session;
            await _store.SaveAsync(ct);

            adapter = _adapterFactory.Create(request.AgentKind, session.RunnerId);
            var spec = await BuildRuntimeLaunchSpecAsync(launchSpec, session, worktree.Path, resumeMode: null, ct);
            EnsureHerdrLaunchAllowed(session, spec);
            claimedLaunch = _launchOwnership?.TryRegister(session.Id, session.StartedAt) ?? false;
            await AdmitWorkspaceAsync(session, ct);
            await adapter.StartAsync(spec, ct);

            RunAttemptStateMachine.Transition(attempt, RunPhase.InitializingSession, UtcNow());
            await _store.SaveAsync(ct);

            await CaptureGrokRulesReceiptAsync(session, ct);
            await WaitForReadyOrThrowAsync(adapter, ct);
            session.Status = SessionStatus.Running;
            session.LastSeenAt = UtcNow();
            await _store.SaveAsync(ct);

            RunAttemptStateMachine.Transition(attempt, RunPhase.StreamingTurn, UtcNow());
            await InitializeGrokRulesAsync(session, ct);
            await _store.SaveAsync(ct);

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
                await _store.SaveAsync(ct);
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
                    await StopTimedOutLaunchAsync(session, adapter);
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
                    await _store.SaveAsync(ct);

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
                    await StopTimedOutLaunchAsync(session, adapter);
                }
            }

            await _store.SaveAsync(ct);

            return new AgentSessionStartResult(session.Id, attempt.Id, worktree.Id, firstDeltaReceived);
        }
        catch (Exception ex) when (session?.Status == SessionStatus.Running
            && (ex is InputDeliveryUncertainException || bootWriteInFlight && InputDeliveryUncertainException.Is(ex)))
        {
            _logger.LogWarning("Input delivery unknown during card launch for session {SessionId}; retaining the process", session.Id);
            await PersistDeferredOriginalWorkAsync(session, attempt, prompt, CancellationToken.None);
            if (bootWriteStartedAt is { } writtenAt)
            {
                var row = await _store.RequireDeferredMessageAsync(attempt.Id, CancellationToken.None);
                row.Status = QueuedMessageStatus.Sent;
                row.SentAt = writtenAt;
                row.DeliveryAttempts = 1;
                row.LastDeliveryStartedAt = writtenAt;
                row.LastDeliveryGeneration = SessionGeneration.Normalize(session.StartedAt);
                row.LastDeliveryBaselineSequence = bootWriteBaseline;
            }
            RunAttemptStateMachine.Transition(attempt, RunPhase.AwaitingInput, UtcNow());
            await _store.SaveAsync(CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            return new AgentSessionStartResult(session.Id, attempt.Id, attempt.WorktreeId!.Value, false);
        }
        catch (Exception ex) when (session?.Status == SessionStatus.Running && bootWriteInFlight && IsRefusedUnwritten(ex)
            && (session.SessionBackend == SessionBackend.PtyHost || !_herdr.IsUnreachable(ex)))
        {
            // CARD-2785: most likely the runner lost its pipe to the terminal host and connects again. The agent
            // lives and has no work. RunAttemptStallDetector types the saved prompt, or ends the launch.
            _logger.LogWarning("Boot prompt of session {SessionId} was refused unwritten ({Reason}); it is saved and the process kept",
                session.Id, ex.Message);
            await PersistDeferredOriginalWorkAsync(session, attempt, prompt, CancellationToken.None);
            RunAttemptStateMachine.Transition(attempt, RunPhase.AwaitingInput, UtcNow());
            await _store.SaveAsync(CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            return new AgentSessionStartResult(session.Id, attempt.Id, attempt.WorktreeId!.Value, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to start agent session for card {CardId}", card.Id);

            if (ex is RunnerCapabilityMismatchException && session is not null)
                await RecordRunnerBuildStaleAsync(session.Id, ex.Message, CancellationToken.None);

            LaunchCleanupKill? cleanup = null;
            if (adapter is not null && session is not null)
                cleanup = await PrepareLaunchCleanupAsync(session, adapter, SessionGeneration.Normalize(session.StartedAt));

            attempt.ErrorDetails = ColumnText.Clip(ex.Message, 4000);
            if (!RunAttemptStateMachine.IsTerminal(attempt.Phase))
                RunAttemptStateMachine.Transition(attempt, RunPhase.Failed, UtcNow());

            if (session is not null)
            {
                session.Status = SessionStatus.Failed;
                session.FailureReason = ColumnText.Clip(ex.Message, 2000);
                session.EndedAt = UtcNow();
                SessionTermination.Record(session, SessionTerminationSource.SystemRequest);
                if (ex is AgentLaunchBlockedException blocked)
                {
                    session.LaunchBlock = GrokSignInIncident.ToSessionBlock(blocked.Block.Kind);
                    if (blocked.Block.Kind == AgentLaunchBlockKind.ProviderSignInRequired)
                        await RecordProviderSignInRequiredAsync(session.Id, blocked, CancellationToken.None);
                }
            }

            if (session is not null && cleanup is not null)
                await CommitLaunchFailureAsync(session, cleanup, null, CancellationToken.None);
            else
                await _store.SaveAsync(CancellationToken.None);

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
        var session = await _store.FindSessionAsync(sessionId, ct)
            ?? throw new NotFoundException(nameof(AgentSession), sessionId);

        // Queued work carries the generation accepted by its caller. Direct launches capture
        // it here. PostgreSQL timestamps persist microseconds, rather than .NET's 100ns ticks.
        var generation = acceptedGeneration ?? session.StartedAt;
        generation = new DateTime(generation.Ticks - generation.Ticks % 10, generation.Kind);
        if (session.StartedAt.Ticks / 10 != generation.Ticks / 10) return;

        await using var failure = new LaunchFailure();
        try
        {
            await LaunchInteractiveProcessAsync(
                session, agentId, launchSpec, remoteControlName,
                resume ? AgentSessionResumeMode.Resume : null, notes, initialPrompt, generation, failure, ct);
        }
        catch (Exception ex) when (ex is not (WorkspaceAdmissionBusyException or RunnerLaunchDeferredException)
            && (!ct.IsCancellationRequested || ex is AgentNotReadyException
                || failure.Cleanup is not null && !string.IsNullOrWhiteSpace(session.RunnerId)))
        {
            _logger.LogWarning(ex, "Failed to start interactive agent session {SessionId}", sessionId);
            await using var evidenceTransaction = await _store.BeginIfNoneAsync(CancellationToken.None);
            // Session before agent, matching CloseSessionOnExitAsync. The opposite order
            // deadlocks that observer (40P01) and drops this not-ready error (CARD-1190).
            await _store.LockSessionForUpdateAsync(sessionId, CancellationToken.None);
            // Serialize status/pointer writers and deletion, while allowing the independent
            // incident writer's FK KEY SHARE lock. FOR UPDATE makes that awaited insert wait
            // for this transaction, which cannot commit until the incident writer returns.
            await _store.LockAgentForNoKeyUpdateAsync(agentId, CancellationToken.None);
            // Cleanup's exit observer has its own context. Re-read before merging typed
            // evidence so an unrelated catch cannot overwrite its proven timeout.
            await _store.ReloadAsync(session, CancellationToken.None);
            // Superseded work has settled. Never attach launch evidence to its replacement.
            if (session.StartedAt != generation)
            {
                if (failure.DesktopPool && failure.Cleanup is { KilledThisGeneration: true })
                    await ReleaseLaunchReservationAsync(failure.Reservation);
                return;
            }
            // A confirmed generation kill completes the outstanding stop. Leave an
            // unconfirmed exit in Stopping with its workspace for reconciliation.
            if (failure.DesktopPool && session.Status is SessionStatus.Stopping or SessionStatus.Stopped)
            {
                if (session.Status == SessionStatus.Stopped || failure.Cleanup is not { KilledThisGeneration: true } killed)
                    return;
                var exit = new SessionRunnerSessionDto(sessionId, null, generation, "Exited", killed.ObservedExitCode,
                    killed.ObservedReason ?? AgentExitReason.Unknown, 0, ExitSignal: killed.ObservedExitSignal);
                await RecordKillCompletionAsync(_store, session, true, exit, CancellationToken.None);
                if (evidenceTransaction is not null) await evidenceTransaction.CommitAsync(CancellationToken.None);
                if (!_store.InTransaction) await PublishKillCompletionAsync(_store, session, exit, CancellationToken.None);
                return;
            }
            var stoppedCheck = session.TerminationSource == SessionTerminationSource.OperatorRequest;
            // The Start API already flipped the agent to Running before this background launch ran.
            // Roll that back even when the stop owns the session's terminal write.
            var agent = await _store.FindAgentTrackedAsync(agentId, CancellationToken.None);
            if (agent is not null
                && agent.Status == AgentStatus.Running
                && string.Equals(agent.PersistentSessionId, sessionId.ToString("D"), StringComparison.OrdinalIgnoreCase))
            {
                agent.Status = stoppedCheck ? AgentStatus.Stopped : AgentStatus.Failed;
                agent.UpdatedAt = UtcNow();
            }

            // The runner can reject the launch after the stop. Leave the fence (or its
            // acknowledged completion) intact and never replace it with an ordinary kill.
            if (DirectResumeCancellation.IsPending(session)
                || (stoppedCheck && session.RunnerStoreId.HasValue && session.Status == SessionStatus.Stopped))
            {
                await CommitLaunchFailureAsync(session, null, evidenceTransaction, CancellationToken.None);
                await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agentId), CancellationToken.None);
                throw;
            }
            var cleanupKill = failure.Cleanup;
            var startupFailure = failure.StartupOutcome;
            session.RestartFailureKind = new RestartFailurePolicy().Classify(ex);
            _herdr.RecordLaunchFailureEvidence(session, ex);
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

            if (!stoppedCheck && session.RestartFailureKind == RestartFailureKind.ContinuityUnavailable
                && agent?.PersistentSessionId == sessionId.ToString("D"))
                await new StandingContinuityState(_store.StandingContinuity, _store.UnitOfWork, _timeProvider).HoldAsync(agentId, sessionId,
                    StandingContinuityReason.NativeSessionMissing, CancellationToken.None);
            await CommitLaunchFailureAsync(session, cleanupKill, evidenceTransaction, CancellationToken.None);
            // CARD-0664 D-2: the ended status is committed unless a caller's transaction still holds it;
            // then the row is an orphan after grace and the reconcile releases it.
            if (!_store.InTransaction)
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
        LaunchFailure failure,
        CancellationToken ct)
    {
        IAgentProtocolAdapter? adapter = null;
        try
        {
            var owner = await RequireCurrentCheckLaunchAsync(session, agentId, acceptedGeneration, ct, queuedLaunch: true);
            if (owner is null) return;
            failure.DesktopPool = owner.IsPoolDelegate && string.IsNullOrWhiteSpace(session.RunnerId);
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
            if (!failure.DesktopPool)
                await RequireCurrentCheckLaunchAsync(session, agentId, acceptedGeneration, ct);
            failure.Reservation = await AdmitWorkspaceAsync(session, ct);
            if (failure.DesktopPool && !await _store.IsCurrentGenerationStatusAsync(
                session.Id, acceptedGeneration, SessionStatus.Starting, ct))
            {
                await ReleaseLaunchReservationAsync(failure.Reservation);
                return;
            }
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
            // CARD-2618: after the ack, an admission retry re-awaits readiness on the same adapter.
            var readyOnly = false;
            var admissionRetries = 0;
            for (var attempt = 1; ; )
            {
                var acked = reattach || readyOnly;
                try
                {
                    adapter ??= _adapterFactory.Create(session.AgentKind, session.RunnerId);
                    // readyOnly: started or attached already, so only readiness is awaited again.
                    if (reattach && !readyOnly)
                    {
                        await ((IAttachableProtocolAdapter)adapter).AttachAsync(session.Id, ct);
                    }
                    else if (!readyOnly)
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
                    failure.Cleanup = null;
                    _logger.LogWarning(
                        "Remote launch of session {SessionId} on runner {RunnerId} already ran and exited "
                        + "(exit code {ExitCode}, reason {ExitReason}) before its re-send on attempt {Attempt}",
                        session.Id, remoteRunnerId, exited.ExitCode, exited.ExitReason, attempt);
                    if (adapter is not null)
                        await adapter.DisposeAsync();
                    adapter = null;
                    throw;
                }
                // CARD-2618: the server's own admission gate refused a request before sending it, so
                // the runner saw nothing. Before the ack the same Launch (same generation fence) is
                // sent again on a fresh adapter; after it readiness is re-awaited on this one. A stop
                // or a revoked generation during the backoff wins. Exhaustion fails as before.
                catch (Exception ex) when (remoteRunnerId is not null
                    && !ct.IsCancellationRequested
                    && PhoneHomeTransportLoss.IsRequestRefusedBeforeSend(ex)
                    && admissionRetries < LaunchAdmissionBackoff.Length)
                {
                    var backoff = LaunchAdmissionBackoff[admissionRetries++];
                    await RecordLaunchAdmissionRetryAsync(session, remoteRunnerId, admissionRetries, backoff, ex, ct);
                    if (!acked && adapter is not null)
                    {
                        // Its Start threw before the runner held anything: no exit watch, nothing to kill.
                        await adapter.DisposeAsync();
                        adapter = null;
                    }

                    await Task.Delay(backoff, _timeProvider, ct);
                    await RequireCurrentCheckLaunchAsync(session, agentId, acceptedGeneration, ct);
                    readyOnly = acked;
                    continue;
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
                    if (acked || loss is PhoneHomeTransportException { Code: PhoneHomeProblemTypes.ConnectionClosedInFlight })
                        failure.Cleanup = LaunchCleanupKill.Unconfirmed(acceptedGeneration);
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
                            readyOnly = false;
                            attempt++;
                            continue;
                        }

                        timedOutAfter = Math.Max(1, _phoneHome.LaunchReattachWaitSeconds);
                    }

                    throw new RemoteLaunchTransportLostException(
                        remoteRunnerId, phase, attempt, retries, waited, timedOutAfter, loss);
                }
            }

            if (failure.DesktopPool)
            {
                // A stop can win during Start or readiness. The launch catch kills only
                // the adapter's accepted generation before disposing it.
                var runningAt = UtcNow();
                if (await _store.MarkStartingSessionRunningAsync(session.Id, acceptedGeneration, runningAt, ct) != 1)
                    throw new ConflictException("The pool session was stopped or replaced during launch.");
                _store.AdoptRunningStamp(session, runningAt);
            }
            else
            {
                await RequireCurrentCheckLaunchAsync(session, agentId, acceptedGeneration, ct);
                session.Status = SessionStatus.Running;
                session.LastSeenAt = UtcNow();
                await _store.SaveAsync(ct);
            }

            _channelInboundWake?.Signal(agentId);

            // Before anything types into the session: if the reused transcript still reads
            // mid-turn, the old process died before its TurnEnd — state the truth (boundary
            // record) so working/idle, the queue and the cards all read idle, not "Working"
            // forever (live miss 2026-08-08).
            await RequireCurrentCheckLaunchAsync(session, agentId, acceptedGeneration, ct);
            var interruptedTurn = await WriteRestartBoundaryIfInterruptedAsync(session.Id, ct);
            var checkSeat = await _store.IsCheckSeatAsync(agentId, CheckInterpreterProvisioner.Slug(_delegationSettings), ct);
            var continues = interruptedTurn && resumeMode == AgentSessionResumeMode.Resume && !checkSeat
                && _settings.ResumeAutoContinue && !string.IsNullOrWhiteSpace(_settings.ResumeContinuePrompt);
            // CARD-2694: before anything flushes the queue, an older continue that was never typed
            // hands its interrupted prompt to this launch's continue (one continue, the original link).
            long? takenOver = null;
            if (continues)
            {
                try
                {
                    takenOver = await _messageQueue.TakeOverPendingResumeContinuesAsync(session.Id, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Pending auto-continue take-over failed for session {SessionId}", session.Id);
                }
            }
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
            var typedSomething = await DeliverLaunchNoteAsync(session.Id, agentId, resumeMode, notes, ct);

            // LAST, and only on a genuine --resume (a fresh conversation has nothing to continue):
            // queue the auto-continue for the interrupted turn. WhenIdle deliberately serialises it
            // AFTER the launch note's turn — enqueued any earlier it would race the remote-control
            // commands and the note into one garbled composer.
            if (continues)
            {
                await RequireCurrentCheckLaunchAsync(session, agentId, acceptedGeneration, ct);
                typedSomething |= await EnqueueResumeContinueAsync(session.Id, takenOver, ct);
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
            await _store.SaveAsync(ct);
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
                await _store.SaveAsync(ct);
            }
            catch (Exception stamp) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(stamp, "Could not stamp the launch completion of kept Herdr Claude session {SessionId}", session.Id);
            }
        }
        catch (RunnerLaunchDeferredException) when (session.Status == SessionStatus.Starting)
        {
            // CARD-2445: a runner read that gates the launch stayed refused before anything was
            // POSTed, so no process exists and nothing is killed. Release the adapter only; the
            // launch queue retries under the same Starting generation.
            if (adapter is not null)
                await adapter.DisposeAsync();
            throw;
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
            failure.StartupOutcome = adapter?.StartupFailureOutcome;
            if (adapter is not null)
                failure.Cleanup = await PrepareLaunchCleanupAsync(session, adapter, acceptedGeneration, failure);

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
        var brief = await _store.LatestReviewerBriefAsync(session.Id, ct);
        if (brief is null)
            return false;
        var request = new DispatchBriefEnsureRequest(brief.TaskId, brief.Attempt, session.Id,
            brief.DispatchedAt, session.StartedAt, false);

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

    /// <summary>CARD-2618: the waits before each retry of a launch request the phone-home gate refused before send.</summary>
    private static readonly TimeSpan[] LaunchAdmissionBackoff =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)];

    /// <summary>
    /// CARD-2618: one launch request refused by the server's phone-home in-flight limit, as a Warning
    /// log line and, when the session serves a Dispatched task, a Warning event saved before the backoff.
    /// </summary>
    private async Task RecordLaunchAdmissionRetryAsync(
        AgentSession session, string runnerId, int attempt, TimeSpan backoff, Exception refusal, CancellationToken ct)
    {
        _logger.LogWarning(refusal,
            "Remote launch of session {SessionId} on runner {RunnerId} was refused by the phone-home in-flight limit "
            + "(attempt {Attempt}); retrying in {BackoffSeconds} s",
            session.Id, runnerId, attempt, backoff.TotalSeconds);
        var task = await _store.LatestDispatchedTaskAsync(session.Id, ct);
        if (task is null)
            return;
        _store.AddTaskEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = task.Id,
            Type = AgentTaskEventType.Warning,
            Detail = $"remote launch on runner '{runnerId}' refused by the phone-home in-flight limit (attempt {attempt}); "
                + $"retrying in {backoff.TotalSeconds:0} s",
            At = UtcNow(),
        });
        await _store.SaveAsync(ct);
    }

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
        var task = await _store.LatestDispatchedTaskAsync(session.Id, ct);
        if (task is null)
            return;
        _store.AddTaskEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = task.Id,
            Type = AgentTaskEventType.Warning,
            Detail = $"remote launch on runner '{runnerId}' lost its phone-home connection {phase} (attempt {attempt}); "
                + (phase == RemoteLaunchTransportLostException.PostAck ? "re-attach" : "re-launch")
                + " is bounded by the transport retries",
            At = UtcNow(),
        });
        await _store.SaveAsync(ct);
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

    private async Task StopTimedOutLaunchAsync(AgentSession session, IAgentProtocolAdapter adapter)
    {
        var cleanup = await PrepareLaunchCleanupAsync(session, adapter, SessionGeneration.Normalize(session.StartedAt));
        if (cleanup is { KilledThisGeneration: false })
            await CommitLaunchFailureAsync(session, cleanup, null, CancellationToken.None);
    }

    private async Task<LaunchCleanupKill?> PrepareLaunchCleanupAsync(
        AgentSession session, IAgentProtocolAdapter adapter, DateTime generation, LaunchFailure? failure = null)
    {
        if (string.IsNullOrWhiteSpace(session.RunnerId))
            return await KillAndDisposeAsync(adapter, generation);

        // Keep the interactive exit watch through the first stop attempt. Cancelling
        // its outstanding Get early drops exit evidence and changes RPC admission.
        // The launch scope releases it even if the failure transaction rolls back.
        if (failure is null) await adapter.DisposeAsync();
        else failure.ExitWatcher = adapter;
        return LaunchCleanupKill.Unconfirmed(generation);
    }

    private async Task CommitLaunchFailureAsync(AgentSession session, LaunchCleanupKill? cleanup,
        ITransactionScope? transaction, CancellationToken ct)
    {
        Guid? intent = null;
        if (cleanup is { KilledThisGeneration: false } pending)
            intent = await RunnerSlotService.RecordDeferredKillAsync(_store.RunnerSlots, _store.UnitOfWork,
                session.RunnerId ?? PhoneHomeProtocol.LocalRunnerId, session.Id, pending.Generation, "failed launch clean-up", ct);
        else
            await _store.SaveAsync(ct);

        // An outer transaction owns publication. Only the scheduled job may
        // attempt its kill, once the intent is visible outside that transaction.
        if (transaction is not null) await transaction.CommitAsync(ct);
        // The desktop adapter already attempted this generation. Leave its retry to the job.
        if (intent is not Guid id || session.RunnerId is null || _directory is null || _store.HasAmbientOrContextTransaction) return;
        try
        {
            await RunnerSlotService.KillGenerationAsync(_directory, _store.RunnerSlots, _store.UnitOfWork,
                id, session.RunnerId!, session.Id, cleanup!.Value.Generation, _timeProvider, ct);
            // A confirmed kill adds its proof to the reason, and the readiness detail replaces exactly the stored text.
            await _store.ReloadStillTrackedAsync(session, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Launch cleanup {IntentId} remains pending for reconciliation", id);
        }
    }

    private async Task<Agent?> RequireCurrentCheckLaunchAsync(AgentSession expected, Guid agentId,
        DateTime acceptedGeneration, CancellationToken ct, bool queuedLaunch = false)
    {
        var agent = await _store.FindAgentSingleUntrackedAsync(agentId, ct);
        var check = agent is not null && StandingSpecialistSeatPolicy.IsCheck(agent);
        if (agent is null || (agent.IsPoolDelegate && !check))
        {
            // Cancellation can retire the pool owner before its launch runs. A standing
            // owner still needs the refusal below to settle both session and agent.
            if (queuedLaunch && expected.Status is SessionStatus.Stopping or SessionStatus.Stopped or SessionStatus.Failed)
                return null;
            return agent ?? throw new NotFoundException(nameof(Agent), agentId);
        }
        var current = await _store.FindSessionSingleUntrackedAsync(expected.Id, ct);
        if (agent.PersistentSessionId != expected.Id.ToString("D") || current?.StartedAt != acceptedGeneration
            || current.Status is not (SessionStatus.Starting or SessionStatus.Running)
            || current.TerminationSource == SessionTerminationSource.OperatorRequest
            || (check && await StandingSpecialistSeatPolicy.StartRefusalAsync(_store.SpecialistSeatPolicy, agent, _delegationSettings, true, ct) is not null))
            throw new ConflictException("The standing launch is no longer authorized for this generation.", "specialist_start_intent_revoked");
        return agent;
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
    private async Task<LaunchCleanupKill> KillAndDisposeAsync(
        IAgentProtocolAdapter adapter, DateTime acceptedGeneration)
    {
        var issuedAt = UtcNow();
        bool? killedGeneration = null;
        AdapterGenerationKill? generationKill = null;
        try
        {
            var grace = TimeSpan.FromMilliseconds(Math.Max(100, _settings.KillGraceMs));
            generationKill = await adapter.KillGenerationAsync(acceptedGeneration, grace, CancellationToken.None);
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
        if (completion.IsCompletedSuccessfully)
        {
            observedExitCode = completion.Result.ExitCode;
            observedExitSignal = completion.Result.ExitSignal;
        }

        await adapter.DisposeAsync();
        return new LaunchCleanupKill(
            killedGeneration == true, acceptedGeneration, issuedAt, observedReason, observedExitCode, observedExitSignal);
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
        async Task<T> ReadAsync<T>(Task<T> read)
        {
            try { return await read; }
            catch (Exception ex)
            {
                _briefRecovery?.ReadFailed(sessionId, ex);
                throw;
            }
        }

        var session = await ReadAsync(_store.FindSessionAsync(sessionId, ct))
            ?? throw new NotFoundException(nameof(AgentSession), sessionId);

        // Both attach paths run provider readiness before the queue. Readiness
        // can itself write a trust answer or composer probe, and Starting can
        // be promoted, so a queue admission check cannot authorize this attach.
        if (session.Status is not (SessionStatus.Starting or SessionStatus.Running)
            || await ReadAsync(RunnerSlotService.HasDeferredKillAsync(_store.RunnerSlots, session, ct)))
            return;

        // CARD-1150: a Running delegate whose current brief is absent or never attempted is
        // recovered here. This branch never starts a process,
        // restamps the launch clocks, republishes SessionStarted, or replays rules bootstrap,
        // and a fault here does not enter the kill below.
        if (session.Status == SessionStatus.Running)
        {
            try
            {
                if (session.DefinitionName == GitHubReviewWorker.Definition)
                {
                    if (await _store.LatestDispatchedTaskAsync(sessionId, ct) is { DispatchedAt: { } dispatch } task
                        && task.AgentId == agentId)
                        await _messageQueue.EnsureDispatchBriefAsync(new DispatchBriefEnsureRequest(
                            task.Id, task.Attempt, sessionId, dispatch, session.StartedAt), ct);
                    await _messageQueue.FlushIfIdleAsync(sessionId, ct);
                    return;
                }
                await RecoverRunningDispatchBriefAsync(session, agentId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                if (session.DefinitionName != GitHubReviewWorker.Definition)
                    _briefRecovery?.ReadFailed(sessionId, ex);
                _logger.LogWarning(ex,
                    "Running brief recovery deferred for session {SessionId}; the process was not stopped",
                    sessionId);
            }

            return;
        }

        // CARD-0574 D-9: capture the attached generation before attach. A replacement that
        // restamps StartedAt must not be the kill target if this resume later fails.
        var resumedGeneration = SessionGeneration.Normalize(session.StartedAt);
        var now = UtcNow();
        var startingSeconds = Math.Max(0, (int)(now - session.StartedAt).TotalSeconds);
        // A later pass over the same Starting row must not move the delivery-watchdog clock.
        if (session.LaunchResumedAt is null)
        {
            session.LaunchResumedAt = now;
            await _store.SaveAsync(ct);
        }

        IAgentProtocolAdapter? adapter = null;
        var attached = false;
        try
        {
            adapter = _adapterFactory.Create(session.AgentKind, session.RunnerId);
            var hasDispatchedTask = await _store.HasDispatchedTaskAsync(session.Id, ct);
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

                var cleanup = await StopUnattachedLaunchAsync(session, resumedGeneration);
                await adapter.DisposeAsync();
                adapter = null;
                await FailInterruptedLaunchAsync(
                    session,
                    agentId,
                    "Launch was interrupted by a server restart before the session became ready. "
                    + "Its launch notes, remote-control name and initial prompt are not durable, "
                    + "so the process must stop before a clean relaunch.",
                    startingSeconds,
                    blocked: null,
                    ct, cleanup);
                return;
            }

            await AdmitWorkspaceAsync(session, ct);
            await ((IAttachableProtocolAdapter)adapter).AttachAsync(session.Id, ct);
            attached = true;
            await CaptureGrokRulesReceiptAsync(session, ct);
            await WaitForReadyOrThrowAsync(adapter, ct);

            var task = await _store.LatestDispatchedTaskAsync(session.Id, ct);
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
            await _store.SaveAsync(ct);

            _channelInboundWake?.Signal(agentId);

            // Reattaching to the same remote process does not end its active turn.
            // Keep a busy recipient busy until the runner reports the turn end.
            if (string.IsNullOrWhiteSpace(session.RunnerId))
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
            LaunchCleanupKill? cleanup = null;
            if (attached && adapter is not null)
                cleanup = await PrepareLaunchCleanupAsync(session, adapter, resumedGeneration);
            else
            {
                if (await NewerRunnerGenerationAsync(session, resumedGeneration, CancellationToken.None) is null)
                    cleanup = await StopUnattachedLaunchAsync(session, resumedGeneration);
                if (adapter is not null)
                    await adapter.DisposeAsync();
            }

            await FailInterruptedLaunchAsync(
                session,
                agentId,
                "Resumed launch after a server restart failed: " + ex.Message,
                startingSeconds,
                ex as AgentLaunchBlockedException,
                CancellationToken.None, cleanup);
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
        var related = await _store.RelatedDelegationMessagesAsync(session.Id, task.Id, marker, ct);
        var request = task.DispatchedAt is DateTime dispatch
            ? new DispatchBriefEnsureRequest(task.Id, task.Attempt, session.Id, dispatch, session.StartedAt)
            : null;
        var hasBrief = related.Any(m => request is null || !DispatchRefocusIdentity.Matches(
            SessionMessageQueueService.ToBriefEvidence(m), request, session.AgentKind, task.Goal));
        var receivedBrief = !hasBrief && await _store.TranscriptContainsUserPromptMarkerAsync(
            session.Id, marker, task.DispatchedAt, ct);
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
        var task = await _store.LatestDispatchedTaskAsync(session.Id, ct);
        if (task?.DispatchedAt is not DateTime dispatchedAt || task.AgentSessionId != session.Id)
            return;

        var resumedGeneration = SessionGeneration.Normalize(session.StartedAt);
        if (!await _runtime.CatchUpForCeilingAsync(session.Id, resumedGeneration, ct,
            allowUnbound: true, allowHistoryWithoutReadiness: true))
            return;

        if (await _store.IsWorkingAsync(session.Id, ct))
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
        if (await _store.BlocksGenericLaunchResumeAsync(session.Id, session.StartedAt, ct))
            return;

        await _store.ReloadAsync(session, ct);
        await _store.ReloadAsync(task, ct);
        if (session.Status != SessionStatus.Running
            || task.Status != AgentTaskStatus.Dispatched
            || task.AgentSessionId != session.Id
            || task.DispatchedAt != dispatchedAt
            || !SessionGeneration.Equal(SessionGeneration.Normalize(session.StartedAt), resumedGeneration))
            return;
        if (await _store.IsWorkingAsync(session.Id, ct))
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
                {
                    _briefRecovery?.SetTried(session.Id, task.Id, dispatchedAt, true, session.RunnerId);
                    LogReadinessFullnessSkipped(session.Id, resumedGeneration, "brief recovery leaves the session running");
                }
                return;
            }

            // Nothing registers this adapter. AgentSessionRuntime.Register is the test-adapter
            // path, and the queue flush types through the runtime, not this recovery instance.
            // Dispose stops the exit watcher and does not kill the process.

            await _store.ReloadAsync(session, ct);
            await _store.ReloadAsync(task, ct);
            if (session.Status != SessionStatus.Running
                || task.Status != AgentTaskStatus.Dispatched
                || task.AgentSessionId != session.Id
                || task.DispatchedAt != dispatchedAt)
                return;

            SessionMessageQueueService.DispatchBriefEnsureResult ensured;
            try
            {
                ensured = await _messageQueue.EnsureDispatchBriefAsync(new DispatchBriefEnsureRequest(
                    task.Id, task.Attempt, session.Id, dispatchedAt, resumedGeneration, Recovery: true), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex,
                    "Running brief ensure failed for session {SessionId}; the obligation stays", session.Id);
                return;
            }

            if (ensured.InputDelivered || ensured.Kind == DispatchBriefKind.Received)
                _briefRecovery?.RecordDelivered(session.Id, task.Id, dispatchedAt);
            else if (ensured.Kind is DispatchBriefKind.Absent or DispatchBriefKind.Reuse)
                _briefRecovery?.SetTried(session.Id, task.Id, dispatchedAt, true, session.RunnerId);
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
        try
        {
            DateTime? since = SessionGeneration.Equal(session.StartedAt, dispatchedAt) ? null : dispatchedAt;
            var hasPrompt = await _store.HasDispatchPromptAsync(session.Id, since, ct);
            if (hasPrompt && since is null)
                return RunningBriefObligation.NotThis;

            var rows = await _store.DelegationRowsSinceAsync(session.Id, task.Id, dispatchedAt, ct);
            var request = new DispatchBriefEnsureRequest(task.Id, task.Attempt, session.Id, dispatchedAt, session.StartedAt);
            bool IsRefocus(SessionQueuedMessage m) => DispatchRefocusIdentity.Matches(
                SessionMessageQueueService.ToBriefEvidence(m), request, session.AgentKind, task.Goal);
            if (hasPrompt)
            {
                // A completed manual /compact writes its own UserPrompts before the brief exists.
                if (rows is not [{ Status: QueuedMessageStatus.Sent } compact] || !IsRefocus(compact))
                    return RunningBriefObligation.NotThis;
                var span = await TranscriptPromptSpan.LoadAsync(
                    _store.PromptSpans, _store.UnitOfWork, session.Id, dispatchedAt, ct);
                return DispatchRefocusIdentity.HasOnlyRefocusPrompts(span, dispatchedAt, compact.Body, session.AgentKind)
                    && await _store.HasSingleManualBoundaryAsync(session.Id,
                        compact.LastDeliveryStartedAt ?? dispatchedAt, compact.LastDeliveryBaselineSequence ?? 0, ct)
                    ? RunningBriefObligation.Absent : RunningBriefObligation.NotThis;
            }
            rows.RemoveAll(IsRefocus);
            if (rows.Count == 0)
                return RunningBriefObligation.Absent;
            if (rows.Count == 1
                && rows[0].ExecutionTaskId == task.Id
                && DispatchBriefEvidence.Pristine(rows[0]))
                return RunningBriefObligation.Unattempted;
            return RunningBriefObligation.NotThis;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _briefRecovery?.ReadFailed(session.Id, ex);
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
        _store.AddTaskEvent(taskEvent);
        if (!afterDelivery)
        {
            await _store.SaveAsync(ct);
            return;
        }

        try
        {
            await _store.SaveAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _store.Detach(taskEvent);
            _logger.LogWarning(ex,
                "Recording '{Detail}' for task {TaskId} after its resumed launch delivered input failed; "
                + "the session is left running", taskEvent.Detail, taskEvent.AgentTaskId);
        }
    }

    internal async Task FailRecoveredRulesStartupAsync(Guid sessionId, CancellationToken ct)
    {
        if (_launchOwnership?.Owns(sessionId) == true) return;
        var session = await _store.RequireSessionAsync(sessionId, ct);
        await _store.ReloadAsync(session, ct);
        if (session.GrokRulesState != GrokRulesState.Failed || session.GrokRulesReadyAt is not null
            || session.Status is not (SessionStatus.Starting or SessionStatus.Running)) return;
        var sessionText = sessionId.ToString("D");
        var agentId = await _store.AgentIdByPersistentSessionAsync(sessionText, ct);
        LaunchCleanupKill? cleanup = null;
        if (!string.IsNullOrWhiteSpace(session.RunnerId))
            cleanup = LaunchCleanupKill.Unconfirmed(SessionGeneration.Normalize(session.StartedAt));
        else
        {
            SessionTermination.Record(session, SessionTerminationSource.SystemRequest);
            await _store.SaveAsync(ct);
            // Local recovery must keep seeing the row until the process is gone.
            if (!await _runtime.KillAsync(sessionId,
                    TimeSpan.FromMilliseconds(Math.Max(100, _settings.KillGraceMs)), ct)) return;
        }
        await FailInterruptedLaunchAsync(session, agentId,
            session.GrokRulesFailure ?? "grok_rules_initialization_failed", 0, null, ct, cleanup);
        foreach (var attempt in await _store.OpenAttemptsAsync(sessionId, ct))
            if (!RunAttemptStateMachine.IsTerminal(attempt.Phase))
            {
                RunAttemptStateMachine.Transition(attempt, RunPhase.Failed, UtcNow());
                attempt.ErrorDetails = session.FailureReason;
            }
        await _store.SaveAsync(ct);
        // The existing dead-session task reconciler releases task claims after observing the exit.
    }

    private async Task FailInterruptedLaunchAsync(
        AgentSession session,
        Guid agentId,
        string reason,
        int startingSeconds,
        AgentLaunchBlockedException? blocked,
        CancellationToken ct,
        LaunchCleanupKill? cleanup = null)
    {
        await using var transaction = await _store.BeginIfNoneAsync(ct);
        if (cleanup is { } attempted && !string.IsNullOrWhiteSpace(session.RunnerId))
        {
            await _store.LockSessionForUpdateAsync(session.Id, ct);
            await _store.ReloadAsync(session, ct);
            if (!SessionGeneration.Equal(session.StartedAt, attempted.Generation)) return;
        }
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

        var agent = await _store.FindAgentTrackedAsync(agentId, ct);
        if (agent is not null
            && agent.Status == AgentStatus.Running
            && string.Equals(agent.PersistentSessionId, session.Id.ToString("D"), StringComparison.OrdinalIgnoreCase))
        {
            agent.Status = AgentStatus.Failed;
            agent.UpdatedAt = UtcNow();
        }

        await CommitLaunchFailureAsync(session, cleanup, transaction, ct);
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

    private async Task<LaunchCleanupKill?> StopUnattachedLaunchAsync(AgentSession session, DateTime generation)
    {
        // A failed attach cannot establish the adapter's identity. Leave the remote
        // generation to the conditional reaper instead of stopping by session id.
        if (!string.IsNullOrWhiteSpace(session.RunnerId))
            return LaunchCleanupKill.Unconfirmed(generation);

        var sessionId = session.Id;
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
        return null;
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
            var store = scope.ServiceProvider.GetRequiredService<IAgentSessionStore>();
            var supervisor = scope.ServiceProvider.GetRequiredService<AgentSupervisorService>();
            await supervisor.RecordIncidentAsync(
                agentId,
                sessionId,
                AgentIncidentKind.LaunchInterruptedByRestart,
                severity,
                message,
                failureReason: message,
                ct: ct);
            await store.SaveAsync(ct);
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
            var agentId = await _store.LatestDispatchedAgentIdAsync(sessionId, ct);
            if (agentId is not Guid id)
            {
                // Cardless/interactive sessions may not have an Agent row to alert through. The
                // exception still preserves the actionable refusal for their caller.
                return;
            }

            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IAgentSessionStore>();
            if (await store.HasIncidentAsync(sessionId, AgentIncidentKind.RunnerBuildStale, ct))
                return;

            var supervisor = scope.ServiceProvider.GetRequiredService<AgentSupervisorService>();
            await supervisor.RecordIncidentAsync(
                id, sessionId, AgentIncidentKind.RunnerBuildStale, AlertSeverity.Critical,
                message, failureReason: message, ct: ct);
            await store.SaveAsync(ct);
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
                agentId = await _store.LatestDispatchedAgentIdAsync(sessionId, ct);

            var grokHome = blocked.Block.GrokHome
                ?? GrokCredentialStore.ResolveGrokHome();

            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IAgentSessionStore>();
            var supervisor = scope.ServiceProvider.GetService<AgentSupervisorService>();
            await GrokSignInIncident.RecordAsync(
                store.ProviderSignInIncidents, supervisor, agentId, sessionId, grokHome, blocked.Block.Reason, ct);
            await store.SaveAsync(ct);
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
            catch (Exception ex) when (attempt > 1 && IsRefusedUnwritten(ex))
            {
                throw new InputDeliveryUncertainException(sessionId); // An earlier attempt did type the prompt.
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

        var session = await _store.ReadSessionCwdKindAsync(sessionId, ct);

        var fileStem = $"spawn-{sessionId.ToString("N")[..8]}";
        string? absolute = null;
        if (!string.IsNullOrWhiteSpace(session?.Cwd))
            absolute = TypedBodySpill.InboxAbsolutePath(session.Cwd, fileStem);

        var fit = TypedBodySpill.Fit(new TypedBodySpill.Request(
            Body: body,
            CeilingBytes: ceilings.BriefInlineMaxBytes,
            AbsoluteSpillPath: absolute,
            RelativeSpillPath: TypedBodySpill.InboxRelativePath(fileStem),
            AgentKind: session?.Kind ?? AgentKind.ClaudeCode,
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
            var store = scope.ServiceProvider.GetRequiredService<IAgentSessionStore>();
            var agent = await store.FindAgentByPersistentSessionTrackedAsync(sessionId.ToString("D"), ct);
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
            await store.SaveAsync(ct);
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

        return await _store.MaxTranscriptSequenceAsync(sessionId, ct);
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

        var candidates = await _store.BootConfirmCandidatesAsync(sessionId, floor, confirmFrom, ct);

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
        await using var isolated = _store.CreateIsolated();
        var session = await isolated.FindSessionAsync(sessionId, ct);
        if (session is null || !SessionGeneration.Equal(session.StartedAt, expectedGeneration))
            return false;
        if (!string.IsNullOrWhiteSpace(session.RunnerId) || session.Status == SessionStatus.Failed && session.RunnerId is null)
        {
            var stopped = await StopWithIntentAsync(isolated, session, source, publish: false, ct);
            await SyncTrackedAfterIsolatedKillAsync(sessionId, ct);
            return stopped;
        }

        if (session.Status is SessionStatus.Created or SessionStatus.Starting
            or SessionStatus.Running or SessionStatus.Stopping)
        {
            SessionTermination.Record(session, source);
        }

        session.Status = SessionStatus.Stopping;
        session.LastSeenAt = UtcNow();
        await isolated.SaveAsync(ct);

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

        await isolated.ReloadAsync(session, ct);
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
        await isolated.SaveAsync(ct);
        await SyncTrackedAfterIsolatedKillAsync(sessionId, ct);
        return killed;
    }

    /// <summary>CARD-2787: whether a stop of this generation is still owed to its runner.</summary>
    internal Task<bool> OwesStopAsync(EarlierSession session, CancellationToken ct) =>
        RunnerSlotService.HasDeferredKillAsync(_store.RunnerSlots, session.RunnerId, session.Id, session.StartedAt, ct);

    /// <summary>
    /// CARD-2787: the caller started a replacement although the runner could not say whether this process lives.
    /// The ordinary deferred kill stops exactly this generation once the runner is back. Joins an open transaction.
    /// </summary>
    internal Task OweStopAsync(EarlierSession session, CancellationToken ct) =>
        RunnerSlotService.RecordDeferredKillAsync(_store.RunnerSlots, _store.UnitOfWork, session.RunnerId!, session.Id,
            SessionGeneration.Normalize(session.StartedAt),
            "replaced while its runner could not be asked; the caller accepted that both may work until then", ct);

    // Remote stops and explicit stops of a Failed desktop generation share the durable
    // intent and its retry. A terminal row keeps its original reason, source and end.
    private async Task<bool> StopWithIntentAsync(IAgentSessionStore store, AgentSession session,
        SessionTerminationSource source, bool publish, CancellationToken ct)
    {
        var id = session.Id;
        var generation = SessionGeneration.Normalize(session.StartedAt);
        var binding = session.RunnerId;
        var runner = binding ?? PhoneHomeProtocol.LocalRunnerId;
        Guid? intent = null;
        bool finished;
        await using (var transaction = await store.BeginAsync(ct))
        {
            if (!await LockStopGenerationAsync(store, session, generation, ct) || session.RunnerId != binding
                || binding is null && session.Status != SessionStatus.Failed
                || DirectResumeCancellation.IsPending(session)) return false;
            // A remote launch can still be in provider preflight. Missing cannot
            // discharge it. Transfer the launch to the same durable owner as caller cancellation.
            var fenceLaunch = session.Status == SessionStatus.Starting
                && session.RunnerStoreId.HasValue && runner != PhoneHomeProtocol.LocalRunnerId;
            finished = session.Status is SessionStatus.Stopped or SessionStatus.Failed;
            if (!finished)
            {
                SessionTermination.Record(session, source);
                session.Status = SessionStatus.Stopping;
                session.LastSeenAt = UtcNow();
            }
            if (fenceLaunch)
            {
                session.FailureReason = DirectResumeCancellation.PendingReason;
                await store.SaveAsync(ct);
            }
            else
                intent = await RunnerSlotService.RecordDeferredKillAsync(store.RunnerSlots, store.UnitOfWork,
                    runner, id, generation, binding is null ? "stop requested on a Failed session" : "remote session stop", ct);
            await transaction.CommitAsync(ct);
        }

        if (_directory is null || store.HasAmbientOrContextTransaction) return false;
        if (intent is not Guid killIntent)
        {
            try
            {
                if (!await _directory.Resolve(runner).CancelLaunchGenerationAsync(
                        id, generation, session.RunnerStoreId!.Value, ct))
                    return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Stop of remote resume for session {SessionId} remains pending", id);
                return false;
            }

            if (!await store.CompleteDirectResumeCancellationAsync(id, session.CardId, generation, UtcNow(), ct))
                return false;

            session.Status = SessionStatus.Stopped;
            if (publish)
                await PublishKillCompletionAsync(store, session, null, ct);
            else
                await ReleaseSessionConsumersAsync(id);
            // A fence acknowledges absence, not that a process was killed.
            return false;
        }
        string? refusal = null;
        var result = await RunnerSlotService.KillGenerationAsync(_directory, store.RunnerSlots, store.UnitOfWork,
            killIntent, runner, id, generation, _timeProvider, ct, desktopRefusal: detail => refusal = detail);
        var killed = result?.Killed == true;
        if (finished)
        {
            if (result is null)
                _logger.LogWarning("Stop of {Status} session {SessionId} generation {Generation} unconfirmed, see intent {IntentId}. {Guidance}",
                    session.Status, id, generation, killIntent, refusal);
            else if (binding is null)
            {
                await using var transaction = await store.BeginAsync(ct);
                if (await LockStopGenerationAsync(store, session, generation, ct))
                    await _runtime.DisposeSessionAsync(id);
                await transaction.CommitAsync(ct);
            }
            return killed;
        }

        var exited = result is null || result.Outcome == KillGenerationOutcomes.Missing
            ? null : await ReadAfterKillAsync(id, killed: true, ct);
        if (exited is { Status: not "Exited" }) return false;
        if (exited?.AcceptedStartedAt is { } accepted && !SessionGeneration.Equal(accepted, generation))
            return false;
        await using (var transaction = await store.BeginAsync(ct))
        {
            await store.LockSessionRowAsync(id, ct);
            if (!await store.ReloadStillTrackedAsync(session, ct) || session.RunnerId != runner
                || !SessionGeneration.Equal(session.StartedAt, generation) || session.Status != SessionStatus.Stopping)
                return killed;
            if (result is null)
            {
                session.FailureReason = ColumnText.Clip(
                    refusal ?? "kill not delivered: remote generation exit was not confirmed.", 2000);
                await store.SaveAsync(ct);
            }
            else
                await RecordKillCompletionAsync(store, session, killed: exited is not null, exited, ct);
            await transaction.CommitAsync(ct);
        }
        if (publish && result is not null)
            await PublishKillCompletionAsync(store, session, exited, ct);
        return killed;
    }

    // Diagnostic only. Remote retry authority is durable before any runner call.
    private async Task RecordUndeliveredKillAsync(IAgentSessionStore store, AgentSession session, Exception ex,
        Guid? intent)
    {
        await RecordStoppingReasonAsync(store, session, "kill not delivered: " + ex.Message, intent);
        _logger.LogWarning(ex,
            "Kill of session {SessionId} was not delivered; the row stays Stopping for the reconciler's retry", session.Id);
    }

    private async Task RecordStoppingReasonAsync(IAgentSessionStore store, AgentSession session, string reason,
        Guid? intent)
    {
        try
        {
            await using var transaction = await store.BeginAsync(CancellationToken.None);
            if (!await LockStopGenerationAsync(store, session, session.StartedAt, CancellationToken.None)
                || session.Status != SessionStatus.Stopping) return;
            session.FailureReason = ColumnText.Clip(reason, 2000);
            session.LastSeenAt = UtcNow();
            await store.SaveAsync(CancellationToken.None);
            if (intent is Guid id)
                await store.RunnerSlots.SetRetryMessageAsync(id,
                    RunnerSlotService.KillRetryMessage(UtcNow(), session.FailureReason), CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (Exception recordEx)
        {
            _logger.LogError(recordEx, "Recording the undelivered kill of session {SessionId} failed", session.Id);
        }
    }

    public async Task KillAsync(Guid sessionId, SessionTerminationSource source, CancellationToken ct)
    {
        // CARD-0319: never flush a caller's still-dirty change tracker. Settlement used to mark
        // the task Succeeded on the caller's scoped context and then call KillAsync on that same
        // context; the first save here committed the task, the pool sweeper deleted the
        // agent, and SettleAsync's later save threw — skipping DeliverToParentAsync.
        await using var isolated = _store.CreateIsolated();
        await KillOnAsync(isolated, sessionId, source, ct);
        await SyncTrackedAfterIsolatedKillAsync(sessionId, ct);
    }

    /// <summary>
    /// Isolated KillAsync leaves the caller's tracker holding a stale Running session and any
    /// still-StreamingTurn RunAttempt. Reload (or detach) so a later save on that context cannot
    /// write the old status / phase back (CARD-0319 leftover, CARD-0336).
    /// </summary>
    private Task SyncTrackedAfterIsolatedKillAsync(Guid sessionId, CancellationToken ct) =>
        _store.SyncTrackedAfterIsolatedKillAsync(sessionId, (what, ex) =>
            _logger.LogDebug(ex, "Detaching stale {What} for session {SessionId} after isolated kill", what, sessionId), ct);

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
        await using var store = _store.CreateIsolated();

        // Publish intent only while the card still names the same claim and the session is
        // the generation the sweep read. Its status can change independently of the card.
        Guid? intent = null;
        int changed;
        await using (var transaction = await store.BeginAsync(ct))
        {
            changed = await store.MarkTerminalGenerationStoppingAsync(
                card.Id, sessionId, claimToken, owner.Status, generation, observedAt, ct);
            if (changed != 1) return false;
            if (!string.IsNullOrWhiteSpace(owner.RunnerId))
                intent = await RunnerSlotService.RecordDeferredKillAsync(store.RunnerSlots, store.UnitOfWork,
                    owner.RunnerId, sessionId, generation, "terminal card stop", ct);
            await transaction.CommitAsync(ct);
        }

        SessionRunnerSessionDto? exited = null;
        try
        {
            if (intent is not null && (_directory is null || store.HasAmbientOrContextTransaction)) return false;
            var result = intent is Guid pending
                ? await RunnerSlotService.KillGenerationAsync(_directory!, store.RunnerSlots, store.UnitOfWork,
                    pending, owner.RunnerId!, sessionId, generation, _timeProvider, ct)
                : await _runtime.RequestGenerationKillAsync(sessionId, generation,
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
        await using (var transaction = await store.BeginAsync(ct))
        {
            current = await store.LockTerminalGenerationAsync(sessionId, card.Id, generation, ct);
            if (current is null)
                return false;

            changed = await store.ReleaseTerminalCardClaimAsync(card.Id, sessionId, claimToken, observedAt, ct);
            if (changed != 1)
                return false;

            await RecordKillCompletionAsync(store, current, killed: exited is not null, exited, ct);
            await transaction.CommitAsync(ct);
        }
        await PublishKillCompletionAsync(store, current, exited, ct);
        return true;
    }

    // A cancel can leave a launch Stopping until its worker lets go. A retry can
    // finish that stop before reconciliation without reopening a completed launch.
    private static bool IsPendingDesktopLaunch(AgentSession session) =>
        session is { RunnerId: null, CardId: null, StandingAgentId: null }
        && (session.Status == SessionStatus.Starting
            || session is { Status: SessionStatus.Stopping, TerminationSource: SessionTerminationSource.SystemRequest,
                InteractiveLaunchCompletedAt: null });

    // CARD-2847: a dispatch lost before launch has no runner record to GET. Only a
    // generation stop can distinguish Missing from an unconfirmed exit or a mismatch.
    private async Task StopDesktopLaunchAsync(
        IAgentSessionStore store, AgentSession session, CancellationToken ct)
    {
        var id = session.Id;
        var generation = session.StartedAt;

        await using (var transaction = await store.BeginAsync(ct))
        {
            // The worker may have published Running since KillOnAsync chose this path.
            if (!await LockStopGenerationAsync(store, session, generation, ct)
                || session.Status is SessionStatus.Stopped or SessionStatus.Failed) return;
            if (session.Status != SessionStatus.Stopping)
            {
                SessionTermination.Record(session, SessionTerminationSource.SystemRequest);
                session.Status = SessionStatus.Stopping;
                session.LastSeenAt = UtcNow();
                await store.SaveAsync(ct);
            }
            await transaction.CommitAsync(ct);
        }

        // A worker can start a process and release ownership while Missing is in flight.
        var launchOwned = _launchOwnership!.Owns(id);
        if ((await _directory!.Local.ReadLaunchCapabilitiesAsync(ct))?.Features?.Contains(
                RunnerCapabilityFeatures.SessionGenerationV1, StringComparer.OrdinalIgnoreCase) != true)
            return;
        var result = await _runtime.RequestGenerationKillAsync(id, generation,
            TimeSpan.FromMilliseconds(Math.Max(100, _settings.KillGraceMs)), ct);
        if (result?.SessionId != id) return;

        SessionRunnerSessionDto? exited = null;
        if (result is { Outcome: KillGenerationOutcomes.Missing, Killed: false, AcceptedStartedAt: null })
        {
            if (launchOwned) return;
        }
        else
        {
            if (!SessionGeneration.Equal(result.AcceptedStartedAt, generation)
                || result is not ({ Killed: true, Outcome: KillGenerationOutcomes.Killed }
                    or { Outcome: KillGenerationOutcomes.AlreadyExited })) return;
            exited = await ReadAfterKillAsync(id, killed: true, ct);
            if (exited.SessionId != id || EarlierSessionGuard.Lives(exited)
                || exited.AcceptedStartedAt is { } accepted && !SessionGeneration.Equal(accepted, generation))
                return;
        }

        await using (var transaction = await store.BeginAsync(ct))
        {
            if (!await LockStopGenerationAsync(store, session, generation, ct) || session.Status != SessionStatus.Stopping) return;
            await RecordKillCompletionAsync(store, session, killed: exited is not null, exited, ct);
            await transaction.CommitAsync(ct);
        }
        await PublishKillCompletionAsync(store, session, exited, ct);
    }

    private async Task KillOnAsync(
        IAgentSessionStore store, Guid sessionId, SessionTerminationSource source, CancellationToken ct)
    {
        var session = await store.FindSessionAsync(sessionId, ct)
            ?? throw new NotFoundException(nameof(AgentSession), sessionId);

        if (IsPendingDesktopLaunch(session)
            && source == SessionTerminationSource.SystemRequest && _directory is not null && _launchOwnership is not null)
        {
            await StopDesktopLaunchAsync(store, session, ct);
            return;
        }

        if (_directory is not null && !string.IsNullOrWhiteSpace(session.RunnerId)
            || session.Status == SessionStatus.Failed && session.RunnerId is null)
        {
            await StopWithIntentAsync(store, session, source, publish: true, ct);
            return;
        }

        var generation = SessionGeneration.Normalize(session.StartedAt);
        if (session.Status is SessionStatus.Stopped or SessionStatus.Failed)
        {
            // CARD-2438 also covers a retired remote runner without a directory. Keep its adapter cleanup.
            try
            {
                if (!await _runtime.RequestGenerationKillAsync(session, ct))
                {
                    _runtime.TakeStopRefusal(sessionId);
                    return;
                }
                await using var transaction = await store.BeginAsync(ct);
                if (await LockStopGenerationAsync(store, session, generation, ct))
                    await _runtime.DisposeSessionAsync(sessionId);
                await transaction.CommitAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _runtime.TakeStopRefusal(sessionId);
                _logger.LogWarning(ex, "Kill of finished session {SessionId} ({Status}) reached no process; the row stays terminal",
                    sessionId, session.Status);
            }
            return;
        }

        // Record intent before the RPC so an exit cannot erase it (CARD-0256).
        Guid? intent = null;
        await using (var transaction = await store.BeginAsync(ct))
        {
            if (!await LockStopGenerationAsync(store, session, generation, ct)
                || session.Status is SessionStatus.Stopped or SessionStatus.Failed) return;

            SessionTermination.Record(session, source);
            session.Status = SessionStatus.Stopping;
            session.LastSeenAt = UtcNow();
            if (string.IsNullOrWhiteSpace(session.RunnerId))
                await store.SaveAsync(ct);
            else
                intent = await RunnerSlotService.RecordDeferredKillAsync(store.RunnerSlots, store.UnitOfWork,
                    session.RunnerId, sessionId, generation, "session stop", ct);
            await transaction.CommitAsync(ct);
        }

        SessionRunnerSessionDto? exited = null;
        var refused = false;
        try
        {
            if (await _runtime.RequestGenerationKillAsync(session, source, ct))
                exited = await ReadAfterKillAsync(sessionId, killed: true, ct);
            else
                refused = true;
        }
        catch (Exception ex)
        {
            // Stopping is durable even if the caller canceled. The exception is the reason.
            _runtime.TakeStopRefusal(sessionId);
            await RecordUndeliveredKillAsync(store, session, ex, intent);
            throw;
        }

        if (refused || exited is null || exited.SessionId != sessionId
            || exited.AcceptedStartedAt is { } accepted && !SessionGeneration.Equal(accepted, generation)
            || exited.Status != "Exited" && exited.ExitCode is null && exited.ExitSignal is not > 0)
        {
            var guidance = _runtime.TakeStopRefusal(sessionId);
            if (guidance is not null)
                await RecordStoppingReasonAsync(store, session, guidance, intent);
            else
                await RecordUndeliveredKillAsync(store, session,
                    new InvalidOperationException("Agent process did not exit within the configured grace period."), intent);
            return;
        }

        _runtime.TakeStopRefusal(sessionId);

        await using (var transaction = await store.BeginAsync(ct))
        {
            if (!await LockStopGenerationAsync(store, session, generation, ct)) return;
            await RecordKillCompletionAsync(store, session, killed: true, exited, ct);
            if (intent is Guid confirmed)
                await store.RunnerSlots.MarkPendingAsync(confirmed, RunnerSlotIntentMarkers.Reconciled, ct);
            await transaction.CommitAsync(ct);
        }
        await PublishKillCompletionAsync(store, session, exited, ct);
    }

    // Resume publishes StartedAt before registering its adapter. Hold this lock through
    // the write and removal of runtime state, never across a runner request.
    private static async Task<bool> LockStopGenerationAsync(
        IAgentSessionStore store, AgentSession session, DateTime generation, CancellationToken ct)
    {
        await store.LockSessionRowAsync(session.Id, ct);
        return await store.ReloadStillTrackedAsync(session, ct) && SessionGeneration.Equal(session.StartedAt, generation);
    }

    internal const string MissingRuntimeReason = "Runtime session was not found during reconciliation.";

    private async Task RecordKillCompletionAsync(IAgentSessionStore store, AgentSession session, bool killed,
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
        // A released remote process has no code or signal left to record.
        if (runnerSession is not null)
            SessionExitEvidence.RecordEnd(session, exitReason);

        var attempt = await store.LatestOpenAttemptAsync(sessionId, ct);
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

        await store.SaveAsync(ct);
    }

    private async Task PublishKillCompletionAsync(IAgentSessionStore store, AgentSession session,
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
            var card = await store.FindCardBoardAsync(cardId, ct);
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

        var session = await _store.FindSessionWithCardAndWorktreeAsync(sessionId, ct)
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

        var activeOtherSession = await _store.HasOtherActiveCardSessionAsync(cardId, session.Id, ct);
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
        var releaseReservation = false;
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
            await _store.SaveAsync(ct);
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
            await using (var transaction = await _store.BeginIfNoneAsync(ct))
            {
                var changed = await _store.MarkStartingSessionRunningAsync(sessionId, generation, runningAt, ct);
                if (changed != 1)
                    throw DirectResumeSuperseded(sessionId);
                ct.ThrowIfCancellationRequested();
                if (transaction is not null)
                    await transaction.CommitAsync(CancellationToken.None);
                runningPublished = true;
            }

            // Reflect the bulk update in the tracked entity without staging a second write.
            _store.AdoptRunningStamp(session, runningAt);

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
                    try
                    {
                        var recorded = await _store.RecordDirectResumeCancellationAsync(sessionId, cardId, generation,
                            UtcNow(), CancellationToken.None);
                        if (recorded == 1 && !_store.HasAmbientOrContextTransaction && _directory is not null
                            && await _directory.Resolve(runnerId)
                            .CancelLaunchGenerationAsync(sessionId, generation, runnerStoreId, CancellationToken.None))
                        {
                            releaseReservation = await _store.CompleteDirectResumeCancellationAsync(sessionId, cardId,
                                generation, UtcNow(), CancellationToken.None)
                                || await EndDirectResumeClaimAsync(session, cardId, generation, SessionStatus.Stopping,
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
                    LaunchCleanupKill? cleanup = null;
                    try
                    {
                        if (adapter is not null)
                            cleanup = await PrepareLaunchCleanupAsync(session, adapter, generation);
                    }
                    finally
                    {
                        // Even a canceled initial save can have committed. Inspect the durable
                        // claim and release it only if it belongs to this generation.
                        releaseReservation = await EndDirectResumeClaimAsync(session, cardId, generation, SessionStatus.Starting,
                            failureReason: null, CancellationToken.None, cleanup);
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
            _logger.LogWarning(ex, "Failed to resume agent session {SessionId}", session.Id);
            // Same evidence-then-teardown order as the interactive launch: read the adapter's output
            // for the not-found needle, then kill what this resume started (KillAndDisposeAsync —
            // disposing alone leaks the process).
            var sessionNotFound = IsClaudeSessionNotFound(adapter, ex);
            var cleanupKill = adapter is null ? null : await PrepareLaunchCleanupAsync(session, adapter, generation);
            var notReady = ex is AgentNotReadyException && !sessionNotFound;

            var publishedStatus = runningPublished ? SessionStatus.Running : SessionStatus.Starting;
            releaseReservation = await EndDirectResumeClaimAsync(session, cardId, generation, publishedStatus,
                sessionNotFound ? ClaudeSessionNotFoundFailureReason : ex.Message, CancellationToken.None,
                notReady || cleanupKill is { KilledThisGeneration: false } ? cleanupKill : null);

            if (sessionNotFound)
                throw new ConflictException(ClaudeSessionNotFoundFailureReason);

            enrichReadinessFailure = notReady;
            throw;
        }
        finally
        {
            try
            {
                if (releaseReservation) await ReleaseLaunchReservationAsync(reservation);
            }
            finally
            {
                _launchOwnership?.Unregister(sessionId);
            }
            if (enrichReadinessFailure)
                await EnrichReadinessFailureAsync(sessionId, generation, session.FailureReason, ct);
        }
    }

    /// <returns>Whether this caller may release its own workspace reservation.</returns>
    private async Task<bool> EndDirectResumeClaimAsync(AgentSession session, Guid cardId, DateTime generation,
        SessionStatus expectedStatus, string? failureReason, CancellationToken ct, LaunchCleanupKill? cleanupKill = null)
    {
        await using var transaction = await _store.BeginIfNoneAsync(ct);
        await _store.LockSessionRowAsync(session.Id, ct);
        if (!await _store.ReloadStillTrackedAsync(session, ct) || !SessionGeneration.Equal(session.StartedAt, generation))
            return true;
        // An operator stop can own this generation even when the launch caller
        // received a rejection. Only fence completion may release its workspace.
        if (DirectResumeCancellation.IsPending(session))
            return false;
        if (session.CardId != cardId
            || (session.Status != expectedStatus && session.Status is not (SessionStatus.Stopped or SessionStatus.Failed)))
            return true;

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

        await _store.ReloadAsync(session.Card!, ct);
        if (session.Card!.OwnerSessionId == session.Id)
        {
            session.Card.OwnerSessionId = null;
            session.Card.ConcurrencyToken = Guid.NewGuid();
            session.Card.UpdatedAt = endedAt;
        }
        await CommitLaunchFailureAsync(session, cleanupKill, transaction, ct);
        return true;
    }

    private static ConflictException DirectResumeSuperseded(Guid sessionId) =>
        new($"Agent session '{sessionId}' changed before resume completed.", "session_resume_superseded");

    private Task<bool> IsCurrentDirectResumeAsync(Guid sessionId, DateTime generation, SessionStatus status, CancellationToken ct) =>
        _store.IsCurrentGenerationStatusAsync(sessionId, generation, status, ct);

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
        var exists = await _store.SessionExistsAsync(sessionId, ct);
        if (!exists)
            throw new NotFoundException(nameof(AgentSession), sessionId);

        var snapshot = _runtime.GetBufferSnapshot(sessionId);
        return new AgentSessionBufferDto(sessionId, snapshot.Buffer, snapshot.LastSequence);
    }

    public async Task<SessionTranscriptDto> GetTranscriptAsync(Guid sessionId, long since, CancellationToken ct)
    {
        var exists = await _store.SessionExistsAsync(sessionId, ct);
        if (!exists)
            throw new NotFoundException(nameof(AgentSession), sessionId);

        // Best-effort: fill any gaps from the live runner (no-op if the session isn't live) before reading.
        await _runtime.SyncTranscriptAsync(sessionId, ct);

        var entries = await _store.TranscriptSinceAsync(sessionId, since, ct);

        // Lower than `since` when retention removed the conversation and its numbers began again: the caller then starts over.
        var last = entries.Count > 0 ? entries[^1].Sequence
            : since > 0 ? Math.Min(since, await _store.MaxTranscriptSequenceAsync(sessionId, ct) ?? 0) : since;
        return new SessionTranscriptDto(sessionId, entries.Select(SessionTranscriptRedaction.Mask).ToList(), last);
    }

    /// <summary>The most lines of one page, and how many it has when the caller does not say.</summary>
    public const int MaxTranscriptPage = 5000;
    public const int DefaultTranscriptPage = 2000;

    /// <summary>
    /// The newest lines, or the newest ones before a line. A standing session has 80,000 lines (100 MB), and a reader looks at
    /// its end first (CARD-2940).
    /// </summary>
    public async Task<SessionTranscriptDto> GetTranscriptPageAsync(Guid sessionId, long? before, int? last, CancellationToken ct)
    {
        var size = last ?? DefaultTranscriptPage;
        if (size is < 1 or > MaxTranscriptPage)
            throw new ValidationException("last", $"Ask for 1 to {MaxTranscriptPage} lines.");
        if (!await _store.SessionExistsAsync(sessionId, ct))
            throw new NotFoundException(nameof(AgentSession), sessionId);

        // Older lines are stored already; only the newest page needs the runner's latest.
        if (before is null)
            await _runtime.SyncTranscriptAsync(sessionId, ct);

        var (entries, hasEarlier) = await _store.TranscriptPageAsync(sessionId, before, size, ct);
        return new SessionTranscriptDto(sessionId, entries.Select(SessionTranscriptRedaction.Mask).ToList(),
            entries.Count > 0 ? entries[^1].Sequence : 0, hasEarlier);
    }

    private async Task<Card> LoadCardAsync(Guid cardId, CancellationToken ct)
    {
        return await _store.LoadCardAsync(cardId, ct)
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
            var preclaimed = await _store.FindPreclaimedSessionAsync(preclaimedSessionId, card.Id, ct)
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
            var assignedBackend = await _store.ReadAssignedBackendAsync(assignedAgentId, ct);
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
        _store.AddSession(session);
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
                || await _store.HasLandingTaskAsync(session.Id, ct)
                || await _store.HasVerificationExecutionAsync(session.Id, ct))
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
                .PrepareLaunchAsync(_store.GrokRules, _store.UnitOfWork, session, spec, ct);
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
        await _store.ReloadAsync(session, ct);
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
            agent = _store.FindAgentUntracked(id);

        agent ??= _store.FindAgentByPersistentSessionUntracked(session.Id.ToString("D"));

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
            var assignedId = await _store.CardAssignedAgentIdAsync(cardId, ct);
            if (assignedId is Guid id)
                return await _store.FindAgentUntrackedAsync(id, ct);
        }

        return await _store.FindAgentByPersistentSessionUntrackedAsync(session.Id.ToString("D"), ct);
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
        if (_store.HasAmbientOrContextTransaction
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
            var store = scope.ServiceProvider.GetRequiredService<IAgentSessionStore>();
            var session = await store.ReadNotReadyFailureAsync(sessionId, generation, failureReason, token);
            if (session is null)
                return false;

            var usage = await SessionContextUsage.LoadFullnessAsync(
                store.SessionContextUsage,
                [(session.Id, session.EffectiveModelId, session.Kind)],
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
            return await store.ReplaceNotReadyReasonAsync(
                sessionId, generation, failureReason, enrichedReason, token) == 1;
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

    /// <summary>
    /// The runner wrote no byte of this input and the agent may well live (CARD-2785). From a Herdr pane, "unreachable"
    /// can also follow a write, so there it does not prove that nothing was typed.
    /// </summary>
    private bool IsRefusedUnwritten(Exception ex) => _herdr.IsUnreachable(ex)
        || ex is ProviderDialogInputRefusedException { Reason: ConditionalInputOutcomes.ObservationUnknown };

    private async Task PersistDeferredOriginalWorkAsync(
        AgentSession session, RunAttempt attempt, string prompt, CancellationToken ct)
    {
        var generation = SessionGeneration.Normalize(session.StartedAt);
        var sem = _messageQueue.GetLock(session.Id);
        await sem.WaitAsync(ct);
        try
        {
            await _store.TryReserveDeferredOriginalWorkAsync(
                session.Id, attempt.Id, prompt, generation, _timeProvider, ct);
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
            var store = scope.ServiceProvider.GetRequiredService<IAgentSessionStore>();
            if (await store.HasIncidentAsync(sessionId, AgentIncidentKind.HerdrPaneLeftOpen, ct))
                return;

            var owner = await store.AgentIdByPersistentSessionAsync(sessionId.ToString("D"), ct);
            if (owner == Guid.Empty)
            {
                _logger.LogWarning(
                    "Herdr pane left open after kill for session {SessionId} but no agent claims it",
                    sessionId);
                return;
            }

            var supervisor = scope.ServiceProvider.GetRequiredService<AgentSupervisorService>();
            await supervisor.RecordIncidentAsync(
                owner,
                sessionId,
                AgentIncidentKind.HerdrPaneLeftOpen,
                AlertSeverity.Warning,
                "Herdr kill left the pane open: a foreign process was in the foreground. Our child was killed by pid; tidy the pane by hand.",
                failureReason: AgentExitReason.HerdrPaneLeftOpen.ToString(),
                ct: ct);
            await store.SaveAsync(ct);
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
            var store = scope.ServiceProvider.GetRequiredService<IAgentSessionStore>();
            if (await store.HasIncidentAsync(sessionId, AgentIncidentKind.RcDegraded, ct))
                return;

            var owner = agentId;
            if (owner is null)
            {
                var persistentOwner = await store.AgentIdByPersistentSessionAsync(sessionId.ToString("D"), ct);
                if (persistentOwner != Guid.Empty)
                    owner = persistentOwner;
            }

            owner ??= await store.AssignedAgentForCardSessionAsync(sessionId, ct);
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
            await store.SaveAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Recording the degraded remote control for session {SessionId} failed", sessionId);
        }
    }

    // Delivers the launch note (bootstrap on fresh/effective-fresh, restart note on resume) through
    // the queue's verified path. Sent at once, NOT WhenIdle: the session just reached Running and is
    // idle by construction, but on the resume paths the reused session row can carry a
    // stale mid-turn transcript that makes IsWorkingAsync read true — a WhenIdle enqueue would skip
    // the idle fast-path, no turn-end is coming, and the stranded watchdog only covers always-on
    // agents. CARD-0233: if a Channel-origin row is still owed a reply (Pending, or Sent with
    // ChannelReplySettledAt null), yield to it — WhenIdle / Origin=System — instead of typing
    // into a composer that is already answering a chat. After a failure the queue keeps the note's row
    // (watchdog / next turn-end recovery); it must never fail the launch. No reply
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
    /// a launch note left no queue row at all until CARD-2800, so a channel-bound agent that
    /// received its whole bootstrap read as silent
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

            if (await _store.HasAnyQueuedMessageAsync(session.Id, ct))
            {
                return;
            }

            var agent = await _store.FindAgentUntrackedAsync(agentId, ct);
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
                || await _store.AgentHasChatChannelAsync(agent.Id, ct);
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
    /// "did this launch type anything" signal.
    /// </summary>
    private async Task<bool> DeliverLaunchNoteAsync(
        Guid sessionId, Guid agentId, AgentSessionResumeMode? resumeMode, LaunchNotes? notes, CancellationToken ct)
    {
        if (notes is null)
            return false;
        var body = resumeMode is null ? notes.FreshBody : notes.ResumeBody;
        if (string.IsNullOrWhiteSpace(body))
            return false;

        var launch = await _store.RequireSessionUntrackedAsync(sessionId, ct);
        if (resumeMode is not null && launch.AgentKind == AgentKind.ClaudeCode
            && launch.CardId is null && launch.WorktreeId is null && launch.StandingAgentId is { } standingOwner
            && await _store.IsStandingPersistentOwnerAsync(standingOwner, sessionId.ToString("D"), ct))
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
        var yieldToChannel = await _store.HasUnsettledChannelMessageAsync(sessionId, ct);
        // CARD-2800: the note is one durable row, also when it is typed at once. After a failure the row says what is
        // known (still pending, typed but not submitted, unknown), and the queue goes on from there. The exception does
        // not say it: a refused Enter also follows a typed body. So nothing here ever queues the note a second time.
        Guid? noteId = null;
        try
        {
            var queue = await _messageQueue.EnqueueAsync(sessionId, body, MessageSendMode.WhenIdle, ct,
                origin: QueuedMessageOrigin.System, onCreated: id => noteId = id, deliverIfIdle: yieldToChannel,
                runtimeActionKey: LaunchNote.NewKey());
            if (!yieldToChannel)
                queue = await _messageQueue.SendNowAsync(sessionId, noteId!.Value, ct);
            if (yieldToChannel || queue.LastDelivery is not null)
                return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Launch note delivery failed for session {SessionId}; the queue keeps row {MessageId}",
                sessionId, noteId);
        }

        await WarnOfUnconfirmedLaunchNoteAsync(sessionId, agentId, noteId, ct);
        // The launch is not silent by design, so it is not the probe's population either.
        return true;
    }

    /// <summary>
    /// CARD-2800: says so where a person sees it, unless the note is known to be still waiting in the queue or to have
    /// arrived. Another flush can deliver it first, and its record can come late.
    /// </summary>
    private async Task WarnOfUnconfirmedLaunchNoteAsync(Guid sessionId, Guid agentId, Guid? noteId, CancellationToken ct)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IAgentSessionStore>();
            if (noteId is { } id && await store.FindQueuedMessageUntrackedAsync(id, ct) is
                { Status: QueuedMessageStatus.Pending }
                or { Status: QueuedMessageStatus.Sent, DeliveryVerdict: DeliveryVerdict.Delivered or DeliveryVerdict.LateConfirmed })
                return;

            await scope.ServiceProvider.GetRequiredService<AgentSupervisorService>().RecordIncidentAsync(
                agentId, sessionId, AgentIncidentKind.DeliveryTransportFailed, AlertSeverity.Warning,
                $"The launch note of session {sessionId:D} has no confirmed delivery, so it may be missing from the "
                + "conversation. Check the session before you send it again.",
                failureReason: "launch-note-unconfirmed", ct: ct);
            await store.SaveAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not record the unconfirmed launch note of session {SessionId}", sessionId);
        }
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
    // CARD-2694: the row carries the interrupted prompt (or the one it took over), so the continue
    // turn answers what that prompt owed.
    private async Task<bool> EnqueueResumeContinueAsync(Guid sessionId, long? takenOver, CancellationToken ct)
    {
        try
        {
            await _messageQueue.EnqueueAsync(
                sessionId, _settings.ResumeContinuePrompt, MessageSendMode.WhenIdle, ct,
                origin: QueuedMessageOrigin.System,
                resumesPromptSequence: takenOver ?? await _store.FindInterruptedPromptSequenceAsync(sessionId, ct));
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
            await _store.SaveAsync(ct);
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
        _store.AddWorktree(worktree);
        card.CurrentWorktreeId = worktree.Id;
        card.ConcurrencyToken = Guid.NewGuid();
        card.UpdatedAt = now;
        attempt.WorktreeId = worktree.Id;
        attempt.Worktree = worktree;
        await _store.SaveAsync(ct);
        return (worktree, Created: true);
    }

    private Task<int> NextAttemptNumberAsync(Guid cardId, CancellationToken ct) =>
        _store.NextAttemptNumberAsync(cardId, ct);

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
    private Task<long> ReadLaunchPromptCeilingAsync(Guid sessionId, CancellationToken ct) =>
        _store.ReadLaunchPromptCeilingAsync(sessionId, ct);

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

    private async Task ReleaseLaunchReservationAsync(WorkspaceReservationSnapshot? reservation)
    {
        if (reservation is null) return;
        await using var scope = _scopeFactory.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<WorkspaceUseAdmission>()
            .ReleaseAsync(reservation, CancellationToken.None);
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
        var store = scope.ServiceProvider.GetRequiredService<IAgentSessionStore>();
        var path = session.Cwd;
        var branch = "";
        var repo = session.Cwd;
        if (session.WorktreeId is Guid worktreeId)
        {
            var worktree = await store.FindWorktreeUntrackedAsync(worktreeId, ct);
            if (worktree is not null)
            {
                if (!string.IsNullOrWhiteSpace(worktree.Path)) path = worktree.Path;
                branch = worktree.Branch ?? "";
                if (!string.IsNullOrWhiteSpace(worktree.RepoPath)) repo = worktree.RepoPath;
            }
        }

        if (string.IsNullOrWhiteSpace(branch) || WorkspaceReservationKey.PathsEqual(repo, path))
        {
            var fallbackPath = session.CardId is null && session.WorktreeId is null ? null : path;
            var task = await store.LatestAdmissionTaskAsync(session.Id, session.CardId, fallbackPath, ct);
            if (task is not null)
            {
                if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
                {
                    var context = await new TaskWorkspaceContextResolver(
                        store.TaskWorkspaceContexts, store.UnitOfWork, store.RowLocks).RequireRemoteExecutionAsync(task, ct);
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

        var session = await _store.FindSessionAsync(sessionId, ct)
            ?? throw new NotFoundException(nameof(AgentSession), sessionId);
        session.Cols = cols;
        session.Rows = rows;
        session.LastSeenAt = UtcNow();
        await _store.SaveAsync(ct);
    }
}
