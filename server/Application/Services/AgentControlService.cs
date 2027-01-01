using System.Runtime.ExceptionServices;
using System.Text.Json;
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

/// <summary>The granted wait a supervisor start must consume with its launch.</summary>
internal sealed record CapacityStartAdmission(Guid WaitId, string ActionKey, AgentKind Kind);

/// <summary>
/// Agent-facing lifecycle layer: starts/stops the persistent process for an agent.
/// Selects the agent's current (or queue-head) card and delegates the actual process
/// work to <see cref="CardService"/> / <see cref="AgentSessionService"/>. When started
/// in remote-control mode the booted agent is renamed and put into /remote-control before
/// its work prompt, so the user can monitor it from elsewhere.
/// </summary>
public sealed class AgentControlService : ICompactionContinuationResume
{
    private static readonly SessionStatus[] LiveSessionStatuses =
        [SessionStatus.Starting, SessionStatus.Running, SessionStatus.Stopping];

    private readonly IAgentControlStore _store;
    private readonly IUnitOfWork _work;
    private readonly IStandingSpecialistSeatPolicyStore _seats;
    private readonly IStandingSessionOwnershipStore _ownership;
    private readonly IStandingContinuityStore _continuity;
    private readonly ICapacityRecoveryStore _capacityStore;
    private readonly ISetBasedWriter _sets;
    private readonly IRowLocks _rowLocks;
    private readonly AgentService _agentService;
    private readonly CardService _cardService;
    private readonly AgentSessionService _agentSessionService;
    private readonly AgentRegistry _agentRegistry;
    private readonly AgentSessionLaunchComposer _launchComposer;
    private readonly AgentTuiLaunchResolver? _launchResolver;
    private readonly AgentSessionLaunchQueue _launchQueue;
    private readonly IEventBus _eventBus;
    private readonly TimeProvider _timeProvider;
    private readonly DelegationSettings _delegationSettings;
    private readonly ILogger<AgentControlService> _logger;
    private readonly AgentWorkspaceProvisioner? _workspace;
    // CARD-0106 S2. Optional like the launch resolver beside it: absent, placeholders go
    // unresolved and the launch tripwire refuses them by name. Production always registers it.
    private readonly ApiKeyEnvResolver? _apiKeyEnvResolver;
    // CARD-0136. Optional so the existing integration harness keeps constructing this
    // unchanged; tests that want the gate wire it explicitly. Production always registers it.
    private readonly SubscriptionQuotaGate? _quotaGate;
    // CARD-0022. Optional so the existing integration harness keeps constructing this
    // unchanged; production always registers it. A Fable AlwaysOn restart is refused —
    // do not silently reroute.
    private readonly ModelAvailability? _modelAvailability;
    private readonly ISessionRunnerClient? _sessionRunner;
    private readonly PolicyRefreshService? _policyRefresh;
    private readonly OrchestratorWorkspaceWarningService? _workspaceWarning;
    private readonly IHerdrLane _herdr;
    private readonly global::Antiphon.SessionRunner.Contracts.GrokRulesSettings _grokRulesSettings;
    private readonly PhoneHomeLaunchPolicy? _phoneHome;
    private readonly ISessionRunnerDirectory? _runnerDirectory;
    private readonly WorkspaceUseAdmission? _workspaceUse;
    private readonly LandDeliveryBoundary? _landBoundary;
    private readonly CapacityRecoveryService? _capacityRecovery;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly StandingRestartEscalationPolicy _restartEscalation;
    private readonly bool _verifyExecutablesOnServer;

    /// <summary>
    /// Seconds the S-4 lost-commit reread may wait on the agent row. 120 matches the grant
    /// reconcile bound (D-12 / StalledAdmissionTimeout): the low end of the 2-5 minute review
    /// range, and longer than the 30s stand-in CommandTimeout 0 was added to outlast. S1 names
    /// no production reread budget. Tests inject a shorter value. Below 1 is not unbounded.
    /// </summary>
    internal int LostCommitRereadTimeoutSeconds { get; set; } = 120;

    /// <summary>CARD-2787: how long a start waits for the runners of earlier conversations, all together.</summary>
    internal TimeSpan EarlierRunnerTimeout { get; set; } = EarlierSessionGuard.AnswerLimit;

    public AgentControlService(
        IAgentControlStore store,
        IUnitOfWork work,
        IStandingSpecialistSeatPolicyStore seats,
        IStandingSessionOwnershipStore ownership,
        IStandingContinuityStore continuity,
        ICapacityRecoveryStore capacityStore,
        IHerdrLaneStore herdrStore,
        IHerdrSupervisionStateStore herdrSupervisionStore,
        IRowLocks rowLocks,
        ISetBasedWriter sets,
        AgentService agentService,
        CardService cardService,
        AgentSessionService agentSessionService,
        AgentRegistry agentRegistry,
        AgentSessionLaunchComposer launchComposer,
        AgentSessionLaunchQueue launchQueue,
        IEventBus eventBus,
        TimeProvider timeProvider,
        IOptions<DelegationSettings> delegationSettings,
        ILogger<AgentControlService> logger,
        AgentTuiLaunchResolver? launchResolver = null,
        // Optional for the same reason as everywhere else here: a harness that wires no provisioner
        // still starts agents, it just starts them without the CLAUDE.md floor.
        AgentWorkspaceProvisioner? workspace = null,
        ApiKeyEnvResolver? apiKeyEnvResolver = null,
        SubscriptionQuotaGate? quotaGate = null,
        ISessionRunnerClient? sessionRunner = null,
        ModelAvailability? modelAvailability = null,
        PolicyRefreshService? policyRefresh = null,
        OrchestratorWorkspaceWarningService? workspaceWarning = null,
        IHerdrLane? herdrLane = null,
        IOptions<SupervisionSettings>? supervision = null,
        IOptions<global::Antiphon.SessionRunner.Contracts.GrokRulesSettings>? grokRulesSettings = null,
        PhoneHomeLaunchPolicy? phoneHome = null,
        ISessionRunnerDirectory? runnerDirectory = null,
        WorkspaceUseAdmission? workspaceUse = null,
        LandDeliveryBoundary? landBoundary = null,
        CapacityRecoveryService? capacityRecovery = null,
        IServiceScopeFactory? scopeFactory = null,
        IOptions<SessionRunnerSettings>? sessionRunnerSettings = null)
    {
        _scopeFactory = scopeFactory;
        _verifyExecutablesOnServer = sessionRunnerSettings?.Value.VerifyExecutablesOnServer ?? true;
        _capacityRecovery = capacityRecovery;
        _landBoundary = landBoundary;
        _workspaceUse = workspaceUse;
        _store = store;
        _work = work;
        _seats = seats;
        _ownership = ownership;
        _continuity = continuity;
        _capacityStore = capacityStore;
        _sets = sets;
        _rowLocks = rowLocks;
        _agentService = agentService;
        _cardService = cardService;
        _agentSessionService = agentSessionService;
        _agentRegistry = agentRegistry;
        _launchComposer = launchComposer;
        _launchResolver = launchResolver;
        _launchQueue = launchQueue;
        _eventBus = eventBus;
        _timeProvider = timeProvider;
        _delegationSettings = delegationSettings.Value;
        _restartEscalation = new StandingRestartEscalationPolicy(supervision?.Value ?? new(), _delegationSettings);
        _logger = logger;
        _workspace = workspace;
        _apiKeyEnvResolver = apiKeyEnvResolver;
        _quotaGate = quotaGate;
        _sessionRunner = sessionRunner;
        _modelAvailability = modelAvailability;
        _policyRefresh = policyRefresh;
        _workspaceWarning = workspaceWarning;
        _grokRulesSettings = grokRulesSettings?.Value ?? new();
        _herdr = herdrLane ?? HerdrLane.Create(herdrStore, herdrSupervisionStore, work, rowLocks,
            supervision ?? Options.Create(new SupervisionSettings()), timeProvider, launchQueue, eventBus);
        _phoneHome = phoneHome;
        _runnerDirectory = runnerDirectory;
    }

    /// <summary>
    /// CARD-0334 S3. Idle-gated like the policy-refresh sweep: kill+resume, or a WhenIdle
    /// notify, without suspending supervision. <paramref name="force"/> skips only the
    /// idle-minutes floor and the cooldown; a session that reads working is always 409
    /// <c>session_working</c>.
    /// </summary>
    public async Task<RefreshPolicyResultDto> RefreshPolicyAsync(
        Guid agentId, bool force, CancellationToken ct)
    {
        if (_policyRefresh is null)
            throw new InvalidOperationException("PolicyRefreshService is not registered.");

        var exists = await _store.AgentExistsAsync(agentId, ct);
        if (!exists)
            throw new NotFoundException(nameof(Agent), agentId);

        var outcome = await _policyRefresh.RefreshAgentAsync(agentId, force, ct);
        var detail = await _agentService.GetByIdAsync(agentId, ct);
        return new RefreshPolicyResultDto(outcome.Refreshed, outcome.Notified, detail);
    }

    /// <summary>
    /// Boots the agent's process if it isn't already running. Idempotent: if the agent already
    /// has a live session this is a no-op (it does NOT re-rename / re-enable remote control).
    /// With a queued/current card it spawns work on that card (card description is the first
    /// prompt). With no card it starts a cardless, human-driven interactive session in the
    /// agent's working directory — idle at the composer unless <see cref="StartAgentRequest.Prompt"/>
    /// is supplied. <see cref="Agent.Details"/> is standing-job metadata (CLAUDE.md) and is never
    /// typed as that prompt (CARD-0283).
    /// </summary>
    public Task<AgentDetailDto> StartAsync(
        Guid agentId, StartAgentRequest request, CancellationToken ct, bool automatic = false, Guid? compactionRecoveryId = null)
        => StartCoreAsync(agentId, request, automatic, compactionRecoveryId, null, ct);

    /// <summary>
    /// The supervisor restarts all agents in one tick and tries each of them again, so no start of its waits for an
    /// old process to leave its tab (CARD-2790).
    /// </summary>
    internal Task<AgentDetailDto> StartSupervisedAsync(Guid agentId, StartAgentRequest request, CancellationToken ct) =>
        StartCoreAsync(agentId, request, automatic: true, compactionRecoveryId: null, supervisedFresh: null, ct, supervised: true);

    internal Task<AgentDetailDto> StartForCapacityAsync(
        Guid agentId, StartAgentRequest request, CapacityStartAdmission admission, CancellationToken ct) =>
        StartCoreAsync(agentId, request, automatic: true, compactionRecoveryId: null, supervisedFresh: null, ct, admission, supervised: true);

    internal Task<AgentDetailDto> StartSupervisedFreshAsync(
        Guid agentId, Guid expectedSessionId, DateTime expectedStartedAt, CapacityStartAdmission? admission, CancellationToken ct) =>
        StartCoreAsync(agentId, new StartAgentRequest(Fresh: true, IgnoreSubscriptionQuota: true,
                CapacityRecovery: admission is not null), automatic: true, compactionRecoveryId: null,
            new SupervisedFreshReservation(expectedSessionId, expectedStartedAt, admission), ct, admission, supervised: true);

    private sealed record SupervisedFreshReservation(
        Guid SessionId, DateTime StartedAt, CapacityStartAdmission? Admission);

    private async Task<AgentDetailDto> StartCoreAsync(
        Guid agentId, StartAgentRequest request, bool automatic, Guid? compactionRecoveryId,
        SupervisedFreshReservation? supervisedFresh, CancellationToken ct,
        CapacityStartAdmission? admission = null, bool supervised = false)
    {
        var capacityAdmission = admission ?? supervisedFresh?.Admission;
        if ((request.Fresh ? 1 : 0) + (request.ResumeSessionId is not null ? 1 : 0) + (request.RetryContinuity ? 1 : 0) > 1)
            throw new ValidationException("start", "fresh, resumeSessionId and retryContinuity are mutually exclusive.");
        if (compactionRecoveryId is not null)
        {
            if (request.Fresh || request.RetryContinuity || request.ResumeSessionId is null)
                throw new ConflictException(
                    "Compaction recovery resumes only the captured conversation.",
                    "standing_recovery_operator_required");
        }
        else if (request.AcceptUnverifiedRunner && (automatic || request.CapacityRecovery))
            throw new ConflictException("Automatic recovery cannot accept an unverified runner.", "standing_recovery_operator_required");
        else if (supervisedFresh is null && (automatic || request.CapacityRecovery) && (request.Fresh || request.ResumeSessionId is not null || request.RetryContinuity))
            throw new ConflictException("Automatic recovery cannot select or discard history.", "standing_recovery_operator_required");
        var agent = await LockAgentAsync(agentId, ct);
        if (supervisedFresh is not null && !_restartEscalation.EligibleAgent(agent))
            throw new ConflictException("This agent is not eligible for automatic fresh recovery.", "standing_automatic_fresh_ineligible");

        if (await StandingSpecialistSeatPolicy.StartRefusalAsync(_seats, agent, _delegationSettings, automatic || request.CapacityRecovery, ct) is { } specialistRefusal)
            throw new ConflictException(specialistRefusal, "specialist_start_refused");
        if (StandingSpecialistSeatPolicy.IsCheck(agent, _delegationSettings)
            && (request.RemoteControl == true || !string.IsNullOrWhiteSpace(request.Prompt)))
            throw new ConflictException("The Check seat accepts correlated specialist tasks only.", "specialist_start_prompt_refused");

        var herdrState = await _herdr.ObserveSupervisionAsync(agentId, request.ResetHerdrFailureHold, false, ct);
        await _store.ReloadAsync(agent, ct);
        var alreadyLive = await HasLiveSessionAsync(agent, ct);
        // CARD-2685: a manual plain or Fresh Start on a native-missing hold of the current
        // conversation opens a new conversation on this agent. This read only routes; the
        // reservation re-checks the same predicate under its locks.
        var nativeMissing = !automatic && !request.CapacityRecovery && compactionRecoveryId is null
            && request.ResumeSessionId is null && !request.RetryContinuity
            && IsNativeMissingHold(herdrState, agent.PersistentSessionId);
        var fresh = request.Fresh || nativeMissing;
        if (herdrState.ContinuityHeldAt is not null && !fresh && request.ResumeSessionId is null && !request.RetryContinuity)
            throw new ConflictException(herdrState.ContinuityEvidence ?? "Conversation recovery needs a decision.", StandingContinuityState.HeldCode);
        if ((request.ResumeSessionId is { } selected && agent.PersistentSessionId != selected.ToString("D") || fresh)
            && (alreadyLive || Guid.TryParse(agent.PersistentSessionId, out var activeId) && _launchQueue.Owns(activeId)))
            throw new ConflictException("Stop the current conversation before selecting another.", "standing_resume_current_active");
        if (!alreadyLive && herdrState.HerdrFailureHeldAt is not null)
            throw new ConflictException(_herdr.HeldMessage(agent.Name, herdrState), IHerdrLane.HeldCode);
        if (!alreadyLive && Guid.TryParse(agent.PersistentSessionId, out var pendingId) && _launchQueue.Owns(pendingId))
        {
            if (!string.IsNullOrWhiteSpace(request.Prompt))
                throw new ConflictException(
                    "The previous launch is still settling. No prompt was accepted. Retry Start after cleanup.",
                    "standing_start_cleanup_pending");
            return await _agentService.GetByIdAsync(agent.Id, ct);
        }

        if (request.CapacityRecovery)
        {
            if (!agent.AlwaysOn)
            {
                throw new ConflictException(
                    "Capacity recovery cannot start an unowned or ephemeral session.",
                    "capacity_recovery_not_standing");
            }

            if (herdrState.Suspended)
            {
                throw new ConflictException(
                    "Capacity recovery cannot start a suspended agent.",
                    "capacity_recovery_suspended");
            }

            if (herdrState.LivenessLatchedAt is not null)
            {
                throw new ConflictException(
                    "Capacity recovery cannot start a liveness-latched agent.",
                    "capacity_recovery_liveness_latched");
            }
        }
        // Already running — leave the existing process (and its remote-control state) untouched.
        if (await HasLiveSessionAsync(agent, ct))
        {
            if (!automatic && !request.CapacityRecovery && herdrState.ContinuityHeldAt is null)
                await ClearSupervisionLatchAsync(agent, ct);
            return await _agentService.GetByIdAsync(agent.Id, ct);
        }

        var kind = await _launchComposer.PeekProfileKindAsync(agent, ct);
        if (kind is AgentKind k && _quotaGate is not null)
        {
            var overridden = await _quotaGate.EnforceAsync(
                k,
                SubscriptionUsageKey.For(agent, k),
                request.IgnoreSubscriptionQuota,
                $"start of agent '{agent.Name}'",
                ct);
            if (overridden is not null)
                RecordQuotaOverrideIncident(agent, overridden);
        }

        if (kind is AgentKind startKind && _modelAvailability is not null)
        {
            var alias = ModelAlias.Normalize(startKind, agent.ModelId)
                ?? ModelLevelAliases.For(startKind, agent.ModelLevel);
            await _modelAvailability.RequireAsync(startKind, alias, ct);
        }

        // A launch is the reconcile point for the CLAUDE.md floor (CARD-0059): Claude reads the file
        // from cwd at every process start, so writing it here means a floor improved in a PR reaches
        // every agent at its next launch with nothing stored to drift. Deliberately BEFORE the card
        // branch, so a card spawn gets it too. Never clobbers an unmarked file and never throws.
        // CARD-0250: pass current channel bindings so a bound agent's floor names the follow-up
        // attach rule. Bindings change without relaunch; the content hash moves at the next Start.
        IReadOnlyList<(string Provider, string Title)> boundChannels = [];
        if (_workspace is not null)
        {
            var rows = await _store.ListBoundChannelsAsync(agent.Id, ct);
            boundChannels = rows.Select(c => (c.Provider, c.Title)).ToList();
        }
        _workspace?.Provision(agent, boundChannels);

        var launchKind = kind ?? agent.Kind;
        RemoteControlPolicy.Require(launchKind, request.RemoteControl == true, $"start of agent '{agent.Name}'");
        var remoteControl = request.RemoteControl ?? agent.RemoteControlEnabled;
        if (remoteControl && !RemoteControlPolicy.Permits(launchKind))
        {
            // Inherited stale flag: ignore, never refuse (D3 / CARD-0212).
            _logger.LogWarning("{Message}", RemoteControlPolicy.IgnoredMessage(launchKind, $"start of agent '{agent.Name}'"));
            remoteControl = false;
        }
        var remoteControlName = remoteControl ? agent.Name : null;
        var card = await ResolveStartCardAsync(agent, ct);
        if (card is not null && (supervisedFresh is not null || request.ResumeSessionId is not null || request.RetryContinuity || nativeMissing))
            throw new ConflictException("Settle queued card work before conversation recovery.", "standing_resume_card_work_pending");
        var launchEnvOverride = AgentLaunchEnv.ValidateOverride(
            request.LaunchEnvOverride, "launchEnvOverride");
        var initialPrompt = string.IsNullOrWhiteSpace(request.Prompt) ? null : request.Prompt.Trim();

        Guid sessionId;
        EarlierSession? unverified = null;
        NativeMissingStart? started = null;
        if (card is not null)
        {
            _phoneHome?.RefuseUnsupportedStart(
                agent, cardStart: true, delegatedTask: false, worktree: false,
                sourceLanding: false, onAgent: false, backend: agent.SessionBackend,
                kind: launchKind, customWrapper: null);
            if (initialPrompt is not null)
            {
                throw new ValidationException(
                    nameof(request.Prompt),
                    "prompt is only valid on a cardless start; this agent has queued or current card work. "
                    + "The card description is delivered as the first prompt.");
            }

            unverified = await RequireEarlierGoneAsync(agent, await ListEarlierAsync(agent, ct), resumed: null,
                StartCall(agent, "\"fresh\":true", request.AcceptUnverifiedRunner), ct);
            var spawn = await _cardService.SpawnAsync(
                card.Id,
                new SpawnCardRequest(
                    RemoteControlName: remoteControlName,
                    LaunchEnvOverride: launchEnvOverride.Count == 0 ? null : launchEnvOverride),
                ct);
            sessionId = spawn.SessionId;
            agent.CurrentCardId = card.Id;
        }
        else
        {
            (sessionId, started) = await StartInteractiveSessionAsync(
                agent, remoteControlName, fresh, launchEnvOverride, initialPrompt,
                request.PolicyRefreshDelta, request.ResumeSessionId, request.RetryContinuity, automatic || request.CapacityRecovery, ct,
                compactionRecoveryId, supervisedFresh, capacityAdmission,
                nativeMissing ? (request.Fresh ? NativeMissingRequest.Fresh : NativeMissingRequest.Plain) : NativeMissingRequest.None,
                request.AcceptUnverifiedRunner, waitForOldProcess: (automatic || request.CapacityRecovery) && !supervised);
            agent.CurrentCardId = null;
        }

        if (card is not null)
        {
            agent.PersistentSessionId = sessionId.ToString("D");
            agent.Status = AgentStatus.Running;
            agent.UpdatedAt = UtcNow();
            await SaveOwingStopAsync(unverified, ct);
            if (!automatic && !request.CapacityRecovery) await ClearSupervisionLatchAsync(agent, ct);
            await _work.SaveAsync(ct);
            if (capacityAdmission is { } cardAdmission)
                await ConsumeCardAdmissionAsync(agent, sessionId, cardAdmission, ct);
        }
        await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agent.Id), ct);
        if (_workspaceWarning is not null)
            await _workspaceWarning.MaybeRaiseForStandingAgentAsync(agent, sessionId, ct);

        var detail = await _agentService.GetByIdAsync(agent.Id, ct);
        if (started is null)
            return detail;
        // Raised after the reservation committed and its queue locks were released. A replayed
        // Start finds the hold cleared and the agent live or launch-owned, so it raises nothing.
        if (_scopeFactory is not null)
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<IAlertService>() is { } alerts)
                await alerts.RaiseAsync(new AlertRaise(AlertSeverity.Warning, "agent-control",
                    "StandingNativeMissingNewConversation", started.Notice,
                    $"agent-control:native-missing:{agent.Id:N}:{started.IncidentId:N}", agent.Id, sessionId), ct);
        }
        return detail with { StartNotice = started.Notice };
    }

    private enum NativeMissingRequest { None, Plain, Fresh }

    private sealed record NativeMissingStart(string Notice, Guid IncidentId);

    // CARD-2685: the one native-missing predicate. Preflight routes on it; the reservation guards on it.
    private static bool IsNativeMissingHold(AgentSupervisionState state, string? pointer) =>
        state.ContinuityHeldAt is not null
        && state.ContinuityReason == StandingContinuityReason.NativeSessionMissing
        && state.ContinuitySessionId?.ToString("D") == pointer;

    public async Task<CompactionResumeResult> ResumeAsync(Guid episodeId, CancellationToken ct)
    {
        var episode = await _store.FindCompactionUntrackedAsync(episodeId, ct);
        if (episode is null)
            return new CompactionResumeResult(false, null, null, "missing");
        if (episode.State == CheckCompactionRecoveryState.ResumeReserved && episode.ResumeAcceptedStartedAt is not null)
            return new CompactionResumeResult(true, episode.ResumeSessionId, episode.ResumeAcceptedStartedAt, "already-reserved");
        if (episode.State != CheckCompactionRecoveryState.Stopped)
            return new CompactionResumeResult(false, null, null, episode.State.ToString());

        try
        {
            await StartAsync(
                episode.PhysicalAgentId,
                new StartAgentRequest(Fresh: false, ResumeSessionId: episode.SessionId),
                ct,
                automatic: true,
                compactionRecoveryId: episode.Id);
        }
        catch (ConflictException ex)
        {
            return new CompactionResumeResult(false, null, null, ex.Code ?? "conflict");
        }

        var reserved = await _store.RequireCompactionUntrackedAsync(episodeId, ct);
        return new CompactionResumeResult(
            reserved.State == CheckCompactionRecoveryState.ResumeReserved,
            reserved.ResumeSessionId,
            reserved.ResumeAcceptedStartedAt,
            reserved.LaunchOutcome ?? "reserved");
    }

    private async Task ReserveCompactionResumeAsync(
        Agent agent, AgentSession session, Guid episodeId, DateTime priorGeneration, CancellationToken ct)
    {
        var episode = await _store.FindCompactionAsync(episodeId, ct)
            ?? throw new ConflictException("Compaction recovery is gone.", "compaction_recovery_missing");
        if (episode.PhysicalAgentId != agent.Id || episode.SessionId != session.Id)
            throw new ConflictException("Compaction recovery does not match this seat.", "compaction_recovery_mismatch");
        if (episode.State != CheckCompactionRecoveryState.Stopped)
            throw new ConflictException("Compaction recovery is not ready to resume.", "compaction_recovery_state");
        if (!SessionGeneration.Equal(episode.AcceptedStartedAt, priorGeneration))
            throw new ConflictException("Compaction recovery is bound to a different generation.", "compaction_recovery_generation");

        episode.State = CheckCompactionRecoveryState.ResumeReserved;
        episode.ResumeSessionId = session.Id;
        episode.ResumeAcceptedStartedAt = session.StartedAt;
        episode.LaunchOutcome = "reserved";
        episode.ConcurrencyToken = Guid.NewGuid();
    }

    // Pre-creates a cardless session row (Starting) in the agent's working directory and hands the
    // actual process launch to the background queue, mirroring how card spawns return immediately.
    // By default the agent's previous Claude session is resumed (same id, `claude --resume`) so the
    // terminal picks up where it left off; `fresh` forces a brand-new conversation.
    private async Task<(Guid SessionId, NativeMissingStart? Started)> StartInteractiveSessionAsync(
        Agent agent,
        string? remoteControlName,
        bool fresh,
        IReadOnlyDictionary<string, string>? launchEnvOverride,
        string? initialPrompt,
        string? policyRefreshDelta,
        Guid? resumeSessionId,
        bool retryContinuity,
        bool automatic,
        CancellationToken ct,
        Guid? compactionRecoveryId = null,
        SupervisedFreshReservation? supervisedFresh = null,
        CapacityStartAdmission? capacityAdmission = null,
        NativeMissingRequest nativeMissingRequest = NativeMissingRequest.None,
        bool acceptUnverifiedRunner = false,
        bool waitForOldProcess = false)
    {
        var expectedAgentVersion = agent.UpdatedAt;
        if (string.IsNullOrWhiteSpace(agent.WorkingDirectory))
            throw new ConflictException($"Agent '{agent.Name}' has no working directory to start a session in.");

        // Canonicalise to a native OS path. Working directories are often stored with forward slashes
        // (e.g. "C:/src/foo"); ConPTY resolves a bare exe (cl.bat) against the cwd, and a non-native
        // path breaks that lookup ("cannot find the file specified"). The card flow dodges this by
        // running in a worktree path that's already backslashed.
        var cwd = Path.GetFullPath(agent.WorkingDirectory);
        if (!Directory.Exists(cwd))
            throw new ConflictException($"Agent '{agent.Name}' working directory does not exist: {cwd}");

        var composition = await _launchComposer.ComposeForAgentAsync(agent, ct);
        var profileKind = await _launchComposer.PeekProfileKindAsync(agent, ct);
        var isClaudeCode = profileKind == AgentKind.ClaudeCode;
        var resolved = await AgentLaunchResolution.ResolveForAgentAsync(
            agent,
            _agentRegistry,
            _launchResolver,
            new AgentLaunchOptions(
                Cols: 120,
                Rows: 30,
                ExtraArgs: composition.ExtraArgs,
                GrokRulesPayload: composition.GrokRulesPayload,
                CommandLineBudgetChars: composition.CommandLineBudgetChars,
                ExtraEnv: composition.ExtraEnv,
                LaunchEnvOverride: launchEnvOverride),
            // ModelTier deliberately omitted (CARD-0246): ResolveForAgentAsync itself fills it from
            // agent.ModelLevel ONLY when agent.ModelId is blank (AgentTuiLaunchResolver.cs:51-55) -
            // passing agent.ModelLevel here unconditionally short-circuited that null-coalesce and
            // made a pinned exact ModelId launch on its tier alias instead.
            ct,
            _apiKeyEnvResolver);
        var spec = resolved.Spec;
        var definitionName = spec.DefinitionName;
        var isStandingSpecialist = StandingSpecialistSeatPolicy.IsCheck(agent, _delegationSettings);
        // The hard launch policy follows the TYPED relation only, never the configured slug.
        // The slug is a compatibility discovery path (CARD-0415: keep logical ownership typed,
        // do not detect seats by name), so an ordinary agent that merely carries the interpreters
        // name is a lookalike: it stays ordinary instead of being refused a start for not holding
        // a contract it was never provisioned with. A renamed real seat keeps its typed relation
        // and stays protected. The softer specialist behaviours below still follow the slug,
        // exactly as they did before this policy existed.
        var isProvisionedSeat = StandingSpecialistSeatPolicy.IsCheck(agent);
        if (isProvisionedSeat)
            spec = CheckSpecialistLaunchPolicy.Apply(spec,
                CheckInterpreterProvisioner.Spec(_delegationSettings) with { WorkingDirectory = agent.WorkingDirectory }, agent.SessionBackend);
        // Distill and Diagnose have no typed Check ownership. Match their standing
        // contracts as well as their configured names, including on supervised starts.
        else if (spec.Kind == AgentKind.ClaudeCode && agent.AlwaysOn && !agent.IsPoolDelegate
            && ((agent.Slug == DiagnoseProvisioner.Slug(_delegationSettings) && agent.SystemPromptAppend == Diagnosis.Contract)
                || (agent.Slug == OutputDistillerProvisioner.Slug(_delegationSettings) && agent.SystemPromptAppend == OutputDistillation.Contract)))
            spec = StandingSpecialistProvisioner.DenyClaudeTools(spec, agent.WorkingDirectory);
        var specialistLaunchEvidence = isProvisionedSeat
            ? SpecialistExecutionEvidenceReader.CaptureLaunch(spec, agent.WorkingDirectory) : null;
        GrokLaunchArgs.EnsureWindowsRulesArgv(spec.Args, spec.Kind, agent.SessionBackend, spec.Env, $"Agent '{agent.Name}'");

        // Bootstrap/restart notes ride on every launch of a preamble-configured agent; the launch
        // path picks FreshBody for explicit creation and ResumeBody for strict resume.
        //
        // Except the standing check interpreter. The gate here is "has a SystemPromptAppend", which
        // when these notes were written meant "has a channel preamble" — CARD-0047 then started
        // using the same field for a standing CONTRACT. Both note bodies order a workspace ritual
        // (read CLAUDE.md, SOUL.md, MEMORY.md, today's memory log), and the specialist has no
        // CLAUDE.md in its scratch directory and a deny-all PreToolUse hook that would refuse the
        // reads anyway. It is an impossible instruction, and obeying it costs a turn of the agent
        // explaining that. Its whole contract already rides --append-system-prompt.
        var notes = isClaudeCode
                && !isStandingSpecialist
                && !string.IsNullOrWhiteSpace(agent.SystemPromptAppend)
            ? new LaunchNotes(ChannelPreamble.BootstrapBody, ChannelPreamble.RestartResumeBody)
            : null;
        if (!isStandingSpecialist && !string.IsNullOrWhiteSpace(policyRefreshDelta))
        {
            // CARD-0334: an orchestrator seat without a channel preamble must still be told
            // why it was relaunched. Resume body is the policy note regardless of preamble;
            // an explicit Fresh request keeps BootstrapBody when one was already composed.
            var policyBody = ChannelPreamble.PolicyRefreshResumeBody(policyRefreshDelta);
            notes = new LaunchNotes(
                FreshBody: notes?.FreshBody ?? ChannelPreamble.BootstrapBody,
                ResumeBody: policyBody);
        }

        _phoneHome?.RefuseUnsupportedStart(
            agent,
            cardStart: false,
            delegatedTask: false,
            worktree: false,
            sourceLanding: false,
            onAgent: false,
            backend: agent.SessionBackend,
            kind: spec.Kind,
            customWrapper: null,
            remoteControl: remoteControlName is not null);
        if (_phoneHome?.IsRunnerBound(agent) == true)
            spec = _phoneHome.Project(spec, agent);
        else if (_verifyExecutablesOnServer)
            AgentExecutableResolver.Default.EnsureSpawnable(spec.Exe);
        else
            _logger.LogDebug(
                "Leaving executable {Exe} for the runner to spawn; SessionRunner:VerifyExecutablesOnServer is false.",
                spec.Exe);

        if (agent.SessionBackend == SessionBackend.Herdr)
        {
            var probe = new AgentSession
            {
                CardId = null,
                DefinitionName = definitionName,
                AgentKind = spec.Kind,
                SpecialistLaunchEvidenceJson = specialistLaunchEvidence,
            };
            spec = spec with { Herdr = await _herdr.ResolveLaunchOptionsAsync(probe, agent, ct) };
        }

        AgentSession? previous = null;
        if (!fresh)
            previous = await FindResumableSessionAsync(agent, spec.Kind, cwd, resumeSessionId, ct);
        var chosenSessionId = previous?.Id ?? Guid.NewGuid();

        var expectedPointer = agent.PersistentSessionId;
        var expectedGeneration = previous?.StartedAt;
        var sourceId = Guid.TryParse(expectedPointer, out var source) ? source : (Guid?)null;
        // Include a Fresh target before it exists: its queue lock bridges commit to enqueue,
        // preventing a later Start from reserving it before this worker owns the launch.
        var involved = new[] { sourceId, chosenSessionId }.OfType<Guid>().Distinct().Order().ToArray();
        if ((resumeSessionId is not null || supervisedFresh is not null) && _sessionRunner is null)
            throw new ServiceUnavailableException("Runner liveness cannot be verified.", "standing_resume_runner_unavailable");
        if (_sessionRunner is not null && involved.Length > 0)
        {
            IReadOnlyList<SessionRunnerSessionDto> processes;
            try { processes = await _sessionRunner.ListAsync(ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested && new RestartFailurePolicy().Classify(ex) == RestartFailureKind.Infrastructure)
            {
                throw new ServiceUnavailableException("Runner liveness is unavailable; refresh and retry.", "standing_resume_runner_unavailable", ex);
            }
            if (processes.Any(p => involved.Contains(p.SessionId) && p.Status != "Exited" && p.ExitCode is null && p.ExitSignal is not > 0))
                throw new ConflictException("An involved conversation still has a live runner process.", "standing_resume_target_active");
        }
        // After the list, so that a silent runner or a live process is named as such and not as a placement problem.
        await PreflightNamedPlacementAsync(agent, spec, chosenSessionId, waitForOldProcess, ct);
        var earlier = await ListEarlierAsync(agent, ct);
        // The locked recheck below decides the same. Here it keeps automatic recovery from waiting for a silent
        // runner whose conversation it may not replace anyway.
        if (supervisedFresh is not null
            && await _store.FindSessionUntrackedAsync(supervisedFresh.SessionId, ct) is { } supervised)
            await RequireSameRunnerAsync(agent, supervised, spec.Kind, cwd, ct);
        EarlierSession? unverified;
        try
        {
            unverified = await RequireEarlierGoneAsync(agent, earlier, previous?.Id, StartCall(agent,
                resumeSessionId is { } selected ? $"\"resumeSessionId\":\"{selected:D}\"" : "\"fresh\":true", acceptUnverifiedRunner), ct);
        }
        catch (ConflictException ex) when (ex.Code == EarlierSessionGuard.UnverifiedCode
            && !fresh && resumeSessionId is null && !agent.IsPoolDelegate)
        {
            // Waiting cannot help, so an unselected start becomes the ordinary durable decision and no retry loop.
            await new StandingContinuityState(_continuity, _work, _timeProvider).HoldAsync(
                agent.Id, sourceId, StandingContinuityReason.TargetIncompatible, ex.Message, ct);
            throw new ConflictException(ex.Message, StandingContinuityState.HeldCode);
        }
        // Coordinate with delivery before taking the short database reservation. These are the
        // same singleton queue locks that guard stamping and typing, in deterministic order.
        var queueLocks = involved.Select(id => _agentSessionService.MessageQueue.GetLock(id)).ToArray();
        var acquired = 0;
        try
        {
            foreach (var queueLock in queueLocks) { await queueLock.WaitAsync(ct); acquired++; }
            await using var reservation = await _work.BeginAsync(ct, joinExisting: false);
            // A fresh Check conversation can move assignments. Reserve them before the
            // sessions so a deferred settlement can finish while we wait for its task.
            var movingCheck = previous is null && sourceId.HasValue && isStandingSpecialist;
            var reserved = movingCheck ? await _store.ListInFlightTaskIdsAsync(agent.Id, sourceId!.Value, ct) : [];
            foreach (var taskId in reserved)
                await _rowLocks.LockForNoKeyUpdateAsync<AgentTask>(taskId, ct);
            // Sessions before the agent. Launch-failure cleanup of one of these conversations
            // already holds that order; the agent lock first deadlocks it (40P01, CARD-1190).
            foreach (var id in involved)
                await _store.LockSessionAsync(id, ct);
            await LockAgentAsync(agent.Id, ct);
            await _store.ReloadAsync(agent, ct);
            if (agent.PersistentSessionId != expectedPointer)
                throw new ConflictException("The current conversation changed; refresh and retry.", "standing_resume_current_changed");
            // The runner answered for one generation; a later one is a new question.
            if (sourceId != previous?.Id && earlier.Find(s => s.Id == sourceId) is { } asked
                && await _store.ReadSessionStartedAtAsync(asked.Id, ct) != asked.StartedAt)
                throw new EarlierSessionConflictException("The current conversation changed; refresh and retry.", "standing_resume_current_changed");
            if (supervisedFresh is not null && sourceId != supervisedFresh.SessionId)
                throw new ConflictException("The supervised conversation changed.", "standing_resume_current_changed");
            if (previous is not null && previous.Id != sourceId && _launchQueue.Owns(previous.Id))
                throw new ConflictException("A launch still owns the selected conversation.", "standing_resume_target_active");
            if (await HasLiveSessionAsync(agent, ct) || involved.Any(id => _launchQueue.Owns(id)))
            {
                if (!fresh && previous?.Id == sourceId) return (previous!.Id, null);
                throw new ConflictException("A conversation launch already owns this agent.", "standing_resume_current_active");
            }
            if (agent.UpdatedAt != expectedAgentVersion)
                throw new ConflictException("Agent settings or intent changed during preflight.", "standing_resume_current_changed");
            // CARD-0167 S3 repair 2 (Review 6c08cd4b R1): a start or resume of a pool row is a
            // launch, so its provider-projection stamp is rewritten from the map THIS spec was
            // resolved from (the funnel's one read), for the kind it launches as. Set after the
            // reservation's reload so both arms below save it with the session row. Names, the URL
            // and the {{key:NAME}} placeholder only, never a value.
            if (agent.IsPoolDelegate)
            {
                agent.PoolClaudeEffort = spec.Kind == AgentKind.ClaudeCode
                    ? ClaudeLaunchArgs.ReadLaunchEffort(spec.Args) : null;
                agent.PoolProviderProjectionJson = ProviderEndpointLayers.PoolFingerprint(
                    spec.Kind,
                    resolved.ProjectProviderEndpoints,
                    agent.ProviderEndpointMode,
                    ProviderEndpoint.Parse(agent.ProviderEndpointJson));
            }
            var intent = await GetOrCreateSupervisionStateAsync(agent.Id, ct);
            if (!_store.IsAdded(intent)) await _store.ReloadAsync(intent, ct);
            if (automatic && (intent.Suspended || intent.LivenessLatchedAt is not null))
                throw new ConflictException("Start was superseded by operator intent.", "standing_start_intent_revoked");
            if (intent.HerdrFailureHeldAt is not null)
                throw new ConflictException("Herdr recovery requires its explicit reset.", IHerdrLane.HeldCode);
            if (intent.ContinuityHeldAt is not null && !fresh && resumeSessionId is null && !retryContinuity)
                throw new ConflictException("Conversation recovery needs a decision.", StandingContinuityState.HeldCode);
            // CARD-2685: the guard. A Fresh request that no longer matches keeps the ordinary Fresh rules.
            var nativeMissing = nativeMissingRequest != NativeMissingRequest.None && IsNativeMissingHold(intent, agent.PersistentSessionId);
            if (nativeMissingRequest == NativeMissingRequest.Plain && !nativeMissing)
                throw new ConflictException("The conversation hold changed; refresh and retry.", "standing_resume_current_changed");
            if (await ResolveStartCardAsync(agent, ct) is not null)
                throw new ConflictException("Card work became pending.", "standing_resume_card_work_pending");
            if (supervisedFresh is not null)
            {
                var captured = await _store.FindSessionUntrackedAsync(supervisedFresh.SessionId, ct);
                if (captured is null || captured.StartedAt != supervisedFresh.StartedAt)
                    throw new ConflictException("The supervised generation changed.", "standing_resume_current_changed");
                if (!_restartEscalation.CanReserve(agent, intent, captured, spec.Kind)
                    || await _store.BlocksAutomaticRestartAsync(agent.Id, ct))
                    throw new ConflictException("Automatic fresh recovery is no longer eligible.", "standing_automatic_fresh_ineligible");
                var ownership = new StandingSessionOwnership(_ownership);
                await ownership.RequireAsync(agent, captured, ct);
                if (ownership.Refusal(agent, captured, spec.Kind, cwd) is { } sourceRefusal)
                    throw new ConflictException("The supervised conversation is incompatible.", sourceRefusal);
                await RequireSameRunnerAsync(agent, captured, spec.Kind, cwd, ct);
                if (_landBoundary is not null)
                    await _landBoundary.ReachedAsync("capacity-start-before-precheck", agent.Id, supervisedFresh.SessionId, ct);
                var wait = await _store.FindOpenCapacityWaitAsync(agent.Id, ct);
                var freshAdmission = supervisedFresh.Admission;
                if (wait is not null || freshAdmission is not null)
                {
                    if (wait is null || freshAdmission is null || wait.ExecutionKind != spec.Kind)
                        throw new ConflictException(
                            "Automatic fresh recovery needs its admitted capacity grant.",
                            "standing_automatic_fresh_capacity_required");
                    if (wait.ActionKey != freshAdmission.ActionKey
                        || !(CapacityRecoveryPolicy.IsGrantCandidate(wait) || wait.State == CapacityRecoveryWaitState.ActionPending))
                        throw new ConflictException(
                            "The capacity grant moved before the start.",
                            "capacity_consume_refused");
                    var grant = await _store.FindProviderUntrackedAsync(wait.ExecutionKind, ct);
                    if (grant is null || grant.GrantedWaitId != wait.Id || grant.GrantedActionKey != wait.ActionKey)
                        throw new ConflictException(
                            "The capacity grant moved before the start.",
                            "capacity_consume_refused");
                }
            }
            if (previous is not null)
            {
                await _store.ReloadAsync(previous, ct);
                if (previous.StartedAt != expectedGeneration)
                    throw new ConflictException("The target generation changed.", "standing_resume_target_active");
                await new StandingSessionOwnership(_ownership).RequireAsync(agent, previous, ct);
                if (new StandingSessionOwnership(_ownership).Refusal(agent, previous, spec.Kind, cwd) is { } refusal)
                    throw new ConflictException("The selected conversation cannot be resumed.", refusal);
                await RequireSameRunnerAsync(agent, previous, spec.Kind, cwd, ct);
            }
            var switching = sourceId is not null && sourceId != chosenSessionId;
            var pending = new List<SessionQueuedMessage>();
            var leftBehind = new List<Guid>();
            NativeMissingStart? started = null;
            if ((resumeSessionId is not null || supervisedFresh is not null) && await _store.HasInFlightWorkAsync(
                agent.Id, involved, supervisedFresh is not null, ct))
                throw new ConflictException("Settle execution assignments before selecting history.", "standing_resume_work_in_flight");
            if (switching)
            {
                pending = await _store.ListPendingSwitchMessagesAsync(sourceId!.Value, ct);
                pending.RemoveAll(LaunchNote.IsNote); // CARD-2800: neither blocks nor moves; canceled when the start is accepted.
                // A lost Input reply leaves a charged attempt Sent without a verdict.
                // Keep it on the source conversation until recovery resolves it.
                var unresolvedSentIds = await _store.ListUnresolvedSentIdsAsync(sourceId.Value, ct);
                leftBehind = pending.Where(m => !StandingQueueSwitchPolicy.NeverAttempted(m)).Select(m => m.Id).Concat(unresolvedSentIds).ToList();
                // CARD-2685: the held source can never confirm uncertain input. It stays there untouched.
                if (nativeMissing)
                    pending = pending.Where(StandingQueueSwitchPolicy.NeverAttempted).ToList();
                else if (leftBehind.Count > 0)
                    throw new ConflictException(
                        "Resolve attempted pending input and any unconfirmed Sent input before switching. "
                        + $"Blocking message ids [{string.Join(", ", leftBehind)}] "
                        + $"in GET /api/sessions/{sourceId}/messages before switching. "
                        + $"For each unconfirmed Sent id, an operator must POST /api/sessions/{sourceId}/messages/{{messageId}}/abandon "
                        + "with X-Antiphon-Operator-Token and a JSON reason. It may already have been delivered; abandonment does not recall it. "
                        + $"For Pending ids use ordinary DELETE /api/sessions/{sourceId}/messages/{{messageId}}.",
                        "standing_resume_delivery_pending");
                if (supervisedFresh is not null && pending.Any(m => !_restartEscalation.CanTransfer(m)))
                    throw new ConflictException($"Resolve producer-bound pending input in GET /api/sessions/{sourceId}/messages before automatic recovery.", "standing_resume_delivery_pending");
                if (pending.Count > 0)
                {
                    var sourceSession = await _store.RequireSessionUntrackedAsync(sourceId!.Value, ct);
                    await new StandingSessionOwnership(_ownership).RequireAsync(agent, sourceSession, ct);
                }
            }

            if (previous is not null)
            {
                GrokRulesLaunchValidation.Validate(spec with { Backend = agent.SessionBackend }, _grokRulesSettings);
                GrokRulesRefreshService.PreflightResume(previous, spec.GrokRulesPayload);
                var resumeNow = UtcNow();
                var priorGeneration = previous.StartedAt;
                previous.DefinitionName = definitionName;
                previous.Status = SessionStatus.Starting;
                previous.StartedAt = SessionGeneration.Next(priorGeneration, resumeNow);
                previous.LastSeenAt = resumeNow;
                previous.EndedAt = null;
                previous.ExitCode = null;
                previous.ExitSignal = null;
                previous.ExitStopIntentJson = null;
                previous.FailureReason = null;
                previous.HerdrSupervisionFailureKind = null;
                previous.RestartFailureKind = null;
                previous.InteractiveLaunchCompletedAt = null;
                previous.StandingAgentId ??= agent.Id;
                // A resume is a new life of this row. Leaving the kill's PolicyRefresh (or a
                // crash's ProcessExit) stamped would make SessionTermination.Record a no-op on
                // the next close — first-writer-wins would never record the real closer.
                previous.TerminationSource = SessionTerminationSource.Unknown;
                previous.DelegationTokenHash = composition.DelegationTokenHash;
                previous.TuiProfileRevisionId = resolved.ProfileRevisionId;
                previous.EffectiveModelId = resolved.EffectiveModelId;
                // A resume is a LAUNCH — the args are rebuilt per invocation, so the resumed process
                // carries whatever the repo says today. Restamping is what keeps the badge honest:
                // leaving the old stamp would keep flagging drift the resume just resolved.
                previous.ComposedBundleStamp = composition.ComposedStamp;
                previous.InstructionFileStamp = composition.InstructionFileStamp;
                previous.OrchestratorInstructionsVersion = composition.OrchestratorInstructionsVersion;
                // CARD-0186: a PATCH that changed the agent's lane takes effect on the next
                // crash-restart rather than being silently ignored for the life of this row.
                previous.SessionBackend = agent.SessionBackend;
                if (capacityAdmission is { } resumeAdmission)
                    previous.CapacityRecoveryActionKey = resumeAdmission.ActionKey;
                if (compactionRecoveryId is Guid recoveryId)
                    await ReserveCompactionResumeAsync(agent, previous, recoveryId, priorGeneration, ct);
                await _work.SaveAsync(ct);

                await AcceptAsync(previous);
                var acceptedGeneration = previous.StartedAt;
                await ConsumeAdmittedStartAsync(previous);
                await CommitOrEnqueueAsync(previous, acceptedGeneration, resume: true);
                return (previous.Id, null);
            }

            var drainingRunner = _phoneHome?.BoundRunnerId(agent);
            if (drainingRunner is not null && _runnerDirectory is not null)
            {
                try
                {
                    _runnerDirectory.ResolveForNewWork(drainingRunner);
                }
                catch (ServiceUnavailableException ex) when (ex.Code is PhoneHomeProblemTypes.RunnerDraining
                    or PhoneHomeProblemTypes.RunnerRetired)
                {
                    throw new ConflictException(ex.Message, ex.Code);
                }
            }

            var now = UtcNow();
            var session = new AgentSession
            {
                Id = chosenSessionId,
                StandingAgentId = agent.IsPoolDelegate ? null : agent.Id,
                CardId = null,
                WorktreeId = null,
                DefinitionName = definitionName,
                AgentKind = spec.Kind,
                SpecialistLaunchEvidenceJson = specialistLaunchEvidence,
                // CARD-0160: snapshot the agent's backend at creation — a later PATCH must not rewrite
                // how THIS session was launched.
                SessionBackend = agent.SessionBackend,
                Status = SessionStatus.Starting,
                Cwd = cwd,
                Cols = 120,
                Rows = 30,
                CreatedAt = now,
                StartedAt = now,
                LastSeenAt = now,
                CapacityRecoveryActionKey = capacityAdmission?.ActionKey,
                DelegationTokenHash = composition.DelegationTokenHash,
                TuiProfileRevisionId = resolved.ProfileRevisionId,
                EffectiveModelId = resolved.EffectiveModelId,
                ComposedBundleStamp = composition.ComposedStamp,
                InstructionFileStamp = composition.InstructionFileStamp,
                OrchestratorInstructionsVersion = composition.OrchestratorInstructionsVersion,
                RunnerId = _phoneHome?.BoundRunnerId(agent),
                RunnerStoreId = _phoneHome?.BoundRunnerId(agent) is { } boundRunner
                    ? await ResolvePhoneHomeStoreIdAsync(boundRunner, ct) : null,
                RunnerCwd = _phoneHome?.BoundRunnerId(agent) is { } boundWorkspace
                    ? _phoneHome.RunnerWorkspaceFor(boundWorkspace) : null,
            };
            _store.AddSession(session);
            await _work.SaveAsync(ct);

            // A NEW session id strands any messages still queued on the previous conversation's session
            // (explicit Fresh, or an unsupported native-resume kind). Carry the
            // pending ones over so they deliver into the new conversation instead of vanishing.
            if (Guid.TryParse(agent.PersistentSessionId, out var previousSessionId)
                && previousSessionId != session.Id)
            {
                // Same follow-through for in-flight tasks: OnTurnEndAsync looks up the open task by
                // AgentSessionId of the session that just ended the turn. Leaving Dispatched/Working
                // rows on the previous id is how CARD-0079's check interpreter answered on the new
                // session and never settled (the occupancy lock then blocked every later check).
                var active = movingCheck ? await _store.ListInFlightTaskIdsAsync(agent.Id, previousSessionId, ct) : [];
                if (active.Except(reserved).Any())
                    throw new ConflictException("Check assignments changed during start. Retry.", "standing_resume_work_in_flight");
                var remapped = active.Count == 0 ? 0 : await _sets.UpdateAsync<AgentTask>(
                    t => active.Contains(t.Id),
                    [ColumnValue<AgentTask>.Of(t => t.AgentSessionId, (Guid?)session.Id)], ct);
                if (remapped > 0)
                    _logger.LogInformation(
                        "Agent {AgentName}: re-pointed {Count} in-flight task(s) from session {Previous} to new session {New}",
                        agent.Name, remapped, previousSessionId, session.Id);

                // CARD-0224 D3: an explicit Fresh new-row launch still targets
                // the agent's last pane. Capture the previous id NOW — PersistentSessionId is
                // overwritten to the new row after this method returns, before the queued launch
                // runs. Never set on the resume arm (same id) or on card spawns.
                if (agent.SessionBackend == SessionBackend.Herdr)
                {
                    spec = spec with { Herdr = _herdr.ReusePaneOf(spec.Herdr, previousSessionId) };
                }
            }

            if (initialPrompt is null && !string.IsNullOrWhiteSpace(agent.Details))
            {
                // CARD-0283: Details is standing-job metadata (CLAUDE.md), not a first prompt. A caller
                // that stuffed a task into Details and then started has done the gym-stat-weightsteps
                // shape — Running with an empty transcript, no error. Say so in the log rather than
                // silently matching a healthy idle AlwaysOn / UI Start.
                _logger.LogInformation(
                    "Cardless start of {AgentName} ({AgentId}): Details is not delivered as a prompt. "
                    + "Session {SessionId} stays idle until POST /api/sessions/{{id}}/messages or StartAgentRequest.Prompt",
                    agent.Name, agent.Id, session.Id);
            }

            await AcceptAsync(session);
            await ConsumeAdmittedStartAsync(session);
            await CommitOrEnqueueAsync(session, session.StartedAt, resume: false);
            return (session.Id, started);

            async Task ConsumeAdmittedStartAsync(AgentSession accepted)
            {
                if (capacityAdmission is not { } spend)
                    return;
                if (_landBoundary is not null)
                    await _landBoundary.ReachedAsync("capacity-start-before-consume", agent.Id, accepted.Id, ct);
                if (_capacityRecovery is null)
                    throw new InvalidOperationException("Capacity start has no recovery service.");
                // The provider update inside this call is the last command before COMMIT.
                var consumed = await _capacityRecovery.RedeemOnAsync(
                    _capacityStore, spend.WaitId, spend.ActionKey, spend.Kind, CapacityRedemptionPath.Start, ct,
                    consume: true,
                    receipt: CapacityConsumeReceipt.Admitted,
                    stampSessionId: accepted.Id,
                    stampSessionStartedAt: accepted.StartedAt);
                if (!consumed.Ok)
                    throw new ConflictException("The capacity grant was not consumed.", "capacity_consume_refused");
            }

            async Task CommitOrEnqueueAsync(AgentSession accepted, DateTime acceptedGeneration, bool resume)
            {
                try
                {
                    await reservation.CommitAsync(ct);
                }
                catch (Exception commitEx) when (capacityAdmission is not null)
                {
                    // An ungated start has no consume to reconcile. A throw after its commit
                    // still counts as a failed admission, which the streak pin requires.
                    await RecoverLostCommitAsync(commitEx, accepted, acceptedGeneration, resume);
                    return;
                }

                EnqueueAccepted(accepted.Id, acceptedGeneration, resume);
            }

            async Task RecoverLostCommitAsync(
                Exception commitEx, AgentSession accepted, DateTime acceptedGeneration, bool resume)
            {
                // Release the reservation's agent lock before the reread takes it, or the
                // in-doubt stand-in and this read deadlock on the same row.
                try
                {
                    await reservation.DisposeAsync();
                }
                catch (Exception disposeEx)
                {
                    _logger.LogWarning(disposeEx,
                        "Supervisor start reservation dispose failed after a lost commit acknowledgement for session {SessionId}",
                        accepted.Id);
                }

                _work.Discard();
                if (_scopeFactory is null)
                {
                    _logger.LogWarning(commitEx,
                        "Supervisor start commit acknowledgement was lost and no scope factory is registered for agent {AgentId}",
                        agent.Id);
                    ExceptionDispatchInfo.Capture(commitEx).Throw();
                    return;
                }

                bool committed;
                try
                {
                    committed = await RereadCommittedStartAsync(agent.Id, accepted.Id, acceptedGeneration, ct);
                }
                catch (Exception rereadEx)
                {
                    _logger.LogWarning(rereadEx,
                        "Supervisor start commit reread failed for agent {AgentId} session {SessionId}",
                        agent.Id, accepted.Id);
                    ExceptionDispatchInfo.Capture(commitEx).Throw();
                    return;
                }

                if (!committed)
                {
                    ExceptionDispatchInfo.Capture(commitEx).Throw();
                    return;
                }
                EnqueueAccepted(accepted.Id, acceptedGeneration, resume);
            }

            void EnqueueAccepted(Guid sessionId, DateTime acceptedGeneration, bool resume) =>
                _launchQueue.EnqueueInteractiveSession(
                    sessionId, agent.Id, acceptedGeneration, spec, remoteControlName, resume: resume, notes: notes,
                    initialPrompt: initialPrompt);

            async Task AcceptAsync(AgentSession accepted)
            {
                if (capacityAdmission is { } acceptedAdmission)
                    intent.CapacityRecoveryActionKey = acceptedAdmission.ActionKey;
                if (unverified is not null)
                    await _agentSessionService.OweStopAsync(unverified, ct);
                if (switching)
                {
                    // CARD-2800: the launch note of the conversation that is left. Its verdict stays as it is.
                    var canceled = await _sets.UpdateAsync(LaunchNote.IsOpenOn(sourceId!.Value),
                        [ColumnValue<SessionQueuedMessage>.Of(m => m.Status, QueuedMessageStatus.Canceled),
                            ColumnValue<SessionQueuedMessage>.Of(m => m.CanceledAt, (DateTime?)UtcNow())], ct);
                    if (canceled > 0)
                        _logger.LogInformation(
                            "Agent {AgentName}: canceled the open launch note of session {Previous}; session {New} gets its own",
                            agent.Name, sourceId, accepted.Id);
                }
                if (pending.Count > 0)
                {
                    var sequence = await _store.MaxMessageSequenceAsync(accepted.Id, ct);
                    foreach (var message in pending)
                    {
                        message.AgentSessionId = accepted.Id;
                        message.Sequence = ++sequence;
                        // The withhold belonged to the old session. The new conversation records its own.
                        message.WithholdCount = 0;
                        message.FirstWithheldAt = null;
                        message.LastWithheldAt = null;
                        message.LastWithholdReason = null;
                    }
                }
                agent.PersistentSessionId = accepted.Id.ToString("D");
                agent.Status = AgentStatus.Running;
                agent.CurrentCardId = null;
                agent.UpdatedAt = UtcNow();
                if (nativeMissing)
                    started = new NativeMissingStart(
                        $"New conversation {accepted.Id:D} on this agent: the provider could not find conversation {expectedPointer} "
                        + $"(NativeSessionMissing, held {intent.ContinuityHeldAt!.Value:O}). Moved {pending.Count} pending message(s) in order. "
                        + $"Left on {expectedPointer}, not resent and not deleted: unconfirmed "
                        + (leftBehind.Count == 0 ? "none." : $"[{string.Join(", ", leftBehind)}]."),
                        Guid.NewGuid());
                StandingContinuityState.Clear(intent);
                if (supervisedFresh is not null)
                {
                    intent.AutomaticFreshConsumed = true;
                    intent.NextRestartAt = null;
                    var queues = pending.Count == 0
                        ? "none"
                        : string.Join(",", pending.Select(message => message.Id.ToString("D")));
                    _store.AddIncident(new AgentIncident
                    {
                        Id = Guid.NewGuid(),
                        AgentId = agent.Id,
                        SessionId = accepted.Id,
                        Kind = AgentIncidentKind.StandingAutomaticFreshStarted,
                        Severity = AlertSeverity.Warning,
                        CreatedAt = UtcNow(),
                        Message = ColumnText.Clip(
                            $"StandingAutomaticFreshStarted agent {agent.Id:D} old {supervisedFresh.SessionId:D} new {accepted.Id:D} count {intent.AutomaticResumeFailures} threshold {_restartEscalation.AutomaticFreshAfterResumeFailures} reason repeated-resume queues {queues}; fresh launch queued; prior conversation retained.",
                            AgentIncident.MessageMaxLength),
                    });
                }
                if (!automatic)
                {
                    intent.ContinuityResumeFailures = 0;
                    new RestartFailurePolicy().ResetAutomaticEpisode(intent);
                    await ClearSupervisionLatchAsync(agent, ct);
                }
                else if (previous is not null && accepted.Id == sourceId
                    && accepted.StandingAgentId == agent.Id && _restartEscalation.EligibleAgent(agent)
                    && compactionRecoveryId is null && spec.Kind is AgentKind.ClaudeCode or AgentKind.Grok)
                {
                    // The marker commits with the accepted generation, never during preflight.
                    intent.LastAutomaticResumeSessionId = accepted.Id;
                    intent.LastAutomaticResumeStartedAt = accepted.StartedAt;
                }
                if (compactionRecoveryId is null
                    && (fresh || resumeSessionId is not null || retryContinuity || spec.Kind is not (AgentKind.ClaudeCode or AgentKind.Grok)))
                    _store.AddIncident(new AgentIncident
                    {
                        Id = started?.IncidentId ?? Guid.NewGuid(),
                        AgentId = agent.Id,
                        SessionId = accepted.Id,
                        Kind = fresh ? AgentIncidentKind.StandingFreshSelected
                            : resumeSessionId is not null || retryContinuity ? AgentIncidentKind.StandingResumeSelected : AgentIncidentKind.ResumeUnsupported,
                        Severity = AlertSeverity.Info,
                        CreatedAt = UtcNow(),
                        Message = ColumnText.Clip(
                            $"Accepted {(supervisedFresh is not null ? "bounded automatic fresh conversation; prior conversation retained" : fresh ? "explicit fresh conversation" : retryContinuity ? "repaired-target retry" : resumeSessionId is not null ? "resume selection" : "new session (native resume unsupported)")}: {expectedPointer ?? "none"} -> {accepted.Id:D}; launch queued."
                            + (unverified is null ? "" : $" The caller accepted that conversation {unverified.Id:D} may still work on runner '{unverified.RunnerId}'; its stop is owed.")
                            + (started is null ? "" : " " + started.Notice),
                            AgentIncident.MessageMaxLength),
                    });
                await _work.SaveAsync(ct);
            }
        }
        finally { for (var i = acquired - 1; i >= 0; i--) queueLocks[i].Release(); }
    }

    private async Task ConsumeCardAdmissionAsync(
        Agent agent, Guid sessionId, CapacityStartAdmission admission, CancellationToken ct)
    {
        if (_capacityRecovery is null)
        {
            _logger.LogWarning(
                "Capacity card start has no recovery service for wait {WaitId} session {SessionId}. The launch stands.",
                admission.WaitId, sessionId);
            return;
        }

        var startedAt = await _store.ReadSessionStartedAtAsync(sessionId, ct);
        try
        {
            if (_landBoundary is not null)
                await _landBoundary.ReachedAsync("capacity-card-before-consume", agent.Id, sessionId, ct);
            var consumed = await _capacityRecovery.ConsumeAdmittedAsync(
                admission.WaitId, admission.ActionKey, admission.Kind, CapacityRedemptionPath.Start, ct,
                stampSessionId: sessionId, stampSessionStartedAt: startedAt);
            if (!consumed.Ok)
            {
                _logger.LogWarning(
                    "Capacity card start consume refused for wait {WaitId} key {ActionKey} session {SessionId}: {Reason}. The launch stands.",
                    admission.WaitId, admission.ActionKey, sessionId, consumed.Reason);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "Capacity card start consume failed for wait {WaitId} key {ActionKey} session {SessionId}. The launch stands.",
                admission.WaitId, admission.ActionKey, sessionId);
        }
    }

    private async Task<bool> RereadCommittedStartAsync(
        Guid agentId, Guid sessionId, DateTime acceptedGeneration, CancellationToken ct)
    {
        await using var scope = _scopeFactory!.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAgentControlStore>();
        var work = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await using var tx = await work.BeginAsync(ct, joinExisting: false);
        var observed = await store.ObserveLostCommitAsync(agentId, sessionId, LostCommitRereadTimeoutSeconds, ct);
        if (observed is null)
            throw new InvalidOperationException("The agent row is gone.");
        var committed = observed.Value.PersistentSessionId == sessionId.ToString("D")
            && SessionGeneration.Equal(observed.Value.StartedAt, acceptedGeneration);
        await tx.CommitAsync(ct);
        return committed;
    }

    public async Task<StandingSessionHistoryDto> GetSessionsAsync(Guid agentId, int take, Guid? before, CancellationToken ct)
    {
        var agent = await _store.FindAgentUntrackedAsync(agentId, ct)
            ?? throw new NotFoundException(nameof(Agent), agentId);
        if (agent.IsPoolDelegate) return new([], null);
        var ownership = new StandingSessionOwnership(_ownership);
        var kind = await _launchComposer.PeekProfileKindAsync(agent, ct) ?? agent.Kind;
        var page = new List<StandingSessionHistoryItemDto>();
        var limit = Math.Clamp(take, 1, 100);
        Guid? next = null;
        DateTime? beforeCreatedAt = null;
        Guid? beforeId = null;
        if (before is { } cursor)
        {
            var boundary = await _store.FindHistoryCursorAsync(agentId, agent.PersistentSessionId, cursor, ct)
                ?? throw new ValidationException("before", "Unknown history cursor.");
            beforeCreatedAt = boundary.CreatedAt;
            beforeId = boundary.Id;
        }
        // Scan bounded batches: contradictory legacy evidence must never leak another owner's history.
        var rows = await _store.ListHistoryAsync(
            agentId, agent.PersistentSessionId, beforeCreatedAt, beforeId, limit * 4 + 1, ct);
        foreach (var session in rows)
        {
            var proof = await ownership.ResolveAsync(session, ct);
            if (proof.Owner != agentId) continue;
            if (page.Count == limit) { next = page[^1].Id; break; }
            var refusal = ownership.Refusal(agent, session, kind, agent.WorkingDirectory)
                ?? (_phoneHome?.RunnerMoveRefusal(agent, session) is null ? null : StandingSessionOwnership.RunnerChangedCode);
            if (_launchQueue.Owns(session.Id)) refusal = "standing_resume_target_active";
            page.Add(new(session.Id, session.CreatedAt, session.EndedAt, session.AgentKind, session.Cwd,
                session.Status, proof.Evidence, refusal is null, refusal));
        }
        if (next is null && rows.Count == limit * 4 + 1) next = rows[^1].Id;
        return new(page, next);
    }

    // CARD-2790. Right after a stop the old process can still sit in the named tab. A person is told so at once and the
    // supervisor tries again, but a single automatic start has no second try, so it waits for a moment.
    private async Task PreflightNamedPlacementAsync(
        Agent agent, AgentLaunchSpec spec, Guid sessionId, bool waitForOldProcess, CancellationToken ct)
    {
        if (agent.SessionBackend != SessionBackend.Herdr)
            return;
        if (_sessionRunner is null)
            return;

        await _herdr.PreflightNamedPlacementAsync(_sessionRunner, spec.Herdr, sessionId, waitForOldProcess, ct);
    }

    private Task<List<EarlierSession>> ListEarlierAsync(Agent agent, CancellationToken ct) =>
        _store.ListRemoteSessionsWithoutEndAsync(
            agent.Id, Guid.TryParse(agent.PersistentSessionId, out var pointer) ? pointer : null, ct);

    // CARD-2787. The resumed conversation itself is left out: its own runner admits one live process per id.
    private Task<EarlierSession?> RequireEarlierGoneAsync(
        Agent agent, IReadOnlyList<EarlierSession> earlier, Guid? resumed, EarlierSessionCall call, CancellationToken ct) =>
        new EarlierSessionGuard(_runnerDirectory, _phoneHome, _store, _agentSessionService, _timeProvider).RequireGoneAsync(
            earlier.Where(s => s.Id != resumed).ToArray(),
            Guid.TryParse(agent.PersistentSessionId, out var pointer) ? pointer : null, call, EarlierRunnerTimeout, ct);

    private static EarlierSessionCall StartCall(Agent agent, string body, bool accept) =>
        new($"POST /api/agents/{agent.Id:D}/start", body, accept);

    /// <summary>One save for the new pointer and the stop that is owed for the conversation it leaves behind.</summary>
    private Task SaveOwingStopAsync(EarlierSession? unverified, CancellationToken ct) =>
        unverified is null ? _work.SaveAsync(ct) : _agentSessionService.OweStopAsync(unverified, ct);

    // The agent's last interactive session is resumable when it is the same session-identity kind
    // (Claude or Grok), ended (Stopped/Failed), and ran in the same working directory — both
    // runners scope conversations per directory, so resuming an id from a different cwd would fail.
    // Codex/OpenCode/Raw always start fresh.
    private async Task<AgentSession?> FindResumableSessionAsync(
        Agent agent, AgentKind kind, string cwd, Guid? selected, CancellationToken ct)
    {
        var supportsNativeResume = kind is AgentKind.ClaudeCode or AgentKind.Grok;
        if (selected is null && string.IsNullOrWhiteSpace(agent.PersistentSessionId))
        {
            if (!agent.IsPoolDelegate && await _store.AnyResumableOwnedHistoryAsync(agent.Id, supportsNativeResume, ct))
            {
                await new StandingContinuityState(_continuity, _work, _timeProvider).HoldAsync(agent.Id, null,
                    StandingContinuityReason.TargetMissing, ct);
                throw new ConflictException("The current pointer is missing but owned history remains. Select history explicitly.", StandingContinuityState.HeldCode);
            }
            return null;
        }
        var previousId = selected ?? (Guid.TryParse(agent.PersistentSessionId, out var parsed) ? parsed : Guid.Empty);
        var previous = await _store.FindSessionAsync(previousId, ct);
        if (selected is null && !supportsNativeResume
            && previous?.AgentKind is not (AgentKind.ClaudeCode or AgentKind.Grok)
            && (previous is not null || !await _store.AnyClaudeOrGrokOwnedHistoryAsync(agent.Id, ct))) return null;
        if (previous is null)
        {
            if (selected is not null) throw new NotFoundException(nameof(AgentSession), previousId);
            await HoldAsync(StandingContinuityReason.TargetMissing);
        }
        try
        {
            await new StandingSessionOwnership(_ownership).RequireAsync(agent, previous!, ct);
            if (new StandingSessionOwnership(_ownership).Refusal(agent, previous!, kind, cwd) is { } refusal)
                throw new ConflictException("The selected conversation is incompatible or active.", refusal);
            await RequireSameRunnerAsync(agent, previous!, kind, cwd, ct);
        }
        catch (ConflictException ex) when (selected is null)
        {
            await HoldAsync(ex.Code is "standing_resume_owner_unproven" or "standing_resume_not_owned"
                ? StandingContinuityReason.OwnershipUnproven : StandingContinuityReason.TargetIncompatible,
                ex.Code == StandingSessionOwnership.RunnerChangedCode ? ex.Message : null);
        }
        return previous;

        async Task HoldAsync(StandingContinuityReason reason, string? detail = null)
        {
            await new StandingContinuityState(_continuity, _work, _timeProvider).HoldAsync(agent.Id,
                previousId == Guid.Empty ? null : previousId, reason, detail, ct);
            throw new ConflictException(detail ?? "Inspect the existing conversation before retrying or starting fresh.", StandingContinuityState.HeldCode);
        }
    }

    // CARD-2781: a resume is routed to the session's recorded runner with the settings of the agent's current one.
    private async Task RequireSameRunnerAsync(Agent agent, AgentSession session, AgentKind kind, string cwd, CancellationToken ct)
    {
        if (_phoneHome?.RunnerMoveRefusal(agent, session) is null)
            return;
        var earlier = await HasConversationOnCurrentRunnerAsync(agent, kind, cwd, ct);
        throw new ConflictException(
            _phoneHome.RunnerMoveRefusal(agent, session, earlier)!, StandingSessionOwnership.RunnerChangedCode);
    }

    // Only wording depends on this, so one bounded batch of recent history is enough.
    private async Task<bool> HasConversationOnCurrentRunnerAsync(Agent agent, AgentKind kind, string cwd, CancellationToken ct)
    {
        var ownership = new StandingSessionOwnership(_ownership);
        foreach (var session in await _store.ListHistoryAsync(agent.Id, agent.PersistentSessionId, null, null, 101, ct))
        {
            if (_phoneHome!.RecordedOnCurrentRunner(agent, session)
                && ownership.Refusal(agent, session, kind, cwd) is null
                && !_launchQueue.Owns(session.Id)
                && (await ownership.ResolveAsync(session, ct)).Owner == agent.Id)
                return true;
        }

        return false;
    }

    /// <summary>
    /// CARD-0213: bind a standing Herdr agent to an operator pane Antiphon did not launch.
    /// Inspect is read-only; the DB row is written Starting before the runner binds anything.
    /// Nothing is typed (no remote-control, no launch note, no queue flush).
    /// </summary>
    public async Task<AgentDetailDto> AttachPaneAsync(Guid agentId, AttachHerdrPaneRequest request, CancellationToken ct,
        WorkspaceAdmissionWaitPolicy admissionWait = WorkspaceAdmissionWaitPolicy.Background)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.PaneId))
            throw new ConflictException("paneId is required.", IHerdrLane.RefusedCode);

        var agent = await LockAgentAsync(agentId, ct);
        if (agent.SessionBackend != SessionBackend.Herdr)
        {
            throw new ConflictException(
                $"Agent '{agent.Name}' is not on the Herdr session backend.",
                IHerdrLane.RefusedCode);
        }

        _herdr.ValidateSessionBackendPairing(SessionBackend.Herdr, agent.Kind);

        if (await HasLiveSessionAsync(agent, ct))
            throw new ConflictException($"Agent '{agent.Name}' already has a live session.", IHerdrLane.SessionActiveCode);

        if (_sessionRunner is null)
            throw new ServiceUnavailableException("Session runner is not configured.", IHerdrLane.UnreachableCode);

        var unverified = await RequireEarlierGoneAsync(agent, await ListEarlierAsync(agent, ct), resumed: null,
            new($"POST /api/agents/{agent.Id:D}/attach-herdr", $"\"paneId\":{JsonSerializer.Serialize(request.PaneId)}",
                request.AcceptUnverifiedRunner), ct);
        var pane = await _herdr.InspectPaneAsync(_sessionRunner, agent.Kind, request.PaneId, ct);

        if (await _store.HasRefOnlyWorkAsync(agent.Id, ct))
            throw new ConflictException("A ref-only task cannot adopt a desktop pane.",
                "ref_only_control_requires_remote_binding");

        var cwd = pane.Cwd is { Length: > 0 } processCwd
            ? Path.GetFullPath(processCwd)
            : Path.GetFullPath(agent.WorkingDirectory);
        var sessionId = pane.NativeSessionId ?? Guid.NewGuid();
        WorkspaceReservationSnapshot? admitted = null;
        if (_workspaceUse is not null)
        {
            var branch = "";
            var repo = string.IsNullOrWhiteSpace(agent.WorkingDirectory) ? cwd : agent.WorkingDirectory;
            var owned = await _store.LatestOwnedWorktreeAsync(agent.Id, ct);
            if (owned is { } hint)
            {
                if (!string.IsNullOrWhiteSpace(hint.WorktreeBranch)) branch = hint.WorktreeBranch;
                if (!string.IsNullOrWhiteSpace(hint.RepoPath)) repo = hint.RepoPath;
                if (!string.IsNullOrWhiteSpace(hint.WorktreePath)
                    && WorkspaceReservationKey.PathsEqual(hint.WorktreePath, cwd))
                    cwd = hint.WorktreePath;
            }

            // CARD-0664 A8: the adopted session owns the row, so its exit, kill or failed attach ends it.
            admitted = await _workspaceUse.RequireConsumerAsync(new WorkspaceReservationCommand(
                WorkspaceReservationKey.For(cwd, branch, repo),
                WorkspaceReservationKind.Launch, null, sessionId), ct, admissionWait);
        }
        AgentSession session;
        var workspaceKey = "none";
        try
        {
            var existing = await _store.FindSessionAsync(sessionId, ct);
            if (existing is not null)
            {
                var owner = await _store.FindAgentByPersistentSessionAsync(sessionId.ToString("D"), ct);
                var ours = (existing.StandingAgentId is null || existing.StandingAgentId == agent.Id)
                    && owner is not null
                    && owner.Id == agent.Id
                    && existing.CardId is null
                    && existing.WorktreeId is null
                    && existing.Status is SessionStatus.Stopped or SessionStatus.Failed
                    && string.Equals(
                        Path.GetFullPath(existing.Cwd), cwd,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                if (ours && !agent.IsPoolDelegate)
                    ours = (await new StandingSessionOwnership(_ownership).ResolveAsync(existing, ct)).Owner == agent.Id;
                if (!ours)
                {
                    var ownerName = existing.CardId is not null
                        ? "a card session"
                        : owner?.Name ?? "another agent";
                    throw new ConflictException(
                        $"session {sessionId:D} is owned by {ownerName}",
                        IHerdrLane.SessionIdTakenCode);
                }

                session = existing;
                session.StandingAgentId ??= agent.IsPoolDelegate ? null : agent.Id;
                var resumeNow = UtcNow();
                session.Status = SessionStatus.Starting;
                // Reattaching the same live process still creates a new stop generation.
                session.StartedAt = SessionGeneration.Next(session.StartedAt, pane.StartTimeUtc ?? resumeNow);
                session.LastSeenAt = resumeNow;
                session.EndedAt = null;
                session.ExitCode = null;
                session.ExitSignal = null;
                session.ExitStopIntentJson = null;
                session.FailureReason = null;
                session.RestartFailureKind = null;
                session.InteractiveLaunchCompletedAt = null;
                session.SessionBackend = SessionBackend.Herdr;
                session.AgentKind = agent.Kind;
                session.Cwd = cwd;
                session.TuiProfileRevisionId = null;
                session.EffectiveModelId = null;
                session.ComposedBundleStamp = null;
                session.InstructionFileStamp = null;
                session.OrchestratorInstructionsVersion = null;
            }
            else
            {
                var definitionName = _agentRegistry.Settings.DefaultDefinition;
                var now = UtcNow();
                session = new AgentSession
                {
                    Id = sessionId,
                    StandingAgentId = agent.IsPoolDelegate ? null : agent.Id,
                    CardId = null,
                    WorktreeId = null,
                    DefinitionName = definitionName,
                    AgentKind = agent.Kind,
                    SessionBackend = SessionBackend.Herdr,
                    Status = SessionStatus.Starting,
                    Cwd = cwd,
                    Cols = 120,
                    Rows = 30,
                    CreatedAt = now,
                    StartedAt = pane.StartTimeUtc ?? now,
                    LastSeenAt = now,
                    TuiProfileRevisionId = null,
                    EffectiveModelId = null,
                    ComposedBundleStamp = null,
                    InstructionFileStamp = null,
                    OrchestratorInstructionsVersion = null,
                };
                _store.AddSession(session);
            }

            // CARD-0167 S3 repair 2 (Review 6c08cd4b R1): an adopted pane's process was launched
            // outside Antiphon, so which provider endpoint it routes through is unknown. A pool row
            // keeps no stamp from an earlier process: it is marked unknown and matches no task.
            if (agent.IsPoolDelegate)
            {
                agent.PoolProviderProjectionJson = ProviderEndpointLayers.UnknownPoolProjection;
                agent.PoolClaudeEffort = null;
            }

            await _work.SaveAsync(ct);

            // "none" unless the lane holds the launch-context resolver (production does not).
            workspaceKey = await _herdr.ResolveAttachWorkspaceKeyAsync(session, agent, ct);
        }
        catch
        {
            // CARD-0664 D-4 shape: a refused adoption releases only its own admission, never the
            // rows of a session it does not own (session_id_taken).
            if (_workspaceUse is not null)
                await _workspaceUse.ReleaseAsync(admitted, CancellationToken.None);
            throw;
        }

        try
        {
            await _herdr.AttachPaneAsync(_sessionRunner, session, pane, workspaceKey, ct);
        }
        catch (Exception ex)
        {
            session.Status = SessionStatus.Failed;
            session.FailureReason = ex is HttpException http && http.Code is { } code ? code : ex.Message;
            session.EndedAt = UtcNow();
            session.LastSeenAt = session.EndedAt.Value;
            SessionTermination.Record(session, SessionTerminationSource.SystemRequest);
            await _work.SaveAsync(CancellationToken.None);
            // CARD-0664 D-6: the adopted session failed; its rows end with it (after the save).
            if (_workspaceUse is not null)
                await _workspaceUse.ReleaseSessionConsumersAsync(sessionId, CancellationToken.None);
            throw;
        }

        session.Status = SessionStatus.Running;
        session.LastSeenAt = UtcNow();
        agent.PersistentSessionId = sessionId.ToString("D");
        agent.Status = AgentStatus.Running;
        agent.UpdatedAt = UtcNow();
        await SaveOwingStopAsync(unverified, ct);

        await ClearSupervisionLatchAsync(agent, ct);
        await _eventBus.PublishToGroupAsync(
            AgentSessionGroups.Session(session.Id),
            "SessionStarted",
            new { sessionId = session.Id, cardId = (Guid?)null },
            ct);
        await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agent.Id), ct);
        if (_workspaceWarning is not null)
            await _workspaceWarning.MaybeRaiseForStandingAgentAsync(agent, session.Id, ct);

        return await _agentService.GetByIdAsync(agent.Id, ct);
    }

    /// <summary>Stops the agent's persistent session (if live) and marks the agent stopped.</summary>
    public async Task<AgentDetailDto> StopAsync(Guid agentId, CancellationToken ct)
    {
        var agent = await LockAgentAsync(agentId, ct);

        if (!agent.IsPoolDelegate)
        {
            // Record human intent before the runner RPC. A launch already queued but not
            // yet started must see the stop even when there is no process to kill yet.
            // Session before agent, same order as launch-failure cleanup. Locking the agent
            // first deadlocks that cleanup (40P01, CARD-1190). The pointer is read without
            // the agent row lock; if it moves before the agent lock lands, retry rather than
            // taking the new session while the agent lock is already held.
            const int maxAttempts = 3;
            for (var attempt = 1; ; attempt++)
            {
                await using var transaction = await _work.BeginAsync(ct, joinExisting: false);
                var pointer = await _store.ReadPersistentSessionIdAsync(agent.Id, ct);
                Guid? lockedSession = null;
                if (Guid.TryParse(pointer, out var sessionToLock))
                {
                    await _store.LockSessionAsync(sessionToLock, ct);
                    lockedSession = sessionToLock;
                }

                var ownerId = agent.StandingSpecialistOwnerId ?? agent.Id;
                await _store.LockAgentUntrackedAsync(ownerId, ct);
                await _store.ReloadAsync(agent, ct);
                if (Guid.TryParse(agent.PersistentSessionId, out var reloadedSession) && reloadedSession != lockedSession)
                {
                    if (attempt == maxAttempts)
                        throw new ConflictException(
                            "The session changed while the stop was taking its locks.",
                            "stop_session_lock_order");
                    continue;
                }

                var intent = await GetOrCreateSupervisionStateAsync(agent.Id, ct);
                if (!intent.Suspended)
                    _store.AddIncident(new AgentIncident
                    {
                        Id = Guid.NewGuid(),
                        AgentId = agent.Id,
                        Kind = AgentIncidentKind.SuspendedByUser,
                        Severity = AlertSeverity.Info,
                        Message = "Stopped by user; always-on supervision suspended until the next manual start.",
                        CreatedAt = UtcNow()
                    });
                intent.Suspended = true;
                intent.NextRestartAt = null;
                intent.UpdatedAt = UtcNow();
                agent.Status = AgentStatus.Stopped;
                agent.UpdatedAt = UtcNow();
                if (lockedSession is Guid stoppingId)
                    await _sets.UpdateAsync<AgentSession>(
                        s => s.Id == stoppingId,
                        [ColumnValue<AgentSession>.Of(x => x.TerminationSource, SessionTerminationSource.OperatorRequest)],
                        ct);
                await _work.SaveAsync(ct);
                await transaction.CommitAsync(ct);
                break;
            }
        }

        if (Guid.TryParse(agent.PersistentSessionId, out var sessionId)
            && await _store.HasLiveSessionAsync(sessionId, LiveSessionStatuses, ct))
        {
            await _agentSessionService.KillAsync(sessionId, SessionTerminationSource.OperatorRequest, ct);
        }

        if (agent.IsPoolDelegate)
        {
            agent.Status = AgentStatus.Stopped;
            agent.UpdatedAt = UtcNow();
        }

        // Deliberate stop of an always-on agent suspends supervision until a manual Start —
        // supervision must never fight a human's explicit intent.
        if (agent.AlwaysOn && agent.IsPoolDelegate)
        {
            var state = await GetOrCreateSupervisionStateAsync(agent.Id, ct);
            if (!state.Suspended)
            {
                state.Suspended = true;
                state.NextRestartAt = null;
                state.UpdatedAt = UtcNow();
                _store.AddIncident(new AgentIncident
                {
                    Id = Guid.NewGuid(),
                    AgentId = agent.Id,
                    Kind = AgentIncidentKind.SuspendedByUser,
                    Severity = AlertSeverity.Info,
                    Message = "Stopped by user; always-on supervision suspended until the next manual start.",
                    CreatedAt = UtcNow(),
                });
            }
        }

        await _work.SaveAsync(ct);
        await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agent.Id), ct);

        return await _agentService.GetByIdAsync(agent.Id, ct);
    }

    private void RecordQuotaOverrideIncident(Agent agent, SubscriptionQuotaVerdict verdict)
    {
        _store.AddIncident(new AgentIncident
        {
            Id = Guid.NewGuid(),
            AgentId = agent.Id,
            Kind = AgentIncidentKind.SubscriptionQuotaOverridden,
            Severity = AlertSeverity.Warning,
            Message = SubscriptionQuotaPolicy.FormatSentence(verdict),
            CreatedAt = UtcNow(),
        });
    }

    private async Task ClearSupervisionLatchAsync(Agent agent, CancellationToken ct)
    {
        var state = await _store.FindSupervisionStateAsync(agent.Id, ct);
        if (state is null
            || (!state.Suspended && state.NextRestartAt is null && state.LivenessLatchedAt is null))
            return;

        var wasSuspended = state.Suspended;
        state.Suspended = false;
        state.NextRestartAt = null;
        state.LivenessLatchedAt = null;
        state.UpdatedAt = UtcNow();
        if (wasSuspended)
        {
            _store.AddIncident(new AgentIncident
            {
                Id = Guid.NewGuid(),
                AgentId = agent.Id,
                Kind = AgentIncidentKind.ResumedByUser,
                Severity = AlertSeverity.Info,
                Message = "Started; always-on supervision resumed.",
                CreatedAt = UtcNow(),
            });
        }

        await _work.SaveAsync(ct);
    }

    private async Task<AgentSupervisionState> GetOrCreateSupervisionStateAsync(Guid agentId, CancellationToken ct)
    {
        var state = await _store.FindSupervisionStateAsync(agentId, ct);
        if (state is null)
        {
            state = new AgentSupervisionState { AgentId = agentId, UpdatedAt = UtcNow() };
            _store.AddSupervisionState(state);
        }

        return state;
    }

    private async Task<bool> HasLiveSessionAsync(Agent agent, CancellationToken ct)
    {
        if (!Guid.TryParse(agent.PersistentSessionId, out var sessionId))
            return false;

        return await _store.HasLiveSessionAsync(sessionId, LiveSessionStatuses, ct);
    }

    // Prefer the agent's current card while it's still runnable, otherwise the head of its queue.
    // Cards whose work is finished (Review/Done/Canceled) are never spawnable: the queue policy
    // dequeues them on transition, but rows written before that policy existed — or raced past
    // it — must not re-trigger the restart respawn loop (CARD-0001: five sessions, one per
    // agent restart, onto a card sitting in Review).
    private async Task<Card?> ResolveStartCardAsync(Agent agent, CancellationToken ct)
    {
        if (agent.CurrentCardId is Guid currentId)
        {
            var current = await _store.FindCardAsync(currentId, ct);
            if (current is not null && !current.BoardColumn.IsTerminal)
            {
                if (IsSpawnable(current))
                    return current;

                if (current.Status == CardStatus.NeedsDecision)
                    _logger.LogDebug(
                        "Agent {AgentName} ({AgentId}): current card {CardIdentifier} ({CardId}) is waiting on a human decision, not respawning on it",
                        agent.Name, agent.Id, current.Identifier, current.Id);
                else
                    _logger.LogWarning(
                        "Agent {AgentName} ({AgentId}): current card {CardIdentifier} ({CardId}) is in status {Status} — work is finished, not respawning on it",
                        agent.Name, agent.Id, current.Identifier, current.Id, current.Status);
            }
        }

        var queued = await _store.ListQueuedCardsAsync(agent.Id, ct);
        foreach (var candidate in queued)
        {
            if (IsSpawnable(candidate))
                return candidate;

            if (candidate.Status == CardStatus.NeedsDecision)
                _logger.LogDebug(
                    "Agent {AgentName} ({AgentId}): skipping queued card {CardIdentifier} ({CardId}) — waiting on a human decision",
                    agent.Name, agent.Id, candidate.Identifier, candidate.Id);
            else
                _logger.LogWarning(
                    "Agent {AgentName} ({AgentId}): skipping queued card {CardIdentifier} ({CardId}) in status {Status} — finished cards should have been dequeued (stale queue row)",
                    agent.Name, agent.Id, candidate.Identifier, candidate.Id, candidate.Status);
        }

        return null;
    }

    private static bool IsSpawnable(Card card) =>
        !card.BoardColumn.IsTerminal
        && card.Status is not (CardStatus.Review or CardStatus.NeedsDecision or CardStatus.Done or CardStatus.Canceled)
        // An archived card is off the board. Left spawnable, one sitting at an agent's queue head
        // would be respawned on at every agent start — the CARD-0001 loop, on a card someone had
        // just taken out of play.
        && card.ArchivedAt is null;

    private async Task<Agent> LockAgentAsync(Guid agentId, CancellationToken ct) =>
        await _store.LockAgentAsync(agentId, ct)
        ?? throw new NotFoundException(nameof(Agent), agentId);

    private Task<Guid> ResolvePhoneHomeStoreIdAsync(string? runnerId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var storeId = _runnerDirectory?.GetLiveStoreId(runnerId);
        if (storeId is null || storeId == Guid.Empty)
            throw new ServiceUnavailableException(
                "Phone-home runner store is unavailable.",
                PhoneHomeProblemTypes.Unavailable);
        return Task.FromResult(storeId.Value);
    }

    private DateTime UtcNow() => _timeProvider.GetUtcNow().UtcDateTime;
}
