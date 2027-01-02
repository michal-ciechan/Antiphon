using System.Text.Json;
using Antiphon.Agents.Pty;
using Antiphon.Observability;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Turns queued tasks into running delegates. Mirrors <see cref="OrchestratorService"/>'s two proven
/// patterns — count-then-skip against a concurrency cap, and a transactional claim so two ticks can
/// never dispatch the same task.
///
/// Everything about WHAT the delegate will be (tier, directory, whether it may delegate) was decided
/// and authorised at creation; this only executes it.
/// </summary>
public sealed partial class AgentTaskDispatcher
{
    private readonly TerminalRunnerSeatReleaseService? _terminalSeatRelease;
    private readonly BlockedTaskSyncRecoveryService? _blockedTaskSync;
    private readonly SettlementSyncRecoveryService? _settlementSync;
    private readonly DispatchConcurrencySettingsService? _dispatchConcurrency;
    private DispatchDecision? _refusedParallel;
    private readonly int _answerReceiptClockToleranceSeconds;
    private readonly IAgentTaskDispatcherStore _store;
    private readonly IAgentTaskDispatcherPartialsStore _partials;
    private readonly AgentRegistry _agentRegistry;
    private readonly AgentSessionLaunchQueue _launchQueue;
    private readonly DispatchBriefRecoveryAdmission? _admission;
    private readonly SessionMessageQueueService _queue;
    private readonly DelegationWorktreeService _worktrees;
    private readonly AgentTaskService _tasks;
    private readonly IDelegateSessionStopper _sessions;
    private readonly DelegationSettings _settings;
    private readonly IEventBus _eventBus;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AgentTaskDispatcher> _logger;
    private readonly PtyDeliveryProfile? _ptyProfile;
    private readonly AgentTaskReplyService? _replies;
    private readonly AgentTaskCheckQueue? _checkQueue;
    private readonly ISessionRunnerClient? _runnerClient;
    private readonly DeadSessionFirstSeenState? _deadSessions;
    private readonly BootWedgeRelaunchState? _bootWedgePending;
    private readonly DelegateBindRefusalRecovery? _bindRefusalRecovery;
    private readonly AgentSessionRuntime? _runtime;
    // CARD-0106 S2. Optional like everything else here; absent, a delegate whose agent env carries a
    // placeholder fails at the launch tripwire by name rather than exporting the literal token.
    private readonly ApiKeyEnvResolver? _apiKeyEnvResolver;
    private readonly IServiceScopeFactory? _scopeFactory;
    // CARD-0140 S2. Optional so every harness that predates this card stays on the registry path.
    // Production wires it (S3); a missing registration here is not a launch of the wrong program,
    // it is today's registry resolve.
    private readonly AgentTuiLaunchResolver? _launchResolver;
    // CARD-0117 D7: parked-at-MaxDeliveryAttempts wording. Optional so predating harnesses keep
    // the shipped default of 3.
    private readonly int _maxDeliveryAttempts;
    // CARD-0153 S2. Optional so S1 harnesses keep constructing this; absent, the transcript arm
    // stands alone.
    private readonly AgentFilesService? _files;
    // CARD-0136. EvaluateAsync only — never EnforceAsync. A refusal here would silently
    // fail a task with no caller present.
    private readonly SubscriptionQuotaGate? _quotaGate;
    // CARD-0063 S2: the repo's named areas. Optional so every harness that predates the map keeps
    // constructing this; absent, a scope name compares as an opaque label, which is exactly S1.
    private readonly AreaMapLoader? _areas;
    // CARD-0248: in-memory sweep watermark. Optional so predating harnesses re-hand every tick
    // (equivalent to ReportSweepRehandSeconds = 0). Production registers the singleton.
    private readonly DeferredReportSweepMarks? _sweepMarks;
    // CARD-0022. Optional so predating harnesses keep constructing this; absent, no model
    // hold is consulted and queued work dispatches the way it does today.
    private readonly ModelAvailability? _modelAvailability;
    // CARD-0305. Same optional contract. Only the NotBefore clock is read here: the kind and tier
    // were snapshotted onto the row at create, and re-resolving a pin at spawn would silently
    // rewrite work that was already authorised.
    private readonly RoutingPinService? _routingPins;
    // CARD-0090. Optional: absent, chain tasks take today's Held skip and are never re-walked.
    private readonly ComplexityRoutingService? _complexityRouting;
    // CARD-0340 S2: the watchdog clock is max(DispatchedAt, LaunchResumedAt), and a Starting
    // session the runner still serves is deferred while launch resume is on. Optional so
    // predating harnesses keep today's fail; a null runner also disables the deferral.
    private readonly bool _reconciliationEnabled;
    private readonly bool _launchResumeEnabled;
    private readonly OrchestratorWorkspaceWarningService? _workspaceWarning;
    private readonly CapacityRecoveryService? _capacityRecovery;

    private readonly IRepositoryMutationLease? _repositoryLeases;
    private readonly VerificationExecutionService? _verification;
    private readonly ITaskProgressGit? _progressGit;
    private readonly DispatchBaseWarningIntentService? _dispatchWarnings;
    private readonly LandDeliveryBoundary? _landBoundary;
    // CARD-0544 D-7. Optional; absent, a queued Interim task is held rather than launched.
    private readonly InterimVerificationPolicy? _interimPolicy;
    private readonly PhoneHomeLaunchPolicy? _phoneHome;
    // CARD-0604 D-15. Both absent means this process cannot dispatch remotely at all, so a
    // runner-bound task stays Queued with a warning rather than running on the desktop.
    private readonly RemoteWorkspaceService? _remoteWorkspace;
    private readonly ISessionRunnerDirectory? _runners;
    private readonly IAgentTaskLaunchSink? _taskLaunchSink;
    private readonly WorkspaceUseAdmission? _workspaceUse;
    private readonly CheckCompactionContinuationService? _compaction;
    private readonly SweepInFlightState? _sweepInFlight;
    private readonly RemoteWorkspacePreparer? _remotePrep;
    private readonly RefOnlyDesktopGate? _refOnlyGate;
    private readonly RefOnlyDesktopProvisioner? _refOnlyProvisioner;
    // CARD-0672 D-2. Both optional: absent, a lease refusal registers no waiter and a land never
    // yields to this dispatcher, which is exactly the behaviour before the turnstile.
    private readonly RepositoryLeaseWaiters? _leaseWaiters;
    private readonly ILandingGit? _landingGit;
    private readonly AgentTaskWorktreeBaseResolver? _baseResolver;
    private readonly CardSiblingInspectionService? _siblingInspection;
    private readonly CardSiblingInspectionQueue? _siblingInspections;
    private readonly HostBudgetService? _hostBudgets;
    private IReadOnlyDictionary<string, HostLimit> _hostLimits = new Dictionary<string, HostLimit>();

    /// <summary>This instance's context, so a test can tell an owned-scope sweep's context apart.</summary>
    internal object Db => _store.PersistenceIdentity;
    internal CardSiblingInspectionQueue? SiblingInspections => _siblingInspections;

    /// <summary>CARD-1128: reports the dependencies received by this dispatcher; tests only.</summary>
    internal (bool BlockedTaskSync, bool SettlementSync) SyncDebtSweepsWired =>
        (_blockedTaskSync is not null, _settlementSync is not null);

    /// <summary>
    /// CARD-1149. A positively absent, unattempted dispatch is held Blocked. The token is the
    /// stable prefix; the sentence is what the caller reads. Automatic relaunch stays at zero.
    /// </summary>
    internal const string DispatchLaunchAbsentReason =
        "dispatch_launch_absent: Launch never reached the runner; no brief attempt is recorded. "
        + "Original input is retained. Automatic relaunch is disabled; inspect the session and queued input, "
        + "then explicitly retry or cancel this task.";

    /// <summary>
    /// CARD-1150. An overdue recoverable brief whose gates refuse recovery. The token is the
    /// stable prefix. Input and attempt counters stay; the session is not stopped.
    /// </summary>
    internal const string DispatchBriefRecoveryHeldReason =
        "dispatch_brief_recovery_held: dispatch brief recovery did not complete before the delivery deadline. "
        + "Original input is retained. The session was not stopped.";

    private readonly TaskProviderWaitReader? _providerWait;
    // CARD-1478. Absent, or a floor of zero, keeps today's launch. The detail is this instance's
    // stash for the tick that traces HeldOnMemory.
    private readonly DesktopLaunchMemoryAdmission? _desktopMemory;
    private readonly WorkspaceDiskPressure? _diskPressure;
    private readonly IAgentKindIntegrations _kindIntegrations;
    private string? _desktopMemoryHoldDetail;

    public AgentTaskDispatcher(
        IAgentTaskDispatcherStore store,
        AgentRegistry agentRegistry,
        AgentSessionLaunchQueue launchQueue,
        SessionMessageQueueService queue,
        DelegationWorktreeService worktrees,
        AgentTaskService tasks,
        IDelegateSessionStopper sessions,
        IOptions<DelegationSettings> settings,
        IEventBus eventBus,
        TimeProvider timeProvider,
        ILogger<AgentTaskDispatcher> logger,
        // CARD-1729 Phase 9: the partial files' persistence, over the same scoped context as store.
        IAgentTaskDispatcherPartialsStore partials,
        PtyDeliveryProfile? ptyProfile = null,
        // Optional so every harness that predates CARD-0046 keeps constructing this; where it is
        // absent the deferred-settlement sweep is simply not armed.
        AgentTaskReplyService? replies = null,
        // Same contract for CARD-0047: no queue registered means no check sweep, so a harness that
        // predates it keeps working and never claims a check it has no worker to run.
        AgentTaskCheckQueue? checkQueue = null,
        // And for CARD-0021's dead-session sweep, which needs BOTH: the runner is the evidence that
        // a session really is gone, and the state is the grace clock. Either missing leaves the
        // sweep unarmed — it must never fail a task on the DB row alone (see
        // FailDeadSessionTasksAsync), so an absent runner client disarms rather than degrades.
        ISessionRunnerClient? runnerClient = null,
        DeadSessionFirstSeenState? deadSessions = null,
        // CARD-0085: optional so predating harnesses keep today's Failed on an empty transcript
        // table. Recovery also needs _replies (it owns settlement); either missing skips the gate.
        DelegateBindRefusalRecovery? bindRefusalRecovery = null,
        // CARD-0020: the fetch-and-persist half of the transcript sync. Every sweep here that is
        // about to make an IRREVERSIBLE decision on "the transcript does not contain X" pulls the
        // runner's own view first — the live stream is not a reliable clock, and the kill that
        // proved it wrong is what produced the records (CARD-0055, session e809ce65). Optional for
        // the same reason as the rest: a harness without it falls back to whatever streamed, which
        // is exactly today's behaviour, and the pull swallows its own failures anyway.
        AgentSessionRuntime? runtime = null,
        ApiKeyEnvResolver? apiKeyEnvResolver = null,
        IServiceScopeFactory? scopeFactory = null,
        AgentTuiLaunchResolver? launchResolver = null,
        IOptions<SupervisionSettings>? supervision = null,
        AgentFilesService? files = null,
        SubscriptionQuotaGate? quotaGate = null,
        AreaMapLoader? areas = null,
        DeferredReportSweepMarks? sweepMarks = null,
        ModelAvailability? modelAvailability = null,
        BootWedgeRelaunchState? bootWedgePending = null,
        RoutingPinService? routingPins = null,
        ComplexityRoutingService? complexityRouting = null,
        IOptions<SessionReconciliationSettings>? reconciliation = null,
        OrchestratorWorkspaceWarningService? workspaceWarning = null,
        CapacityRecoveryService? capacityRecovery = null,
        IRepositoryMutationLease? repositoryLeases = null,
        VerificationExecutionService? verification = null,
        ITaskProgressGit? progressGit = null,
        DispatchBaseWarningIntentService? dispatchWarnings = null,
        LandDeliveryBoundary? landBoundary = null,
        InterimVerificationPolicy? interimPolicy = null,
        PhoneHomeLaunchPolicy? phoneHome = null,
        WorkspaceUseAdmission? workspaceUse = null,
        CheckCompactionContinuationService? compaction = null,
        RemoteWorkspaceService? remoteWorkspace = null,
        ISessionRunnerDirectory? runners = null,
        IAgentTaskLaunchSink? taskLaunchSink = null,
        // CARD-0633 D-3. Absent (every predating harness), sweeps run on this instance and are
        // always awaited; present together with scopeFactory, each sweep gets its own scope.
        SweepInFlightState? sweepInFlight = null,
        // CARD-0633 D-4/D-5. Absent, a runner-bound task that still needs its mirror stays Queued
        // with a warning: this process has no way to prepare it off the tick.
        RemoteWorkspacePreparer? remotePrep = null,
        // CARD-0672 D-2: the dispatch-first turnstile. The git service resolves the waiter key
        // (the repository's common directory); without it the key is the full repository path.
        RepositoryLeaseWaiters? leaseWaiters = null,
        ILandingGit? landingGit = null,
        AgentTaskWorktreeBaseResolver? baseResolver = null,
        HostBudgetService? hostBudgets = null,
        TerminalRunnerSeatReleaseService? terminalSeatRelease = null,
        BlockedTaskSyncRecoveryService? blockedTaskSync = null,
        SettlementSyncRecoveryService? settlementSync = null,
        DispatchConcurrencySettingsService? dispatchConcurrency = null,
        CardSiblingInspectionService? siblingInspection = null,
        CardSiblingInspectionQueue? siblingInspections = null,
        TaskProviderWaitReader? providerWait = null,
        DesktopLaunchMemoryAdmission? desktopMemory = null,
        RefOnlyDesktopGate? refOnlyGate = null,
        RefOnlyDesktopProvisioner? refOnlyProvisioner = null,
        QueuedAdmissionAlertCursor? queuedAdmissionAlerts = null,
        WorkspaceDiskPressure? diskPressure = null,
        // Codex boundary: optional for hand-built harnesses, which get the launch-only default.
        IAgentKindIntegrations? kindIntegrations = null,
        // Null keeps today's unconditional running-brief handoff.
        DispatchBriefRecoveryAdmission? admission = null,
        IGitHubReviewPickupStore? pickupStore = null)
    {
        _kindIntegrations = kindIntegrations ?? AgentKindIntegrations.Default;
        _admission = admission;
        _pickupStore = pickupStore;
        _refOnlyGate = refOnlyGate;
        _refOnlyProvisioner = refOnlyProvisioner;
        _queuedAdmissionAlerts = queuedAdmissionAlerts ?? new QueuedAdmissionAlertCursor();
        _desktopMemory = desktopMemory;
        _diskPressure = diskPressure;
        _providerWait = providerWait;
        _dispatchConcurrency = dispatchConcurrency;
        _siblingInspection = siblingInspection;
        _siblingInspections = siblingInspections;
        _terminalSeatRelease = terminalSeatRelease;
        _blockedTaskSync = blockedTaskSync;
        _settlementSync = settlementSync;
        _answerReceiptClockToleranceSeconds = supervision?.Value.DeliveryVerification.UnobservableBaselineConfirmClockToleranceSeconds ?? 30;
        _hostBudgets = hostBudgets;
        _baseResolver = baseResolver;
        _leaseWaiters = leaseWaiters;
        _landingGit = landingGit;
        _sweepInFlight = sweepInFlight;
        _remotePrep = remotePrep;
        _taskLaunchSink = taskLaunchSink;
        _remoteWorkspace = remoteWorkspace;
        _runners = runners;
        _workspaceUse = workspaceUse;
        _interimPolicy = interimPolicy;
        _phoneHome = phoneHome;
        _compaction = compaction;
        _repositoryLeases = repositoryLeases;
        _verification = verification;
        _progressGit = progressGit;
        _dispatchWarnings = dispatchWarnings;
        _landBoundary = landBoundary;
        _capacityRecovery = capacityRecovery;
        _complexityRouting = complexityRouting;
        _routingPins = routingPins;
        _bootWedgePending = bootWedgePending;
        _sweepMarks = sweepMarks;
        _areas = areas;
        _modelAvailability = modelAvailability;
        _apiKeyEnvResolver = apiKeyEnvResolver;
        _scopeFactory = scopeFactory;
        _launchResolver = launchResolver;
        _maxDeliveryAttempts = Math.Max(1, supervision?.Value.DeliveryVerification.MaxDeliveryAttempts ?? 3);
        _files = files;
        _runtime = runtime;
        _runnerClient = runnerClient;
        _deadSessions = deadSessions;
        _checkQueue = checkQueue;
        _replies = replies;
        _bindRefusalRecovery = bindRefusalRecovery;
        _ptyProfile = ptyProfile;
        _store = store;
        _partials = partials;
        _agentRegistry = agentRegistry;
        _launchQueue = launchQueue;
        _queue = queue;
        _worktrees = worktrees;
        _tasks = tasks;
        _sessions = sessions;
        _settings = settings.Value;
        _eventBus = eventBus;
        _timeProvider = timeProvider;
        _logger = logger;
        _quotaGate = quotaGate;
        _reconciliationEnabled = reconciliation?.Value.Enabled ?? true;
        _launchResumeEnabled = reconciliation?.Value.LaunchResumeEnabled ?? true;
        _workspaceWarning = workspaceWarning;
    }

    private Task MaybeWarnOrchestratorWorkspaceAsync(
        AgentTask task, Agent agent, Guid sessionId, CancellationToken ct)
    {
        if (_workspaceWarning is null || task.Kind != AgentTaskKind.Orchestrator)
            return Task.CompletedTask;
        return _workspaceWarning.MaybeRaiseForOrchestratorTaskAsync(agent, sessionId, ct);
    }

    /// <summary>
    /// Whether the CARD-0055 pull-before-you-judge round trip is actually available (CARD-0020).
    /// The runtime is an OPTIONAL constructor dependency so that every harness predating it keeps
    /// constructing this — which means a missing DI registration in production would not fail, it
    /// would silently leave two irreversible sweeps judging the streamed rows alone, forever, with
    /// no symptom. Exists so that state is assertable rather than invisible.
    /// </summary>
    internal bool TranscriptPullArmed => _runtime is not null;

    /// <param name="SweepFailures">
    /// How many of the tick's clocks threw. Non-zero means the tick ran DEGRADED — the failed
    /// sweep did nothing this time round — and each failure is logged at Error by
    /// <see cref="RunSweepAsync"/> naming which one it was.
    /// </param>
    public sealed record TickResult(
        int Eligible, int Dispatched, int SkippedConcurrency, int SkippedScope, int Failures,
        int SweepFailures = 0,
        int SkippedModelAvailability = 0,
        /// <summary>
        /// CARD-0305: queued rows whose routing pin is not due yet. A separate counter from
        /// <see cref="SkippedModelAvailability"/> on purpose — a dated pin and a fleet hold are
        /// two different clocks and conflating them hides which one the work is waiting on.
        /// </summary>
        int SkippedRoutingPin = 0,
        int BlockedRoutingExhausted = 0,
        int ResumedRoutingBlocked = 0,
        int SkippedCapacityWait = 0,
        /// <summary>CARD-0672 D-3: queued rows refused the repository mutation lease this tick.</summary>
        int HeldOnLease = 0,
        /// <summary>CARD-0672 D-3: runner-bound rows held because their runner is full or not eligible.</summary>
        int HeldOnRunner = 0,
        bool AdmissionBudgetExhausted = false,
        int AdmissionStorageFailures = 0);

    internal enum DispatchOneResult
    {
        Dispatched, HeldOnLease, HeldForAgent, HeldForRemotePrep, NotClaimed, HeldOnParallel,
        /// <summary>CARD-1428 D-3: the claim's revalidation under the lease found the sibling observation stale.</summary>
        SiblingObservationStale,
        /// <summary>CARD-1478: a new desktop worker is below the fresh memory floor. The claim was not kept.</summary>
        HeldOnMemory,
        HeldOnWorkspaceAdmission,
        /// <summary>CARD-2463: a SourceLanding custody read was refused by the server's own limiter. The claim was not kept.</summary>
        HeldOnRunnerRead,
    }

    private enum HoldKind
    {
        Scope, RoutingPin, ModelHeld, CapacityWait, RepairSourceLanding, SiblingLanding, Lease, ConcurrencyCap, PinnedAgent,
        RemotePrep, RemotePrepBackoff, RunnerUnavailable, RunnerCapacity, RunnerDraining, RunnerDisk, Parallel,
        // CARD-1427 D-2: a prerequisite of the cut is pending (the same-card inspection has no
        // result yet, or the observation went stale at claim). Unlike SiblingLanding, a task held
        // here still waits for the lease, so its registered waiter is kept by the end-of-tick reconcile.
        SiblingInspectionPending,
        // CARD-1478: queued, pre-claim. The task still waits for a fresh sample at or above the floor.
        DesktopMemory,
        WorkspaceAdmission,
        // CARD-2140 S3a D-1, S3b-1: a direct slot task whose slot is released or whose release has been asked.
        DirectSlotRearm,
    }

    private sealed class QueuedHoldIndex
    {
        public Dictionary<Guid, string> LastHeld { get; } = new();
        public Dictionary<Guid, DateTime> HeldSince { get; } = new();
        public HashSet<Guid> Warned { get; } = new();
        public HashSet<Guid> Errored { get; } = new();
        // CARD-0672 D-3: the current stint's Held rows and its floor, for the per-class ledger.
        public Dictionary<Guid, List<(DateTime At, string Detail)>> HeldRows { get; } = new();
        public Dictionary<Guid, DateTime> Floor { get; } = new();
        public Dictionary<Guid, UnendedWalledSession> Walled { get; } = new();
    }

    internal async Task<int> DispatchReadyWaitersAsync(CancellationToken ct)
    {
        if (_leaseWaiters is null || !_leaseWaiters.TryTakeReady(out var ready)) return 0;
        if (_scopeFactory is null) return (await RunAdmissionPassAsync(ready, ct)).Dispatched;
        await using var scope = _scopeFactory.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().RunAdmissionPassAsync(ready, ct)).Dispatched;
    }

    /// <summary>Compatibility path for direct callers; hosting owns the two loops separately.</summary>
    public async Task<TickResult> TickAsync(CancellationToken ct)
    {
        using var span = AntiphonTrace.Span("dispatcher.tick");
        TickResult maintenance;
        using (AntiphonTrace.Span("dispatcher.maintenance"))
            maintenance = await RunMaintenanceAsync(ct);
        TickResult admission;
        using (AntiphonTrace.Span("dispatcher.admission"))
            admission = await DispatchQueuedAsync(ct);
        return admission with
        {
            SweepFailures = admission.SweepFailures + maintenance.SweepFailures,
            ResumedRoutingBlocked = admission.ResumedRoutingBlocked + maintenance.ResumedRoutingBlocked,
        };
    }

    public Task<TickResult> DispatchQueuedAsync(CancellationToken ct) => RunAdmissionPassAsync(null, ct);

    public async Task<TickResult> RunMaintenanceAsync(CancellationToken ct)
    {
        using var observation = new RuntimePhase(_logger, _timeProvider, Guid.Empty, "dispatcher.maintenance");
        var sweepFailures = 0;
        var resumedRoutingBlocked = 0;
        if (!_settings.Enabled) return new TickResult(0, 0, 0, 0, 0);
        if (_compaction is not null)
        {
            sweepFailures += await RunSweepAsync(
                "compaction continuation",
                (d, ct2) => d._compaction?.SweepAsync(ct2) ?? Task.FromResult(0),
                ct);
        }

        // The clocks below are INDEPENDENT and each runs isolated (see RunSweepAsync). They
        // used to be five bare awaits, which quietly made every one of them a single point of
        // failure for all the others AND for dispatching: one poisoned session in the settlement
        // sweep would abort the tick before the check sweep and the dispatch loop had run, on every
        // tick, and the only trace was one "Delegation dispatch tick failed" line that named
        // neither which clock had died nor what had stopped as a result.
        // Accepted input is an existing obligation even when automatic seat release is off.
        sweepFailures += await RunSweepAsync("released-seat answers", (d, ct2) => d.RecoverReleasedSeatAnswersAsync(ct2), ct);
        sweepFailures += await RunSweepAsync("blocked-task sync", (d, ct2) => d.RecoverBlockedTaskSyncAsync(ct2), ct);
        // CARD-1082 D-5. One indexed read when no debt is due. The kill switch is not consulted:
        // it stops a new settlement from minting a row, and a row already accepted still recovers.
        sweepFailures += await RunSweepAsync("settlement sync debt", (d, ct2) => d.RecoverSettlementSyncAsync(ct2), ct);

        // CARD-0302: Check-role Blocked rows with a reading are stale evidence, not questions.
        // Remap them before anything else so the attention feed and notifier see Succeeded.
        sweepFailures += await RunSweepAsync(
            "remap blocked check interpretations",
            (d, ct2) => AgentTaskCheckService.RemapBlockedInterpretationsAsync(
                d._store.Checks, d._store.UnitOfWork, d._timeProvider, ct2),
            ct);

        // Before dispatching new work, deal with running work that has gone quiet — IF any role
        // still carries both EscalateTo and EscalateAfterMinutes. Shipped defaults disarm the
        // auto-trigger (CARD-0158); the sweep short-circuits to zero queries when nothing is armed.
        // Manual /escalate still uses EscalateTo alone via AgentTaskService.ResolveEscalationTarget.
        sweepFailures += await RunSweepAsync("auto-escalate stalled", (d, ct2) => d.AutoEscalateStalledAsync(ct2), ct);

        // And with work that never STARTED — no turn prompt after dispatch means the boot prompt
        // was lost, which is categorically different from slow progress and must fail loudly,
        // never escalate (a bigger model can't fix an undelivered brief).
        sweepFailures += await RunSweepAsync("delivery watchdog", (d, ct2) => d.FailNeverStartedAsync(ct2), ct);

        // And with work whose SESSION died under it (CARD-0021). Distinct from the watchdog above,
        // which only ever asks whether a Dispatched task started: a Working task is outside its
        // query altogether, and a task whose session wrote a transcript and then died passes its
        // "did it start" test forever. Three zombies sat open for hours on 2026-08-09 that way.
        sweepFailures += await RunSweepAsync("dead-session reconciler", (d, ct2) => d.FailDeadSessionTasksAsync(ct2), ct);

        // And with work that started, never stopped, and has now run past a deadline (CARD-0020).
        // The three clocks above all ask a question about DELIVERY or LIVENESS; a task whose brief
        // landed, whose session is alive and which is simply never going to finish answered every
        // one of them for as long as it ran. RolePolicyEntry.TimeoutMinutes was declared for this
        // and read nowhere, so until now there was no deadline on a working task at all.
        sweepFailures += await RunSweepAsync("provider input wait", (d, ct2) => d.DetectProviderWaitsAsync(ct2), ct);
        sweepFailures += await RunSweepAsync("overdue-task deadline", (d, ct2) => d.FailOverdueTasksAsync(ct2), ct);

        // And with work that is still writing rows but none of them is new (CARD-0153). After the
        // overdue deadline on purpose: a task that clock is about to fail does not need a stall
        // row on top. Detection only — this sweep never fails, kills, or escalates.
        sweepFailures += await RunSweepAsync("progress stall", (d, ct2) => d.DetectStalledProgressAsync(ct2), ct);

        // And with warm delegates that have sat idle too long — the pool trades memory for
        // startup latency, and the janitor is what keeps that trade bounded.
        sweepFailures += await RunSweepAsync("retire idle warm agents", (d, ct2) => d.RetireIdleWarmAgentsAsync(ct2), ct);

        // And with pool delegates nothing released (CARD-0691 D-1): release is a state this tick
        // enforces, not a call every terminal writer must remember. After the janitor, so a row it
        // just retired is not looked at twice.
        sweepFailures += await RunSweepAsync("pool release", (d, ct2) => d.ReleaseUnownedPoolDelegatesAsync(ct2), ct);

        // And with settlements deferred waiting for a turn-ending response's own text (CARD-0046).
        // Nothing re-triggers a response that never writes text, so the grace needs a clock, and
        // this is the one that already runs on a 5 s cadence before the early return below.
        sweepFailures += await RunSweepAsync("settle deferred reports", (d, ct2) => d.SettleDeferredReportsAsync(ct2), ct);

        // And with running work that is DUE A LOOK (CARD-0047). This is where every other
        // "running-work-gone-quiet" clock already lives, and check-due times have minute
        // granularity, so a 5 s cadence is two orders of magnitude finer than needed. It CLAIMS AND
        // HANDS OFF only — see RunScheduledChecksAsync for why the tick must never run a check.
        sweepFailures += await RunSweepAsync("scheduled checks", (d, ct2) => d.RunScheduledChecksAsync(ct2), ct);

        // And with a task that Failed before it was ever dispatched, whose caller has not yet
        // heard (CARD-0231). Same NextCheckAt ramp as a check, but it only re-sends the failure
        // note — nothing to probe, no interpreter, no session.
        sweepFailures += await RunSweepAsync("unacknowledged failure reminders", (d, ct2) => d.RemindUnacknowledgedFailuresAsync(ct2), ct);

        // And with check notes still Pending whose task has since settled (CARD-0074). The
        // interpreter window is closed in RunCheckAsync; this is the queue window — WhenIdle
        // notes that sat while the task finished. Mark, never suppress; the amend goes through
        // the queue's per-session lock so it cannot race a flush mid-type.
        sweepFailures += await RunSweepAsync("superseded check notes", (d, ct2) => d.ReconcileSupersededChecksAsync(ct2), ct);

        // The cap bounds concurrent Claude PROCESSES, so interpretation tasks are outside it both
        // ways — they neither consume a slot nor wait for one. A Check task is pinned to the
        // standing interpreter and delivered into a session that is already running, so it spawns
        // nothing; counting it would let a system at the cap starve every interpretation and
        // silently degrade all checks exactly when the operator most wants eyes on the fleet.
        // Their own backlog is bounded separately, on the interpreter (CARD-0047 §1.3).
        sweepFailures += await RunSweepAsync(
            "resume routing-blocked",
            async (d, ct2) => resumedRoutingBlocked = await d.ResumeRoutingBlockedAsync(ct2),
            ct);
        return new TickResult(0, 0, 0, 0, 0, sweepFailures, ResumedRoutingBlocked: resumedRoutingBlocked);
    }

    private async Task<TickResult> DispatchCoreAsync(
        IReadOnlyList<Guid>? ready, AdmissionPass pass, CancellationToken stoppingToken, CancellationToken ct)
    {
        using var observation = new RuntimePhase(_logger, _timeProvider, Guid.Empty,
            ready is null ? "dispatcher.admission.full" : "dispatcher.admission.ready");
        if (!_settings.Enabled)
        {
            _leaseWaiters?.ReconcileDispatch(new HashSet<Guid>(), ready);
            return new TickResult(0, 0, 0, 0, 0);
        }
        if (ready is { Count: 0 })
        {
            ready = await _store.ListReadyWorktreeTaskIdsAsync(ct);
            if (ready.Count == 0)
                return new TickResult(0, 0, 0, 0, 0);
        }
        // CARD-0653: a runner-bound task occupies that runner's declared seats, not this
        // desktop process cap. An empty RunnerId is the local process-spawning population.
        _hostLimits = _hostBudgets is null
            ? new Dictionary<string, HostLimit>()
            : (await _hostBudgets.ListAsync(ct)).ToDictionary(h => h.HostId, StringComparer.Ordinal);
        var localHost = _hostLimits.GetValueOrDefault("local");
        var localLimit = localHost?.Effective ?? _settings.MaxConcurrentTasks;
        var active = await _store.CountLocalActiveTasksAsync(ct);

        // Deadline is durable: recovery does not depend on the optional caller surviving.
        // The injected clock is a local so EF parameters it. Guid.NewGuid() stays inline so
        // Npgsql emits gen_random_uuid() and each canceled row gets its own token.
        var expiredAt = UtcNow();
        await _store.ExpireOptionalWorkSkipLockedAsync(expiredAt, ct);
        var queueSnapshot = await _store.ListAdmissionQueueAsync(ct);
        var queued = queueSnapshot.Select(row => row.Task).ToList();
        var admissionFaults = queueSnapshot.Where(row => row.Fault is not null)
            .ToDictionary(row => row.Task.Id, row => row.Fault!);
        // Partial ready passes still read the complete queue. Reconcile that snapshot before
        // selecting a batch (including an empty one), so unrelated workers/results survive.
        _siblingInspections?.Reconcile(queued.Select(t => t.Id).ToHashSet());
        if (ready is not null)
            queued = ready.Select(id => queued.FirstOrDefault(t => t.Id == id))
                .OfType<AgentTask>().Take(8).ToList();
        pass.Eligible = queued.Count;
        // The list above is this tick's snapshot. A mirror can commit after it and before the
        // row's hold check; tests finish that mirror here. Production leaves the hook null.
        if (AfterQueuedSnapshotAsync is { } afterQueued)
            await afterQueued(_store.PersistenceIdentity, ct);
        if (queued.Count == 0 && (_capacityRecovery is null || !await _store.AnyRetainedCapacityWaitAsync(ct)))
        {
            _leaseWaiters?.ReconcileDispatch(new HashSet<Guid>(), ready);
            if (ready is null)
                await DetectQueuedAdmissionStallAsync(queued, 0, ct);
            return new TickResult(
                0, 0, 0, 0, 0);
        }

        // Tasks that declare overlapping file scopes must not run concurrently — the second waits
        // rather than racing on read-modify-write. This is the cost of Shared being the default,
        // and the mitigation for it.
        //
        // ReadOnly is outside the lease in BOTH directions (CARD-0063 §2.3): it writes nothing, so
        // it can neither corrupt a writer nor be corrupted by one, and holding it only ever cost a
        // wait for no reason. The key is the REPO, not the declared working directory — a task
        // dispatched with `-Dir <repo>/client` used to compare with nothing.
        //
        // Unscoped rows are loaded too, because D3's SerialiseSharedWriters says a second
        // write-capable task in one shared checkout is a collision REGARDLESS of scope. Check-role
        // tasks are outside the lease entirely: they are pinned to the standing interpreter, spawn
        // nothing, and write nothing.
        var busyScopes = await _store.ListBusyScopeHoldersAsync(ct);
        var heldScopes = busyScopes
            .Select(s => SharedWriterLeaseProjection.Holder.From(
                s.Id,
                s.Title,
                s.RepoPath,
                s.WorkingDirectory,
                s.Scope,
                s.Workspace,
                s.WorktreeBranch,
                // Resolved against the HOLDER's own repo map: two tasks only ever compare when
                // they share a repo, so both sides always read the same antiphon.areas.json.
                AreasFor(s.RepoPath)))
            .ToList();

        // CARD-0481: a new reason deserves a trace even when this task was held before.
        // Repeated ticks with the same reason stay silent inside the current stint.
        // CARD-0535 / CARD-1100: the stint floor is the last Dispatched (At, Id). HeldAged
        // prefixes stay on that floor so age escalation is restart-safe without new columns.
        var queuedIds = queued.Select(t => t.Id).ToList();
        var holdIndex = await LoadQueuedHoldIndexAsync(queuedIds, ct);
        var lastHeld = holdIndex.LastHeld;

        // Only process-spawning dispatches count against the cap — see the `active` query above.
        var dispatchedAgainstCap = 0;

        // CARD-0412 N-1: a retained CapacityWait returning to counted execution takes the freed
        // slot ahead of any newly Queued task, including an older CreatedAt queued row.
        if (_capacityRecovery is not null)
        {
            var resumedRemote = new Dictionary<string, int>(StringComparer.Ordinal);
            var resumedAny = false;
            var returning = await _store.ListReturningCapacityTasksAsync(ct);
            foreach (var retained in returning)
            {
                var runnerId = retained.RunnerId;
                if (string.IsNullOrEmpty(runnerId))
                {
                    if (active + dispatchedAgainstCap >= localLimit)
                        continue;
                }
                else
                {
                    var runnerLimit = _hostLimits.GetValueOrDefault(runnerId);
                    var limit = runnerLimit?.Effective ?? _runners?.DeclaredCapacity(runnerId);
                    var countedTasks = await _store.CountRunnerCountedTasksAsync(runnerId, ct);
                    // A retained task already owns its process. Its session (and the sessions
                    // of other retained tasks) cannot consume a new launch seat on return.
                    var (occupied, _) = await ReadRunnerOccupancyAsync(runnerId, retained.Id, ct,
                        excludeRetainedSessions: true);
                    if (limit is null || Math.Max(countedTasks, occupied)
                        + resumedRemote.GetValueOrDefault(runnerId) >= limit.Value)
                        continue;
                }
                if (_capacityRecovery.IsEnabled
                    && !await TryRedeemCapacityWaitAsync(retained, CapacityRedemptionPath.Dispatch, ct, consume: true))
                    continue;
                if (string.IsNullOrEmpty(runnerId)
                    && !await _capacityRecovery.TryClaimCountedSlotAsync(
                        _store.Tasks.CapacityRecovery, localLimit, retainedReturn: true, ct))
                    continue;
                retained.CapacityWaitRetained = false;
                resumedAny = true;
                if (string.IsNullOrEmpty(runnerId))
                {
                    active++;
                }
                else
                {
                    resumedRemote[runnerId] = resumedRemote.GetValueOrDefault(runnerId) + 1;
                }
            }
            if (resumedAny)
                await _store.SaveAsync(ct);
        }
        var skippedConcurrency = 0;
        var skippedScope = 0;
        var skippedModelAvailability = 0;
        var skippedRoutingPin = 0;
        var skippedCapacityWait = 0;
        var blockedRoutingExhausted = 0;
        var heldThisTick = new List<(Guid TaskId, HoldKind Kind)>();
        // CARD-0672 D-2: the waiter key per repository, resolved once per tick.
        var waiterKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        var desktopMemoryPass = new DesktopLaunchMemoryAdmission.Pass();

        // CARD-2121: demote only an inspection-gate row with no retained result; every other row stays on CreatedAt then Id.
        foreach (var task in ready is null
                     ? queued.OrderBy(DemoteResultlessInspection).ThenBy(t => t.CreatedAt).ThenBy(t => t.Id)
                     : queued.AsEnumerable())
        {
            ct.ThrowIfCancellationRequested();
            pass.Examined++;
            if (admissionFaults.TryGetValue(task.Id, out var fault))
            {
                if (fault.TerminalReason is not null)
                {
                    pass.Skip("database-failure-pending");
                    await RetryAdmissionFailureWriteAsync(task, fault, ct);
                    continue;
                }
                if (fault.NextAttemptAt > UtcNow())
                {
                    pass.Skip("database-retry-backoff");
                    continue;
                }
            }
            if (_store.IsDetached(task))
                _store.Attach(task);

            var candidate = new AdmissionCandidate(_store.CaptureAdmissionTracking(task), task, stoppingToken);
            _activeAdmissionCandidate = candidate;
            var holdCount = heldThisTick.Count;
            var dispatchedBefore = pass.Dispatched;
            try
            {
                await DispatchCandidateAsync(task, candidate);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested
                && (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                && (candidate.ClaimRevision.HasValue || IsAdmissionStorageFailure(ex)))
            {
                var databaseFailure = IsAdmissionStorageFailure(ex);
                // Capacity deadlocks have historically counted as admission refusals. They now
                // spend the same durable retry budget as every other transient database fault.
                if (candidate.Reservation is null || _store.PostgresSqlState(ex) is not ("40P01" or "40001"))
                    pass.Failures++;
                _siblingInspections?.Invalidate(task.Id);
                if (candidate.ClaimCommitted && !candidate.LaunchAccepted && pass.Dispatched == dispatchedBefore)
                    AccountForRunningTask(task);

                // A failed insert must not be re-sent by the next candidate or the held-age sweep.
                heldThisTick.RemoveRange(holdCount, heldThisTick.Count - holdCount);
                candidate.ResetTracking();
                if (databaseFailure)
                {
                    pass.StorageFailures++;
                    candidate.SkipReason = "database-failure";
                    _logger.LogWarning("Dispatch database failure for task {ShortId} ({ErrorType}); continuing admission",
                        DelegationReportFormatter.Short(task.Id), ex.GetBaseException().GetType().Name);
                    if (!candidate.ClaimCommitted)
                        await RecordAdmissionStorageFailureAsync(task, candidate, ex, stoppingToken);
                }
                else
                {
                    candidate.SkipReason = "dispatch-failure";
                    _logger.LogWarning(ex, "Failed to dispatch task {ShortId}",
                        DelegationReportFormatter.Short(task.Id));
                    if (!candidate.LaunchAccepted)
                        await TryFailAdmissionCandidateAsync(task, candidate, ex, stoppingToken);
                }
            }
            finally
            {
                _activeAdmissionCandidate = null;
                if (candidate.LaunchAccepted && pass.Dispatched == dispatchedBefore)
                {
                    pass.Dispatched++;
                    AccountForRunningTask(task);
                }
                if (pass.Dispatched == dispatchedBefore)
                    pass.Skip(ct.IsCancellationRequested ? "canceled" : candidate.SkipReason
                        ?? (heldThisTick.Count > holdCount ? heldThisTick[^1].Kind.ToString()
                            : task.Status == AgentTaskStatus.Queued ? "deferred" : task.Status.ToString()));
            }
        }

        ct.ThrowIfCancellationRequested();
        // CARD-0672 D-2: only a task refused the lease on THIS tick still waits for it.
        // CARD-1427 D-1/D-2: except that a registered waiter whose only hold this tick is a cut
        // prerequisite (inspection pending, observation stale at claim) keeps its turn and its Since.
        var heldOnLease = heldThisTick.Where(h => h.Kind == HoldKind.Lease).Select(h => h.TaskId).ToHashSet();
        var prerequisitePending = heldThisTick.Where(h => h.Kind == HoldKind.SiblingInspectionPending)
            .Select(h => h.TaskId).ToHashSet();
        _leaseWaiters?.ReconcileDispatch(heldOnLease, ready, prerequisitePending);

        var occupantShorts = busyScopes
            .Select(s => DelegationReportFormatter.Short(s.Id))
            .Take(8)
            .ToList();
        try
        {
            await EscalateHeldAgeAsync(
                heldThisTick, lastHeld, holdIndex, queued, active + dispatchedAgainstCap, occupantShorts, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && IsAdmissionStorageFailure(ex))
        {
            _store.Discard();
            _logger.LogWarning("Could not record aged dispatch holds ({ErrorType})", ex.GetBaseException().GetType().Name);
        }

        if (ready is null)
            await DetectQueuedAdmissionStallAsync(queued, localLimit - active - dispatchedAgainstCap, ct);
        ct.ThrowIfCancellationRequested();

        var heldOnRunner = heldThisTick.Count(h =>
            h.Kind is HoldKind.RunnerCapacity or HoldKind.RunnerUnavailable or HoldKind.RunnerDraining or HoldKind.RunnerDisk);
        return new TickResult(
            queued.Count, pass.Dispatched, skippedConcurrency, skippedScope, pass.Failures, 0,
            skippedModelAvailability, skippedRoutingPin, blockedRoutingExhausted, 0, skippedCapacityWait,
            heldOnLease.Count, heldOnRunner, AdmissionStorageFailures: pass.StorageFailures);

        void AccountForRunningTask(AgentTask task)
        {
            if (!AgentTaskRoles.IsSpecialist(task.Role) && string.IsNullOrEmpty(task.RunnerId))
                dispatchedAgainstCap++;
            if (SharedWriterLeaseProjection.Participates(task.Workspace, task.Role))
            {
                var key = ScopeResolver.KeyFor(task.RepoPath, task.WorkingDirectory);
                var scope = ScopeResolver.Resolve(task.Scope, AreasFor(task.RepoPath));
                heldScopes.Add(new SharedWriterLeaseProjection.Holder(
                    task.Id, task.Title, key, scope, task.Workspace, task.WorktreeBranch));
            }
        }

        async Task DispatchCandidateAsync(AgentTask task, AdmissionCandidate candidate)
        {
            if (task.DispatchNotBeforeAt > UtcNow()
                && lastHeld.GetValueOrDefault(task.Id) == WorkspaceAdmissionBusyException.ProblemCode)
            {
                heldThisTick.Add((task.Id, HoldKind.WorkspaceAdmission));
                return;
            }

            if (await HoldForWalledSessionAsync(task, holdIndex, ct))
            {
                heldThisTick.Add((task.Id, HoldKind.RunnerUnavailable));
                return;
            }

            // Old rows can retain the public desktop aliases. Use the canonical null binding
            // before capacity, platform and preparation checks. Persist it before the
            // separate claim context reads the queued row.
            if (!Enum.IsDefined(task.DesktopWorkspaceKind)
                || task.DesktopWorkspaceKind == DesktopWorkspaceKind.Checkout && task.TaskRefWorkspaceBindingId is not null)
            {
                heldThisTick.Add((task.Id, HoldKind.RunnerUnavailable));
                await TraceHeldAsync(task, "desktop_workspace_binding_contradictory", lastHeld, ct);
                return;
            }
            if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly
                && (string.IsNullOrWhiteSpace(task.RunnerId) || RunnerRequestIntent.IsDesktopAlias(task.RunnerId)))
            {
                heldThisTick.Add((task.Id, HoldKind.RunnerUnavailable));
                await TraceHeldAsync(task, "ref_only_requires_remote_runner", lastHeld, ct);
                return;
            }
            if (RunnerRequestIntent.IsDesktopAlias(task.RunnerId))
            {
                task.RunnerId = null;
                // DispatchOneAsync opens a fresh claim context and must read the same binding.
                await _store.SaveAsync(ct);
            }

            var runnerBound = !string.IsNullOrEmpty(task.RunnerId);
            if (!runnerBound
                && !AgentTaskRoles.IsSpecialist(task.Role)
                && active + dispatchedAgainstCap >= localLimit)
            {
                skippedConcurrency++;
                var capDetail = localHost?.Configured is null
                    ? DispatchHoldDetails.ConcurrencyCap(localLimit)
                    : DispatchHoldDetails.HostBudget("local", active + dispatchedAgainstCap,
                        localLimit, localHost.Configured, null);
                heldThisTick.Add((task.Id, HoldKind.ConcurrencyCap));
                if (await TraceHeldAsync(task, capDetail, lastHeld, ct))
                {
                    _logger.LogInformation(
                        "Task {ShortId} held: {Detail}",
                        DelegationReportFormatter.Short(task.Id), capDetail);
                }
                return;
            }

            var taskKey = ScopeResolver.KeyFor(task.RepoPath, task.WorkingDirectory);
            var inLease = SharedWriterLeaseProjection.Participates(task.Workspace, task.Role);
            var taskScope = inLease
                ? ScopeResolver.Resolve(task.Scope, AreasFor(task.RepoPath))
                : ResolvedScope.Empty;

            // The pair decides, not the area (2.3). Only Shared-to-Shared waits; a worktree on
            // either side dispatches and the caller is TOLD, because a worktree collision costs a
            // rebase at merge and blocking it throws away the parallelism worktrees exist to give.
            SharedWriterLeaseProjection.Overlap? blocking = null;
            IReadOnlyList<SharedWriterLeaseProjection.Overlap>? warned = null;
            if (inLease)
            {
                var decision = SharedWriterLeaseProjection.Decide(
                    heldScopes, taskKey, task.Workspace, taskScope, _settings.SerialiseSharedWriters);
                blocking = decision.Blocking;
                warned = decision.Warnings.Count == 0 ? null : decision.Warnings;
            }

            if (blocking is { } held)
            {
                skippedScope++;
                heldThisTick.Add((task.Id, HoldKind.Scope));
                if (await TraceHeldAsync(task, held.Describe(task), lastHeld, ct))
                {
                    // Information, and only on the transition into held - a per-tick line would
                    // write twelve an hour per waiting task and say nothing new after the first.
                    _logger.LogInformation(
                        "Task {ShortId} held behind running task {HolderShortId}: {Detail}",
                        DelegationReportFormatter.Short(task.Id),
                        DelegationReportFormatter.Short(held.Holder.TaskId), held.Describe(task));
                }

                return;
            }

            // CARD-0305: a DATED pin holds its work until the operator's instant. Create returned
            // 200 Queued for exactly this — the pin is why the work exists — so the wait belongs
            // here, ahead of the fleet-hold skip below. Two clocks, two counters, two sentences:
            // "not before" is this card's, "is held" is CARD-0022/0309's.
            if (_routingPins is not null && !AgentTaskRoles.IsSpecialist(task.Role))
            {
                var pin = await _routingPins.FindActiveAsync(task.CardId, task.Role, ct)
                    ?? await _routingPins.FindActiveAsync(null, task.Role, ct);
                if (pin?.NotBefore is { } notBefore && notBefore > UtcNow())
                {
                    skippedRoutingPin++;
                    heldThisTick.Add((task.Id, HoldKind.RoutingPin));
                    if (await TraceHeldAsync(task, $"routing pin not before {notBefore:yyyy-MM-ddTHH:mm:ssZ}; dispatch "
                                + $"paused ({pin.Reason}).", lastHeld, ct))
                    {
                        _logger.LogInformation(
                            "Task {ShortId} held: routing pin not before {NotBefore}",
                            DelegationReportFormatter.Short(task.Id), notBefore);
                    }

                    return;
                }
            }

            // Refuse unsupported remote kinds before any claim, worktree, reused-session input
            // or remote preparation. Desktop Codex is admitted after CARD-0796 qualification.
            if (!DefaultRunnerRoutingPolicy.IsHostKindAdmitted(task.RunnerId, task.AgentKind))
            {
                await BlockRunnerKindAsync(task, DefaultRunnerRoutingPolicy.RunnerKindBlockedReason(
                    task.RunnerId!, task.AgentKind, ModelLevelAliases.For(task.AgentKind, task.ModelLevel)), ct);
                blockedRoutingExhausted++;
                return;
            }

            // CARD-0022: a held model must not spawn. Check-role tasks skip only if the
            // interpreter's own alias is held — a fable hold does not starve haiku checks.
            // CARD-0090: a chain-chosen task re-walks instead of sitting Held on a snapshot
            // alias the operator already listed a fallback for. A Required pin is never
            // rerouted by a tick.
            // CARD-1513: a Rerouted rewalk whose standing agent still launches a held model
            // Blocks instead of falling through to spawn.
            // CARD-0336: a subscription-quota verdict is a dispatch warning, not a skip. Create
            // is the refuse; Tick used to treat Evaluate's warning as quotaRefuse and leave the
            // task Queued with a model-hold event.
            if (_modelAvailability is not null)
            {
                var alias = await DispatchModelAlias.ForTaskAsync(_store.Tasks.ModelAlias, task, task.ModelLevel, task.AgentId, ct);
                var modelHeld = await _modelAvailability.IsHeldAsync(task.AgentKind, alias, ct);

                if (modelHeld)
                {
                    var rewalk = ComplexityRoutingService.IsListGoverned(task) && _complexityRouting is not null
                        ? await TryRewalkQueuedChainAsync(task, alias, ct)
                        : RewalkOutcome.None;
                    if (rewalk == RewalkOutcome.Rerouted)
                    {
                        // Kind/level updated to a survivor that does not launch a held
                        // standing-agent model; fall through to spawn.
                    }
                    else if (rewalk == RewalkOutcome.BlockedStandingAgent)
                    {
                        // Already Blocked for a human. Do not spawn the held model.
                        blockedRoutingExhausted++;
                        return;
                    }
                    else if (rewalk == RewalkOutcome.BlockedRunnerKind)
                    {
                        blockedRoutingExhausted++;
                        return;
                    }
                    else if (rewalk == RewalkOutcome.ClaimLost)
                    {
                        return;
                    }
                    else if (ComplexityRoutingService.IsListGoverned(task)
                        && _complexityRouting is not null
                        && await BlockQueuedChainIfExhaustedAsync(task, ct))
                    {
                        blockedRoutingExhausted++;
                        return;
                    }
                    else
                    {
                        skippedModelAvailability++;
                        if (_capacityRecovery is not null)
                        {
                            var hold = await _modelAvailability.GetActiveHoldAsync(task.AgentKind, alias, ct);
                            await _capacityRecovery.EnsureWaitOnAsync(_store.Tasks.CapacityRecovery, new CapacityWaitRegistration
                            {
                                ConsumerKey = $"task:{task.Id:N}",
                                ConsumerKind = CapacityWaitConsumerKind.QueuedTask,
                                ExecutionKind = task.AgentKind,
                                RequestedKind = task.AgentKind,
                                RequestedAlias = alias,
                                BlockedAt = UtcNow(),
                                TaskId = task.Id,
                                SessionId = task.AgentSessionId,
                                HoldId = hold?.Id,
                                HoldRevision = hold?.Revision ?? 0,
                                HoldAlreadyCleared = hold is null,
                            }, ct);
                            // A new attempt can hit the same reason already traced by an old one.
                            // Its fresh wait must persist even when TraceHeldAsync is silent.
                            await _store.SaveAsync(ct);
                        }

                        heldThisTick.Add((task.Id, HoldKind.ModelHeld));
                        if (await TraceHeldAsync(task, $"{alias} is held; dispatch paused for that model.", lastHeld, ct))
                        {
                            _logger.LogInformation(
                                "Task {ShortId} held: model {Alias} is unavailable",
                                DelegationReportFormatter.Short(task.Id), alias);
                        }

                        return;
                    }
                }
            }

            // A root that has burned through its budget stops dispatching. Work already in flight is
            // left alone — killing it would lose reports that have already been paid for.
            if (await RootIsOverBudgetAsync(task.RootTaskId, ct))
            {
                await BlockAsync(task, $"Run cost ceiling reached (${_settings.MaxCostUsdPerRoot:0.00}).", ct);
                return;
            }

            // CARD-0215 / CARD-0146 S4: a card-bound Worktree task branches from
            // merge-target-or-HEAD, never a sibling. Hold while that sibling's land is in
            // flight. The pipeline-stage case is any IsStage Worktree (TestDesign behind a
            // landing Plan, Code behind Plan, …); helpers use the same git-ancestry hold
            // because a Docs worktree from master would still miss the sibling's commits.
            // Otherwise dispatch with a warning so a superseded plan cannot block Execute.
            if (task.RepairSourceTaskId is Guid repairOwnerId && task.WorktreePath is null)
            {
                var owner = await _store.Tasks.FindTaskUntrackedAsync(repairOwnerId, ct);
                if (owner?.LandRequestedAt is not null)
                {
                    heldThisTick.Add((task.Id, HoldKind.RepairSourceLanding));
                    await TraceHeldAsync(task, $"{DelegationReportFormatter.Short(owner.Id)} is landing", lastHeld, ct);

                    return;
                }
            }

            SiblingBaseGuard? siblingObservation = null;
            CardSiblingInspectionIntent? siblingIntent = null;
            if (task.Workspace == WorkspaceMode.Worktree
                && task.CardId is not null
                && task.WorktreePath is null
                && task.RepairSourceTaskId is null
                && task.SourceLandingOperationId is null)
            {
                if (_siblingInspection is null || _siblingInspections is null)
                    throw new InvalidOperationException("Sibling inspection worker is not registered.");
                // No Git runs here. Durable Held precedes advisory enqueue, so restart re-arms safely.
                using var intentBudget = _siblingInspection.Begin(task.RepoPath ?? "", ct);
                var fallback = await _siblingInspection.ConfiguredDefaultAsync(task, intentBudget, ct);
                if (task.RepoPath is null) return;
                siblingIntent = CardSiblingInspectionIntent.From(task, fallback);
                // CARD-1428 D-4: a read does not consume the result; a lease refusal below reuses it.
                var siblingGuard = _siblingInspections.Peek(siblingIntent);
                if (siblingGuard is null)
                {
                    heldThisTick.Add((task.Id, HoldKind.SiblingInspectionPending));
                    // A consumed land result clears the peek, so the next tick would replace the
                    // landing sentence with the pending sentence and write another Held event.
                    var pendingDetail = DispatchHoldDetails.SiblingInspectionPending;
                    if (lastHeld.TryGetValue(task.Id, out var previousHold)
                        && previousHold.StartsWith("held: ", StringComparison.Ordinal)
                        && previousHold.Contains(" is landing and is not yet in ", StringComparison.Ordinal))
                        pendingDetail = previousHold;
                    await TraceHeldAsync(task, pendingDetail, lastHeld, ct);
                    if (!_siblingInspections.TryEnqueue(siblingIntent))
                        await TraceHeldAsync(task, DispatchHoldDetails.SiblingInspectionCapacity, lastHeld, ct);
                    return;
                }
                if (siblingGuard.Hold is { } heldSibling)
                {
                    // Only a fresh observation lifts a sibling-land hold, so this result is consumed
                    // as before; retention (CARD-1428) is for a result the lease refused to act on.
                    _siblingInspections.Invalidate(task.Id);
                    heldThisTick.Add((task.Id, HoldKind.SiblingLanding));
                    if (await TraceHeldAsync(task, heldSibling.HoldDetail, lastHeld, ct))
                    {
                        _logger.LogInformation(
                            "Task {ShortId} held: {Detail}",
                            DelegationReportFormatter.Short(task.Id), heldSibling.HoldDetail);
                    }

                    return;
                }

                if (!siblingGuard.PendingKnown)
                {
                    _siblingInspections.Invalidate(task.Id);
                    heldThisTick.Add((task.Id, HoldKind.SiblingLanding));
                    await TraceHeldAsync(task, DispatchHoldDetails.SiblingIntegrationUnknown, lastHeld, ct);
                    return;
                }
                siblingObservation = siblingGuard;
            }

            // CARD-2904: a draining runner can already be offline. Check the proposed destination
            // before giving up the old binding. An incompatible redirect can change on a later tick.
            var redirect = DrainRedirectFor(task);
            if (await ClassifyRequiredPlatformAsync(task, redirect?.RedirectTo ?? task.RunnerId, ct) is { } platformGate)
            {
                if (redirect is null && platformGate.Block)
                {
                    await BlockAsync(task, platformGate.Detail, ct);
                    return;
                }

                heldThisTick.Add((task.Id, redirect is null ? HoldKind.RunnerUnavailable : HoldKind.RunnerDraining));
                if (await TraceHeldAsync(task, platformGate.Detail, lastHeld, ct))
                {
                    _logger.LogInformation(
                        "Task {ShortId} held: {Detail}",
                        DelegationReportFormatter.Short(task.Id), platformGate.Detail);
                }

                return;
            }

            // CARD-0633 D-5: a runner-bound task holds cheaply BEFORE any claim - a backoff after a
            // failed preparation, a preparation still in flight, or a runner that cannot take work.
            // Each is one deduplicated Held trace, never a Warning per tick.
            if ((await RemoteHoldForAsync(task, redirect, ct) ?? DesktopDiskHoldFor(task)) is { } runnerHold)
            {
                heldThisTick.Add((task.Id, runnerHold.Kind));
                if (await TraceHeldAsync(task, runnerHold.Detail, lastHeld, ct))
                {
                    _logger.LogInformation(
                        "Task {ShortId} held: {Detail}",
                        DelegationReportFormatter.Short(task.Id), runnerHold.Detail);
                }

                return;
            }

            candidate.ClaimRevision = task.ConcurrencyToken;
            if (_capacityRecovery is { IsEnabled: true }
                && await FindUnfinishedCapacityWaitAsync(task, ct) is { } wait
                && !await TryRedeemCapacityWaitAsync(task, wait, CapacityRedemptionPath.Dispatch, ct,
                    consume: false, candidate))
            {
                skippedCapacityWait++;
                if (task.CapacityWaitId != wait.Id)
                {
                    task.CapacityWaitId = wait.Id;
                    await _store.SaveAsync(ct);
                }
                var detail = $"waiting for {wait.ExecutionKind} capacity ({wait.RequestedAlias ?? "any alias"}); "
                    + $"capacity wait {DelegationReportFormatter.Short(wait.Id)} not yet granted.";
                heldThisTick.Add((task.Id, HoldKind.CapacityWait));
                if (await TraceHeldAsync(task, detail, lastHeld, ct))
                    _logger.LogInformation("Task {ShortId} held: {Detail}", DelegationReportFormatter.Short(task.Id), detail);
                return;
            }

            var outcome = await DispatchOneAsync(task, desktopMemoryPass, siblingObservation, siblingIntent, ct, candidate);
            // CARD-1428 D-4: a result is reused only by a task that is still pre-claim. An outcome
            // that left the queue, committed the claim, lost the row or found the observation
            // stale releases it; a lease refusal keeps it for the next attempt.
            if (siblingIntent is not null && outcome is (DispatchOneResult.Dispatched or DispatchOneResult.HeldForRemotePrep
                    or DispatchOneResult.NotClaimed or DispatchOneResult.SiblingObservationStale))
                _siblingInspections!.Invalidate(task.Id);
            if (outcome == DispatchOneResult.SiblingObservationStale)
            {
                // CARD-1428 D-3: the same intent is re-inspected at once, and the task's lease
                // waiter keeps its turn across this tick (CARD-1427 D-2).
                heldThisTick.Add((task.Id, HoldKind.SiblingInspectionPending));
                await TraceHeldAsync(task, DispatchHoldDetails.SiblingInspectionPending, lastHeld, ct);
                if (!_siblingInspections!.TryEnqueue(siblingIntent!))
                    await TraceHeldAsync(task, DispatchHoldDetails.SiblingInspectionCapacity, lastHeld, ct);
                return;
            }

            if (outcome == DispatchOneResult.HeldOnLease)
            {
                var leaseDetail = await DescribeLeaseHoldAsync(task, ct);
                heldThisTick.Add((task.Id, HoldKind.Lease));
                await RegisterLeaseWaiterAsync(task, waiterKeys, ct);
                if (await TraceHeldAsync(task, leaseDetail, lastHeld, ct))
                {
                    _logger.LogInformation(
                        "Task {ShortId} held: {Detail}",
                        DelegationReportFormatter.Short(task.Id), leaseDetail);
                }

                return;
            }

            if (outcome == DispatchOneResult.HeldForRemotePrep)
            {
                // The claim is committed and the preparer owns the network work; the task
                // stays Queued and a later tick launches into the recorded mirror.
                var since = _remotePrep!.IsInFlight(task.Id, out var began) ? began : UtcNow();
                var prepDetail = DispatchHoldDetails.RemoteMirrorRequested(task.RunnerId ?? RunnerPlatformWire.DesktopId, since);
                heldThisTick.Add((task.Id, HoldKind.RemotePrep));
                if (await TraceHeldAsync(task, prepDetail, lastHeld, ct))
                {
                    _logger.LogInformation(
                        "Task {ShortId} held: {Detail}",
                        DelegationReportFormatter.Short(task.Id), prepDetail);
                }

                return;
            }

            if (outcome == DispatchOneResult.HeldForAgent)
            {
                var agentDetail = await DescribeAgentWaitAsync(task, ct);
                heldThisTick.Add((task.Id, HoldKind.PinnedAgent));
                if (await TraceHeldAsync(task, agentDetail, lastHeld, ct))
                {
                    _logger.LogInformation(
                        "Task {ShortId} held: {Detail}",
                        DelegationReportFormatter.Short(task.Id), agentDetail);
                }

                return;
            }

            if (outcome == DispatchOneResult.HeldOnParallel)
            {
                // The claim transaction already wrote the one deduped Held row.
                heldThisTick.Add((task.Id, HoldKind.Parallel));
                return;
            }

            if (outcome == DispatchOneResult.HeldOnMemory)
            {
                var detail = _desktopMemoryHoldDetail
                    ?? DispatchHoldDetails.DesktopLaunchMemory(
                        "unknown", null, null, _settings.DesktopLaunchMemoryFloorMb);
                _desktopMemoryHoldDetail = null;
                heldThisTick.Add((task.Id, HoldKind.DesktopMemory));
                if (await TraceHeldAsync(task, detail, lastHeld, ct))
                {
                    _logger.LogInformation(
                        "Task {ShortId} held: {Detail}",
                        DelegationReportFormatter.Short(task.Id), detail);
                }

                return;
            }

            if (outcome == DispatchOneResult.HeldOnWorkspaceAdmission)
            {
                var retryAt = UtcNow() + WorkspaceAdmissionBusyException.RetryDelay();
                var updated = await _store.DeferDispatchNotBeforeAsync(task.Id, task.ConcurrencyToken, retryAt, ct);
                if (updated != 0)
                {
                    heldThisTick.Add((task.Id, HoldKind.WorkspaceAdmission));
                    await TraceHeldAsync(task, WorkspaceAdmissionBusyException.ProblemCode, lastHeld, ct);
                }
                return;
            }

            if (outcome == DispatchOneResult.HeldOnRunnerRead)
            {
                // CARD-2463: nothing was launched; the task stays Queued and backs off like a busy workspace.
                var retryAt = UtcNow() + RunnerLaunchDeferredException.RetryDelay();
                var updated = await _store.DeferDispatchNotBeforeAsync(task.Id, task.ConcurrencyToken, retryAt, ct);
                if (updated != 0)
                {
                    heldThisTick.Add((task.Id, HoldKind.RunnerUnavailable));
                    await TraceHeldAsync(task, RunnerLaunchDeferredException.ProblemCode, lastHeld, ct);
                }
                return;
            }

            if (outcome == DispatchOneResult.Dispatched)
            {
                pass.Dispatched++;
                AccountForRunningTask(task);

                // Dispatched anyway, but the caller owes somebody a rebase - say which task and
                // which branch. Written after the dispatch so a launch that throws leaves no
                // warning about work that never started.
                if (warned is not null)
                {
                    var warnedAt = UtcNow();
                    foreach (var overlap in warned)
                    {
                        _store.Tasks.AddTaskEvent(new AgentTaskEvent
                        {
                            Id = Guid.NewGuid(),
                            AgentTaskId = task.Id,
                            Type = AgentTaskEventType.Warning,
                            Detail = overlap.Describe(task),
                            At = warnedAt,
                        });
                    }

                    await _store.SaveAsync(ct);
                }

                // The other half of the transition: a task that was held and now runs.
                if (lastHeld.TryGetValue(task.Id, out var releasedDetail))
                {
                    _logger.LogInformation(
                        "Task {ShortId} released: hold cleared (last reason: {Detail})",
                        DelegationReportFormatter.Short(task.Id), releasedDetail);
                }
            }
        }
    }

    /// <summary>
    /// CARD-0727 D-8. An unlaunched, non-SourceLanding task on a draining runner with an eligible
    /// redirect is moved before the ordinary gates. The row is saved before any request to the target.
    /// The tick's Queued list is a snapshot: a mirror can record its path after that load, and an
    /// earlier claim rollback can detach the instance. Reload before reading the path, reattaching
    /// when the tracker was cleared, and leave the row alone when it is no longer a queued task
    /// with no session on this runner.
    /// CARD-0824 D-3 (review 3a354688): a task still bound to a workspace slot on this runner moves only
    /// after this runner confirms the slot released; until then the row keeps this runner and the slot, and
    /// the hold names <see cref="WorkspaceSlotCodes.ReleasePending"/>. A lease is never left on the old
    /// runner while the task is bound to the new one. Review f4c293bc D-1: an old runner that keeps answering
    /// <see cref="WorkspaceSlotCodes.UnknownSlot"/> is asked a bounded number of times; then the hold names
    /// <see cref="WorkspaceSlotCodes.ReleaseStuck"/> until an operator records the release.
    /// </summary>
    private async Task<(string RunnerId, string? SlotHold)> RebindDrainingAsync(
        AgentTask task, string runnerId, RunnerState state, CancellationToken ct)
    {
        if (!await ReloadForDrainRebindAsync(task, ct)
            || task.Status != AgentTaskStatus.Queued
            || task.AgentSessionId is not null
            || task.SourceLandingOperationId is not null
            || !string.Equals(task.RunnerId, runnerId, StringComparison.Ordinal))
            return (task.RunnerId ?? runnerId, null);

        var target = state.RedirectTo!;
        if (task.RemoteWorkspaceSlotId is { } slotId && task.RemoteWorkspaceSlotReleasedAt is null)
        {
            var release = await ReleaseSlotBeforeRebindAsync(task, runnerId, ct);
            if (release == SlotRelease.Stuck)
                return (runnerId, DispatchHoldDetails.WorkspaceSlotReleaseStuck(
                    runnerId, slotId, task.RemoteWorkspaceSlotGeneration ?? 0, target));
            if (release != SlotRelease.Released)
                return (runnerId, DispatchHoldDetails.WorkspaceSlotReleasePending(
                    runnerId, slotId, task.RemoteWorkspaceSlotGeneration ?? 0, target));
        }
        var oldPath = task.RemoteWorktreePath;
        if (_remoteWorkspace is not null && !string.IsNullOrWhiteSpace(oldPath))
        {
            var residue = await _remoteWorkspace.RemoveMirrorAsync(task, ct, task.WorktreeBaseSha);
            if (residue is not null)
            {
                _store.Tasks.AddTaskEvent(new AgentTaskEvent
                {
                    Id = Guid.NewGuid(),
                    AgentTaskId = task.Id,
                    Type = AgentTaskEventType.Warning,
                    Detail = $"Remote mirror {oldPath} could not be removed from runner '{runnerId}'; the task still moves.",
                    At = UtcNow(),
                });
            }
        }

        task.RunnerId = target;
        task.ConcurrencyToken = Guid.NewGuid();
        task.RemoteWorktreePath = null;
        task.RemotePrepFailures = 0;
        task.DispatchNotBeforeAt = null;
        _store.Tasks.AddTaskEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = task.Id,
            Type = AgentTaskEventType.Warning,
            Detail = $"runner drain_redirect from={runnerId} to={target} reason={state.DrainReason}",
            At = UtcNow(),
        });
        await _store.SaveAsync(ct);
        return (target, null);
    }

    /// <summary>
    /// D-3: the idempotent slot release, sent to the runner the row is still bound to. Only a released,
    /// already free or quarantined reply stamps the release and lets the rebind go on; a refusal, a lost
    /// reply or a missing transport keeps the task on this runner for the next tick.
    /// Review f4c293bc D-1: an unknown slot or unconfirmed generation counts against the bound the
    /// terminal reconciler uses (<see cref="WorkspaceSlotReleaseService.UnknownSlotAttempts"/>, one shared count); once
    /// it is spent the runner is not asked again and the task waits for an operator's recorded release. An unknown
    /// slot is never taken as a release: the lease may still be held where the server cannot see it.
    /// </summary>
    private async Task<SlotRelease> ReleaseSlotBeforeRebindAsync(AgentTask task, string runnerId, CancellationToken ct)
    {
        if (_remoteWorkspace is null)
            return SlotRelease.Pending;
        var slotId = task.RemoteWorkspaceSlotId;
        var generation = task.RemoteWorkspaceSlotGeneration;
        var path = task.RemoteWorktreePath;
        var attempt = task.Attempt;
        var token = task.ConcurrencyToken;
        var desktopBinding = task.TaskRefWorkspaceBindingId;
        var releaseStore = _store.WorkspaceSlots;
        var history = await releaseStore.ReadHistoryAsync(task, ct);
        if (history is null)
            return SlotRelease.Pending;
        Guid? store = null;
        if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
        {
            if (history.PreparationId is not Guid preparation)
                return SlotRelease.Pending;
            store = _runners?.GetLiveStoreId(runnerId);
            // Keep the ref and baseline checks on the preparation that produced this lease.
            var owners = await _store.ListMirrorOwnerStoreIdsAsync(
                task.Id, attempt, runnerId, preparation, task.WorktreeBranch, task.WorktreeBaseSha, path, ct);
            if (store is null || generation is null or <= 0 || owners.Count != 1
                || !Guid.TryParse(owners[0], out var recordedStore) || recordedStore != store)
                return SlotRelease.Pending;
        }
        if (history.Stuck || history.Refusals >= WorkspaceSlotReleaseService.UnknownSlotAttempts)
            return SlotRelease.Stuck;
        PhoneHomeWorkspaceSlotReleaseResponse response;
        try
        {
            response = await _remoteWorkspace.ReleaseSlotAsync(task, history.RunnerStoreId, ct);
        }
        catch (ConflictException ex) when (WorkspaceSlotReleaseService.UnconfirmedReason(ex) is { } reason)
        {
            var stuck = WorkspaceSlotReleaseService.RecordUnknown(releaseStore, task, history, UtcNow(), reason);
            await _store.SaveAsync(ct);
            _logger.LogWarning("Workspace slot {Slot} of task {Task} refused by draining runner {Runner} (attempt {Attempt}): {Reason}",
                task.RemoteWorkspaceSlotId, task.Id, runnerId, history.Refusals + 1, reason);
            return stuck ? SlotRelease.Stuck : SlotRelease.Pending;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning("Workspace slot {Slot} of task {Task} on draining runner {Runner} was not released: {Reason}",
                task.RemoteWorkspaceSlotId, task.Id, runnerId, ex.Message);
            return SlotRelease.Pending;
        }

        WorkspaceSlotReleaseService.LogDeferred(_logger, task, response);
        if (response.Outcome is not ("released" or "already_free" or "quarantined")
            || response.SlotId != slotId || response.Generation != generation)
            return SlotRelease.Pending;
        if (store is not null && (_runners?.GetLiveStoreId(runnerId) != store
            || !await ReloadForDrainRebindAsync(task, ct) || task.Status != AgentTaskStatus.Queued
            || task.AgentSessionId is not null || task.RunnerId != runnerId || task.Attempt != attempt
            || task.ConcurrencyToken != token || task.DesktopWorkspaceKind != DesktopWorkspaceKind.RefOnly
            || task.TaskRefWorkspaceBindingId != desktopBinding || task.RemoteWorkspaceSlotId != slotId
            || task.RemoteWorkspaceSlotGeneration != generation || task.RemoteWorktreePath != path))
            return SlotRelease.Pending;
        task.RemoteWorkspaceSlotReleasedAt = UtcNow();
        task.RemoteWorktreePath = null;
        _store.Tasks.AddTaskEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = task.Id,
            Type = AgentTaskEventType.Warning,
            Detail = $"workspace slot {task.RemoteWorkspaceSlotId} generation {task.RemoteWorkspaceSlotGeneration} {response.Outcome} on draining runner '{runnerId}' before the drain redirect.",
            At = UtcNow(),
        });
        await _store.SaveAsync(ct);
        return SlotRelease.Released;
    }

    private enum SlotRelease { Released, Pending, Stuck }

    /// <summary>
    /// Re-reads <paramref name="task"/> so a drain rebind uses the row the database has now.
    /// A detached instance (an earlier rollback cleared the tracker) is attached first;
    /// Reload throws on a detached entity.
    /// </summary>
    private async Task<bool> ReloadForDrainRebindAsync(AgentTask task, CancellationToken ct)
    {
        if (!await _store.TaskRowExistsAsync(task.Id, ct))
            return false;
        if (_store.IsDetached(task))
            _store.Attach(task);
        await _store.ReloadAsync(task, ct);
        return true;
    }

    private RunnerState? DrainRedirectFor(AgentTask task)
    {
        if (_runners is null || task.RunnerId is not { Length: > 0 } runnerId
            || task.AgentSessionId is not null || task.SourceLandingOperationId is not null)
            return null;
        var state = _runners.DrainState(runnerId);
        if (state is not { Draining: true, RetiredAt: null, RedirectTo: { } target }
            || _phoneHome?.AllowsDelegatedTasks(target) != true
            || _runners.DrainState(target) is { Draining: true } or { RetiredAt: not null })
            return null;
        try
        {
            _runners.Resolve(target);
            return state;
        }
        catch (Exception ex) when (ex is ServiceUnavailableException or ConflictException)
        {
            return null;
        }
    }

    /// <summary>
    /// CARD-2121. True only for an inspection-gate row with no retained result, so that row sorts
    /// last. A cached result, and every row that is not the gate, stays on CreatedAt then Id.
    /// </summary>
    private bool DemoteResultlessInspection(AgentTask task) =>
        _siblingInspections is not null
        && task.Workspace == WorkspaceMode.Worktree
        && task.CardId is not null
        && task.WorktreePath is null
        && task.RepairSourceTaskId is null
        && task.SourceLandingOperationId is null
        && !_siblingInspections.HasRetainedResult(task.Id);

    // Desktop aliases have been normalized to an empty binding. Keep housekeeping available.
    private (HoldKind Kind, string Detail)? DesktopDiskHoldFor(AgentTask task)
    {
        if (task.Workspace != WorkspaceMode.Worktree || !string.IsNullOrEmpty(task.RunnerId))
            return null;
        try
        {
            return DiskHoldFor(RunnerPlatformWire.DesktopId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Desktop disk floor could not be read. Worktree dispatch stays open");
            return null;
        }
    }

    private (HoldKind Kind, string Detail)? DiskHoldFor(string runnerId) =>
        _diskPressure?.Read(runnerId, retainStaleHold: true) is { Hold: true } low
            ? (HoldKind.RunnerDisk, $"runner_disk_low: {runnerId} {low.Disk.Path} has {low.Disk.FreeBytes} free bytes")
            : null;

    /// <summary>
    /// CARD-0633 D-5 gates (a)-(c) for a runner-bound task, in that order. Null means claim as
    /// usual. Without a runner directory the claim path's "unavailable in this process" warning
    /// still applies, so this stays silent.
    /// </summary>
    private async Task<(HoldKind Kind, string Detail)?> RemoteHoldForAsync(
        AgentTask task, RunnerState? redirect, CancellationToken ct)
    {
        // CARD-2140 S3a D-1, S3b-1 (d): the launch boundary for a direct slot. Any attempt of the task launches in its slot
        // while the slot is unreleased and unclaimed (the runner still holds the lease for the task). Once the release pass
        // has claimed it the runner may free it at any time, so a requeued attempt waits for the pass to return it to the
        // pending sentinel, which then leases a new slot.
        // Review 84f428f4 D-2: a requeue saved after the pass stamped the release owes the pass nothing, so the re-arm is made
        // here from the database state; the next tick leases a new slot.
        if (WindowsSlotCheckout.IsDirectSlot(task) && !WindowsSlotCheckout.DirectSlotHeld(task))
        {
            if (task.Status == AgentTaskStatus.Queued && task.RemoteWorkspaceSlotReleasedAt is not null)
                await _store.WorkspaceSlots.RearmStampedAsync(task, WindowsSlotCheckout.Pending(task.Id), ct);
            return (HoldKind.DirectSlotRearm, DispatchHoldDetails.DirectSlotRearm(
                task.RemoteWorkspaceSlotId!, task.RemoteWorkspaceSlotGeneration ?? 0, task.RemoteWorkspaceSlotReleasedAt is not null));
        }
        // CARD-2140 S2: a direct slot preparation in flight holds like a runner mirror does.
        if (string.IsNullOrEmpty(task.RunnerId) && WindowsSlotCheckout.IsPending(task.WorktreePath)
            && _remotePrep is not null && _remotePrep.IsInFlight(task.Id, out var directSince))
            return (HoldKind.RemotePrep, DispatchHoldDetails.RemoteMirrorRequested(RunnerPlatformWire.DesktopId, directSince));
        if (_runners is null || task.RunnerId is not { Length: > 0 } runnerId)
            return null;
        // A mirror in flight belongs to the runner it was asked of. Rebinding first lets that
        // mirror's path land on the redirect, and the task then launches there in a directory
        // that exists only on the drained runner. The next tick rebinds and removes it.
        if (_remotePrep is not null && _remotePrep.IsInFlight(task.Id, out var since))
            return (HoldKind.RemotePrep, DispatchHoldDetails.RemoteMirrorRequested(runnerId, since));
        if (redirect is not null)
        {
            (runnerId, var slotHold) = await RebindDrainingAsync(task, runnerId, redirect, ct);
            if (slotHold is not null)
                return (HoldKind.RunnerDraining, slotHold);
        }
        if (task.DispatchNotBeforeAt is { } notBefore && notBefore > UtcNow())
        {
            return (HoldKind.RemotePrepBackoff,
                DispatchHoldDetails.RemotePrepBackoff(runnerId, task.RemotePrepFailures, notBefore));
        }
        try
        {
            _runners.ResolveForNewWork(runnerId);
        }
        catch (Exception ex) when (ex is ServiceUnavailableException or ConflictException)
        {
            if (ex is HttpException http && http.Code is PhoneHomeProblemTypes.RunnerDraining or PhoneHomeProblemTypes.RunnerRetired)
            {
                var state = _runners.DrainState(runnerId);
                return (HoldKind.RunnerDraining,
                    DispatchHoldDetails.RunnerDraining(runnerId, state?.DrainReason, state?.RedirectTo));
            }

            return (HoldKind.RunnerUnavailable, DispatchHoldDetails.RunnerUnavailable(runnerId, ex.Message));
        }

        // CARD-0653: declared seats, before any claim or remote prep. Failed and stopped
        // sessions do not reserve. In-flight mirrors and prepared-but-unlaunched tasks do.
        if (DiskHoldFor(runnerId) is { } diskHold)
            return diskHold;
        var runnerLimit = _hostLimits.GetValueOrDefault(runnerId);
        if ((runnerLimit?.Effective ?? _runners.DeclaredCapacity(runnerId)) is int capacity)
        {
            var (occupied, seats) = await ReadRunnerOccupancyAsync(runnerId, task.Id, ct);
            if (occupied >= capacity)
            {
                var detail = runnerLimit?.Configured is null
                    ? DispatchHoldDetails.RunnerAtCapacity(runnerId, occupied, capacity)
                    : DispatchHoldDetails.HostBudget(runnerId, occupied, capacity, runnerLimit.Configured, runnerLimit.Declared);
                var unowned = seats.Where(s => s.ShowInCapacityHold).Select(s => s.SessionId).Order().ToList();
                if (unowned.Count > 0)
                {
                    const int limit = 3;
                    var ids = unowned.Take(limit).Select(DelegationReportFormatter.Short);
                    var more = unowned.Count > limit ? $" (+{unowned.Count - limit} more)" : "";
                    detail += $" Sessions with no open task: {string.Join(", ", ids)}{more}.";
                }
                return (HoldKind.RunnerCapacity, detail);
            }
        }

        return null;
    }

    private async Task<(int Occupied, List<RunnerSeatRow> Seats)> ReadRunnerOccupancyAsync(
        string runnerId, Guid exceptTaskId, CancellationToken ct, bool excludeRetainedSessions = false)
    {
        var seats = await _store.ListRunnerSeatsAsync(runnerId, excludeRetainedSessions, ct);
        var pendingLaunch = await _store.CountPendingLaunchTasksAsync(runnerId, exceptTaskId, ct);
        var inFlight = _remotePrep?.InFlightCount(runnerId, exceptTaskId) ?? 0;
        return (seats.Count + pendingLaunch + inFlight, seats);
    }

    /// <summary>
    /// CARD-0672 D-2: a task refused the lease waits for it where a land can see it. The key is the
    /// repository's common directory, as the lease's own; if git cannot say, the full repository
    /// path stands in, which still matches a land on the same path.
    /// </summary>
    private async Task RegisterLeaseWaiterAsync(
        AgentTask task, Dictionary<string, string> waiterKeys, CancellationToken ct)
    {
        if (_leaseWaiters is null || task.RepoPath is not { Length: > 0 } repository)
            return;
        if (!waiterKeys.TryGetValue(repository, out var common))
        {
            common = Path.GetFullPath(repository);
            if (_landingGit is not null)
            {
                try
                {
                    common = await _landingGit.CommonDirectoryAsync(repository, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "Lease waiter key for {Repository} falls back to the full path", repository);
                }
            }

            waiterKeys[repository] = common;
        }

        var compatible = DelegationWorktreeService.IsOrdinaryPreflightTask(task)
            && !await _store.TaskHasParkAsync(task.Id, ct);
        _leaseWaiters.Register(common, task.Id, RepositoryLeasePurposes.Dispatch, _timeProvider.GetUtcNow(), compatible);
    }

    internal async Task<bool> TraceHeldAsync(
        AgentTask task, string detail, Dictionary<Guid, string> lastHeld, CancellationToken ct)
    {
        await using var readinessLock = RemoteWorkspaceReadiness.IsInFlight(detail) && !_store.InTransaction
            ? await _store.BeginAsync(ct) : null;
        if (RemoteWorkspaceReadiness.IsInFlight(detail))
        {
            var current = await _store.ReadQueuedTaskSkipLockedAsync(task.Id, ct);
            if (current is null || current.Status != AgentTaskStatus.Queued
                || !string.IsNullOrWhiteSpace(current.RemoteWorktreePath)) return false;
        }
        if (lastHeld.TryGetValue(task.Id, out var previous) && previous == detail)
            return false;
        _store.Tasks.AddTaskEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Held,
            Detail = detail, At = UtcNow(),
        });
        await _store.SaveAsync(ct);
        if (readinessLock is not null) await readinessLock.CommitAsync(ct);
        lastHeld[task.Id] = detail;
        return true;
    }

    /// <summary>The deferred kill is tried every two minutes, so this outlasts a restart of the runner.</summary>
    private static readonly TimeSpan WalledSessionLimit = TimeSpan.FromMinutes(30);

    /// <summary>
    /// CARD-2806: the stop at a usage wall is best-effort and nobody reads a refusal there. So the next attempt waits here
    /// until the end of the old process is proven, by the row or by its owed stop, and no runner is asked. After the
    /// limit the task fails with its old session, so that a retry asks about it and the operator can accept the risk.
    /// </summary>
    private async Task<bool> HoldForWalledSessionAsync(AgentTask task, QueuedHoldIndex index, CancellationToken ct)
    {
        if (index.Walled.GetValueOrDefault(task.Id) is not { } old)
            return false;
        var since = index.HeldRows.GetValueOrDefault(task.Id)?
            .Where(row => row.Detail.StartsWith(DispatchHoldDetails.WalledSessionPrefix, StringComparison.Ordinal))
            .Select(row => (DateTime?)row.At).Min();
        if (since is { } start && UtcNow() - start >= WalledSessionLimit)
        {
            task.AgentSessionId = old.SessionId;
            await FailAndNotifyAsync(task,
                $"The next attempt was not started: the end of session {old.SessionId:D} on runner '{old.RunnerId ?? "desktop"}' "
                + $"was not confirmed within {WalledSessionLimit.TotalMinutes:0} minutes after a usage wall, so its process may "
                + "still run. A retry asks about that session first.", "walled-session", ct);
            return true;
        }
        var detail = DispatchHoldDetails.WalledSession(old.SessionId, old.RunnerId, WalledSessionLimit);
        if (await TraceHeldAsync(task, detail, index.LastHeld, ct))
            _logger.LogInformation("Task {ShortId} held: {Detail}", DelegationReportFormatter.Short(task.Id), detail);
        return true;
    }

    /// <summary>
    /// Strictly after the stint floor. Equal timestamps break by <see cref="Guid.CompareTo(Guid)"/>.
    /// </summary>
    private static bool IsAfterStintFloor(DateTime at, Guid id, DateTime floorAt, Guid floorId) =>
        at > floorAt || (at == floorAt && id.CompareTo(floorId) > 0);

    private async Task<QueuedHoldIndex> LoadQueuedHoldIndexAsync(
        IReadOnlyList<Guid> queuedIds, CancellationToken ct)
    {
        var index = new QueuedHoldIndex();
        if (queuedIds.Count == 0)
            return index;
        foreach (var walled in await _store.Tasks.ListUnendedWalledSessionsAsync(queuedIds, ct))
            index.Walled[walled.TaskId] = walled;
        var rows = await _store.ListHoldEventsAsync(queuedIds, ct);
        foreach (var group in rows.GroupBy(e => e.AgentTaskId))
        {
            // Event ids are random guids, not insertion order. The last Dispatched row is
            // the greatest (At, Id) under Guid.CompareTo, the same tie-break as
            // ThenByDescending(e => e.Id) on Held. A row is in the stint only when its
            // pair is strictly greater, so a same-timestamp Held ordered after that id
            // still dedupes and one ordered before still starts a new row.
            var floorAt = DateTime.MinValue;
            var floorId = Guid.Empty;
            var hasDispatch = false;
            foreach (var row in group)
            {
                if (row.Type != AgentTaskEventType.Dispatched)
                    continue;
                if (!hasDispatch || IsAfterStintFloor(row.At, row.Id, floorAt, floorId))
                {
                    floorAt = row.At;
                    floorId = row.Id;
                    hasDispatch = true;
                }
            }

            bool InStint(DateTime at, Guid id) =>
                hasDispatch
                    ? IsAfterStintFloor(at, id, floorAt, floorId)
                    : at > DateTime.MinValue;

            // CARD-1100: dedupe against this stint only. The same sentence after a
            // re-queue must write a new Held row, or HeldSince and the pipeline reason stay unset.
            var lastHeld = group
                .Where(e => e.Type == AgentTaskEventType.Held && InStint(e.At, e.Id))
                .OrderByDescending(e => e.At).ThenByDescending(e => e.Id)
                .FirstOrDefault();
            if (lastHeld is not null)
                index.LastHeld[group.Key] = lastHeld.Detail;

            var stint = group
                .Where(e => e.Type == AgentTaskEventType.Held && InStint(e.At, e.Id))
                .OrderBy(e => e.At).ThenBy(e => e.Id)
                .ToList();
            var firstHeld = stint.FirstOrDefault();
            if (firstHeld is not null)
                index.HeldSince[group.Key] = firstHeld.At;
            index.Floor[group.Key] = floorAt;
            index.HeldRows[group.Key] = stint.Select(e => (e.At, e.Detail)).ToList();

            foreach (var aged in group.Where(e => e.Type == AgentTaskEventType.HeldAged && InStint(e.At, e.Id)))
            {
                if (aged.Detail.StartsWith(DispatchHoldDetails.WarningPrefix, StringComparison.Ordinal))
                    index.Warned.Add(group.Key);
                if (aged.Detail.StartsWith(DispatchHoldDetails.ErrorPrefix, StringComparison.Ordinal))
                    index.Errored.Add(group.Key);
            }
        }

        return index;
    }

    private async Task<string> DescribeLeaseHoldAsync(AgentTask task, CancellationToken ct)
    {
        if (_repositoryLeases is not null && task.RepoPath is not null)
        {
            var observed = await _repositoryLeases.FindOwnerAsync(task.RepoPath, ct);
            if (observed?.State == RepositoryLeaseOwnerState.Known)
                return DispatchHoldDetails.LeaseHeldByOwner(observed.TaskId, observed.Purpose, observed.AcquiredAt,
                    await FindLandingStepAsync(observed, ct));
            if (observed?.State == RepositoryLeaseOwnerState.Unknown)
            {
                var reason = await _repositoryLeases.DescribeUnavailableAsync(task.RepoPath, ct);
                if (!string.IsNullOrWhiteSpace(reason))
                    return DispatchHoldDetails.LeaseFenced(reason);
                var admission = await FindRunningLandMatchAsync(task, ct);
                if (admission is not null)
                    return DispatchHoldDetails.LeaseUnknownAdmissionWriter(
                        DelegationReportFormatter.Short(admission.Holder.Id),
                        admission.Holder.Title,
                        DelegationReportFormatter.Short(admission.Request.Id));
                return DispatchHoldDetails.LeaseOccupiedUnknown;
            }
        }

        var running = await FindRunningLandMatchAsync(task, ct);
        if (running is not null)
        {
            return DispatchHoldDetails.LeaseHeldByLand(
                DelegationReportFormatter.Short(running.Holder.Id),
                running.Holder.Title,
                DelegationReportFormatter.Short(running.Request.Id),
                running.Request.StartedAt ?? running.Request.RequestedAt);
        }

        if (_repositoryLeases is not null && task.RepoPath is not null)
        {
            var reason = await _repositoryLeases.DescribeUnavailableAsync(task.RepoPath, ct);
            if (!string.IsNullOrWhiteSpace(reason))
                return DispatchHoldDetails.LeaseFenced(reason);
        }

        return DispatchHoldDetails.LeaseOccupiedUnknown;
    }

    /// <summary>CARD-0743: the step of the landing that holds the lease now; null for another holder or an unknown step.</summary>
    private async Task<LandingCurrentStep?> FindLandingStepAsync(RepositoryLeaseOwner owner, CancellationToken ct)
    {
        if (owner is not { Purpose: RepositoryLeasePurposes.Land, TaskId: Guid landing, AcquiredAt: { } acquired })
            return null;
        try
        {
            return LandingCurrentStep.Find(await _store.FindLandProgressAsync(landing, ct), acquired);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && IsAdmissionStorageFailure(ex))
        {
            // The step only describes the hold; a failed read of it must not cost the task an admission retry.
            _logger.LogDebug(ex, "The current step of the landing of task {TaskId} could not be read", landing);
            return null;
        }
    }

    private async Task<RunningLandMatch?> FindRunningLandMatchAsync(AgentTask task, CancellationToken ct)
    {
        var taskKey = ScopeResolver.KeyFor(task.RepoPath, task.WorkingDirectory);
        var running = await _store.ListRunningLandRequestsAsync(ct);
        var match = running
            .Where(x => ScopeResolver.KeyFor(x.Holder.RepoPath, x.Holder.WorkingDirectory) == taskKey)
            .OrderBy(x => x.Request.StartedAt ?? DateTime.MaxValue)
            .ThenBy(x => x.Request.Id)
            .FirstOrDefault();
        return match is null ? null : new RunningLandMatch(match.Holder, match.Request);
    }

    private sealed record RunningLandMatch(AgentTask Holder, AgentTaskLandRequest Request);

    private async Task<string> DescribeAgentWaitAsync(AgentTask task, CancellationToken ct)
    {
        if (task.AgentId is not Guid pinId)
            return DispatchHoldDetails.PinnedAgentNoOpenTask("(none)", AgentStatus.Stopped);

        var agent = await _store.Tasks.FindAgentUntrackedAsync(pinId, ct);
        if (agent is null)
            return DispatchHoldDetails.PinnedAgentNoOpenTask("retired", AgentStatus.Stopped, pinId);

        if (agent.IsPoolDelegate)
        {
            var parked = await _store.FindParkedPinnedTaskAsync(agent.Id, task.Id, ct);
            if (parked is null)
                return DispatchHoldDetails.PinnedAgentNoOpenTask(agent.Name, agent.Status, agent.Id);

            return DispatchHoldDetails.PinnedAgentParkedOn(
                agent.Name, DelegationReportFormatter.Short(parked.Id), parked.Status);
        }

        if (await LiveSessionIdOfAsync(agent, ct) is not Guid session)
            return DispatchHoldDetails.StandingAgentNoSession(agent.Name);

        var busy = await _store.FindBusyStandingTaskAsync(agent.Id, task.Id, session, ct);
        if (busy is null)
            return DispatchHoldDetails.StandingAgentNoSession(agent.Name);

        return DispatchHoldDetails.StandingAgentBusy(
            agent.Name, DelegationReportFormatter.Short(busy.Id), busy.Status);
    }

    private async Task EscalateHeldAgeAsync(
        IReadOnlyList<(Guid TaskId, HoldKind Kind)> heldThisTick,
        Dictionary<Guid, string> lastHeld,
        QueuedHoldIndex index,
        IReadOnlyList<AgentTask> queued,
        int running,
        IReadOnlyList<string> occupantShorts,
        CancellationToken ct)
    {
        if (heldThisTick.Count == 0)
            return;
        var now = UtcNow();
        var byId = queued.ToDictionary(t => t.Id);
        var changed = new HashSet<Guid>();
        foreach (var (taskId, kind) in heldThisTick)
        {
            if (kind == HoldKind.RoutingPin)
                continue;
            if (!index.HeldSince.TryGetValue(taskId, out var heldSince))
                continue;
            if (!byId.TryGetValue(taskId, out var task))
                continue;
            if (!lastHeld.TryGetValue(taskId, out var reason) || string.IsNullOrEmpty(reason))
                continue;
            var age = (now - heldSince).TotalSeconds;
            if (age < _settings.DispatchHeldWarningSeconds)
                continue;
            var seconds = (int)age;
            // CARD-0672 D-3: the rows loaded at the start of this tick. A row this tick wrote is
            // stamped now, so it adds no time.
            var ledger = DispatchHoldLedger.FromRows(
                index.HeldRows.TryGetValue(taskId, out var rows) ? rows : [],
                index.Floor.TryGetValue(taskId, out var floor) ? floor : DateTime.MinValue,
                now);
            if (age >= _settings.DispatchHeldWarningSeconds && !index.Warned.Contains(taskId))
            {
                var detail = DispatchHoldDetails.Escalation(
                    DispatchHoldDetails.WarningPrefix, seconds, heldSince, task.CreatedAt, reason,
                    running, _settings.MaxConcurrentTasks, occupantShorts, ledger);
                _store.Tasks.AddTaskEvent(new AgentTaskEvent
                {
                    Id = Guid.NewGuid(), AgentTaskId = taskId, Type = AgentTaskEventType.HeldAged,
                    Detail = detail, At = now,
                });
                index.Warned.Add(taskId);
                changed.Add(taskId);
                LogHeldAged(LogLevel.Warning, taskId, detail, ledger);
            }

            if (age >= _settings.DispatchHeldErrorSeconds && !index.Errored.Contains(taskId))
            {
                var detail = DispatchHoldDetails.Escalation(
                    DispatchHoldDetails.ErrorPrefix, seconds, heldSince, task.CreatedAt, reason,
                    running, _settings.MaxConcurrentTasks, occupantShorts, ledger);
                _store.Tasks.AddTaskEvent(new AgentTaskEvent
                {
                    Id = Guid.NewGuid(), AgentTaskId = taskId, Type = AgentTaskEventType.HeldAged,
                    Detail = detail, At = now,
                });
                index.Errored.Add(taskId);
                changed.Add(taskId);
                LogHeldAged(LogLevel.Error, taskId, detail, ledger);
            }
        }

        if (changed.Count == 0)
            return;
        await _store.SaveAsync(ct);
        foreach (var taskId in changed)
        {
            var rootId = byId.TryGetValue(taskId, out var task) ? task.RootTaskId : taskId;
            await _eventBus.PublishToAllAsync(
                "AgentTaskChanged", new { taskId, rootId }, ct);
        }
    }

    private void LogHeldAged(LogLevel level, Guid taskId, string detail, DispatchHoldLedger ledger) =>
        _logger.Log(
            level,
            "Task {ShortId} held aged: {Detail} (leaseWait={LeaseWaitSeconds} prepWait={PrepWaitSeconds} "
            + "runnerWait={RunnerWaitSeconds} capWait={CapWaitSeconds} otherWait={OtherWaitSeconds} "
            + "inspectionWait={InspectionWaitSeconds} class={HoldClass})",
            DelegationReportFormatter.Short(taskId), detail,
            ledger.SecondsFor(DispatchHoldClass.Lease), ledger.SecondsFor(DispatchHoldClass.RemotePrep),
            ledger.SecondsFor(DispatchHoldClass.Runner), ledger.SecondsFor(DispatchHoldClass.Cap),
            ledger.OtherSeconds, ledger.SecondsFor(DispatchHoldClass.SiblingInspection), ledger.DominantName);

    /// <summary>
    /// Re-walk a queued chain task whose snapshot alias cannot run. Returns
    /// <see cref="RewalkOutcome.Rerouted"/> when kind/level were updated to a different survivor
    /// whose standing-agent model is not held (caller falls through to spawn). A held standing-agent
    /// model Blocks instead (CARD-1513). Required pins never reroute.
    /// </summary>
    private async Task<RewalkOutcome> TryRewalkQueuedChainAsync(
        AgentTask task, string currentAlias, CancellationToken ct)
    {
        var walk = await WalkTaskChainAsync(task, ct);
        if (walk is null)
            return RewalkOutcome.None;
        if (PinForbidsReroute(walk, task))
            return RewalkOutcome.None;
        if (walk.Chosen is not { } chosen)
            return RewalkOutcome.None;
        if (chosen.Kind == task.AgentKind && chosen.Level == task.ModelLevel)
            return RewalkOutcome.None;

        // CARD-0659 D-5: the walk may not publish a kind the task's runner cannot run. Block with
        // the runner, original kind and pin intact instead of launching or preparing anything.
        if (!DefaultRunnerRoutingPolicy.IsHostKindCompatible(task.RunnerId, chosen.Kind))
        {
            await BlockRunnerKindAsync(task,
                DefaultRunnerRoutingPolicy.RunnerKindBlockedReason(task.RunnerId!, chosen.Kind, chosen.Alias), ct);
            return RewalkOutcome.BlockedRunnerKind;
        }

        // CARD-1513: the walk skips held candidates by tier alias, but a standing agent launches
        // its own model on any candidate. Rerouting and falling through would spawn that held
        // model. Block for a human with no kind/level change and no Rerouted event. An ephemeral
        // agent is not this case: StandingAgentModelAsync returns null and the requeue retires it.
        if (_modelAvailability is not null
            && await DispatchModelAlias.StandingAgentModelAsync(_store.Tasks.ModelAlias, task, chosen.Kind, ct) is { } agentModel
            && await _modelAvailability.GetActiveHoldAsync(chosen.Kind, agentModel, ct) is { } hold)
        {
            await BlockHeldStandingAgentAsync(task, currentAlias, chosen, agentModel, hold, ct);
            return RewalkOutcome.BlockedStandingAgent;
        }

        if (_store.InTransaction)
            throw new InvalidOperationException("Queued reroute refuses an ambient transaction.");
        var token = task.ConcurrencyToken;
        await using var reroute = await _store.BeginAsync(ct);
        await _store.ExecuteSqlAsync($"""
            SELECT "Id" FROM "AgentTasks" WHERE "Id" = {task.Id} FOR UPDATE
            """, ct);
        await _store.ReloadAsync(task, ct);
        if (task.Status != AgentTaskStatus.Queued || task.ConcurrencyToken != token)
            return RewalkOutcome.ClaimLost;

        var from = currentAlias;
        task.AgentKind = chosen.Kind;
        task.ModelLevel = chosen.Level;
        task.RequestedModelAlias = null; // a kind/level move launches the new ladder slug
        if (_capacityRecovery is not null)
            await _capacityRecovery.SupersedeTaskWaitsOnAsync(
                _store.Tasks.CapacityRecovery, task.Id, "rerouted-at-dispatch", ct, (chosen.Kind, chosen.Alias));
        var index = 0;
        for (var i = 0; i < walk.Outcomes.Count; i++)
        {
            if (walk.Outcomes[i].Outcome == "chosen")
            {
                index = i + 1;
                break;
            }
        }

        _store.Tasks.AddTaskEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = task.Id,
            Type = AgentTaskEventType.Rerouted,
            ModelLevel = chosen.Level,
            Detail =
                $"{from} held → {chosen.Alias} ({ComplexityRoutingService.ListEventLabel(walk)} {index}/{walk.Outcomes.Count}) at dispatch",
            At = UtcNow(),
        });
        await _store.SaveAsync(ct);
        await reroute.CommitAsync(ct);
        _logger.LogInformation(
            "Task {ShortId} rerouted at dispatch: {From} → {To}",
            DelegationReportFormatter.Short(task.Id), from, chosen.Alias);
        return RewalkOutcome.Rerouted;
    }

    private async Task<bool> BlockQueuedChainIfExhaustedAsync(AgentTask task, CancellationToken ct)
    {
        var walk = await WalkTaskChainAsync(task, ct);
        if (walk is null || walk.Chosen is not null || PinForbidsReroute(walk, task))
            return false;

        var pin = await PinForTaskAsync(task, ct);
        var reason = walk.ExhaustedSentence(pin) + " A human must choose; do not pick a kind yourself.";
        task.Status = AgentTaskStatus.Blocked;
        task.FailureReason = reason;
        task.AgentSessionId = null;
        task.ConcurrencyToken = Guid.NewGuid();
        _store.Tasks.AddTaskEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = task.Id,
            Type = AgentTaskEventType.Blocked,
            Detail = reason,
            At = UtcNow(),
        });
        await _tasks.EnqueueBlockedParentNoteAsync(task, reason, ct);
        await _store.SaveAsync(ct);
        _logger.LogInformation(
            "Task {ShortId} blocked: routing exhausted at dispatch",
            DelegationReportFormatter.Short(task.Id));
        return true;
    }

    private async Task<CapacityRecoveryWait?> FindUnfinishedCapacityWaitAsync(AgentTask task, CancellationToken ct)
    {
        if (_capacityRecovery is null)
            return null;
        return await _store.FindUnfinishedCapacityWaitAsync(task.Id, task.AgentKind, ct);
    }

    private async Task<bool> TryRedeemCapacityWaitAsync(
        AgentTask task, CapacityRedemptionPath path, CancellationToken ct, bool consume = true)
    {
        var wait = await FindUnfinishedCapacityWaitAsync(task, ct);
        return wait is null || await TryRedeemCapacityWaitAsync(task, wait, path, ct, consume);
    }

    private async Task<bool> TryRedeemCapacityWaitAsync(
        AgentTask task, CapacityRecoveryWait wait, CapacityRedemptionPath path, CancellationToken ct,
        bool consume = true, AdmissionCandidate? candidate = null)
    {
        if (wait.State == CapacityRecoveryWaitState.WaitingForHold)
            return false;
        var provider = await _store.FindCapacityProviderAsync(wait.ExecutionKind, ct);
        if (provider is null
            || provider.GrantedWaitId != wait.Id
            || provider.GrantedActionKey != wait.ActionKey)
            return false;
        if (!consume)
        {
            if (candidate is not null)
                candidate.Reservation = new CapacityClaimReservation(wait.Id, wait.ActionKey, provider.GrantVersion);
            var gated = await _capacityRecovery!.RedeemGateAsync(
                wait.Id, wait.ActionKey, wait.ExecutionKind, path, ct);
            if (candidate is not null && gated.GrantVersion is int generation)
                candidate.Reservation = new CapacityClaimReservation(wait.Id, wait.ActionKey, generation);
            return gated.Ok;
        }

        // Retained return stays on the own-scope Admitted wrapper until S3.
        var result = await _capacityRecovery!.RedeemAsync(
            wait.Id, wait.ActionKey, wait.ExecutionKind, path, ct);
        return result.Ok;
    }

    private async Task<int> ResumeRoutingBlockedAsync(CancellationToken ct)
    {
        if (_complexityRouting is null)
            return 0;

        var blocked = await _store.ListRoutingBlockedTasksAsync(ComplexityRoutingService.RoutingExhaustedPrefix, ct);
        var blockedIds = blocked.Select(t => t.Id).ToList();
        var reroutedCounts = await _store.CountReroutedEventsAsync(blockedIds, ct);
        var resumed = 0;
        foreach (var task in blocked)
        {
            var walk = await WalkTaskChainAsync(task, ct);
            if (walk?.Chosen is not { } chosen)
                continue;
            if (PinForbidsReroute(walk, task))
                continue;
            // Loop-guard Block: a candidate may be free (opus) but this cascade already tried
            // every slot. Auto-resume would dispatch/wall/kill without bound.
            if (ComplexityRoutingService.CascadeTriedEveryCandidate(
                    reroutedCounts.GetValueOrDefault(task.Id), walk.Outcomes.Count))
                continue;

            // CARD-0659 D-5: the walk's choice is a kind this task's runner cannot run. Record that
            // once (one Blocked event per transition) and leave the task Blocked; the same
            // incompatible choice on a later tick is not a reason to requeue it.
            if (!DefaultRunnerRoutingPolicy.IsHostKindCompatible(task.RunnerId, chosen.Kind))
            {
                await BlockRunnerKindAsync(task,
                    DefaultRunnerRoutingPolicy.RunnerKindBlockedReason(task.RunnerId!, chosen.Kind, chosen.Alias), ct);
                continue;
            }

            await using var resume = await _store.BeginAsync(ct);
            await _store.ExecuteSqlAsync($"""
                SELECT "Id" FROM "AgentTasks" WHERE "Id" = {task.Id} FOR UPDATE
                """, ct);
            await _store.ReloadAsync(task, ct);
            if (task.Status != AgentTaskStatus.Blocked)
                continue;

            if (_capacityRecovery is not null)
            {
                await _capacityRecovery.SupersedeTaskWaitsOnAsync(
                    _store.Tasks.CapacityRecovery, task.Id, "resumed-routing-blocked", ct, (chosen.Kind, chosen.Alias));
                await _capacityRecovery.EnsureWaitOnAsync(_store.Tasks.CapacityRecovery, new CapacityWaitRegistration
                {
                    ConsumerKey = $"task:{task.Id:N}",
                    ConsumerKind = CapacityWaitConsumerKind.RoutingBlockedTask,
                    ExecutionKind = chosen.Kind,
                    RequestedKind = chosen.Kind,
                    RequestedAlias = chosen.Alias,
                    BlockedAt = UtcNow(),
                    TaskId = task.Id,
                    SessionId = task.AgentSessionId,
                    HoldAlreadyCleared = true,
                }, ct);
            }

            task.Status = AgentTaskStatus.Queued;
            task.AgentKind = chosen.Kind;
            task.ModelLevel = chosen.Level;
            task.RequestedModelAlias = null; // resume adopts the chain candidate's ladder slug
            task.FailureReason = null;
            task.ConcurrencyToken = Guid.NewGuid();
            var index = 0;
            for (var i = 0; i < walk.Outcomes.Count; i++)
            {
                if (walk.Outcomes[i].Outcome == "chosen")
                {
                    index = i + 1;
                    break;
                }
            }

            _store.Tasks.AddTaskEvent(new AgentTaskEvent
            {
                Id = Guid.NewGuid(),
                AgentTaskId = task.Id,
                Type = AgentTaskEventType.Rerouted,
                ModelLevel = chosen.Level,
                Detail =
                    $"{ResumedRoutingQueueEventPrefix}{chosen.Alias} ({ComplexityRoutingService.ListEventLabel(walk)} {index}/{walk.Outcomes.Count})",
                At = UtcNow(),
            });
            await _store.SaveAsync(ct);
            await resume.CommitAsync(ct);
            resumed++;
        }

        return resumed;
    }

    private async Task<ComplexityRoutingService.Walk?> WalkTaskChainAsync(AgentTask task, CancellationToken ct)
    {
        if (_complexityRouting is null || !ComplexityRoutingService.IsListGoverned(task))
            return null;

        var pin = await PinForTaskAsync(task, ct);

        Agent? owner = null;
        if (task.AgentId is Guid agentId)
            owner = await _store.Tasks.FindAgentUntrackedAsync(agentId, ct);

        if (task.Complexity is { } complexity)
        {
            return await _complexityRouting.WalkAsync(
                complexity, task.Kind, task.Role, pin, task.CardId, owner, ignoreSubscriptionQuota: false, ct);
        }

        if (!pin.Applied)
            return null;

        var composed = RoutingCandidates.Compose(
            pin,
            chain: null,
            chainLabel: null,
            task.ExplicitAgentKind,
            task.ExplicitModelLevel,
            (k, l) => _complexityRouting.ResolveAgainstRolePolicy(task.Kind, task.Role, k, l));
        return await _complexityRouting.WalkComposedListAsync(
            composed, task.Kind, task.Role, pin, owner, ignoreSubscriptionQuota: false, ct);
    }

    private async Task<RoutingPinService.Decision> PinForTaskAsync(AgentTask task, CancellationToken ct)
    {
        if (_routingPins is null)
            return RoutingPinService.Decision.None;
        return await _routingPins.ResolveAsync(
            task.CardId,
            task.Role,
            new RoutingPinService.Ask(null, null, task.AgentId, IgnoreRoutingPin: false),
            ct);
    }

    private static bool PinForbidsReroute(ComplexityRoutingService.Walk walk, AgentTask task) =>
        !walk.Walked && walk.Source.StartsWith("pin:", StringComparison.Ordinal);

    /// <summary>
    /// Run one of the tick's clocks so that its failure costs ONLY itself.
    ///
    /// <para>Every sweep here scans the whole table, so any one of them can meet a row, a session or
    /// a downstream service that throws — and the condition is usually persistent, so it repeats on
    /// every 5 s tick. Bare-awaited, that made the tick a chain: a throw in the second sweep meant
    /// the third, fourth and fifth never ran and nothing was dispatched, indefinitely, and the only
    /// evidence was a "Delegation dispatch tick failed" warning that named neither the dead clock
    /// nor its casualties. A check-in that silently stopped firing because the settlement sweep met
    /// a bad session is exactly the failure this shape prevents.</para>
    ///
    /// <para>Error, not Warning: a clock that is not running is not a transient hiccup, and it is
    /// also counted into <see cref="TickResult.SweepFailures"/> so the caller can see the tick ran
    /// degraded without reading the log.</para>
    ///
    /// <para>A cancellation that is OUR cancellation is shutdown and rethrown. Every other
    /// <see cref="OperationCanceledException"/> is a timeout wearing the same type (an HttpClient
    /// timeout is a TaskCanceledException) and is a transient failure like any other.</para>
    /// <para>CARD-0633 D-3: each sweep also runs under a cooperative budget
    /// (<see cref="DelegationSettings.SweepBudgetSeconds"/>); overrunning it is a failure. With a
    /// scope factory AND the <see cref="SweepInFlightState"/> singleton (production), the sweep
    /// runs on a fresh dispatcher from its own <see cref="AsyncServiceScope"/>, so one that ignores
    /// its cancelled token can be abandoned after <see cref="DelegationSettings.SweepAbandonGraceSeconds"/>
    /// more without anything else touching its DbContext; the scope is disposed when the sweep
    /// finally ends, and until then the next tick skips that sweep by name. Without either (most
    /// harnesses), the sweep runs on this instance and is always awaited: abandoning a sweep on the
    /// tick's shared context is the defect 912b195e shipped and 587fd147 reverted.</para>
    /// </summary>
    internal async Task<int> RunSweepAsync(
        string name, Func<AgentTaskDispatcher, CancellationToken, Task<int>> sweep, CancellationToken ct)
    {
        using var span = AntiphonTrace.Span("dispatcher.sweep " + name);
        var budget = TimeSpan.FromSeconds(_settings.SweepBudgetSeconds);
        if (_scopeFactory is null || _sweepInFlight is null)
            return await RunAwaitedSweepAsync(name, this, sweep, budget, ct);

        var now = UtcNow();
        if (!_sweepInFlight.TryBegin(name, now, out var runningSince))
        {
            _logger.LogError(
                "Delegation sweep '{Sweep}' is still running from an earlier tick ({AgeSeconds:0}s) "
                + "and was skipped this tick", name, (now - runningSince).TotalSeconds);
            return 1;
        }

        // The claim is released exactly once on every path: here when the owned scope could not be
        // built or is not used, and by the run's continuation once the handed-off sweep really ends.
        // Scope creation or disposal throwing must never strand it (Review 9e27ec79): a stranded
        // claim skips that sweep forever.
        var inFlight = _sweepInFlight;
        AsyncServiceScope? scope = null;
        var claimHeld = true;
        async Task ReleaseClaimAsync()
        {
            if (!claimHeld)
                return;
            claimHeld = false;
            try
            {
                if (scope is { } s)
                    await s.DisposeAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Delegation sweep '{Sweep}' could not dispose its own scope", name);
            }
            finally
            {
                inFlight.End(name);
            }
        }

        try
        {
            AgentTaskDispatcher? owned;
            try
            {
                scope = _scopeFactory.CreateAsyncScope();
                owned = scope.Value.ServiceProvider.GetService<AgentTaskDispatcher>();
            }
            catch (Exception ex)
            {
                await ReleaseClaimAsync();
                _logger.LogError(ex, "Delegation sweep '{Sweep}' could not build its own scope and did nothing this tick", name);
                return 1;
            }

            if (owned is null || ReferenceEquals(owned, this))
            {
                await ReleaseClaimAsync();
                return await RunAwaitedSweepAsync(name, this, sweep, budget, ct);
            }

            owned.CatchUpOverride = CatchUpOverride;
            owned.WorkspaceProbeOverride = WorkspaceProbeOverride;
            owned.ProgressStallSweepFault = ProgressStallSweepFault;
            owned.ReuseEnqueueOverride = ReuseEnqueueOverride;

            var budgetCts = new CancellationTokenSource(budget, _timeProvider);
            var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budgetCts.Token);
            var run = ObserveSweepAsync(name, owned, sweep, budgetCts, linked.Token, ct);
            var ownedScope = scope.Value;
            var logger = _logger;
            var released = run.ContinueWith(async _ =>
            {
                try
                {
                    linked.Dispose();
                    budgetCts.Dispose();
                    await ownedScope.DisposeAsync();
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Delegation sweep '{Sweep}' could not dispose its own scope", name);
                }
                finally
                {
                    inFlight.End(name);
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
            claimHeld = false; // the continuation above owns the release from here

            using var graceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var grace = TimeSpan.FromSeconds(_settings.SweepAbandonGraceSeconds);
            var deadline = Task.Delay(budget + grace, _timeProvider, graceCts.Token);
            if (await Task.WhenAny(run, deadline) == run)
            {
                await graceCts.CancelAsync();
                await released;
                return await run;
            }

            ct.ThrowIfCancellationRequested();
            _logger.LogError(
                "Delegation sweep '{Sweep}' ignored its {BudgetSeconds}s budget and was abandoned after a further "
                + "{GraceSeconds}s on its own scope; that scope is disposed when the sweep ends, and the sweep "
                + "is skipped until then", name, budget.TotalSeconds, grace.TotalSeconds);
            return 1;
        }
        finally
        {
            await ReleaseClaimAsync();
        }
    }

    /// <summary>The fallback: budget-cancelled, but always awaited on <paramref name="target"/>.</summary>
    private async Task<int> RunAwaitedSweepAsync(
        string name, AgentTaskDispatcher target, Func<AgentTaskDispatcher, CancellationToken, Task<int>> sweep,
        TimeSpan budget, CancellationToken ct)
    {
        using var budgetCts = new CancellationTokenSource(budget, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budgetCts.Token);
        return await ObserveSweepAsync(name, target, sweep, budgetCts, linked.Token, ct);
    }

    /// <summary>0 when the sweep finished inside its budget, 1 (logged at Error) otherwise; rethrows only shutdown.</summary>
    private async Task<int> ObserveSweepAsync(
        string name, AgentTaskDispatcher target, Func<AgentTaskDispatcher, CancellationToken, Task<int>> sweep,
        CancellationTokenSource budget, CancellationToken token, CancellationToken ct)
    {
        try
        {
            await sweep(target, token);
            if (!budget.IsCancellationRequested)
                return 0;
            _logger.LogError(
                "Delegation sweep '{Sweep}' finished but overran its {BudgetSeconds}s budget", name,
                _settings.SweepBudgetSeconds);
            return 1;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (budget.IsCancellationRequested)
            {
                _logger.LogError(
                    ex, "Delegation sweep '{Sweep}' was cancelled at its {BudgetSeconds}s budget and did nothing "
                    + "more this tick; the remaining sweeps and dispatching continue", name, _settings.SweepBudgetSeconds);
            }
            else
            {
                _logger.LogError(
                    ex, "Delegation sweep '{Sweep}' failed and did nothing this tick; "
                    + "the remaining sweeps and dispatching continue", name);
            }

            return 1;
        }
    }

    /// <summary>
    /// The automatic rung of the ladder: a task whose role policy names BOTH EscalateTo and
    /// EscalateAfterMinutes, still running past that window with NO transcript progress, is
    /// stopped and requeued one tier up. Progress resets the clock — a task that keeps producing
    /// output is thinking, not stalled, however long it takes.
    ///
    /// <para><b>Ships disarmed (CARD-0158).</b> No role's default carries both knobs, so this
    /// method returns 0 before its first query. Debug keeps <c>EscalateTo = Frontier</c> for the
    /// manual ladder; an operator who wants the old 25-minute kill-and-requeue re-arms it with
    /// one appsettings key. Do not re-arm lightly: the only two historical firings (2026-08-11)
    /// were idle-after-done, now owned earlier by the delivery watchdog's uncorrelated arm, and
    /// 25 minutes sits inside the measured healthy local-execution window.</para>
    /// </summary>
    internal async Task<int> AutoEscalateStalledAsync(CancellationToken ct)
    {
        // Which roles can auto-escalate at all is config; don't scan tasks that have nowhere to go.
        // EscalateTo alone (Debug, Test) is the manual ladder — both knobs required to arm the clock.
        var escalatable = _settings.RolePolicy
            .Where(p => p.Value.EscalateTo is not null && p.Value.EscalateAfterMinutes is not null)
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
        if (escalatable.Count == 0)
            return 0;

        var running = await _store.ListEscalatableRunningTasksAsync(ct);

        var escalated = 0;
        var now = UtcNow();
        foreach (var task in running)
        {
            if (!escalatable.TryGetValue(task.Role.ToString(), out var policy))
                continue;
            // Already at (or above) the configured target — repeating the bump would be a no-op
            // that still kills the session. Frontier = 0, so "at or above" is <=.
            if ((int)task.ModelLevel <= (int)policy.EscalateTo!.Value)
                continue;

            var window = TimeSpan.FromMinutes(policy.EscalateAfterMinutes!.Value);
            var lastProgress = await _store.Tasks.LatestTranscriptAtAsync(task.AgentSessionId!.Value, ct);
            var stalledSince = lastProgress is { } p && p > task.DispatchedAt!.Value
                ? p
                : task.DispatchedAt!.Value;
            if (now - stalledSince < window)
                continue;

            // CARD-1490: escalating onto a held alias would kill this session and park the task
            // behind the hold. Leave it running; the clock fires again once the hold clears.
            if (_modelAvailability is not null
                && await _modelAvailability.IsHeldAsync(
                    task.AgentKind, await DispatchModelAlias.AfterRequeueAsync(_store.Tasks.ModelAlias, task, policy.EscalateTo!.Value, ct), ct))
                continue;

            AgentTask? tracked = null;
            try
            {
                // The handoff (BuildBrief) carries FailureReason into the next attempt — say WHY
                // this escalated so the bigger model starts from the stall, not from zero.
                tracked = await _store.RequireTrackedTaskAsync(task.Id, ct);
                tracked.FailureReason =
                    $"Stalled: no transcript progress for {(int)(now - stalledSince).TotalMinutes} minutes "
                    + $"at {ModelLevelAliases.For(task.AgentKind, task.ModelLevel)}.";
                await _tasks.EscalateAsync(
                    task.Id, policy.EscalateTo, ct,
                    reason: $"Auto: no progress for {(int)window.TotalMinutes}+ minutes.");
                escalated++;
                _logger.LogInformation(
                    "Task {ShortId} auto-escalated to {Level} after stalling",
                    DelegationReportFormatter.Short(task.Id), policy.EscalateTo);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A concurrent settle or cancel beat us to the row — that IS progress; move on.
                // Or its runner cannot confirm the stop (CARD-2798). The next save of the tick must not keep half of it.
                if (tracked is not null)
                    await _store.ReloadAsync(tracked, ct);
                _logger.LogDebug(ex, "Auto-escalation of task {ShortId} skipped",
                    DelegationReportFormatter.Short(task.Id));
            }
        }

        return escalated;
    }

    /// <summary>
    /// The delivery backstop (CARD-0003/CARD-0020) for a task still Dispatched
    /// <see cref="DelegationSettings.DeliveryFailTimeoutMinutes"/> after dispatch. Two ways that
    /// happens, and it reports which:
    ///
    /// <list type="bullet">
    /// <item>The brief never arrived — no non-housekeeping typed or queued prompt after this
    /// task's <c>DispatchedAt</c>. On a fresh session that is "zero transcript entries" (four tasks sat
    /// like that for up to 26 minutes on 2026-08-09). On a reused warm-pool session the inherited
    /// history made the old "any entry at all" test always true, so this branch was unreachable
    /// even when the NEW brief never landed (CARD-0077). The predicate is
    /// <see cref="TranscriptPromptSpan"/>, the same one settlement already uses.</item>
    /// <item>The brief arrived, the delegate worked and REPORTED, but no turn could be matched to
    /// the task, so nothing settled it (2026-08-11: three tasks stranded overnight after the pty
    /// ate the head of the brief and the marker with it).</item>
    /// </list>
    ///
    /// Deliberately separate from the stall scan above: escalation re-runs work on a bigger model,
    /// which would launder a lost prompt into a billed upgrade. The stranded-queue watchdog gets
    /// the whole window to redeliver a reverted brief first.
    /// </summary>
    internal async Task<int> FailNeverStartedAsync(CancellationToken ct)
    {
        var timeout = TimeSpan.FromMinutes(_settings.DeliveryFailTimeoutMinutes);
        if (timeout <= TimeSpan.Zero)
            return 0;

        var now = UtcNow();
        var cutoff = now - timeout;
        var briefCutoff = now.AddMinutes(-5);
        var suspects = await _store.ListDeliverySuspectsAsync(cutoff > briefCutoff ? cutoff : briefCutoff, ct);

        var failed = 0;
        var sessionIds = suspects.Select(t => t.AgentSessionId!.Value).Distinct().ToList();
        var sessionById = (await _store.ListDeliverySessionSnapsAsync(sessionIds, ct))
            .ToDictionary(s => s.Id);

        IReadOnlyList<SessionRunnerSessionDto>? runnerList = null;
        var runnerListFetched = false;
        Dictionary<string, IReadOnlyList<SessionRunnerSessionDto>?>? ownerLists = null;

        foreach (var task in suspects)
        {
            ct.ThrowIfCancellationRequested();
            var observedAttempt = task.Attempt;
            var sessionId = task.AgentSessionId!.Value;
            if (_launchQueue.Owns(sessionId))
                continue;
            sessionById.TryGetValue(sessionId, out var sessionSnap);
            if (sessionSnap?.GrokRulesState is GrokRulesState.Pending or GrokRulesState.Failed)
                continue; // The persisted rules deadline owns initialization, before any task brief.

            // CARD-0340 S2: a resumed launch's watchdog clock is the resume, not dispatch.
            // Do not restamp DispatchedAt — FailNeverStarted finds the brief with
            // m.CreatedAt >= task.DispatchedAt.
            var clock = task.DispatchedAt!.Value;
            if (sessionSnap?.LaunchResumedAt is DateTime resumed && resumed > clock)
                clock = resumed;
            // A declined early recovery still owes the ordinary delivery verdict.
            var recoveryResult = MissingBriefResult.Declined;
            if (clock <= briefCutoff && (_runnerClient is not null || _runners is not null)
                && sessionSnap is { Status: SessionStatus.Running, StartedAt: { } generation }
                && SessionGeneration.Equal(generation, task.DispatchedAt)
                && task.AgentId is Guid agentId && task.Kind == AgentTaskKind.Worker
                && await _store.SingleAgentUntrackedAsync(agentId, ct) is { IsPoolDelegate: true } agent)
            {
                recoveryResult = await RecoverMissingBriefAsync(task, agent, sessionId, generation, ct);
                if (recoveryResult == MissingBriefResult.Failed) failed++;
                if (recoveryResult is MissingBriefResult.InFlight or MissingBriefResult.Relaunched or MissingBriefResult.Failed) continue;
            }
            if (clock >= cutoff)
                continue;

            // CARD-2792: a remote session is judged by its own runner. A dead row belongs to the dead-session sweep,
            // which asks that runner. While the runner of a launch is silent, the launch may still be running there.
            var owner = RunnerRequestIntent.CanonicalRunnerId(sessionSnap is null ? task.RunnerId : sessionSnap.RunnerId);
            if (owner is not null && DeadSessionSweepArmed && AgentTaskLiveness.IsDeadSession(sessionId, sessionSnap is null
                    ? null : new(sessionSnap.Status, sessionSnap.EndedAt, sessionSnap.FailureReason)))
                continue;
            if (owner is not null && sessionSnap?.Status == SessionStatus.Starting)
            {
                ownerLists ??= await AskOwnersAsync(sessionById.Values.Where(s => s.Status == SessionStatus.Starting)
                    .Select(s => RunnerRequestIntent.CanonicalRunnerId(s.RunnerId)).OfType<string>(), ct);
                if (ownerLists[owner] is null)
                {
                    await HoldForOwnerAsync(task, owner, living: false, ct, generation: sessionSnap.StartedAt);
                    continue;
                }

                _deadSessions?.EndHold(task.Id);
            }

            // Defer a Starting session the runner still serves: the reconciler's pass 1c will
            // resume it. Without this, a restart longer than ten minutes loses the race to
            // the dispatcher's first tick.
            if (sessionSnap?.Status == SessionStatus.Starting
                && _reconciliationEnabled
                && _launchResumeEnabled
                && (owner is not null || _runnerClient is not null))
            {
                if (owner is null && !runnerListFetched)
                {
                    runnerListFetched = true;
                    try
                    {
                        runnerList = await _runnerClient!.ListAsync(ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || RunnerDeadline.Expired(ex, ct))
                    {
                        _logger.LogDebug(ex,
                            "Runner {RunnerId} unavailable, deferring Starting sessions", PhoneHomeProtocol.LocalRunnerId);
                    }
                }

                if (owner is null)
                {
                    if (runnerList is null)
                    {
                        await HoldForOwnerAsync(task, PhoneHomeProtocol.LocalRunnerId, living: false, ct,
                            generation: sessionSnap.StartedAt);
                        continue;
                    }

                    _deadSessions?.EndHold(task.Id);
                }

                var runnerSession = (owner is null ? runnerList : ownerLists![owner])?.FirstOrDefault(s => s.SessionId == sessionId);
                if (runnerSession is not null
                    && string.Equals(runnerSession.Status, "Running", StringComparison.OrdinalIgnoreCase)
                    && string.IsNullOrEmpty(runnerSession.Pending))
                {
                    _logger.LogInformation(
                        "delivery watchdog deferring: session {SessionId} is an interrupted launch the reconciler will resume",
                        sessionId);
                    continue;
                }
            }

            // PULL BEFORE YOU JUDGE (CARD-0055, plan section 6.1). Everything below decides on "the
            // transcript does not contain X" and then FAILS the task and KILLS the session — the
            // most irreversible pair in this file — and the live stream is not a reliable clock:
            // on session e809ce65 six records landed in one burst at the instant of the kill,
            // because the flush is triggered by the session ENDING, so the kill produced the
            // evidence that the kill was wrong. This costs one runner round trip per suspect, ten
            // minutes after dispatch, on a query that returns nothing on a healthy day.
            await CatchUpTranscriptAsync(sessionId, ct);

            // With no brief row, only this attempt's marker ties a turn to the task.
            // An operator can type and get an answer while the brief is missing.
            var span = await TranscriptPromptSpan.LoadAsync(
                _store.Replies.PromptSpans, _store.UnitOfWork, sessionId, task.DispatchedAt, ct);
            var marker = DelegationReportFormatter.TaskMarker(task.Id);
            var briefRow = await _store.FindDeliveryBriefAsync(sessionId, task.DispatchedAt, marker, ct);
            var hasTurn = span.TurnPrompts.Count > 0;
            var started = hasTurn && (briefRow is not null || span.HasMarker(marker));
            var eligibleIncident = hasTurn && (await _store.ListUncorrelatedIncidentsAsync(sessionId, ct))
                .Any(i => UncorrelatedReportEvidence.IsEvidenceFor(task, i.SessionId, i.CreatedAt));
            if (!started && briefRow is null
                && sessionSnap is { Status: SessionStatus.Running, StartedAt: { } runningSince })
            {
                // A missing wrapper can leave either a naked echo or only the synthetic continuation.
                // Neither permits recovery into an ambiguous session. Preserve arm 2 for an
                // independently reported attribution failure outside the refocus.
                var prompts = span.RawPrompts.Where(p => p.Timestamp == null || p.Timestamp > task.DispatchedAt);
                var compaction = prompts.Any(p => TranscriptKinds.IsCompactionContinuationPrompt(p.Kind, p.Text));
                var missingWrapper = compaction && !prompts.Any(p =>
                    TranscriptKinds.TryReadLocalCommandName(p.Kind, p.Text) == ContextCompactionService.CompactCommandName);
                if (missingWrapper || hasTurn && (compaction || !eligibleIncident))
                {
                    await HoldDispatchBriefRecoveryAsync(task, sessionId, runningSince, ct, missingBrief: true);
                    if (task.Status == AgentTaskStatus.Failed) failed++;
                    continue;
                }
            }
            if (started
                && span.TurnPrompts.All(p => p.Kind == TranscriptKinds.QueuedUserPrompt))
            {
                _logger.LogInformation(
                    "Task {ShortId}: delivery watchdog sees queued-only turn evidence on session {SessionId} "
                    + "({Count} QueuedUserPrompt row(s) after dispatch); withholding the never-started failure",
                    DelegationReportFormatter.Short(task.Id), sessionId, span.TurnPrompts.Count);
            }

            // CARD-0117 D7: the brief's own queue row outranks the transcript. A Pending brief is
            // direct, positive evidence about THIS task's own message; `started` is evidence about
            // some prompt, and the uncorrelated incident is evidence about some turn. CARD-2582: a
            // complete UserPrompt of the row's typed body in the span outranks the row in turn.
            var briefReceived = briefRow is { Status: QueuedMessageStatus.Pending }
                && TranscriptPromptSpan.HasCompleteReceipt(span, briefRow.Body);
            var briefNeverTyped = briefRow is { Status: QueuedMessageStatus.Pending } && !briefReceived;
            if (briefReceived)
            {
                _logger.LogInformation(
                    "Task {ShortId}: delivery watchdog found a complete UserPrompt receipt on session {SessionId}; "
                    + "Pending queue row treated as stale (CARD-2582)",
                    DelegationReportFormatter.Short(task.Id), sessionId);
            }

            // CARD-0117 D8: decline to judge a provably-untyped brief on a provably-working session.
            // The queue row is a different subsystem from the transcript, so this is not the pair
            // CARD-0055 forbids. Every later tick re-evaluates: Sent → the normal arms; idle with
            // the brief still Pending → arm 1 below; never-stops → TaskDeadlinePolicy (no kill).
            if (briefNeverTyped && await _store.IsWorkingAsync(sessionId, ct))
            {
                _logger.LogInformation(
                    "Task {ShortId}: delivery watchdog deferring — the brief is still queued Pending "
                    + "and session {SessionId} is working; the clock passes to TaskDeadlinePolicy",
                    DelegationReportFormatter.Short(task.Id), sessionId);
                continue;
            }

            // CARD-1149/1150. Arbitration uses the rows this method already loaded. A proven
            // recoverable debt is handed to the launch owner or held; anything unproven falls
            // through to today's failure. The stopper gate below is separate. A received brief
            // (CARD-2582 D-4) is not dispatch debt: recovery would retype a delivered brief.
            if (recoveryResult != MissingBriefResult.Unclear && !briefReceived && await TryDeferRecoverableDispatchDebtAsync(
                    task,
                    sessionSnap?.Status,
                    sessionSnap?.FailureReason,
                    sessionSnap?.EndedAt,
                    sessionSnap?.StartedAt,
                    sessionSnap?.RunnerId,
                    sessionId,
                    briefRow?.Status,
                    briefRow?.DeliveryAttempts ?? 0,
                    briefRow is not null,
                    briefRow?.SentAt,
                    briefRow?.CanceledAt,
                    briefRow?.LastDeliveryStartedAt,
                    briefRow?.DeliveryVerdict,
                    hasTurn,
                    runnerListFetched ? runnerList : null,
                    ct))
            {
                if (task.Status == AgentTaskStatus.Failed) failed++;
                continue;
            }

            string reason = "";
            var withholdKill = false;
            var arm2Committed = false;
            var arm2NotificationId = Guid.Empty;
            if (briefNeverTyped || (!started && !eligibleIncident))
            {
                // CARD-0085: an empty TranscriptEntries table is not evidence the work did not
                // happen. Pull git / later-JSONL evidence before writing Failed (and killing).
                // After CARD-0077 this also covers a reused session whose only new records are
                // the compact's housekeeping — the work may still have landed unbound.
                // Only when `started` is false: a Pending brief with real prompts since dispatch
                // is a delivery miss, not a bind refusal.
                // CARD-0551: a file that carries the brief and no done report withholds the kill
                // (evaluated before the CARD-0112 capability-mismatch branch).
                if (!started)
                {
                    var recovery = await TryRecoverBindRefusalAsync(task, sessionId, ct);
                    if (recovery.Outcome == BindRefusalOutcome.Recovered)
                        continue;
                    if (recovery.Outcome == BindRefusalOutcome.UnreportedActivity)
                    {
                        reason =
                            $"Boot prompt reached the session but its transcript is unbound: {(int)timeout.TotalMinutes} "
                            + "minutes after dispatch Antiphon ingested no transcript row for this task, while "
                            + $"transcript file {recovery.UnreportedJsonlPath} carries this task's brief and no "
                            + "closing report token yet. The delegate may be WORKING with no transcript bound "
                            + "to read (CARD-0064); the session was NOT killed — read it before re-running.";
                        withholdKill = true;
                    }
                }

                if (!withholdKill && recoveryResult == MissingBriefResult.Unclear)
                {
                    await HoldDispatchBriefRecoveryAsync(task, sessionId, task.DispatchedAt.Value, ct);
                    if (task.Status == AgentTaskStatus.Failed) failed++;
                    continue;
                }

                if (!withholdKill
                    && !started
                    && await TryGetRunnerCapabilityMismatchAsync(task, sessionId, owner, ct) is { } mismatch)
                {
                    // CARD-0112: an explicit capability omission is positive evidence that this runner
                    // cannot observe the task's transcript. Fail the uncorrelatable task, but do not
                    // kill a session that may have been doing the requested work all along.
                    reason = mismatch.Message;
                    withholdKill = true;
                }
                else if (!withholdKill)
                {
                    var history = briefRow is null ? null : await BootPromptDeliveryHistory.DescribeAsync(
                        _store.BootPrompts, briefRow.Id, briefRow.CreatedAt, briefRow.DeliveryAttempts,
                        briefRow.LastDeliveryStartedAt, briefRow.DeliveryVerdict, ct);
                    var evidence = DescribeBriefQueueEvidence(
                        briefRow?.Status, briefRow?.DeliveryAttempts ?? 0, history);
                    reason = started && briefNeverTyped
                        ? $"Boot prompt was never delivered: {(int)timeout.TotalMinutes} minutes after dispatch "
                          + "the session has written prompts since dispatch, but none of them was this "
                          + $"task's brief — it is still queued Pending ({evidence}). "
                          + "See the agent's incidents for the delivery errors — and if one of them is a "
                          + "TranscriptBindFailed, the delegate may have been WORKING all along with no "
                          + "transcript bound to read (CARD-0064), so check the session before re-running."
                        : $"Boot prompt was never delivered: {(int)timeout.TotalMinutes} minutes after dispatch "
                          + $"the session wrote no turn prompt of either kind for this task ({evidence}). "
                          + "See the agent's incidents for the delivery errors — and if one of them is a "
                          + "TranscriptBindFailed, the delegate may have been WORKING all along with no "
                          + "transcript bound to read (CARD-0064), so check the session before re-running.";
                }
            }
            else
            {
                // CARD-0714: recheck after catch-up, before an incident is allowed to kill.
                // A marked report with no incident is settled here too. A missing reply service
                // defers arm 2 instead of trusting the historical incident.
                if (DelayBeforeArm2RecheckAsync is { } beforeRecheck)
                    await beforeRecheck(sessionId, ct);

                if (_replies is null)
                {
                    if (eligibleIncident)
                    {
                        _logger.LogWarning(
                            "Task {ShortId}: delivery watchdog deferring arm 2; reply attribution is unavailable for a fresh verdict",
                            DelegationReportFormatter.Short(task.Id));
                    }

                    continue;
                }

                var observed = new Arm2Attempt(
                    task.Id, task.AgentSessionId, task.ConcurrencyToken, task.DispatchedAt, task.RepliedAtSequence);
                var wrote = false;
                var arm2Reason =
                    $"Delegate reported but the result could not be attributed: {(int)timeout.TotalMinutes} "
                    + "minutes after dispatch the session has ended a turn with a report whose prompt "
                    + "carries no task marker (most likely the brief was mangled in delivery). The work "
                    + $"may be real — read session {sessionId} before re-running this task.";
                var notificationIdForArm2 = Guid.NewGuid();
                try
                {
                    await _replies.RecheckForDeliveryWatchdogAsync(
                        sessionId,
                        task.Id,
                        async ct2 =>
                        {
                            if (!eligibleIncident)
                                return;
                            if (DelayBeforeArm2ConditionalWriteAsync is { } beforeWrite)
                                await beforeWrite(sessionId, ct2);
                            wrote = await TryFailArm2ConditionalAsync(
                                task, arm2Reason, notificationIdForArm2, observed, ct2);
                        },
                        ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(
                        ex, "Task {ShortId}: attribution recheck failed; withholding arm 2",
                        DelegationReportFormatter.Short(task.Id));
                    continue;
                }

                if (!wrote)
                    continue;

                reason = arm2Reason;
                arm2Committed = true;
                arm2NotificationId = notificationIdForArm2;
            }

            // CARD-0117 D9: negative transcript evidence about a mid-turn session is not grounds
            // to destroy the work on screen. The task still Fails; the session lives (CARD-0056
            // "unclaimed never implies kill" — RemoveEphemeralAgentAsync may leave it unclaimed).
            if (!withholdKill
                && await _store.IsWorkingAsync(sessionId, ct))
            {
                withholdKill = true;
            }

            // The Failed commit must carry the caller's immutable delivery obligation.
            // Queue insertion and even this process may fail after that commit.
            // Arm 2 already committed inside the settle lock; kill and delivery stay outside it.
            var notificationId = arm2Committed ? arm2NotificationId : Guid.NewGuid();
            if (!arm2Committed)
            {
                // CARD-2145: after the evidence reads, before the write. The hook must not
                // reload this tracked task. Production leaves it null.
                if (DelayBeforeNeverStartedConditionalWriteAsync is { } beforeNeverStartedWrite)
                    await beforeNeverStartedWrite(task.Id, ct);
                // Captured after the hook, from the tracked row, and not reloaded into the predicate.
                if (!await TryFailNeverStartedConditionalAsync(
                        task, reason, notificationId,
                        task.Status, task.ConcurrencyToken, task.AgentSessionId, task.Attempt, ct))
                    continue;
            }
            else
                await _store.ReloadAsync(task, ct);

            if (BeforeNeverStartedCleanupAsync is { } beforeCleanup)
                await beforeCleanup(task, sessionId, ct);

            await _store.ReloadAsync(task, ct);
            if (task.Status != AgentTaskStatus.Failed
                || task.AgentSessionId != sessionId
                || task.Attempt != observedAttempt)
            {
                _logger.LogInformation(
                    "Task {ShortId}: delivery watchdog withholding cleanup; the failure is not the current attempt",
                    DelegationReportFormatter.Short(task.Id));
                continue;
            }

            if (!withholdKill && !await CleanupPermittedAsync(sessionId, ct))
                withholdKill = true;

            if (!withholdKill)
            {
                try
                {
                    await _sessions.KillAsync(sessionId, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || RunnerDeadline.Expired(ex, ct))
                {
                    withholdKill = true;
                    _logger.LogWarning(ex,
                        "Runner {RunnerId} did not confirm the stop of session {SessionId} for task {ShortId}",
                        owner ?? PhoneHomeProtocol.LocalRunnerId, sessionId, DelegationReportFormatter.Short(task.Id));
                }
            }

            if (!withholdKill)
            {
                // KillOnAsync writes FailureReason=null on a clean kill. The row is the only
                // evidence left once RemoveEphemeralAgentAsync deletes the agent (CARD-0340).
                var killedSession = await _store.FindTrackedSessionAsync(sessionId, ct);
                // A lost launch already records absence or the runner's launch fence.
                // Preserve that evidence instead of claiming a process was killed.
                if (killedSession is not null && SessionGeneration.Equal(killedSession.StartedAt, sessionSnap?.StartedAt)
                    && killedSession.FailureReason is not (AgentSessionService.MissingRuntimeReason or SessionEndProof.Runner))
                    killedSession.FailureReason = "Killed by the delivery watchdog: " + reason;
            }

            await _tasks.RemoveEphemeralAgentAsync(task, task.AgentId, ct);
            await _store.SaveAsync(ct);

            // The caller must HEAR about the death, not discover it: same note path as a normal
            // completion, and the board sees the status flip.
            if (task.ReplyTo == AgentTaskReplyTo.Session && task.ParentSessionId is Guid parentSession)
            {
                var notification = await _store.RequireLandNotificationAsync(notificationId, ct);
                try
                {
                    await _queue.EnqueueAsync(
                        parentSession, notification.Body, MessageSendMode.WhenIdle, ct,
                        QueuedMessageOrigin.Delegation, $"task:{task.RootTaskId:N}",
                        task.Id, notification.ContentDigest, notification.Body.Split('\n')[0],
                        sourceLandNotificationId: notification.Id);
                    await _store.Queue.ApplyCompletionStampAsync(
                        task.Id, notification.ContentDigest, UtcNow(), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(
                        ex, "Could not deliver never-started failure of task {ShortId} to parent session {SessionId}",
                        DelegationReportFormatter.Short(task.Id), parentSession);
                }
            }

            await _eventBus.PublishToAllAsync(
                "AgentTaskChanged", new { taskId = task.Id, rootId = task.RootTaskId }, ct);
            _logger.LogWarning(
                "Task {ShortId} failed by the delivery watchdog (session {SessionId}): {Reason}",
                DelegationReportFormatter.Short(task.Id), sessionId, reason);
            failed++;
        }

        return failed;
    }

    private enum DispatchRecoveryListing
    {
        NoChannel = 0,
        Unknown = 1,
        NotListed = 2,
        Refused = 3,
        Eligible = 4,
        InFlight = 5,
        AwaitingInput = 6,
    }

    /// <summary>
    /// CARD-1149/1150. Returns true when this tick must not write today's never-started failure.
    /// Absent-launch debt uses the same hold as the dead-session sweep. Running debt is resumed
    /// only on a full whitelist, or held when a gate positively refuses. Unknown evidence returns
    /// false so today's failure stays, and <see cref="CleanupPermittedAsync"/> still withholds the stop.
    /// </summary>
    private async Task<bool> TryDeferRecoverableDispatchDebtAsync(
        AgentTask task,
        SessionStatus? sessionStatus,
        string? sessionFailureReason,
        DateTime? sessionEndedAt,
        DateTime? sessionStartedAt,
        string? sessionRunnerId,
        Guid sessionId,
        QueuedMessageStatus? briefStatus,
        int briefAttempts,
        bool briefFound,
        DateTime? briefSentAt,
        DateTime? briefCanceledAt,
        DateTime? briefLastStarted,
        DeliveryVerdict? briefVerdict,
        bool hasTurn,
        IReadOnlyList<SessionRunnerSessionDto>? cachedRunnerList,
        CancellationToken ct)
    {
        if (sessionStatus == SessionStatus.Failed
            && string.Equals(
                sessionFailureReason,
                SessionReconciliationService.RunnerUnknownSessionReason,
                StringComparison.Ordinal))
        {
            var decision = await DecideAbsentLaunchAsync(
                task,
                new AgentTaskLiveness.SessionSnapshot(sessionStatus.Value, sessionEndedAt, sessionFailureReason),
                cachedRunnerList,
                ct);
            if (decision != AbsentLaunchDecision.NotThisShape)
                return true;
        }

        if (sessionStatus != SessionStatus.Running || sessionStartedAt is not DateTime startedAt)
            return false;

        var unattempted = briefFound
            && briefStatus == QueuedMessageStatus.Pending
            && briefAttempts == 0
            && briefSentAt is null
            && briefCanceledAt is null
            && briefLastStarted is null
            && briefVerdict is null;
        var absent = !briefFound && !hasTurn;
        var exhausted = briefFound
            && briefStatus == QueuedMessageStatus.Pending
            && briefAttempts >= _maxDeliveryAttempts;
        if (!unattempted && !absent && !exhausted)
            return false;
        // A Working session with an unattempted or exhausted brief defers. Absent debt
        // defers only when this dispatch window itself has working activity. A previous
        // task's still-open prompt is not this task's missing brief, so today's failure stays.
        if (await _store.IsWorkingAsync(sessionId, ct))
        {
            if (!absent)
                return true;
            if (task.DispatchedAt is DateTime dispatchedAt
                && await HasWorkingActivitySinceAsync(sessionId, dispatchedAt, ct))
                return true;
            return false;
        }

        var listing = await ReadDispatchRecoveryListingAsync(
            sessionId, sessionRunnerId, startedAt, cachedRunnerList, ct);
        if (listing == DispatchRecoveryListing.AwaitingInput)
            listing = DispatchRecoveryListing.Eligible;
        var recoverable = unattempted || absent;
        if (listing == DispatchRecoveryListing.InFlight)
            return true;

        if (listing == DispatchRecoveryListing.Eligible && recoverable && _launchResumeEnabled)
        {
            if (task.Role == StandingSpecialistSeats.Role
                && await _store.CancelSettledSubjectCheckAsync(sessionId, UtcNow(), ct))
            {
                _logger.LogInformation(
                    "Task {ShortId}: delivery watchdog canceled the check; the subject is already settled",
                    DelegationReportFormatter.Short(task.Id));
                return true;
            }

            if (_admission is not null && task.DispatchedAt is DateTime admittedAt)
            {
                var decision = _admission.Decide(sessionId, task.Id, admittedAt, UtcNow());
                if (decision == DispatchBriefRecoveryDecision.Backoff)
                {
                    _logger.LogInformation(
                        "Task {ShortId}: delivery watchdog backing off session {SessionId}; the brief is still undelivered",
                        DelegationReportFormatter.Short(task.Id), sessionId);
                    return true;
                }

                if (decision == DispatchBriefRecoveryDecision.Capped)
                {
                    _logger.LogInformation(
                        "Task {ShortId}: delivery watchdog capped session {SessionId} after undelivered handoffs",
                        DelegationReportFormatter.Short(task.Id), sessionId);
                    return await HoldDispatchBriefRecoveryAsync(task, sessionId, startedAt, ct);
                }
            }

            _logger.LogInformation(
                "Task {ShortId}: delivery watchdog handing session {SessionId} to running brief recovery",
                DelegationReportFormatter.Short(task.Id), sessionId);
            _launchQueue.ResumeInterrupted(sessionId, task.AgentId ?? Guid.Empty);
            try
            {
                await _launchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(30), ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _logger.LogInformation(
                    "Task {ShortId}: running brief recovery has not settled; withholding the never-started failure",
                    DelegationReportFormatter.Short(task.Id));
            }

            return true;
        }

        if (listing is DispatchRecoveryListing.Refused or DispatchRecoveryListing.Eligible)
            return await HoldDispatchBriefRecoveryAsync(task, sessionId, startedAt, ct);

        return false;
    }

    /// <summary>
    /// Working activity in this dispatch window. The kind filter matches the
    /// transcript working query, and a timestamp is required so a pre-dispatch
    /// row cannot qualify.
    /// </summary>
    private Task<bool> HasWorkingActivitySinceAsync(Guid sessionId, DateTime since, CancellationToken ct) =>
        _store.HasWorkingActivitySinceAsync(sessionId, since, ct);

    private async Task<DispatchRecoveryListing> ReadDispatchRecoveryListingAsync(
        Guid sessionId,
        string? runnerId,
        DateTime startedAt,
        IReadOnlyList<SessionRunnerSessionDto>? cachedLocal,
        CancellationToken ct)
    {
        if (_launchQueue.Owns(sessionId))
            return DispatchRecoveryListing.InFlight;

        var remote = !string.IsNullOrWhiteSpace(runnerId);
        if (!remote && _runnerClient is null && _runners is null)
            return DispatchRecoveryListing.NoChannel;

        SessionRunnerSessionDto? listed = null;
        var sawList = false;
        try
        {
            if (remote)
            {
                if (await AskOwnerAsync(runnerId!, ct) is not { } sessions)
                    return DispatchRecoveryListing.Unknown;
                sawList = true;
                listed = sessions.FirstOrDefault(s => s.SessionId == sessionId);
            }
            else if (_runnerClient is null)
            {
                return DispatchRecoveryListing.Unknown;
            }
            else
            {
                var sessions = cachedLocal ?? await _runnerClient.ListAsync(ct);
                sawList = true;
                for (var i = 0; i < sessions.Count; i++)
                {
                    if (sessions[i].SessionId == sessionId)
                    {
                        listed = sessions[i];
                        break;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Dispatch recovery inventory for session {SessionId} is unavailable", sessionId);
            return DispatchRecoveryListing.Unknown;
        }

        if (!sawList)
            return DispatchRecoveryListing.Unknown;
        if (listed is null)
            return DispatchRecoveryListing.NotListed;
        if (listed.AcceptedStartedAt is not DateTime accepted)
            return DispatchRecoveryListing.Unknown;
        if (!SessionGeneration.Equal(accepted, startedAt)
            || !string.Equals(listed.Status, "Running", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(listed.Pending))
            return DispatchRecoveryListing.Refused;
        if (await _store.BlocksGenericLaunchResumeAsync(sessionId, startedAt, ct))
            return DispatchRecoveryListing.Refused;
        return listed is { TranscriptBound: false, TranscriptUnboundReason: "awaiting-input" }
            ? DispatchRecoveryListing.AwaitingInput : DispatchRecoveryListing.Eligible;
    }

    /// <summary>
    /// Visible hold for recoverable or exhausted brief debt. A lost recheck or a save fault leaves
    /// the task Dispatched so this tick does not also write Failed. Attempts are not reset and no
    /// replacement brief is inserted.
    /// </summary>
    private async Task<bool> HoldDispatchBriefRecoveryAsync(
        AgentTask task, Guid sessionId, DateTime startedAt, CancellationToken ct, bool missingBrief = false)
    {
        var expectedAttempt = task.Attempt;
        var expectedDispatchedAt = task.DispatchedAt;
        var gate = _queue.GetLock(sessionId);
        await gate.WaitAsync(ct);
        AgentTaskLandNotification? failure = null;
        try
        {
            var addedBefore = _store.CaptureAddedEntities();
            try
            {
                await using var tx = await _store.BeginAsync(ct);
                await _store.ExecuteSqlAsync(
                    $"""SELECT 1 FROM "AgentTasks" WHERE "Id" = {task.Id} FOR UPDATE""", ct);
                await _store.ReloadAsync(task, ct);
                var session = await _store.ReadSessionClockAsync(sessionId, ct);
                if (task.Status != AgentTaskStatus.Dispatched
                    || task.Attempt != expectedAttempt
                    || task.AgentSessionId != sessionId
                    || task.DispatchedAt != expectedDispatchedAt
                    || session is null
                    || session.Status != SessionStatus.Running
                    || session.StartedAt != startedAt
                    || await _store.IsWorkingAsync(sessionId, ct))
                    return true;

                var reason = DispatchBriefRecoveryHeldReason;
                if (missingBrief)
                {
                    // The queue may have delivered between the sweep and acquiring its gate.
                    var marker = DelegationReportFormatter.TaskMarker(task.Id);
                    if (await _store.FindDeliveryBriefAsync(sessionId, expectedDispatchedAt, marker, ct) is not null
                        || (await TranscriptPromptSpan.LoadAsync(_store.Replies.PromptSpans, _store.UnitOfWork,
                            sessionId, expectedDispatchedAt, ct)).HasMarker(marker))
                        return true;
                    reason += " No brief row or marked prompt was found. Inspect the session before retrying.";
                }
                // Specialist callers have already stopped waiting. Nobody will answer a hold.
                // Leave the composer and delivery attempts under queue ownership in both cases.
                if (AgentTaskRoles.IsSpecialist(task.Role))
                    failure = await FailAsync(task, reason, ct);
                else
                {
                    task.CompletedAt = null;
                    StageBlocked(task, reason);
                    if (task.ReplyTo == AgentTaskReplyTo.Session)
                        await _tasks.EnqueueBlockedParentNoteAsync(task, reason, ct);
                    await _store.SaveAsync(ct);
                }
                await tx.CommitAsync(ct);
            }
            catch (Exception ex)
            {
                await DiscardUncommittedHoldAsync(task, addedBefore);
                if (ex is OperationCanceledException && ct.IsCancellationRequested)
                    throw;
                _logger.LogWarning(
                    ex, "Dispatch brief recovery hold for task {ShortId} did not commit; the debt stays",
                    DelegationReportFormatter.Short(task.Id));
                return true;
            }
        }
        finally
        {
            gate.Release();
        }

        try
        {
            if (task.Status == AgentTaskStatus.Failed)
            {
                await ReleaseFailedTaskAsync(task);
                await NotifyFailedTaskAsync(task, task.FailureReason!, "delivery watchdog", failure, ct);
                return true;
            }
            await _eventBus.PublishToAllAsync(
                "AgentTaskChanged", new { taskId = task.Id, rootId = task.RootTaskId }, ct);
            _logger.LogInformation(
                "Task {ShortId} held blocked: dispatch brief recovery did not complete before the delivery deadline",
                DelegationReportFormatter.Short(task.Id));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex, "Dispatch brief recovery hold for task {ShortId} committed but the change notice failed",
                DelegationReportFormatter.Short(task.Id));
        }

        return true;
    }

    /// <summary>
    /// A stopper needs a current failure, a fresh non-Working verdict, and positive absence.
    /// A listed session or unavailable inventory withholds. No runner client and no directory
    /// keeps today's kill.
    /// </summary>
    private async Task<bool> CleanupPermittedAsync(Guid sessionId, CancellationToken ct)
    {
        if (await _store.IsWorkingAsync(sessionId, ct))
            return false;

        var runnerId = await _store.SessionRunnerIdAsync(sessionId, ct);
        if (_runnerClient is null && _runners is null)
            return string.IsNullOrWhiteSpace(runnerId);

        return await ReadAbsenceAsync(sessionId, cachedLocal: null, ct) == RunnerAbsence.Positive;
    }

    private string DescribeBriefQueueEvidence(QueuedMessageStatus? status, int deliveryAttempts, string? history)
    {
        var queueState = status switch
        {
            QueuedMessageStatus.Pending when deliveryAttempts <= 0 && history is null
                => "the brief is still queued Pending and was never attempted",
            QueuedMessageStatus.Pending when deliveryAttempts <= 0
                => "the brief is still queued Pending",
            QueuedMessageStatus.Pending when deliveryAttempts >= _maxDeliveryAttempts
                => "the brief is still queued Pending, parked at MaxDeliveryAttempts",
            QueuedMessageStatus.Pending
                => $"the brief is still queued Pending after {deliveryAttempts} delivery attempt(s) failed",
            QueuedMessageStatus.Sent
                => "the brief is marked Sent, but the session never wrote a turn prompt for this task",
            null => "no brief was queued for this task after dispatch",
            _ => $"brief status: {status}",
        };
        return history is null ? queueState : $"{queueState}, {history}";
    }

    private async Task<RunnerCapabilityMismatch?> TryGetRunnerCapabilityMismatchAsync(
        AgentTask task, Guid sessionId, string? owner, CancellationToken ct)
    {
        RunnerCapabilityMismatch? mismatch;
        try
        {
            // The runner that serves this session answers. Another one may read other formats.
            if ((owner is null ? _runnerClient : _runners?.Resolve(owner)) is not { } runner)
                return null;
            mismatch = await runner.GetTranscriptCapabilityMismatchAsync(task.AgentKind, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A failed probe is explicitly no evidence. The normal watchdog verdict remains the
            // conservative behaviour until a runner positively enumerates an omission.
            _logger.LogDebug(ex, "Could not probe session-runner transcript capabilities for task {ShortId}",
                DelegationReportFormatter.Short(task.Id));
            return null;
        }

        if (mismatch is null)
            return null;

        await RecordRunnerBuildStaleIncidentAsync(task.AgentId, sessionId, mismatch.Message, ct);
        return mismatch;
    }

    private async Task RecordRunnerBuildStaleIncidentAsync(
        Guid? agentId, Guid sessionId, string message, CancellationToken ct)
    {
        if (agentId is not Guid id || _scopeFactory is null)
            return;

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IAgentTaskDispatcherStore>();
            // A watchdog runs every tick. One incident per session is the useful diagnostic; a
            // second identical row would only obscure that the runner was never restarted.
            if (await store.HasRunnerBuildStaleIncidentAsync(sessionId, ct))
                return;

            var supervisor = scope.ServiceProvider.GetRequiredService<AgentSupervisorService>();
            await supervisor.RecordIncidentAsync(
                id, sessionId, AgentIncidentKind.RunnerBuildStale, AlertSeverity.Critical,
                message, failureReason: message, ct: ct);
            await store.SaveAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not record stale-runner incident for session {SessionId}", sessionId);
        }
    }

    /// <summary>
    /// CARD-0021: an open task whose SESSION is dead is failed, with the session's own reason, and
    /// the caller is told. Detection of this state already existed (the attention projection's
    /// DeadSession row, CARD-0035) — what did not was anything that ACTED on it, so three tasks sat
    /// Dispatched for hours on 2026-08-09 behind sessions that had been gone the whole time.
    ///
    /// <para>Re-running work is the caller's decision. CARD-2925 allows one replacement for a
    /// cold Grok launch that expired at Starting session before any work was submitted.</para>
    ///
    /// <para><b>It never kills anything, and that is the point.</b> CARD-0056 exists because a row
    /// reading Failed was once wrong about a perfectly healthy session — the operator's own — and a
    /// pass that resolved the mismatch by killing would have killed it mid-sentence. Everything
    /// destructive that <see cref="FailNeverStartedAsync"/> does on its way out stays there; this
    /// sweep is its tail MINUS the kill. Two evidence gates guard even the DB write, both required:
    /// </para>
    ///
    /// <list type="number">
    /// <item>The runner must ANSWER. An unreachable runner is no evidence of anything (the doctrine
    /// <c>SessionReconciliationService</c> already runs on), and the task has waited minutes
    /// already — another 5 s tick costs nothing.</item>
    /// <item>The runner must NOT list the session Running. That combination — row dead, process
    /// alive — is precisely the false-Failed shape reconciliation's third pass re-adopts, and
    /// re-adoption flips the row back to Running, which takes the task out of this predicate
    /// altogether. It also covers the flap-cap state, where a human has already been escalated to.</item>
    /// <item>Both gates ask the runner that owns the session (CARD-2792). Reconciliation re-adopts only local rows, so a
    /// live remote session with a dead row stays open here until its own report settles the task or its process ends.</item>
    /// </list>
    ///
    /// <para>Plus <see cref="DelegationSettings.DeadSessionFailGraceMinutes"/> from the FIRST sweep
    /// that saw the task dead, so re-adoption and a late settlement both win the race.
    /// Blocked specialist tasks no longer await settlement. The first pass can close them
    /// once the session has ended and the same runner gates agree.</para>
    ///
    /// <para><see cref="AgentTaskRole.Check"/> tasks are included: a zombie Dispatched check on a
    /// dead previous session is what occupied the standing interpreter for two days (CARD-0079).
    /// <c>ReplyTo = None</c> already suppresses a completion note, and
    /// <see cref="AgentTaskService.RemoveEphemeralAgentAsync"/> only deletes pool delegates, so
    /// the specialist is safe. The sweep still never kills a session.</para>
    /// </summary>
    internal async Task<int> FailDeadSessionTasksAsync(CancellationToken ct)
    {
        if (!DeadSessionSweepArmed)
            return 0;

        var grace = TimeSpan.FromMinutes(_settings.DeadSessionFailGraceMinutes);

        // CARD-1167. The same read also picks a Failed dead-session row whose caller note
        // never landed. FailAndNotifyAsync commits Failed before EnqueueAsync, and a throw
        // there used to be final because this sweep did not revisit Failed rows.
        var candidates = await _store.ListDeadSessionCandidatesAsync(AgentTaskLiveness.DeadSessionFailurePrefix, ct);
        var open = candidates
            .Where(t => t.Status is AgentTaskStatus.Dispatched or AgentTaskStatus.Working or AgentTaskStatus.Blocked)
            .ToList();
        _deadSessions.KeepOnly(open.Select(t => t.Id).ToHashSet());
        if (candidates.Count == 0)
            return 0;

        foreach (var owed in candidates)
        {
            if (owed.Status != AgentTaskStatus.Failed)
                continue;
            ct.ThrowIfCancellationRequested();
            await RecoverLostDeadSessionFailureNoteAsync(owed, ct);
        }

        if (open.Count == 0)
            return 0;

        var sessionIds = open
            .Where(t => t.AgentSessionId is not null)
            .Select(t => t.AgentSessionId!.Value)
            .Distinct()
            .ToList();
        var rowById = (await _store.ListDeadSessionSnapshotsAsync(sessionIds, ct)).ToDictionary(s => s.Id);
        DateTime? GenerationOf(AgentTask task) =>
            task.AgentSessionId is Guid id ? rowById.GetValueOrDefault(id)?.StartedAt : null;
        bool InGrace(AgentTask task) =>
            (task.Status != AgentTaskStatus.Blocked || _deadSessions.HoldOf(task.Id) is not null)
            && InDeadSessionGrace(task.Id, GenerationOf(task), grace);

        var dead = new List<(AgentTask Task, AgentTaskLiveness.SessionSnapshot? Session, string? Owner, bool EndProven)>();
        foreach (var task in open)
        {
            // CARD-0299 S2: the old session is Stopping while RelaunchWedgedAsync attaches a
            // fresh one. Skip this tick so we do not Fail a task that is being relaunched.
            if (_bootWedgePending is not null && _bootWedgePending.IsPending(task.Id))
                continue;

            var row = task.AgentSessionId is Guid sid ? rowById.GetValueOrDefault(sid) : null;
            AgentTaskLiveness.SessionSnapshot? session = row is null ? null : new(
                row.Status, row.EndedAt, row.FailureReason, row.TerminationSource, row.ExitCode, row.LaunchBlock,
                row.ExitSignal, SessionExitEvidence.ReadIntent(row.ExitStopIntentJson));

            if (AgentTaskLiveness.IsDeadSession(task.AgentSessionId, session))
                // A task without a session, or with one on the desktop, is judged by the local list.
                dead.Add((task, session, task.AgentSessionId is null ? null
                    : RunnerRequestIntent.CanonicalRunnerId(row is null ? task.RunnerId : row.RunnerId), EndIsProven(row)));
            else if (row?.Status != SessionStatus.Starting || _deadSessions.HoldOf(task.Id) is null)
                // It recovered (or never was). Drop the burned grace: a later, unrelated death must
                // start its own window rather than be acted on the instant it is first seen.
                // A launch that the delivery watchdog holds has no grace to drop.
                _deadSessions.Forget(task.Id);
        }

        if (dead.Count == 0)
            return 0;

        // Each runner speaks only for its own sessions, so a silent local one holds back no remote task (CARD-2792).
        IReadOnlyList<SessionRunnerSessionDto>? runnerSessions = null;
        try
        {
            if (dead.Any(d => d.Owner is null))
                runnerSessions = await _runnerClient.ListAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Gate 1. Not an error and not degraded operation — the sweep simply has no evidence
            // this pass. Debug, because a runner restart makes this the ordinary case for a minute.
            _logger.LogDebug(
                ex, "Dead-session reconciliation skipped for {Count} task(s): session runner unreachable",
                dead.Count(d => d.Owner is null));
            dead.RemoveAll(d => d.Owner is null);
        }

        var runnerRunning = (runnerSessions ?? [])
            .Where(s => string.Equals(s.Status, "Running", StringComparison.OrdinalIgnoreCase))
            .Select(s => s.SessionId)
            .ToHashSet();

        // A remote runner is asked only when a task is due, once for all of them. A runner that is silent or still runs
        // the process starts a new grace, so the question does not come back on every tick.
        var owners = await AskOwnersAsync(
            dead.Where(d => d.Owner is not null && !d.EndProven && !InGrace(d.Task))
                .Select(d => d.Owner!), ct);

        var now = UtcNow();
        var failed = 0;
        var undelivered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (task, session, owner, endProven) in dead)
        {
            ct.ThrowIfCancellationRequested();

            // Gate 2. The row is wrong about a live process — CARD-0056's exact shape. Leave the
            // task alone and forget it: reconciliation re-adopts the session, which flips the row to
            // Running and takes this task out of the predicate.
            if (owner is null && task.AgentSessionId is Guid live && runnerRunning.Contains(live))
            {
                _deadSessions.Forget(task.Id);
                _logger.LogDebug(
                    "Task {ShortId} reads dead-session but the runner still serves session {SessionId} — "
                    + "leaving it to reconciliation",
                    DelegationReportFormatter.Short(task.Id), live);
                continue;
            }

            // CARD-1161. Grace is GetElapsedTime from this process's stamp. A negative age
            // withholds and keeps the stamp. This comparison does not read wall time.
            if (InGrace(task))
                continue;

            // CARD-2792: why the task may not be failed in this pass. Its own report can still settle it.
            bool? heldLiving = null;
            var answer = runnerSessions;
            if (owner is not null && !endProven)
            {
                // Due only since the question was sent: the next tick asks.
                if (!owners.TryGetValue(owner, out var owned))
                    continue;
                if (owned is null)
                    heldLiving = false;
                else if (owned.Any(s => s.SessionId == task.AgentSessionId && EarlierSessionGuard.Lives(s)))
                    heldLiving = true;
                answer = owned;
            }

            // CARD-2946. The Blocked Check remap already owns any completed reading.
            // A blocked specialist has no pending turn to recover or launch to repeat.
            if (task.Status == AgentTaskStatus.Blocked)
            {
                if (heldLiving is bool stillLive)
                {
                    await HoldForOwnerAsync(task, owner!, stillLive, ct, generation: GenerationOf(task));
                    continue;
                }
                var reason = $"{AgentTaskLiveness.DeadSessionFailurePrefix} "
                    + $"{AgentTaskLiveness.Describe(task.AgentSessionId, session)} while {task.Role} was blocked "
                    + $"(session {task.AgentSessionId:D}).";
                if (await FailAndNotifyAsync(task, reason, CommitRecoveryObligations.DeadSessionReconcilerSweep, ct))
                    failed++;
                _deadSessions.Forget(task.Id);
                continue;
            }

            // CARD-2796: the row says only that its runner did not know the session, but the end is known by now: from the
            // row, or because the runner reports the exit of exactly this process. The runner was away before, so the
            // last records of the session can still be missing here.
            var unknown = session?.FailureReason?.StartsWith(
                SessionReconciliationService.RunnerUnknownSessionReason, StringComparison.Ordinal) == true;
            var exitReported = unknown && ReportsExit(answer, rowById[task.AgentSessionId!.Value]);
            // A Failed row, an empty inventory or an operator retirement alone cannot authorize a new process.
            var grokStart = task is { Status: AgentTaskStatus.Dispatched, Kind: AgentTaskKind.Worker,
                    AgentKind: AgentKind.Grok, BootWedgeRelaunchCount: 0, RepliedAt: null, ReleasedSeatAnswerId: null,
                    AgentSessionId: Guid oldId }
                && rowById.GetValueOrDefault(oldId) is { Status: SessionStatus.Failed,
                    LaunchBlock: SessionLaunchBlock.GrokStartingSessionDeadline,
                    TerminationSource: SessionTerminationSource.SystemRequest } start
                && task.DispatchedAt == start.StartedAt && (RunnerConfirmedEnd(start) || ReportsExit(answer, start))
                ? start : null;
            var records = AgentSessionRuntime.LastRecords.Read;
            var pulled = exitReported || unknown && endProven || grokStart is not null;
            if (pulled)
            {
                // One failed pull per runner and pass: it may have used up the whole limit. The others stay due.
                if (undelivered.Contains(owner ?? ""))
                    continue;
                var seen = rowById[task.AgentSessionId!.Value];
                var revision = task.ConcurrencyToken;
                records = await PullLastRecordsAsync(seen.Id, ct);
                if (records == AgentSessionRuntime.LastRecords.Unread)
                    undelivered.Add(owner ?? "");

                // The pull takes time. A task or a session that changed meanwhile is judged anew.
                await _store.ReloadAsync(task, ct);
                if (_store.IsDetached(task) || task.ConcurrencyToken != revision || task.AgentSessionId != seen.Id
                    || task.Status is not (AgentTaskStatus.Dispatched or AgentTaskStatus.Working)
                    || (await _store.ListDeadSessionSnapshotsAsync([seen.Id], ct)).SingleOrDefault() != seen)
                {
                    _deadSessions.Forget(task.Id);
                    continue;
                }
            }
            // The report can be among the records that did not arrive.
            var awaitsRecords = records == AgentSessionRuntime.LastRecords.Unread;
            if (!awaitsRecords && heldLiving is null)
                _deadSessions.EndHold(task.Id);
            else if (awaitsRecords && !endProven)
                heldLiving = false;
            else if (awaitsRecords)
            {
                _deadSessions.Hold(task.Id, task.AgentSessionId!.Value, owner ?? PhoneHomeProtocol.LocalRunnerId, living: false,
                    _timeProvider.GetTimestamp(), out var wait, records: true, GenerationOf(task));
                // Nothing runs any more after a proven end, so that wait has a limit. It counts from the first failed pull.
                awaitsRecords = _timeProvider.GetElapsedTime(wait.Since) < SilenceBeforeNote;
            }

            // CARD-0085: same gate as FailNeverStartedAsync, and ONLY when this session also has
            // zero TranscriptEntries. A dead session that ingested turns is CARD-0021's "no report
            // is coming"; do not widen.
            var hasTranscript = false;
            string? unreportedJsonlPath = null;
            if (task.AgentSessionId is Guid unbound)
            {
                hasTranscript = await _store.SessionHasTranscriptAsync(unbound, ct);
                if (!hasTranscript && (heldLiving is null || awaitsRecords))
                {
                    var recovery = await TryRecoverBindRefusalAsync(task, unbound, ct);
                    if (recovery.Outcome == BindRefusalOutcome.Recovered)
                    {
                        _deadSessions.Forget(task.Id);
                        continue;
                    }

                    if (recovery.Outcome == BindRefusalOutcome.UnreportedActivity)
                        unreportedJsonlPath = recovery.UnreportedJsonlPath;
                }
            }

            // CARD-0288: a dead session with a sitting marked-done report is Succeeded, not
            // Failed. Kill is not a settlement path; this is the last chance on the Fail path.
            // CARD-0085's zero-transcript bind recovery above stays first and unchanged.
            if (hasTranscript && _replies is not null && task.AgentSessionId is Guid settleSession)
            {
                var admissionDeferred = await _replies.SettleTurnEndAndCheckAdmissionAsync(settleSession, ct);
                await _store.ReloadAsync(task, ct);
                if (task.Status is not AgentTaskStatus.Dispatched and not AgentTaskStatus.Working)
                {
                    _logger.LogInformation(
                        "dead-session reconciler settled task {ShortId} from the transcript rather than failing it",
                        DelegationReportFormatter.Short(task.Id));
                    _deadSessions.Forget(task.Id);
                    continue;
                }
                if (admissionDeferred)
                {
                    if (pulled)
                        _deadSessions.RestartGrace(task.Id);
                    continue;
                }
            }

            if (heldLiving is bool living)
            {
                await HoldForOwnerAsync(task, owner ?? PhoneHomeProtocol.LocalRunnerId, living, ct,
                    endReported: awaitsRecords, GenerationOf(task));
                continue;
            }
            if (awaitsRecords)
                continue;

            var classified = AgentTaskLiveness.ClassifyFailure(task.AgentSessionId, session, hasTranscript,
                recordsRead: records == AgentSessionRuntime.LastRecords.Read);
            var classifiedReason = unreportedJsonlPath is null
                ? classified.Reason
                : classified.Reason.TrimEnd()
                    + $" transcript file {unreportedJsonlPath} carries the brief and no report";

            // CARD-0547 D-3: settlement may still owe a gated commit its record. Hold within the
            // window, keeping the grace bookkeeping (the session is still dead); past it, fail
            // and abandon the obligation by name.
            var pending = await CommitRecoveryObligations.LoadUnresolvedAsync(_store.Tasks.CommitRecovery, task.Id, ct);
            if (CommitRecoveryObligations.ShouldHold(pending, CommitRecoveryHold, now))
            {
                _logger.LogDebug(
                    "Task {ShortId}'s session is dead but it holds an unresolved commit-recovery obligation "
                    + "{Event} (started {At}); leaving it to settlement",
                    DelegationReportFormatter.Short(task.Id), pending[0].EventId, pending[0].StartedAt);
                // This can last for hours, and a pull on every tick would take the turn of the runner's other tasks.
                if (pulled)
                    _deadSessions.RestartGrace(task.Id);
                continue;
            }

            // CARD-1149. After the grace and the existing bind, report, and commit-recovery gates,
            // a positively absent unattempted launch becomes a Blocked hold. Every other shape keeps
            // today's failure. A withhold leaves the grace clock so a later pass can still act; only
            // a committed hold forgets it. This decision does not fail, retry, stop, or release.
            // CARD-2796: a process with a known end was not absent, so there is nothing to decide.
            var absentLaunch = endProven || exitReported
                ? AbsentLaunchDecision.NotThisShape
                : await DecideAbsentLaunchAsync(
                    task, session, runnerSessions, ct, nativeAttempt: unreportedJsonlPath is not null);
            if (absentLaunch == AbsentLaunchDecision.Held)
                _deadSessions.Forget(task.Id);
            if (absentLaunch != AbsentLaunchDecision.NotThisShape)
                continue;

            if (grokStart is not null && records == AgentSessionRuntime.LastRecords.None
                && !hasTranscript && unreportedJsonlPath is null && pending.Count == 0
                && await TryRelaunchAsync(task.Id, grokStart.Id, "Grok Starting session deadline", grokStart, ct))
            {
                _deadSessions.Forget(task.Id);
                continue;
            }

            // The FailNeverStartedAsync tail, minus its KillAsync. Nothing here may be destructive:
            // the whole justification for acting is that the session is already gone, so if that
            // evidence is ever wrong a kill would be the CARD-0056 disaster rather than tidiness.
            if (await FailAndNotifyAsync(
                task, classifiedReason, CommitRecoveryObligations.DeadSessionReconcilerSweep, ct,
                classified.FailureCode, orphaned: pending))
                failed++;
            _deadSessions.Forget(task.Id);
        }

        return failed;
    }

    /// <summary>
    /// CARD-1167. One caller note for a dead-session failure whose enqueue threw after the
    /// Failed commit. A row that already exists is stamped and not inserted again.
    /// CARD-1182. A missing parent session row cannot take that note. Stamp the task so the
    /// next sweep does not select it. Any other enqueue failure stays unstamped and is retried.
    /// </summary>
    private async Task RecoverLostDeadSessionFailureNoteAsync(AgentTask task, CancellationToken ct)
    {
        var existing = await _store.FindLostDeadSessionNoteAsync(task.Id, task.CompletedAt, ct);
        if (existing?.NotificationId is Guid notificationId)
        {
            // A crash can leave just the outbox row. Its unique key also covers a concurrent scan.
            if (_scopeFactory is not null)
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<AgentTaskLandNotificationService>()
                    .ReconcileAsync(notificationId, ct);
            }
            return;
        }
        if (existing is not null)
        {
            await _store.Queue.ApplyCompletionStampAsync(task.Id, existing.ContentDigest, existing.CreatedAt, ct);
            return;
        }

        if (task.ParentSessionId is not Guid parentSession || string.IsNullOrEmpty(task.FailureReason))
            return;

        var reason = task.FailureReason;
        if (!await _store.Sessions.SessionExistsAsync(parentSession, ct))
        {
            _logger.LogWarning(
                "Could not deliver the dead-session failure of task {ShortId} to parent session {SessionId}",
                DelegationReportFormatter.Short(task.Id), parentSession);
            await _store.Queue.ApplyCompletionStampAsync(
                task.Id, DelegationNoteDigest.Compute(reason), UtcNow(), ct);
            return;
        }

        // CARD-1186. After the existing-note and missing-parent returns. A failed event read
        // throws here, so the task stays unstamped and the next sweep can retry.
        var proven = await CommitRecoveryObligations.LoadAbandonedForSavedFailureAsync(_store.Tasks.CommitRecovery, task.Id, reason, ct);
        var guidance = CommitRecoveryObligations.FormatAbandonedGuidance(task.Id, proven);
        var note = DelegationReportFormatter.BuildCompletionNote(
            task, _settings, reason, warning: guidance.Warning, git: guidance.Git,
            land: await LandCompletionFacts.LoadAsync(_store.Tasks.LandCompletion, task, ct));
        try
        {
            await _queue.EnqueueAsync(
                parentSession, note.Body, MessageSendMode.WhenIdle, ct,
                QueuedMessageOrigin.Delegation, $"task:{task.RootTaskId:N}",
                task.Id, DelegationNoteDigest.Compute(reason), note.Header);
        }
        catch (NotFoundException ex) when (ex.EntityName == nameof(AgentSession))
        {
            _logger.LogWarning(
                ex, "Could not deliver the dead-session failure of task {ShortId} to parent session {SessionId}",
                DelegationReportFormatter.Short(task.Id), parentSession);
            await _store.Queue.ApplyCompletionStampAsync(
                task.Id, DelegationNoteDigest.Compute(reason), UtcNow(), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex, "Could not deliver the dead-session failure of task {ShortId} to parent session {SessionId}",
                DelegationReportFormatter.Short(task.Id), parentSession);
        }
    }

    private enum AbsentLaunchDecision
    {
        NotThisShape = 0,
        Withheld = 1,
        Held = 2,
    }

    private enum RunnerAbsence
    {
        Positive = 0,
        Listed = 1,
        Unknown = 2,
    }

    /// <summary>
    /// CARD-1149. The current attempt is a hold only when the session failed for the exact
    /// runner-unknown reason, the task is not mid-turn, the brief was never attempted, and the
    /// owning runner positively reports the session absent. Listed and unknown inventory withhold
    /// without failing. A different reason or an attempted brief stays on the existing failure path.
    /// </summary>
    private async Task<AbsentLaunchDecision> DecideAbsentLaunchAsync(
        AgentTask task,
        AgentTaskLiveness.SessionSnapshot? session,
        IReadOnlyList<SessionRunnerSessionDto>? runnerSessions,
        CancellationToken ct,
        bool nativeAttempt = false)
    {
        if (task.AgentSessionId is not Guid sessionId)
            return AbsentLaunchDecision.NotThisShape;
        if (!string.Equals(
                session?.FailureReason,
                SessionReconciliationService.RunnerUnknownSessionReason,
                StringComparison.Ordinal))
            return AbsentLaunchDecision.NotThisShape;

        // Captured before any await. The hold recheck compares these observed values, so removing
        // the working guard below admits a Working task and the recheck then commits the hold.
        var expectedStatus = task.Status;
        var expectedAttempt = task.Attempt;
        var expectedDispatchedAt = task.DispatchedAt;

        if (expectedStatus == AgentTaskStatus.Working
            || await _store.IsWorkingAsync(sessionId, ct))
        {
            _logger.LogDebug(
                "Task {ShortId} is mid-turn on an absent-launch session; leaving it untouched",
                DelegationReportFormatter.Short(task.Id));
            return AbsentLaunchDecision.Withheld;
        }

        var expected = await _store.ReadSessionStartAsync(sessionId, ct);
        if (expected is null)
            return AbsentLaunchDecision.Withheld;

        if (await ReadAbsenceAsync(sessionId, runnerSessions, ct) != RunnerAbsence.Positive)
            return AbsentLaunchDecision.Withheld;

        // CARD-1153 D-4. Pre-screen the database facts with a provisional native-empty fact, so a
        // nonpristine brief or a native attempt never closes the runner identity. The provisional
        // value is confined to this check: the decision below uses only a validated certificate.
        var facts = await ReadAbsentLaunchEvidenceAsync(task, sessionId, session?.FailureReason, ct);
        AbsenceCertificate? certificate = null;
        if (AbsentLaunchPolicy.IsNeverAttempted(WithNativeEmpty(facts, !nativeAttempt)))
            certificate = await ReadAbsenceCertificateAsync(sessionId, expected.StartedAt, expected.RunnerStoreId, ct);
        if (nativeAttempt || !AbsentLaunchPolicy.IsNeverAttempted(WithNativeEmpty(facts, certificate is not null)))
        {
            // Reading evidence can take time. An intervening live turn/process still wins
            // over the ordinary failure, including when the evidence read itself failed.
            if (await _store.IsWorkingAsync(sessionId, ct)
                || await ReadAbsenceAsync(sessionId, cachedLocal: null, ct) != RunnerAbsence.Positive)
                return AbsentLaunchDecision.Withheld;
            return AbsentLaunchDecision.NotThisShape;
        }

        return await TryHoldAbsentLaunchAsync(
            task, sessionId, expectedStatus, expectedAttempt, expectedDispatchedAt, expected.StartedAt,
            certificate!, ct);
    }

    /// <summary>
    /// CARD-1153: a validated never-created certificate, the store the request named, and this
    /// dispatcher's monotonic timestamp and wall deadline, both taken before the request was sent.
    /// No certificate survives this decision: the hold re-checks it under the lock and then drops it.
    /// </summary>
    private sealed record AbsenceCertificate(
        SessionRunnerAbsenceEvidence Evidence, Guid? RequestedRunnerStoreId, long RequestedTimestamp, DateTime LocalDeadline);

    private static AbsentLaunchEvidence? WithNativeEmpty(AbsentLaunchEvidence? facts, bool nativeEmpty) =>
        facts is null ? null : facts with { EmptyNativeTranscript = nativeEmpty };

    /// <summary>
    /// CARD-1153 D-1. One bounded prepare for the session this cold dispatch just allocated and
    /// committed. Unsupported, refused or failed preparation leaves no proof and never prevents
    /// the launch; only caller cancellation propagates.
    /// </summary>
    private async Task PrepareAbsenceEvidenceAsync(AgentTask claimed, AgentSession session, CancellationToken ct)
    {
        if (_runnerClient is null)
            return;
        try
        {
            var prepared = await _runnerClient.PrepareAbsenceEvidenceAsync(
                session.Id, session.StartedAt, session.RunnerStoreId, ct);
            _logger.LogDebug(
                "Task {ShortId}: absence evidence for session {SessionId} prepared={Prepared} ({Reason})",
                DelegationReportFormatter.Short(claimed.Id), session.Id, prepared.Prepared, prepared.Reason);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Task {ShortId}: absence evidence preparation for session {SessionId} failed",
                DelegationReportFormatter.Short(claimed.Id), session.Id);
        }
    }

    /// <summary>
    /// CARD-1153 D-4. Only a Proven result from the owning runner's transport for this exact
    /// session, generation and (when bound) store is a certificate. Every other result,
    /// including a 404, an empty transcript, an unsupported runner or a failed read, is null.
    /// </summary>
    private async Task<AbsenceCertificate?> ReadAbsenceCertificateAsync(
        Guid sessionId, DateTime startedAt, Guid? runnerStoreId, CancellationToken ct)
    {
        if (_runnerClient is null)
            return null;
        var requested = _timeProvider.GetTimestamp();
        var deadline = UtcNow() + RunnerAbsenceEvidenceValidator.Lifetime;
        try
        {
            var result = await _runnerClient.CertifyAbsenceAsync(sessionId, startedAt, runnerStoreId, ct);
            if (!result.IsProven || result.Evidence is not { } evidence)
            {
                _logger.LogDebug("Absence certificate for session {SessionId} is {Kind}: {Reason}",
                    sessionId, result.Kind, result.Reason);
                return null;
            }

            return evidence.SessionId == sessionId
                && SessionGeneration.Equal(evidence.AcceptedStartedAt, startedAt)
                && (runnerStoreId is not Guid bound || evidence.RunnerStoreId == bound)
                    ? new AbsenceCertificate(evidence, runnerStoreId, requested, deadline)
                    : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Absence certificate for session {SessionId} is unknown", sessionId);
            return null;
        }
    }

    /// <summary>
    /// The first-read certificate still names the locked row and has not expired. Its age is
    /// monotonic elapsed time since before the request, so a wall-clock rollback cannot extend
    /// its five-second life; a negative age is not an age. The wall deadline is kept as a second,
    /// fail-safe bound: a forward jump past it only withholds, and the next pass asks again.
    /// </summary>
    private bool AbsenceCertificateHolds(
        AbsenceCertificate certificate, Guid sessionId, DateTime startedAt, Guid? runnerStoreId) =>
        certificate.Evidence.SessionId == sessionId
        && SessionGeneration.Equal(certificate.Evidence.AcceptedStartedAt, startedAt)
        && certificate.RequestedRunnerStoreId == runnerStoreId
        && (runnerStoreId is not Guid bound || certificate.Evidence.RunnerStoreId == bound)
        && _timeProvider.GetElapsedTime(certificate.RequestedTimestamp) is var age
        && age >= TimeSpan.Zero && age <= RunnerAbsenceEvidenceValidator.Lifetime
        && UtcNow() <= certificate.LocalDeadline;

    /// <summary>
    /// Rare due-failure path only; database facts. The native-empty fact is left unknown here and
    /// is supplied by the caller: provisional for the pre-screen, the certificate for a decision.
    /// </summary>
    private async Task<AbsentLaunchEvidence?> ReadAbsentLaunchEvidenceAsync(
        AgentTask task, Guid sessionId, string? failureReason, CancellationToken ct)
    {
        try
        {
            var marker = DelegationReportFormatter.TaskMarker(task.Id);
            var correlationPrefix = $"task-input:{task.Id:D}:";
            var facts = await _store.ReadAbsentLaunchFactsAsync(
                task, sessionId, marker, correlationPrefix,
                DispatchHoldDetails.SiblingInspectionPending,
                DispatchHoldDetails.SiblingInspectionCapacity,
                DispatchHoldDetails.SiblingIntegrationUnknown,
                AbsentLaunchPolicy.MessageColumns.Split(' '), ct);
            // CARD-1153: no transcript read here. A 404 or an empty transcript is not a
            // never-created certificate; the caller supplies the native-empty fact.
            return new(task.Id, sessionId, task.Status, task.DispatchedAt, task.Goal, failureReason,
                facts.Messages, facts.KnownColumns, facts.NeverWorking, facts.EmptyTranscript,
                EmptyNativeTranscript: null, RunnerAbsent: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Absent-launch evidence is unknown for task {TaskId}", task.Id);
            return null;
        }
    }

    /// <summary>
    /// Positive absence is an id missing from the owning runner's inventory. Any listed status or
    /// generation is listed. A remote owner is never judged from the local list; unavailable
    /// inventory and a missing directory are unknown, not an empty list.
    /// </summary>
    private async Task<RunnerAbsence> ReadAbsenceAsync(
        Guid sessionId, IReadOnlyList<SessionRunnerSessionDto>? cachedLocal, CancellationToken ct)
    {
        var runnerId = await _store.SessionRunnerIdAsync(sessionId, ct);
        if (!string.IsNullOrWhiteSpace(runnerId))
        {
            return await AskOwnerAsync(runnerId, ct) is not { } owned ? RunnerAbsence.Unknown
                : ContainsSession(owned, sessionId) ? RunnerAbsence.Listed : RunnerAbsence.Positive;
        }

        IReadOnlyList<SessionRunnerSessionDto> local;
        if (cachedLocal is not null)
            local = cachedLocal;
        else if (_runnerClient is null)
            return RunnerAbsence.Unknown;
        else
        {
            try
            {
                local = await _runnerClient.ListAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Local runner list for session {SessionId} is unknown", sessionId);
                return RunnerAbsence.Unknown;
            }
        }

        return ContainsSession(local, sessionId) ? RunnerAbsence.Listed : RunnerAbsence.Positive;
    }

    private static bool ContainsSession(IReadOnlyList<SessionRunnerSessionDto> sessions, Guid sessionId)
    {
        for (var i = 0; i < sessions.Count; i++)
        {
            if (sessions[i].SessionId == sessionId)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Queue gate, then a fresh task lock. Status, attempt, session, dispatch time, and generation
    /// are rechecked, and so is the owning runner. The blocked state, its event, and the caller
    /// note commit together or not at all. The change notice is published after the lock is released.
    /// </summary>
    private async Task<AbsentLaunchDecision> TryHoldAbsentLaunchAsync(
        AgentTask task,
        Guid sessionId,
        AgentTaskStatus expectedStatus,
        int expectedAttempt,
        DateTime? expectedDispatchedAt,
        DateTime expectedStartedAt,
        AbsenceCertificate certificate,
        CancellationToken ct)
    {
        var gate = _queue.GetLock(sessionId);
        await gate.WaitAsync(ct);
        AbsentLaunchDecision decision;
        try
        {
            decision = await HoldUnderLockAsync(
                task, sessionId, expectedStatus, expectedAttempt, expectedDispatchedAt, expectedStartedAt, certificate, ct);
        }
        finally
        {
            gate.Release();
        }

        if (decision != AbsentLaunchDecision.Held)
            return decision;

        try
        {
            await _eventBus.PublishToAllAsync(
                "AgentTaskChanged", new { taskId = task.Id, rootId = task.RootTaskId }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex, "Absent-launch hold for task {ShortId} committed but the change notice failed",
                DelegationReportFormatter.Short(task.Id));
        }

        _logger.LogInformation(
            "Task {ShortId} held blocked: launch never reached the runner and no brief attempt is recorded",
            DelegationReportFormatter.Short(task.Id));
        return AbsentLaunchDecision.Held;
    }

    private async Task<AbsentLaunchDecision> HoldUnderLockAsync(
        AgentTask task,
        Guid sessionId,
        AgentTaskStatus expectedStatus,
        int expectedAttempt,
        DateTime? expectedDispatchedAt,
        DateTime expectedStartedAt,
        AbsenceCertificate certificate,
        CancellationToken ct)
    {
        var addedBefore = _store.CaptureAddedEntities();
        try
        {
            await using var tx = await _store.BeginAsync(ct);
            await _store.ExecuteSqlAsync(
                $"""SELECT 1 FROM "AgentTasks" WHERE "Id" = {task.Id} FOR UPDATE""", ct);
            await _store.ReloadAsync(task, ct);
            if (task.Status != expectedStatus
                || task.Attempt != expectedAttempt
                || task.AgentSessionId != sessionId
                || task.DispatchedAt != expectedDispatchedAt)
                return AbsentLaunchDecision.Withheld;

            var fresh = await _store.ReadHoldSessionFreshAsync(sessionId, ct);
            if (fresh is null
                || fresh.Status != SessionStatus.Failed
                || fresh.StartedAt != expectedStartedAt
                || !string.Equals(
                    fresh.FailureReason,
                    SessionReconciliationService.RunnerUnknownSessionReason,
                    StringComparison.Ordinal))
                return AbsentLaunchDecision.Withheld;

            // Re-read every whitelist fact after the queue gate and task lock. A turn which
            // started while waiting must be withheld, not routed to terminal failure.
            var facts = await ReadAbsentLaunchEvidenceAsync(task, sessionId, fresh.FailureReason, ct);
            if (task.Status == AgentTaskStatus.Working
                || await _store.IsWorkingAsync(sessionId, ct)
                || await ReadAbsenceAsync(sessionId, cachedLocal: null, ct) != RunnerAbsence.Positive)
                return AbsentLaunchDecision.Withheld;
            if (!AbsentLaunchPolicy.IsNeverAttempted(WithNativeEmpty(facts, nativeEmpty: true)))
                return AbsentLaunchDecision.NotThisShape;

            // CARD-1153 D-4: the native-empty fact is the first read's certificate, re-checked
            // here immediately before staging: the same generation and store as the locked
            // session row, and unexpired by this dispatcher's monotonic age. A changed condition is a
            // withhold; the next due pass asks the runner again.
            if (!AbsentLaunchPolicy.IsNeverAttempted(WithNativeEmpty(
                    facts, AbsenceCertificateHolds(certificate, sessionId, fresh.StartedAt, fresh.RunnerStoreId))))
                return AbsentLaunchDecision.Withheld;

            task.CompletedAt = null;
            StageBlocked(task, DispatchLaunchAbsentReason);
            if (task.ReplyTo == AgentTaskReplyTo.Session)
                await _tasks.EnqueueBlockedParentNoteAsync(task, DispatchLaunchAbsentReason, ct);
            await _store.SaveAsync(ct);
            await tx.CommitAsync(ct);
            return AbsentLaunchDecision.Held;
        }
        catch (Exception ex)
        {
            // The transaction rolled back. Staged Blocked state, its event, and the caller
            // note stay tracked unless they are dropped here, and the next task's save in
            // this same context would persist them without another eligibility check.
            await DiscardUncommittedHoldAsync(task, addedBefore);
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
                throw;
            _logger.LogWarning(
                ex, "Absent-launch hold for task {ShortId} did not commit; the dispatch debt stays",
                DelegationReportFormatter.Short(task.Id));
            return AbsentLaunchDecision.Withheld;
        }
    }

    private Task DiscardUncommittedHoldAsync(AgentTask task, HashSet<object> addedBefore) =>
        _store.DiscardUncommittedHoldAsync(task, addedBefore);

    /// <summary>
    /// The deadline on work that STARTED and never stops (CARD-0020 S2/S3). Two clocks, evaluated
    /// together by the shared <see cref="TaskDeadlinePolicy"/> and the tighter one wins:
    ///
    /// <list type="number">
    /// <item><b>The hard ceiling</b> — <c>RolePolicyEntry.TimeoutMinutes</c> (240) from
    /// <c>DispatchedAt</c>, excluding completed Blocked waits. This is the config the card is right
    /// about: it was declared, defaulted to 60, and read NOWHERE, so a task that got its brief and
    /// then ran forever had no deadline at all. 240 rather than the shipped 60 because 5 of 247
    /// successful tasks (2.0%) ran past 60 minutes and the longest ran 2 732 — enabling the old
    /// default would have killed real work on day one. A Review round 2 or 3 with a prior Found or
    /// Clean verdict uses <c>RolePolicyEntry.ShortTimeoutMinutes</c> (60, source <c>shortReview</c>)
    /// instead, and only when create passed no ceiling. The 240 role value stays the full-review
    /// ceiling.</item>
    /// <item><b>The phase-aware deadline</b> — 20 minutes waiting on the model, 90 running a local
    /// tool, and only while the session is MID-TURN. A tightening of the ceiling, not a
    /// replacement.</item>
    /// </list>
    ///
    /// <para><b>It fails and reports; it never escalates, kills or retries.</b> Escalation would
    /// re-run the work on a bigger model, which is the wrong response to a task that will not end —
    /// the same argument <see cref="FailNeverStartedAsync"/> makes in its own comment. The session
    /// is deliberately left ALIVE: unlike a never-started session there may be real work in it, and
    /// CARD-0056 is the standing reminder of what a wrong kill costs. Retry stays a human click.</para>
    ///
    /// <para><b>An unresolved boot episode is never failed here</b> (CARD-1151, option B). A
    /// transcript-confirmed prompt with no model row since the launch clock is detection only,
    /// whichever clock is breached: one Warning per episode stage and an operator decision, never
    /// a failure, retry, stop, release, incident or alias hold. A model row returns the task to
    /// the ordinary clocks below.</para>
    ///
    /// <para><b>Three gates before anything is written</b>, in this order:</para>
    /// <list type="number">
    /// <item><b>Stand down for CARD-0072.</b> An unresolved <c>ApiErrorRecovery</c> row for this
    /// session means the retry ladder owns it — it is the more specific mechanism, it schedules its
    /// own resumes (hourly for Transient/Wall) and it escalates to Critical on its own caps.
    /// Failing the task underneath it would settle work the ladder is still reviving.</item>
    /// <item><b>Pull, then judge</b> (CARD-0055). Only for a task that has ALREADY tripped a
    /// deadline on the stored rows, so the round trip is bounded by the tasks about to be failed
    /// rather than paid on every tick for every healthy long-running task. The pull can only ever
    /// move a phase clock backwards — a record that arrives is a record the phase read was missing
    /// — so it can only ever withhold a failure, never cause one.</item>
    /// <item><b>Bind-refusal recovery</b> (CARD-0085). An empty (or unbound) transcript is not
    /// evidence that the work did not happen; ask the working directory before writing Failed.</item>
    /// </list>
    ///
    /// <para>The attention projection previews this at 80% of whichever limit applies
    /// (<see cref="AttentionKind.Overdue"/>), the way <c>NeverStartedGrace</c> previews the delivery
    /// watchdog — so a human sees it while a reply, a check or a cancel are all still open.</para>
    /// </summary>
    internal async Task<int> FailOverdueTasksAsync(CancellationToken ct)
    {
        var open = await _store.ListOpenClockTasksAsync(ct);
        if (open.Count == 0)
            return 0;

        var pauses = await TaskDeadlinePolicy.PausesAsync(_store.Deadlines, open, UtcNow(), ct);

        var failed = 0;
        var forgotten = false;
        foreach (var listed in open)
        {
            ct.ThrowIfCancellationRequested();

            // Isolated per task, which the sibling sweeps are not. They fail one suspect a tick at
            // most and retry the rest 5 s later; this one walks EVERY open task on every tick, so a
            // single row that throws every time (a poisoned session, a runner that 500s on it)
            // would be a permanent, silent deadline outage for all the others rather than a skipped
            // tick. RunSweepAsync stays the outer net for anything outside the loop.
            try
            {
                // The rows read above are detached once a failure was forgotten below, and related tasks among them would
                // bring its Failed status back into the context: read this one again.
                var task = forgotten ? await _store.Tasks.FindTaskTrackedAsync(listed.Id, ct) : listed;
                if (task is null)
                    continue;
                var paused = task.ConcurrencyToken == listed.ConcurrencyToken
                    ? pauses.GetValueOrDefault(task.Id)
                    : await TaskDeadlinePolicy.PauseAsync(_store.Deadlines, task, UtcNow(), ct);
                if (await TryFailOverdueAsync(task, paused, ct))
                    failed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // CARD-2866: a Failed status, its event and its notices stay tracked after a failed save, and the next
                // task's save would write them for a caller that is never told.
                _store.Discard();
                forgotten = true;
                _logger.LogError(
                    ex, "Overdue-deadline evaluation of task {ShortId} failed; the sweep continues "
                    + "with the remaining {Count} task(s)",
                    DelegationReportFormatter.Short(listed.Id), open.Count - 1);
            }
        }

        return failed;
    }

    /// <summary>
    /// A watchdog-selected No interrupts the tool turn and removes its local-tool deadline.
    /// Re-read the binding after the key send; a task that moved or settled during the send is
    /// not ours to fail. This path deliberately leaves the live session with its standing/pool owner.
    /// </summary>
    internal async Task<bool> FailAutoRefusedUnsafeDeleteAsync(Guid expectedTaskId, Guid sessionId, CancellationToken ct)
    {
        _store.Discard();
        var task = await _store.Tasks.FindTaskTrackedAsync(expectedTaskId, ct);
        if (task is null || task.AgentSessionId != sessionId
            || task.Status is not (AgentTaskStatus.Dispatched or AgentTaskStatus.Working))
            return false;

        var reason = $"Unsafe cleanup approval in session {sessionId}: watchdog selected No for "
            + "a dangerous rm operation on a possibly-empty variable path. The task is Failed. "
            + "The live session was not killed; inspect it before deciding whether to retry.";
        return await FailAndNotifyAsync(task, reason, "unsafe-rm-refusal", ct);
    }

    /// <summary>
    /// One task's pass through <see cref="FailOverdueTasksAsync"/>'s three gates. Returns true only
    /// when the task was actually failed.
    /// </summary>
    private async Task<bool> TryFailOverdueAsync(AgentTask task, TimeSpan paused, CancellationToken ct)
    {
        // Typed decisions are saved in another scope. A long-lived sweep context must
        // observe acknowledgement/rearm before using its outstanding-hold shortcut.
        var batchRevision = task.ConcurrencyToken;
        if (task.CeilingHoldEpisodeId is not null)
            await _store.ReloadAsync(task, ct);
        if (task.Status is not (AgentTaskStatus.Dispatched or AgentTaskStatus.Working)
            || task.AgentSessionId is null || task.DispatchedAt is null)
            return false;
        var sessionId = task.AgentSessionId!.Value;

        // A Reply while an earlier task was being swept can close another pause.
        var revision = task.ConcurrencyToken;
        if (revision != batchRevision)
            paused = await TaskDeadlinePolicy.PauseAsync(_store.Deadlines, task, UtcNow(), ct);

        // First pass on the stored rows alone. TaskDeadlinePolicy returns null in one
        // comparison for anything not yet near a limit, so the ordinary tick costs nothing.
        var suspected = await TaskDeadlinePolicy.EvaluateAsync(_store.Deadlines, task, UtcNow(), _settings, ct, paused: paused);
        if (suspected is not { Breached: true })
            return false;

        // An outstanding decision does not need another full pull every five seconds.
        // Separate phase facts still bring a genuinely overdue phase through the usual gates.
        if (CeilingHoldFacts.Active(task) && suspected.Kind == TaskDeadlinePolicy.DeadlineKind.Ceiling && suspected.Boot is null)
            return false;

        // Gate 1 — CARD-0072 owns this session.
        if (await _store.HasUnresolvedApiErrorRecoveryAsync(sessionId, ct))
        {
            _logger.LogDebug(
                "Task {ShortId} is past its deadline but session {SessionId} has an unresolved "
                + "API-error recovery — leaving it to the retry ladder",
                DelegationReportFormatter.Short(task.Id), sessionId);
            return false;
        }

        // Gate 1b — CARD-0547 D-3. Settlement may still owe a gated commit its record. DB-only and
        // before the transcript pull, so a held task costs no runner round-trip per tick.
        var pending = await CommitRecoveryObligations.LoadUnresolvedAsync(_store.Tasks.CommitRecovery, task.Id, ct);
        if (CommitRecoveryObligations.ShouldHold(pending, CommitRecoveryHold, UtcNow()))
        {
            _logger.LogDebug(
                "Task {ShortId} is past its deadline but holds an unresolved commit-recovery obligation "
                + "{Event} (started {At}); leaving it to settlement",
                DelegationReportFormatter.Short(task.Id), pending[0].EventId, pending[0].StartedAt);
            return false;
        }

        // CARD-1151 D-1: an unresolved boot episode is detection only. It returns here, before the
        // pull, unless a new stage is due; A-7 keeps a recorded episode off the runner.
        BootStallOwnership? bootOwnership = null;
        if (suspected.Boot is { } suspectedBoot)
        {
            bootOwnership = await BootStallReadOwnershipAsync(task, sessionId, ct);
            if (!await BootStallNeedsPullAsync(task, sessionId, suspectedBoot, bootOwnership, ct))
                return false;
        }

        // Gate 2 — pull the runner's own view, then re-read the clocks against it.
        var evaluatedAttempt = task.Attempt;
        var evaluatedDispatch = task.DispatchedAt;
        // Boot facts already carry the accepted generation; their writer rechecks it under
        // its ownership fence. Keep the separate pre-pull observation for non-boot paths.
        var evaluatedGeneration = suspected.Boot?.SessionStartedAt;
        if (suspected.Boot is null)
            evaluatedGeneration = await _store.ReadSessionStartedAtAsync(sessionId, ct);
        var confirmedPull = CatchUpOverride is not null;
        if (CatchUpOverride is { } observe)
            await observe(sessionId, ct);
        else if (evaluatedGeneration is { } accepted && accepted != default && _runtime is not null)
            confirmedPull = await _runtime.CatchUpForCeilingAsync(sessionId, accepted, ct,
                allowHistoryWithoutReadiness: suspected.Kind != TaskDeadlinePolicy.DeadlineKind.Ceiling
                    && _kindIntegrations.For(task.AgentKind).OmitsReaderProgress);
        var wait = _providerWait is null ? null : await _providerWait.ReadAsync(task.Id, true, ct);
        await _store.ReloadAsync(task, ct);
        // A live answer can close a new pause without changing the attempt or session.
        if (task.ConcurrencyToken != revision || task.AgentSessionId != sessionId
            || task.Attempt != evaluatedAttempt || task.DispatchedAt != evaluatedDispatch
            || task.Status is not (AgentTaskStatus.Dispatched or AgentTaskStatus.Working)) return false;
        var verdict = await TaskDeadlinePolicy.EvaluateAsync(_store.Deadlines, task, UtcNow(), _settings, ct, wait, paused);
        if (verdict is not { Breached: true })
        {
            _logger.LogInformation(
                "Task {ShortId} was past its deadline on the stored transcript and is not on the "
                + "runner's — the pull is what saved it; leaving it alone",
                DelegationReportFormatter.Short(task.Id));
            return false;
        }

        // Still unresolved after the pull: record the due stage, never fail. A model row the pull
        // landed makes the verdict NotBoot and the ordinary non-destructive policy below applies.
        if (verdict.Boot is { } boot)
        {
            bootOwnership ??= await BootStallReadOwnershipAsync(task, sessionId, ct);
            await BootStallDetectAsync(task, sessionId, boot, bootOwnership, ct);
            return false;
        }

        // Unreachable: BootModelWait arms only with boot facts. Kept fail-closed so a future
        // edit to the policy cannot turn a boot clock into a failure.
        if (verdict.Kind == TaskDeadlinePolicy.DeadlineKind.BootModelWait)
            return false;

        // A stored breach is only a reason to look. Even a previously confirmed observation
        // cannot establish that the runner has no newer work on this pass.
        if (!confirmedPull)
        {
            if (verdict.Kind != TaskDeadlinePolicy.DeadlineKind.Ceiling)
                await WarnOnceAsync(task, $"Deadline held for attempt {evaluatedAttempt} on session {sessionId:D}. "
                    + "The runner transcript could not be confirmed. The next sweep will try again.", ct);
            return false;
        }

        if (verdict.Kind == TaskDeadlinePolicy.DeadlineKind.Ceiling)
        {
            // A phase pull can move the task back under its phase limit. Leave any
            // newly exposed ceiling to its own stricter observation on the next sweep.
            if (suspected.Kind != TaskDeadlinePolicy.DeadlineKind.Ceiling && CatchUpOverride is null) return false;
            var session = await _store.FindSessionUntrackedSingleAsync(sessionId, ct);
            if (session is null || evaluatedGeneration is not { } generation || generation == default
                || session.StartedAt != generation || session.Status != SessionStatus.Running
                || _runtime?.RemoteInventoryPending(session.RunnerId) == true
                || !await ObserveCeilingSessionAsync(session, ct))
                return false;
            if (verdict.Working)
            {
                await TryHoldCeilingAsync(task, generation, paused, ct);
                return false;
            }
        }

        // Gate 3 — CARD-0085, and ONLY for the population CARD-0085 was written for: a session that
        // ingested nothing. Same predicate as the dead-session reconciler. A session with rows is
        // judged by its rows (the report path settles it; this sweep fails it, non-destructively) —
        // CARD-0551 case (b): ten of eleven recoveries traced to this gate had a bound transcript.
        // Skipped when the task holds a commit-recovery obligation (CARD-0547).
        var hasTranscript = await _store.SessionHasTranscriptAsync(sessionId, ct);
        if (hasTranscript)
        {
            var ingested = await _store.CountSessionTranscriptsAsync(sessionId, ct);
            _logger.LogInformation(
                "Task {ShortId} is past its deadline with {Count} ingested row(s); bind-refusal recovery not attempted",
                DelegationReportFormatter.Short(task.Id), ingested);
        }

        var bindRefusal = BindRefusalResult.None;
        if (!hasTranscript && pending.Count == 0)
            bindRefusal = await TryRecoverBindRefusalAsync(task, sessionId, ct);
        if (bindRefusal.Outcome == BindRefusalOutcome.Recovered)
            return false;

        // Recovery can prove a result in a retained file, but absent activity cannot prove idle.
        if (verdict.Kind == TaskDeadlinePolicy.DeadlineKind.Ceiling && !hasTranscript) return false;

        // The delegate's failure notice adds its own metadata and instructions. Lead with
        // recovery and keep the reason short, retaining the exact Overdue summary.
        var reason = wait is { IsWait: true }
            ? $"Keep the worktree and pending queue. Inspect session {sessionId} and its seat before recovery. "
                + "Task Failed. The deadline did not stop the session or free its seat. "
                + $"Idle remote seat release keeps the checkout. Refine is refused. {verdict.Summary}"
            : $"Inspect session {sessionId} and any kept checkout before retrying. "
                + "The task is Failed, not escalated and not retried. The session was NOT killed. "
                + $"After two proven idle minutes, the pool may release a remote worker and keep its checkout. {verdict.Summary}";
        if (_providerWait is not null && task.AgentKind == AgentKind.ClaudeCode && wait is null)
            reason += " Current provider dialog observation unavailable; the ordinary deadline still applies.";
        if (bindRefusal.Outcome == BindRefusalOutcome.UnreportedActivity)
        {
            reason = reason.TrimEnd()
                + $" transcript file {bindRefusal.UnreportedJsonlPath} carries the brief and no report";
        }

        return await FailAndNotifyAsync(task, reason, "overdue-task deadline", ct, orphaned: pending);
    }

    /// <summary>
    /// CARD-0153 test seam. Production is null and uses <see cref="CatchUpTranscriptAsync"/>'s
    /// runtime pull. Tests set this to land (or withhold) transcript rows at the moment the stall
    /// sweep is about to raise, without constructing a live runner.
    /// </summary>
    internal Func<Guid, CancellationToken, Task>? CatchUpOverride { get; set; }

    /// <summary>
    /// CARD-1072 test seam. Production leaves it null and probes through
    /// <see cref="AgentFilesService"/>. A sweep test counts calls without starting git.
    /// </summary>
    internal IWorkspaceProgressProbe? WorkspaceProbeOverride { get; set; }

    /// <summary>
    /// CARD-0727 test seam. Runs after this tick's Queued snapshot is loaded and before any row
    /// is claimed. Production leaves it null.
    /// </summary>
    internal Func<object, CancellationToken, Task>? AfterQueuedSnapshotAsync { get; set; }

    /// <summary>The reply singleton this dispatcher settles through. Tests share it with the watchdog.</summary>
    internal AgentTaskReplyService? Replies => _replies;

    /// <summary>
    /// Test hook: after a started task is chosen for arm 2, before the settle lock is taken
    /// (CARD-0714). Null in production.
    /// </summary>
    internal Func<Guid, CancellationToken, Task>? DelayBeforeArm2RecheckAsync { get; set; }

    /// <summary>
    /// Test hook: after a fresh uncorrelated verdict, still inside the settle lock, before the
    /// arm-2 conditional update (CARD-0714). Null in production.
    /// </summary>
    internal Func<Guid, CancellationToken, Task>? DelayBeforeArm2ConditionalWriteAsync { get; set; }

    /// <summary>
    /// Test hook: after the never-started evidence reads, before the non-arm-2 write captures
    /// status, token, session, and attempt (CARD-2145). The argument is the task id. Null in
    /// production. The hook must not reload the sweep's tracked task.
    /// </summary>
    internal Func<Guid, CancellationToken, Task>? DelayBeforeNeverStartedConditionalWriteAsync { get; set; }

    /// <summary>
    /// CARD-1150 test seam. Runs after a never-started failure commits and before cleanup
    /// re-reads the task. Production leaves it null.
    /// </summary>
    internal Func<AgentTask, Guid, CancellationToken, Task>? BeforeNeverStartedCleanupAsync { get; set; }

    private readonly record struct Arm2Attempt(
        Guid TaskId,
        Guid? SessionId,
        Guid Token,
        DateTime? DispatchedAt,
        long? RepliedAtSequence);

    /// <summary>
    /// CARD-0153 test seam. Production is null. Tests set this so the ninth clock throws and
    /// <see cref="TickResult.SweepFailures"/> can be shown to count it without taking the other
    /// eight down.
    /// </summary>
    internal Exception? ProgressStallSweepFault { get; set; }

    /// <summary>
    /// Pull the runner's own transcript view and persist it, so the next read is judging current
    /// evidence (CARD-0055). Never throws and never touches the message queue —
    /// <see cref="AgentSessionRuntime.CatchUpTranscriptAsync"/> is the fetch-and-persist half of the
    /// sync precisely because the full one re-enters the per-session queue lock. A dispatcher built
    /// without the runtime skips the pull and falls back to whatever streamed, which is what every
    /// harness predating this did.
    /// </summary>
    private async Task CatchUpTranscriptAsync(Guid sessionId, CancellationToken ct)
    {
        if (CatchUpOverride is { } hook)
        {
            await hook(sessionId, ct);
            return;
        }

        if (_runtime is null)
            return;

        try
        {
            await _runtime.CatchUpTranscriptAsync(sessionId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The runtime already swallows an unreachable runner; this covers everything else it
            // does on the way (persisting the snapshot). A pull that fails leaves the caller judging
            // the streamed rows, which is exactly what it did before this call existed — it must
            // never be the reason a watchdog stops running.
            _logger.LogDebug(ex, "Transcript catch-up failed for session {SessionId}", sessionId);
        }
    }

    /// <summary>
    /// The ninth clock (CARD-0153): a working task whose rows keep landing and none of them is
    /// new. Detection only — records a <see cref="AgentIncidentKind.TaskProgressStalled"/> incident
    /// (Warning, then Error at 90 minutes, Critical only when channel-bound) and never fails,
    /// kills, escalates, or retypes. Deduped per stall episode against the newest incident of this
    /// kind on the same session, so a restart cannot re-raise every open stall.
    ///
    /// <para><b>Pull before you raise</b> (CARD-0055): only for a task that already has a stall
    /// verdict on the stored rows, so the round trip is bounded by tasks about to be reported
    /// rather than paid on every tick. A pull that yields novel rows withholds the incident.</para>
    /// </summary>
    internal async Task<int> DetectStalledProgressAsync(CancellationToken ct)
    {
        if (ProgressStallSweepFault is { } fault)
            throw fault;

        var stall = _settings.StallDetection;
        if (!stall.Enabled || stall.StallMinutes <= 0)
            return 0;

        var open = await _store.ListOpenClockTasksAsync(ct);
        if (open.Count == 0)
            return 0;

        var raised = 0;
        // One probe per normalised directory for this tick. A later tick probes again:
        // the arm exists to notice a new file, so it is not cached across ticks.
        // The cached arm has no SharedCheckout flag; each task applies its own (CARD-1118).
        // Post-catch-up reuses that arm. A file written in the sub-second gap before the
        // verdict is seen on the next tick; that window is accepted.
        var probedDirectories = new Dictionary<string, WorkspaceProgressArm?>(ProbeDirectoryComparer);
        foreach (var task in open)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await TryRaiseProgressStallAsync(task, probedDirectories, ct))
                    raised++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogError(
                    ex, "Progress-stall evaluation of task {ShortId} failed; the sweep continues "
                    + "with the remaining task(s)",
                    DelegationReportFormatter.Short(task.Id));
            }
        }

        return raised;
    }

    private async Task<bool> TryRaiseProgressStallAsync(
        AgentTask task,
        Dictionary<string, WorkspaceProgressArm?> probedDirectories,
        CancellationToken ct)
    {
        var workspace = await ProbeStalledProgressWorkspaceAsync(task, probedDirectories, ct);
        var suspected = await TaskProgressPolicy.EvaluateAsync(
            _store.Progress, task, UtcNow(), _settings, ct, workspace.Arm, workspace.KnownWorking);
        if (suspected is null)
            return false;

        var sessionId = task.AgentSessionId!.Value;
        await CatchUpTranscriptAsync(sessionId, ct);
        workspace = await ProbeStalledProgressWorkspaceAsync(task, probedDirectories, ct);
        var verdict = await TaskProgressPolicy.EvaluateAsync(
            _store.Progress, task, UtcNow(), _settings, ct, workspace.Arm, workspace.KnownWorking);
        if (verdict is null)
        {
            _logger.LogInformation(
                "Task {ShortId} stall withheld: novel rows on pull",
                DelegationReportFormatter.Short(task.Id));
            return false;
        }

        var latest = await _store.FindLatestProgressStallAsync(sessionId, ct);

        var severity = StallSeverity(
            verdict, await IsChannelBoundAsync(sessionId, ct), alreadyRaised: latest is not null);

        if (latest is not null && latest.CreatedAt >= verdict.LastProgressAt)
        {
            if (latest.Severity >= severity)
                return false;
        }

        if (task.AgentId is not Guid agentId)
            return false;

        // AgentTasks.AgentId has no foreign key, so a Working task can outlive its Agent row. Name
        // the agent only while its row exists (the dedupe above is keyed by session), and never
        // leave a failed insert tracked: the next SaveChanges on this context (the rest of this
        // sweep, or the same tick's dispatch when the sweep shares the context) would resend it
        // and fail with it (rc b8cbfb24 group 86).
        var incident = new AgentIncident
        {
            Id = Guid.NewGuid(),
            AgentId = await _store.AgentExistsUntrackedAsync(agentId, ct) ? agentId : null,
            SessionId = sessionId,
            Kind = AgentIncidentKind.TaskProgressStalled,
            Severity = severity,
            Message = (_providerWait is null ? null : await _providerWait.CachedAsync(task.Id, ct)) is { IsWait: true } wait
                ? wait.Diagnosis + " " + verdict.Summary : verdict.Summary,
            FailureReason = verdict.FailureReason,
            CreatedAt = UtcNow(),
        };
        _store.Tasks.AddIncident(incident);
        try
        {
            await _store.SaveAsync(ct);
        }
        catch
        {
            _store.Detach(incident);
            throw;
        }
        _logger.LogWarning(
            "Task {ShortId} progress stalled ({Severity}): {Summary}",
            DelegationReportFormatter.Short(task.Id), severity, verdict.Summary);
        return true;
    }

    private AlertSeverity StallSeverity(
        TaskProgressPolicy.Verdict verdict, bool channelBound, bool alreadyRaised)
    {
        var errorAfter = _settings.StallDetection.EscalateToErrorAfterMinutes;
        var atError = alreadyRaised
            && errorAfter > 0
            && verdict.StalledFor >= TimeSpan.FromMinutes(errorAfter);
        if (!atError)
            return AlertSeverity.Warning;
        return channelBound ? AlertSeverity.Critical : AlertSeverity.Error;
    }

    private IWorkspaceProgressProbe? ProgressProbe => WorkspaceProbeOverride ?? _files;

    private static readonly StringComparer ProbeDirectoryComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Directory facts from one probe, plus whether this evaluation already read working state.</summary>
    private readonly record struct StallWorkspaceRead(WorkspaceProgressArm? Arm, bool? KnownWorking);

    /// <summary>
    /// CARD-1072. The progress-stall arm can only withhold a stall, so it runs after
    /// <see cref="StallDetectionSettings.StallMinutes"/> and only for a mid-turn session.
    /// A runner-bound row stores the desktop main checkout in <see cref="AgentTask.WorkingDirectory"/>
    /// and has no local tree to read. One completed probe is reused per desktop launch directory
    /// during this tick, including the post-catch-up re-evaluation. CARD-1151 removed
    /// the boot-stall guard, its only other caller. CARD-1118 keeps <see cref="WorkspaceProgressArm.SharedCheckout"/>
    /// off the cache and treats a stale <c>local</c>/<c>desktop</c> <see cref="AgentTask.RunnerId"/> as the desktop.
    /// </summary>
    private async Task<StallWorkspaceRead> ProbeStalledProgressWorkspaceAsync(
        AgentTask task,
        Dictionary<string, WorkspaceProgressArm?> probedDirectories,
        CancellationToken ct)
    {
        var probe = ProgressProbe;
        if (probe is null || task.DispatchedAt is not DateTime dispatched)
            return new StallWorkspaceRead(null, null);
        if (UtcNow() - dispatched < TimeSpan.FromMinutes(_settings.StallDetection.StallMinutes))
            return new StallWorkspaceRead(null, null);
        // Remote work is on the runner mirror. Probing the desktop checkout reads the wrong tree.
        if (!RunnerRequestIntent.IsDesktopBinding(task.RunnerId))
            return new StallWorkspaceRead(null, null);
        if (task.AgentSessionId is not Guid sessionId)
            return new StallWorkspaceRead(null, null);
        if (!await _store.IsWorkingAsync(sessionId, ct))
            return new StallWorkspaceRead(null, false);

        var shared = task.Workspace == WorkspaceMode.Shared;
        var directory = WorkspacePath.DesktopLaunchDirectory(task);
        var key = NormaliseProbeDirectory(directory);
        if (key is not null && probedDirectories.TryGetValue(key, out var cached))
            return new StallWorkspaceRead(ApplySharedCheckout(cached, shared), true);

        var arm = await probe.ProbeProgressAsync(directory, dispatched, shared, ct);
        // Only a completed probe is stored. An earlier task that never probed must not
        // hide a later task on the same directory. The stored arm has no checkout flag.
        var stored = arm with { SharedCheckout = false };
        if (key is not null)
            probedDirectories[key] = stored;
        return new StallWorkspaceRead(ApplySharedCheckout(stored, shared), true);
    }

    private static WorkspaceProgressArm? ApplySharedCheckout(WorkspaceProgressArm? arm, bool sharedCheckout) =>
        arm is null ? null : arm with { SharedCheckout = sharedCheckout };

    private static string? NormaliseProbeDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return null;
        try
        {
            // Lexical key (CARD-1118): resolve a native path, then use the shared path spelling.
            // GetFullPath collapses ".." and does not resolve symlinks. AgentService
            // stores the trimmed working directory; the request check rejects a blank
            // one. Pinned dispatch copies that stored string onto the task, so the
            // path may contain ".." or a symlink. Two symlink spellings of one
            // directory can stay two keys, and each miss probes its own path.
            // Collapsed spellings share the first arm for this tick. The probe opens
            // the stored path, so ".." through a symlink can reuse another directory's arm.
            return WorkingDirectoryIdentity.CasePreservingKey(Path.GetFullPath(directory));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// Same shape as <c>ApiErrorRecoveryService.IsChannelBoundAsync</c>: the agent whose
    /// persistent session is this one, bound to a chat channel. A wedged ordinary delegate is a
    /// task, not an outage; a wedged channel-bound agent is a human waiting on a dead line.
    /// </summary>
    private async Task<bool> IsChannelBoundAsync(Guid sessionId, CancellationToken ct)
    {
        var sessionIdText = sessionId.ToString("D");
        var agentId = await _store.FindAgentIdByPersistentSessionAsync(sessionIdText, ct);
        if (agentId is not Guid id)
            return false;
        return await _store.ChatChannelHasAgentAsync(id, ct);
    }

    /// <summary>
    /// The NON-DESTRUCTIVE failure tail: write Failed, retire an ephemeral delegate, tell the
    /// caller, publish the change. Shared by the two sweeps that fail a task without killing its
    /// session — everything destructive stays in <see cref="FailNeverStartedAsync"/>, which is the
    /// only one holding evidence that the session never did anything (CARD-0021, CARD-0056).
    ///
    /// <para>The completion note is best-effort by design: the caller must HEAR about the death
    /// rather than discover it, but a parent session that cannot take a message is not a reason to
    /// leave the task open.</para>
    /// </summary>
    /// <summary>
    /// CARD-0324 S3: registry-path Grok with an Absent/Empty store fails before spawn.
    /// Returns true when the task was failed (caller must not enqueue).
    /// </summary>
    private async Task<bool> TryFailGrokCredentialProbeAsync(
        AgentTask claimed, DelegateProgram program, Func<CancellationToken, Task> commitBeforeNotify,
        CancellationToken ct)
    {
        var env = MergeRegistryGrokProbeEnv(claimed, program);
        var grokHome = GrokCredentialStore.ResolveGrokHome(env);
        var finding = GrokCredentialStore.Inspect(grokHome, env);
        if (!GrokCredentialStore.IsLaunchBlocking(finding))
            return false;

        var reason = GrokSignInPromptDetector.BlockReason(grokHome);
        try
        {
            AgentSupervisorService? supervisor = null;
            if (_scopeFactory is not null)
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                supervisor = scope.ServiceProvider.GetService<AgentSupervisorService>();
                if (supervisor is not null)
                {
                    var store = scope.ServiceProvider.GetRequiredService<IAgentTaskDispatcherStore>();
                    await GrokSignInIncident.RecordAsync(
                        store.Sessions.ProviderSignInIncidents, supervisor, claimed.AgentId, sessionId: null, grokHome, reason, ct);
                    await store.SaveAsync(ct);
                }
            }

            if (supervisor is null)
                await GrokSignInIncident.RecordAsync(
                    _store.Sessions.ProviderSignInIncidents, supervisor: null, claimed.AgentId, sessionId: null, grokHome, reason, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Could not record provider-sign-in incident for task {ShortId}",
                DelegationReportFormatter.Short(claimed.Id));
        }

        await FailAndNotifyAsync(
            claimed, reason, "grok-credential-probe", ct, AgentTaskFailureCode.AuthenticationRequired,
            commitBeforeNotify: commitBeforeNotify);
        return true;
    }

    /// <summary>
    /// A silent <c>GetProviderAuthAsync</c> used to sit inside the claim's <c>FOR UPDATE</c>
    /// (review 0b52f4cd). The RPC runs before that transaction, and this budget bounds the tick
    /// when the runner never answers. Timeout and transport failure match the old catch: the task
    /// is not failed.
    /// </summary>
    private static readonly TimeSpan RunnerCredentialProbeBudget = TimeSpan.FromSeconds(5);

    private async Task<Antiphon.SessionRunner.Contracts.RunnerProviderAuthDto?> ReadGrokProviderAuthBeforeClaimAsync(
        AgentTask task, CancellationToken ct)
    {
        if (_runners is null
            || !_agentRegistry.Settings.GrokCredentialProbeEnabled
            || string.IsNullOrWhiteSpace(task.RunnerId)
            || task.AgentKind != AgentKind.Grok)
            return null;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(RunnerCredentialProbeBudget);
        try
        {
            return await _runners.Resolve(task.RunnerId).GetProviderAuthAsync("grok", budget.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Grok credential probe timed out for runner {RunnerId}; the claim was not opened",
                task.RunnerId);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Grok credential probe unavailable for runner {RunnerId}", task.RunnerId);
            return null;
        }
    }

    private async Task<bool> TryFailRunnerGrokCredentialProbeAsync(
        AgentTask claimed,
        Antiphon.SessionRunner.Contracts.RunnerProviderAuthDto? answer,
        Func<CancellationToken, Task> commitBeforeNotify,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(claimed.RunnerId) || answer?.LoggedIn != false)
            return false;

        var home = _phoneHome?.ChildGrokHomeFor(claimed.RunnerId) ?? "/state/grok";
        var reason = $"provider_sign_in_required: Grok is not signed in on runner '{claimed.RunnerId}' "
            + $"(GROK_HOME={home}). On {claimed.RunnerId} run "
            + "`docker exec -it -u 1654:1654 -e HOME=/home/app "
            + $"-e GROK_HOME={home} antiphon-runner-session-runner-1 grok login`, then re-dispatch.";
        var episodeKey = $"grok-home:{claimed.RunnerId}:{home}";
        try
        {
            AgentSupervisorService? supervisor = null;
            if (_scopeFactory is not null)
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                supervisor = scope.ServiceProvider.GetService<AgentSupervisorService>();
                if (supervisor is not null)
                {
                    var store = scope.ServiceProvider.GetRequiredService<IAgentTaskDispatcherStore>();
                    if (!await store.HasProviderSignInIncidentAsync(episodeKey, ct))
                    {
                        await ProviderSignInIncident.RecordAsync(store.Sessions.ProviderSignInIncidents, supervisor,
                            claimed.AgentId, sessionId: null, episodeKey, reason, ct);
                        await store.SaveAsync(ct);
                    }
                }
            }

            if (supervisor is null && !await _store.HasProviderSignInIncidentAsync(episodeKey, ct))
                await ProviderSignInIncident.RecordAsync(_store.Sessions.ProviderSignInIncidents, null, claimed.AgentId,
                    sessionId: null, episodeKey, reason, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not record Grok provider-sign-in incident for task {ShortId}",
                DelegationReportFormatter.Short(claimed.Id));
        }

        await FailAndNotifyAsync(claimed, reason, "grok-credential-probe", ct,
            AgentTaskFailureCode.AuthenticationRequired, commitBeforeNotify: commitBeforeNotify);
        return true;
    }

    private async Task<Antiphon.SessionRunner.Contracts.RunnerProviderAuthDto?> ReadClaudeProviderAuthBeforeClaimAsync(
        AgentTask task, CancellationToken ct)
    {
        if (_runners is null || _phoneHome?.ClaudeAuthProbeEnabledFor(task.RunnerId) != true
            || task.RunnerId is null || task.AgentKind != AgentKind.ClaudeCode)
            return null;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(RunnerCredentialProbeBudget);
        try
        {
            return await _runners.Resolve(task.RunnerId).GetProviderAuthAsync("claude", budget.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Claude credential probe timed out for runner {RunnerId}; the claim was not opened",
                task.RunnerId);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Claude credential probe unavailable for runner {RunnerId}", task.RunnerId);
            return null;
        }
    }

    private async Task<bool> TryFailClaudeCredentialProbeAsync(
        AgentTask claimed,
        Antiphon.SessionRunner.Contracts.RunnerProviderAuthDto? answer,
        Func<CancellationToken, Task> commitBeforeNotify,
        CancellationToken ct)
    {
        if (_phoneHome is null || claimed.RunnerId is null || answer?.LoggedIn != false)
            return false;

        // CARD-0628 D-1 (operator decision): the `claude setup-token` OAuth token in the runner
        // container's CLAUDE_CODE_OAUTH_TOKEN is primary; an interactive login on the store is the
        // fallback; an Anthropic API key is never offered.
        var reason = $"Claude Code is not signed in on runner '{claimed.RunnerId}' "
            + $"(CLAUDE_CONFIG_DIR={_phoneHome.ChildClaudeHomeFor(claimed.RunnerId)}). Provide CLAUDE_CODE_OAUTH_TOKEN "
            + "(from `claude setup-token`) to the runner container through the deploy environment and redeploy it; "
            + $"or, as the fallback, on {claimed.RunnerId} run "
            + "`docker exec -it -u 1654:1654 -e HOME=/home/app "
            + $"-e CLAUDE_CONFIG_DIR={_phoneHome.ChildClaudeHomeFor(claimed.RunnerId)} "
            + "antiphon-runner-session-runner-1 claude auth login`. ANTHROPIC_API_KEY is never used. Then re-dispatch.";
        var episodeKey = $"claude-home:{claimed.RunnerId}:{_phoneHome.ChildClaudeHomeFor(claimed.RunnerId)}";
        try
        {
            AgentSupervisorService? supervisor = null;
            if (_scopeFactory is not null)
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                supervisor = scope.ServiceProvider.GetService<AgentSupervisorService>();
                if (supervisor is not null)
                {
                    var store = scope.ServiceProvider.GetRequiredService<IAgentTaskDispatcherStore>();
                    if (!await store.HasProviderSignInIncidentAsync(episodeKey, ct))
                    {
                        await ProviderSignInIncident.RecordAsync(store.Sessions.ProviderSignInIncidents, supervisor,
                            claimed.AgentId, sessionId: null, episodeKey, reason, ct);
                        await store.SaveAsync(ct);
                    }
                }
            }
            if (supervisor is null && !await _store.HasProviderSignInIncidentAsync(episodeKey, ct))
                await ProviderSignInIncident.RecordAsync(_store.Sessions.ProviderSignInIncidents, null, claimed.AgentId,
                    sessionId: null, episodeKey, reason, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not record Claude provider-sign-in incident for task {ShortId}",
                DelegationReportFormatter.Short(claimed.Id));
        }

        await FailAndNotifyAsync(claimed, reason, "claude-credential-probe", ct,
            AgentTaskFailureCode.AuthenticationRequired, commitBeforeNotify: commitBeforeNotify);
        return true;
    }

    private Dictionary<string, string> MergeRegistryGrokProbeEnv(AgentTask claimed, DelegateProgram program)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (_agentRegistry.Settings.Definitions.TryGetValue(program.DefinitionName, out var def))
        {
            foreach (var (key, value) in def.Env)
                env[key] = value;
        }

        foreach (var (key, value) in AgentLaunchEnv.Parse(claimed.InheritedLaunchEnvJson))
            env[key] = value;
        foreach (var (key, value) in AgentLaunchEnv.Parse(claimed.LaunchEnvOverrideJson))
            env[key] = value;
        return env;
    }

    /// <summary>
    /// CARD-0382: a rules-argv refusal after the claim transaction. The session row already
    /// exists in Starting; terminalize it with the rules code and SystemRequest, then fail the
    /// task without the "before a session existed" prefix. No brief is queued (composition
    /// threw before EnqueueAsync).
    /// </summary>
    private async Task StageGrokRulesSessionFailureAsync(
        AgentTask claimed, ConflictException ex, CancellationToken ct)
    {
        _logger.LogWarning(ex, "Grok rules argv refused for task {ShortId}",
            DelegationReportFormatter.Short(claimed.Id));

        if (claimed.AgentSessionId is Guid sessionId)
        {
            var session = await _store.FindTrackedSessionAsync(sessionId, ct);
            if (session is not null && session.Status != SessionStatus.Failed)
            {
                session.Status = SessionStatus.Failed;
                session.FailureReason = ex.Message;
                session.EndedAt = UtcNow();
                session.LastSeenAt = session.EndedAt.Value;
                SessionTermination.Record(session, SessionTerminationSource.SystemRequest);
            }
        }

    }

    private async Task<bool> FailAndNotifyAsync(
        AgentTask task, string reason, string sweep, CancellationToken ct,
        AgentTaskFailureCode? failureCode = null,
        IReadOnlyList<CommitRecoveryObligations.Pending>? orphaned = null,
        Func<CancellationToken, Task>? commitBeforeNotify = null)
    {
        // CARD-0547 D-3: an unresolved commit-recovery obligation is closed by name in the same
        // transaction as the failure, and the reason, the parent's note and its git= bit carry it.
        // CARD-1186: the recovered note uses the same order and the same warning/git text.
        string? git = null;
        string? warning = null;
        IReadOnlyList<CommitRecoveryObligations.Pending>? ordered = null;
        if (orphaned is { Count: > 0 })
        {
            ordered = CommitRecoveryObligations.InGuidanceOrder(orphaned);
            var ids = string.Join(", ", ordered.Select(p => $"{p.EventId:D} (settlement {p.Settlement})"));
            reason = $"{reason} The task held unresolved commit-recovery obligation(s) {ids}; "
                + "they were abandoned and any gated commit is local and unpushed.";
            var guidance = CommitRecoveryObligations.FormatAbandonedGuidance(task.Id, ordered);
            git = guidance.Git;
            warning = guidance.Warning;
        }
        // A preflight claim already holds the task lock. Sweeps have only a snapshot.
        await using var edit = _store.InTransaction ? null : await _store.BeginAsync(ct);
        if (edit is not null && !await _store.Replies.TryLockSettlementAsync(task, ct))
        {
            await _store.ReloadAsync(task, ct);
            return false;
        }
        if (ordered is { Count: > 0 })
        {
            // Tracked before FailAsync so its SaveChangesAsync commits them with the Failed status.
            var abandonedAt = UtcNow();
            foreach (var p in ordered)
                _store.Tasks.AddTaskEvent(CommitRecoveryObligations.Abandon(p, sweep, reason, abandonedAt));
        }
        var notification = await FailAsync(task, reason, ct, failureCode, warning: warning, git: git);
        if (edit is not null)
        {
            await edit.CommitAsync(ct);
            await ReleaseFailedTaskAsync(task);
        }
        // CARD-2448 D-6: a dead Merge helper writes the same owner land warning the reply and cancel paths
        // write; the request stays NeedsResolution. FailAsync has already saved Failed, so this lands in the
        // save below, not atomically with it, and a later sweep does not fail the helper again.
        await MergeHelperOutcome.RecordUnresolvedAsync(_store.Tasks.MergeHelper, task, UtcNow(), ct);
        await _tasks.RemoveEphemeralAgentAsync(task, task.AgentId, ct);
        await _store.SaveAsync(ct);
        // A completion note uses a separate DbContext and stamps this task. Commit the
        // pre-flight claim first or its row lock blocks that stamp until command timeout.
        if (commitBeforeNotify is not null)
        {
            await commitBeforeNotify(ct);
            // CARD-0664 D-2: FailAsync skipped its release inside the claim; the Failed status is committed now.
            await ReleaseTaskConsumersAsync(task);
        }

        await NotifyFailedTaskAsync(task, reason, sweep, notification, ct);
        return true;
    }

    private async Task NotifyFailedTaskAsync(
        AgentTask task, string reason, string sweep, AgentTaskLandNotification? notification,
        CancellationToken ct)
    {
        if (notification?.ParentSessionId is Guid parentSession)
        {
            try
            {
                var recipient = await _store.LandNotifications.StandingSuccessorAsync(parentSession, ct) ?? parentSession;
                await _queue.EnqueueAsync(
                    recipient, notification.Body, MessageSendMode.WhenIdle, ct,
                    QueuedMessageOrigin.Delegation, $"task:{task.RootTaskId:N}",
                    task.Id, notification.ContentDigest,
                    TaskCompletionNotification.FailureHeader(notification.Body, reason), sourceLandNotificationId: notification.Id,
                    afterLandQueueInsert: (_, token) =>
                        _store.Queue.ApplyCompletionStampAsync(task.Id, notification.ContentDigest, UtcNow(), token));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(
                    ex, "Could not deliver the {Sweep} failure of task {ShortId} to parent session {SessionId}",
                    sweep, DelegationReportFormatter.Short(task.Id), parentSession);
            }
        }

        await _eventBus.PublishToAllAsync(
            "AgentTaskChanged", new { taskId = task.Id, rootId = task.RootTaskId }, ct);
        _logger.LogWarning(
            "Task {ShortId} failed by the {Sweep}: {Reason}",
            DelegationReportFormatter.Short(task.Id), sweep, reason);
    }

    /// <summary>
    /// The clock behind CARD-0046's grace window. Settlement defers when the turn-ending response
    /// has not written its own text yet; the ordinary resolution is the text's own arrival
    /// re-triggering <see cref="AgentTaskReplyService.OnTurnEndAsync"/>. But a response that never
    /// writes text at all is real — 1 in 180 measured, a lone <c>end_turn</c> thinking record
    /// followed by "API Error: Connection lost mid-response" — and nothing would ever come back for
    /// it, so that task would sit Dispatched until the 10-minute delivery watchdog killed it.
    ///
    /// Deliberately NARROW: it re-invokes settlement only for a session whose LATEST TurnEnd is
    /// still missing its own response's text past the grace. Every other running task is left
    /// untouched rather than being re-settled on a cadence.
    ///
    /// <para>CARD-0288 adds arm 0 ahead of both clocks: a marked <c>[antiphon-report:…]</c> already
    /// in the transcript re-hands on this tick. It does not wait for
    /// <see cref="DelegationSettings.SubagentGraceMinutes"/> or
    /// <see cref="DelegationSettings.FinalMessageGraceSeconds"/>, and it stays armed when those
    /// hatches are zeroed.</para>
    ///
    /// <para>Slice 4 adds the second clock, for the same reason: a turn that launched BACKGROUND
    /// subagents defers until their notifications return, and a subagent can die without ever
    /// notifying. That one is measured from the session's last transcript entry — a notification
    /// arriving resets it — and it is self-limiting, because the settlement it triggers takes the
    /// task out of Dispatched and out of this scan.</para>
    ///
    /// <para>CARD-0248: an UNCHANGED boundary is re-handed at most once per
    /// <see cref="DelegationSettings.ReportSweepRehandSeconds"/> (default 60). The predicates are
    /// monotonic, so without that watermark the sweep re-entered settlement every 5 s and ate the
    /// CARD-0159 nudge. Correctness never depends on the watermark — <c>ClassifyReportAsync</c>'s
    /// gates make re-entry inert — it only bounds the load. A changed boundary always hands off
    /// immediately. Settlement itself now requires a later boundary, a delivered nudge, and (for
    /// text-less turns) the response window; this method just finds candidates.</para>
    /// </summary>
    internal async Task<int> SettleDeferredReportsAsync(CancellationToken ct)
    {
        if (_replies is null)
            return 0;
        // CARD-0288 arm 0 (marked report already in the transcript) is independent of the two
        // grace hatches. Tests zero those knobs to isolate other clocks; a sitting [antiphon-report]
        // must still re-hand on the 5 s tick.
        var finalMessageArmed = _settings.FinalMessageGraceSeconds > 0;
        var subagentsArmed = _settings.SubagentGraceMinutes > 0;

        var cutoff = UtcNow() - TimeSpan.FromSeconds(_settings.FinalMessageGraceSeconds);
        var subagentCutoff = UtcNow() - TimeSpan.FromMinutes(_settings.SubagentGraceMinutes);
        var openTasks = await _store.ListDeferredOpenTasksAsync(ct);
        var sessions = openTasks.Select(t => t.SessionId).Distinct().ToList();
        var tasksBySession = openTasks
            .GroupBy(t => t.SessionId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var swept = 0;
        foreach (var sessionId in sessions)
        {
            ct.ThrowIfCancellationRequested();

            if (!tasksBySession.TryGetValue(sessionId, out var openForSelection))
                continue;

            (long Sequence, string? ApiCallId, DateTime CreatedAt, string? Kind, string? StopReason)? end = null;
            TaskReportSelection? sweepSelection = null;
            Guid? sweepTaskId = null;
            foreach (var open in openForSelection)
            {
                var taskRow = await _store.Tasks.FindTaskUntrackedAsync(open.Id, ct);
                if (taskRow is null)
                    continue;

                TaskReportSelection selection;
                try
                {
                    selection = await TaskReportTurnSelector.SelectAsync(_store.Replies.ReportTurns, sessionId, taskRow, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(
                        ex, "Task {ShortId}: deferred sweep could not attribute a boundary; withholding this pass",
                        DelegationReportFormatter.Short(open.Id));
                    continue;
                }

                if (selection.Kind == TaskReportSelectionKind.PreReply)
                {
                    _logger.LogDebug(
                        "Task {ShortId}: marked report at boundary {Sequence} predates the reply watermark #{Watermark}; not re-handing",
                        DelegationReportFormatter.Short(open.Id), selection.BoundarySequence, taskRow.RepliedAtSequence);
                    continue;
                }

                if (selection.Kind is not (TaskReportSelectionKind.Selected or TaskReportSelectionKind.Uncorrelated)
                    || selection.BoundarySequence is not long boundarySequence)
                    continue;

                var row = await _store.FindBoundaryTranscriptAsync(sessionId, boundarySequence, ct);
                // A cancelled task boundary is idle, never a report. Housekeeping cancels were
                // already skipped by the selector.
                if (row is null || !TranscriptKinds.IsReportBoundary(row.Kind, row.StopReason))
                    continue;

                end = (row.Sequence, row.ApiCallId, row.CreatedAt, row.Kind, row.StopReason);
                sweepSelection = selection;
                sweepTaskId = taskRow.Id;
                _logger.LogDebug(
                    "Task {TaskId} sweep selected boundary {BoundarySequence} owning prompt {PromptSequence} skipped {Skipped}",
                    taskRow.Id,
                    selection.BoundarySequence,
                    selection.EffectiveOwnerSequence,
                    string.Join(",", selection.Skipped.Select(s => s.Sequence.ToString() + ":" + s.Reason)));
                break;
            }

            if (end is null || sweepSelection is null)
                continue;
            var boundary = end.Value;

            var now = UtcNow();
            var rehandSeconds = _settings.ReportSweepRehandSeconds;

            // (0) CARD-0288: a marked closing line is already in the transcript. The live observer
            // missed the settle (server-down catch-up is the usual cause). Re-hand on this tick,
            // not after SubagentGraceMinutes. Identity, not a prose heuristic.
            if (tasksBySession.TryGetValue(sessionId, out var sessionTasks))
            {
                var markedTexts = sweepSelection.Kind == TaskReportSelectionKind.Selected
                    ? await TaskReportTurnSelector.LoadResponseTextsAsync(
                        _store.Replies.ReportTurns, sessionId, sweepSelection, boundary.ApiCallId, ct)
                    : [];
                Guid? markedTaskId = null;
                if (sweepTaskId is Guid selectedId)
                {
                    foreach (var text in markedTexts)
                    {
                        if (!DelegationReportFormatter.TryFindReportToken(selectedId, text, out _))
                            continue;
                        markedTaskId = selectedId;
                        break;
                    }
                }

                if (markedTaskId is Guid tid)
                {
                    var marked = sessionTasks.First(t => t.Id == tid);
                    if (marked.RepliedAtSequence is long replyWatermark && boundary.Sequence <= replyWatermark)
                    {
                        _logger.LogDebug(
                            "Task {ShortId}: marked report at boundary {Sequence} predates the reply watermark #{Watermark}; not re-handing",
                            DelegationReportFormatter.Short(tid), boundary.Sequence, replyWatermark);
                        continue;
                    }

                    if (_sweepMarks is not null
                        && !_sweepMarks.ShouldHandOff(sessionId, boundary.Sequence, lastEntryAt: null, now, rehandSeconds))
                    {
                        continue;
                    }

                    // CARD-0320: the live observer may already be inside OnTurnEndAsync for this
                    // task (status still Dispatched/Working until persist). Re-entering would
                    // double-deliver. Skip if the task left the open states, or a settle is in
                    // flight. Record the watermark BEFORE the await so a 5 s tick during a
                    // slow settle cannot pile another hand-off.
                    var stillOpen = await _store.TaskIsOpenAsync(tid, ct);
                    if (!stillOpen)
                        continue;

                    if (_replies.IsSettleInFlight(sessionId))
                    {
                        _logger.LogWarning(
                            "Task {ShortId}: marked report already in transcript at boundary {Sequence} — "
                            + "settlement already in flight ({Holder}), not re-entering",
                            DelegationReportFormatter.Short(tid), boundary.Sequence,
                            _replies.DescribeSettleHolder(sessionId) ?? "holder just finished");
                        _sweepMarks?.RecordHandOff(sessionId, boundary.Sequence, lastEntryAt: null, now);
                        continue;
                    }

                    _logger.LogWarning(
                        "Task {ShortId}: marked report already in transcript at boundary {Sequence} — "
                        + "re-invoking settlement",
                        DelegationReportFormatter.Short(tid), boundary.Sequence);
                    _sweepMarks?.RecordHandOff(sessionId, boundary.Sequence, lastEntryAt: null, now);
                    await _replies.OnTurnEndAsync(sessionId, ct);
                    swept++;
                    continue;
                }
            }

            // (1) The turn-ending response never wrote its own text. No id to wait on, or still
            // inside the grace, means nothing was deferred. CreatedAt, never the record's
            // Timestamp: that one is backdated up to 30 s (CARD-0046).
            if (finalMessageArmed && boundary.ApiCallId is string apiCallId && boundary.CreatedAt <= cutoff)
            {
                var landed = await _store.HasAssistantTextAsync(sessionId, apiCallId, TranscriptKinds.AssistantText, ct);
                if (!landed)
                {
                    if (_sweepMarks is null
                        || _sweepMarks.ShouldHandOff(sessionId, boundary.Sequence, lastEntryAt: null, now, rehandSeconds))
                    {
                        _logger.LogWarning(
                            "Session {SessionId}: no text from the turn-ending response after {Grace}s — "
                            + "settling on what the turn produced",
                            sessionId, _settings.FinalMessageGraceSeconds);
                        await _replies.OnTurnEndAsync(sessionId, ct);
                        _sweepMarks?.RecordHandOff(sessionId, boundary.Sequence, lastEntryAt: null, now);
                        swept++;
                    }
                    continue;
                }
            }

            // (S1) CARD-0294: nudged, still idle on that same unmarked boundary past the
            // waiting clock. Independent of the two grace hatches (tests zero those knobs).
            // Do not call OnTurnEndAsync — same-boundary would no-op, a later boundary
            // would settle-anyway Succeeded.
            if (_settings.UnmarkedWaitingMinutes > 0
                && tasksBySession.TryGetValue(sessionId, out var waitingTasks))
            {
                var blockedWaiting = false;
                foreach (var candidate in waitingTasks)
                {
                    if (AgentTaskRoles.IsSpecialist(candidate.Role))
                        continue;
                    if (candidate.ReportNudgedAt is not DateTime nudgedAt)
                        continue;
                    if (now - nudgedAt < TimeSpan.FromMinutes(_settings.UnmarkedWaitingMinutes))
                        continue;
                    if (candidate.ReportNudgedSequence is not long nudgedSeq
                        || boundary.Sequence != nudgedSeq)
                        continue;
                    if (await _store.IsWorkingAsync(sessionId, ct))
                        continue;

                    _logger.LogWarning(
                        "Task {ShortId}: unmarked idle past {Minutes}m after the closing-line nudge "
                        + "at boundary {Sequence} — blocking as UnmarkedWaiting",
                        DelegationReportFormatter.Short(candidate.Id),
                        _settings.UnmarkedWaitingMinutes,
                        boundary.Sequence);
                    await _replies.BlockUnmarkedWaitingAsync(sessionId, ct);
                    swept++;
                    blockedWaiting = true;
                    break;
                }
                if (blockedWaiting)
                    continue;
            }

            // (2) Background subagents that never notified. Silence on the WHOLE session is the
            // signal — while they are working there is nothing else to write, and a notification
            // landing resets the clock. Settlement itself decides whether any launch is actually
            // outstanding; this is only the clock, and a no-op in every other case.
            if (!subagentsArmed)
                continue;
            var lastEntryAt = await _store.Tasks.LatestTranscriptAtAsync(sessionId, ct);
            if (lastEntryAt is DateTime quietSince && quietSince <= subagentCutoff)
            {
                if (_sweepMarks is null
                    || _sweepMarks.ShouldHandOff(sessionId, boundary.Sequence, quietSince, now, rehandSeconds))
                {
                    _logger.LogDebug(
                        "Session {SessionId}: silent for {Grace}+ minutes — re-checking settlement for "
                        + "background subagents that never reported",
                        sessionId, _settings.SubagentGraceMinutes);
                    await _replies.OnTurnEndAsync(sessionId, ct);
                    _sweepMarks?.RecordHandOff(sessionId, boundary.Sequence, quietSince, now);
                    swept++;
                }
            }
        }

        _sweepMarks?.Prune(sessions);
        return swept;
    }

    /// <summary>
    /// The check-in sweep (CARD-0047 §1.1, §1.5). Selects tasks whose <see cref="AgentTask.NextCheckAt"/>
    /// has come, advances the schedule, and hands the ids to <see cref="AgentTaskCheckQueue"/>.
    ///
    /// <para><b>It claims and hands off; it never runs a check.</b> <see cref="TickAsync"/> is serial
    /// and runs every 5 s; a check takes seconds and, from slice 4, a model call. Awaiting one here
    /// would stall dispatching for its duration, so the only thing this method does with a due task
    /// is write its next schedule and drop the id on a channel.</para>
    ///
    /// <para><b>Re-arm BEFORE run.</b> The schedule is advanced and COMMITTED before the id is
    /// handed off, so a crash (or a throwing check) costs one skipped check instead of a task that
    /// is due forever and re-claimed on every 5 s tick. The claim itself is one conditional UPDATE
    /// keyed on the values this sweep read, so two ticks — or two server instances — cannot both
    /// claim the same check.</para>
    ///
    /// <para>Checking stops on three conditions, all handled here rather than in the worker: the
    /// task leaving Dispatched/Working (the filter — settlement needs no bookkeeping), the caller's
    /// session being gone or exited (nobody is listening, so the schedule is cleared), and the
    /// check budget being spent (the last check still RUNS, and its note says the budget is spent).</para>
    /// </summary>
    internal async Task<int> RunScheduledChecksAsync(CancellationToken ct)
    {
        if (!_settings.CheckEnabled || _checkQueue is null)
            return 0;

        var now = UtcNow();
        // RECURSION GUARD, the other half of the one in ArmFirstCheck: nothing arms
        // NextCheckAt on an interpretation task, and nothing selects one either. Checks
        // that checked checks would create an interpretation per interpretation.
        var due = await _store.ListDueScheduledChecksAsync(now, ct);

        var claimed = 0;
        foreach (var task in due)
        {
            ct.ThrowIfCancellationRequested();

            if (!await CallerIsListeningAsync(task, ct))
            {
                // Disarm rather than keep gathering facts nobody will read. Not an error: a caller
                // whose session ended has usually just finished with the run.
                if (await ClaimCheckAsync(task, nextCheckAt: null, checkCount: task.CheckCount, ct))
                {
                    _logger.LogInformation(
                        "Checks on task {ShortId} stopped — its caller session {SessionId} is gone",
                        DelegationReportFormatter.Short(task.Id), task.ParentSessionId);
                }
                continue;
            }

            var checkNumber = task.CheckCount + 1;
            var budgetSpent = checkNumber >= Math.Max(1, _settings.CheckMaxCount);
            var nextCheckAt = budgetSpent
                ? (DateTime?)null
                : now + CheckSchedule.NextInterval(_settings, task.ExpectedDurationMinutes, checkNumber);

            if (!await ClaimCheckAsync(task, nextCheckAt, checkNumber, ct))
                continue; // another tick took this one

            _checkQueue.TryEnqueue(task.Id);
            claimed++;
        }

        return claimed;
    }

    /// <summary>
    /// CARD-0231: re-send the pre-dispatch failure note on the check ramp while nothing shows the
    /// caller has heard. Not a check — no probe, no interpreter, no session. Failed +
    /// <c>NextCheckAt</c> is now a legal state; <see cref="RunScheduledChecksAsync"/> must keep
    /// filtering it out.
    /// </summary>
    internal async Task<int> RemindUnacknowledgedFailuresAsync(CancellationToken ct)
    {
        // Delivery obligations are independent of the optional check ramp and remain
        // discoverable after Failed (or a later retry). Only whole UserPrompt proof closes them.
        var recovered = await RecoverDeliveryFailureNotificationsAsync(ct);
        if (!_settings.CheckEnabled)
            return recovered;

        var now = UtcNow();
        var due = await _store.ListDueFailureRemindersAsync(now, ct);
        if (due.Count == 0)
            return recovered;

        var ids = due.Select(t => t.Id).ToList();
        var notes = await _store.ListFailureReminderNotesAsync(ids, ct);
        var notesByTask = notes
            .GroupBy(n => n.SourceTaskId)
            .ToDictionary(
                g => g.Key,
                g => g.Select(n => (n.Status, n.DeliveryAttempts)).ToList());

        var acted = 0;
        foreach (var task in due)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await RemindOneUnacknowledgedFailureAsync(
                    task, notesByTask.GetValueOrDefault(task.Id), now, ct))
                    acted++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogError(
                    ex, "Failure reminder on task {ShortId} failed; the sweep continues",
                    DelegationReportFormatter.Short(task.Id));
            }
        }

        return acted + recovered;
    }

    private async Task<int> RecoverDeliveryFailureNotificationsAsync(CancellationToken ct)
    {
        if (_scopeFactory is null)
            return 0;
        var now = UtcNow();
        var ids = await _store.ListDueDeliveryFailureIdsAsync(now, ct);
        foreach (var id in ids)
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<AgentTaskLandNotificationService>()
                    .ReconcileAsync(id, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Delivery failure notification {NotificationId} remains owed", id);
            }
        }
        return ids.Count;
    }

    private async Task<bool> RemindOneUnacknowledgedFailureAsync(
        AgentTask task,
        IReadOnlyList<(QueuedMessageStatus Status, int DeliveryAttempts)>? notes,
        DateTime now,
        CancellationToken ct)
    {
        // The batch query projects an anonymous type; normalize here so the arms stay readable.
        var rows = notes ?? [];
        var acknowledged = task.LastPolledResultAt is not null
            || task.ReadAt is not null
            || rows.Any(n => n.Status is QueuedMessageStatus.Sent or QueuedMessageStatus.Canceled);
        if (acknowledged)
        {
            if (await ClaimCheckAsync(task, nextCheckAt: null, checkCount: task.CheckCount, ct))
            {
                _logger.LogInformation(
                    "Failure reminder on task {ShortId} disarmed — the caller has acknowledged the failure",
                    DelegationReportFormatter.Short(task.Id));
                return true;
            }

            return false;
        }

        if (!await CallerIsListeningAsync(task, ct))
        {
            if (await ClaimCheckAsync(task, nextCheckAt: null, checkCount: task.CheckCount, ct))
            {
                _logger.LogInformation(
                    "Checks on task {ShortId} stopped — its caller session {SessionId} is gone",
                    DelegationReportFormatter.Short(task.Id), task.ParentSessionId);
                return true;
            }

            return false;
        }

        var inFlight = rows.Any(n =>
            n.Status == QueuedMessageStatus.Pending && n.DeliveryAttempts < _maxDeliveryAttempts);
        if (inFlight)
        {
            var next = now + CheckSchedule.NextInterval(
                _settings, task.ExpectedDurationMinutes, Math.Max(1, task.CheckCount + 1));
            return await ClaimCheckAsync(task, next, task.CheckCount, ct);
        }

        var checkNumber = task.CheckCount + 1;
        var budgetSpent = checkNumber >= Math.Max(1, _settings.CheckMaxCount);
        var nextCheckAt = budgetSpent
            ? (DateTime?)null
            : now + CheckSchedule.NextInterval(_settings, task.ExpectedDurationMinutes, checkNumber);
        if (!await ClaimCheckAsync(task, nextCheckAt, checkNumber, ct))
            return false;

        var firstNoteState = rows.Count == 0 ? "absent" : "parked";
        var max = Math.Max(1, _settings.CheckMaxCount);
        var workspaceNote =
            $"reminder {checkNumber}/{max} — the first failure note did not reach you";
        if (budgetSpent)
            workspaceNote += $"; final reminder — the {max}-reminder budget is spent";

        var reason = task.FailureReason ?? string.Empty;
        var note = DelegationReportFormatter.BuildCompletionNote(
            task, _settings, reason, workspaceNote: workspaceNote, land: await LandCompletionFacts.LoadAsync(_store.Tasks.LandCompletion, task, ct));
        try
        {
            await _queue.EnqueueAsync(
                task.ParentSessionId!.Value, note.Body, MessageSendMode.WhenIdle, ct,
                QueuedMessageOrigin.Delegation, $"task:{task.RootTaskId:N}",
                task.Id, DelegationNoteDigest.Compute(reason), note.Header);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex, "Could not deliver failure reminder #{CheckNumber} of task {ShortId} to parent session {SessionId}",
                checkNumber, DelegationReportFormatter.Short(task.Id), task.ParentSessionId);
            return true;
        }

        var detail = $"Failure reminder #{checkNumber} queued: first note {firstNoteState}";
        if (budgetSpent)
            detail += $"; final reminder — the {max}-reminder budget is spent";
        _store.Tasks.AddTaskEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = task.Id,
            Type = AgentTaskEventType.Warning,
            Detail = detail,
            At = now,
        });
        await _store.SaveAsync(ct);
        return true;
    }

    /// <summary>
    /// Queue window (CARD-0132): a still-Pending check note whose task settled after enqueue is
    /// canceled before delivery once the completion note exists. Its digest is retained as an event.
    ///
    /// <para>Only <c>DeliveryAttempts == 0</c> rows are touched. A note that has been typed once
    /// carries a baseline sequence; amending it would make late-confirm hunt for banner text
    /// that was never typed.</para>
    /// </summary>
    internal async Task<int> ReconcileSupersededChecksAsync(CancellationToken ct)
    {
        var pending = await _store.ListPendingUntypedCheckNotesAsync(ct);
        if (pending.Count == 0)
            return 0;

        // One read for all of them: the notes of a caller nobody can reach stay pending for weeks.
        var tasks = new Dictionary<Guid, Guid>(pending.Count);
        foreach (var note in pending)
            if (AgentTaskCheckService.TryParseCheckConversationKey(note.ConversationKey, out var id))
                tasks[note.Id] = id;
        if (tasks.Count == 0)
            return 0;
        var superseded = (await _store.Checks.ListSettledWithCompletionNoteAsync(tasks.Values.Distinct().ToList(), ct))
            .ToDictionary(t => t.Id);

        var canceled = 0;

        foreach (var note in pending)
        {
            ct.ThrowIfCancellationRequested();

            if (!tasks.TryGetValue(note.Id, out var taskId) || !superseded.TryGetValue(taskId, out var settled))
                continue;
            if ((settled.CompletedAt ?? UtcNow()) <= note.CreatedAt)
                continue;
            // The list is as old as this pass. The cancel asks again under the session's lock and tells what it canceled.
            if (await _queue.CancelSupersededCheckAsync(note.AgentSessionId, note.Id, taskId, ct) is (var now, var body))
            {
                var capturedAt = AgentTaskCheckService.TryReadCapturedAt(body, out var parsed)
                    ? parsed
                    : note.CreatedAt;
                var banner = AgentTaskCheckService.SupersededBanner(now.Status, now.CompletedAt ?? UtcNow(), capturedAt);
                _store.Tasks.AddTaskEvent(new AgentTaskEvent
                {
                    Id = Guid.NewGuid(),
                    AgentTaskId = taskId,
                    Type = AgentTaskEventType.Check,
                    Detail = $"{banner}\n\n{body}",
                    At = UtcNow(),
                });
                await _store.SaveAsync(ct);
                canceled++;
            }
        }

        return canceled;
    }

    /// <summary>
    /// Advance the schedule atomically. The WHERE carries the values this sweep READ, so the update
    /// applies exactly once even if two ticks race; a zero row count means someone else won.
    /// </summary>
    private async Task<bool> ClaimCheckAsync(
        AgentTask task, DateTime? nextCheckAt, int checkCount, CancellationToken ct)
    {
        var seenNextCheckAt = task.NextCheckAt;
        var seenCheckCount = task.CheckCount;
        var rows = await _store.ClaimCheckScheduleAsync(
            task.Id, seenNextCheckAt, seenCheckCount, nextCheckAt, checkCount, ct);
        return rows > 0;
    }

    /// <summary>Is there still a caller session to deliver a check note into?</summary>
    private async Task<bool> CallerIsListeningAsync(AgentTask task, CancellationToken ct)
    {
        if (task.ParentSessionId is not Guid parent)
            return false;
        return await _store.CallerSessionIsListeningAsync(parent, ct);
    }

    // The claim owns the queued revision. A close may have committed without settling this task.
    private async Task<bool> CancelClosedCardClaimAsync(AgentTask claimed, CancellationToken ct,
        Func<Task>? rollbackCreation = null)
    {
        if (claimed.CardId is not Guid cardId || AgentTaskRoles.IsSpecialist(claimed.Role)
            || CardClosure.From(await _store.Tasks.RequireCardUntrackedAsync(cardId, ct)) is not { } closure
            || !closure.Includes(claimed))
            return false;

        // Retries and released-seat answers reuse the task row. An empty prefix includes
        // explicit reroutes and usage walls as well as capacity resumes.
        var entry = await _store.LatestAdmissionQueueEventAsync(claimed.Id, resumedPrefix: string.Empty, ct);
        if (entry?.At >= closure.At) return false;

        // Discard the private checkout coordinates before persisting cancellation. Only the
        // attempt that created this checkout has authority to remove it after the commit.
        if (rollbackCreation is not null) await _store.ReloadAsync(claimed, ct);
        await _tasks.CancelCurrentAsync(claimed, CardTaskSettlement.ComposeReason(closure), left: null, ct);
        await CommitClaimWithoutLaunchAsync(claimed, ct);
        if (rollbackCreation is not null) await rollbackCreation();
        await _tasks.AfterCancelCommitAsync(claimed, ct);
        return true;
    }

    private async Task<bool> ExpireClaimedOptionalWorkAsync(AgentTask task, CancellationToken ct)
    {
        using var observation = new RuntimePhase(_logger, _timeProvider, task.AgentSessionId ?? Guid.Empty,
            "dispatcher.claim-expiry", task.Id);
        if (!(AgentTaskRoles.IsOptionalWork(task)
              || (task.Role == StandingSpecialistSeatPolicy.Role && task.SpecialistInputPolicyJson is null))
            || task.ExecutionDeadlineAt is not DateTime deadline
            || deadline > UtcNow()) return false;
        task.Status = AgentTaskStatus.Canceled;
        task.CompletedAt = UtcNow();
        task.FailureReason = "Optional work expired before execution.";
        task.ConcurrencyToken = Guid.NewGuid();
        await _store.SaveAsync(ct);
        return true;
    }

    /// <summary>
    /// CARD-0672 D-1: the second crossing of a runner-bound task - desktop worktree cut, runner
    /// mirror recorded - which only claims the row and launches into the mirror. A runner task is
    /// Worktree-only and never a follow-up (AgentTaskService refuses both at create); the workspace
    /// check keeps that local rather than assumed. Repairs,
    /// SourceLanding snapshots and Interim verifications are excluded because their claim path
    /// runs git against the repository.
    /// </summary>
    internal static bool LaunchesPreparedMirror(AgentTask task) =>
        !string.IsNullOrEmpty(task.RunnerId)
        && task.Workspace == WorkspaceMode.Worktree
        && !string.IsNullOrEmpty(task.WorktreePath)
        && !string.IsNullOrEmpty(task.RemoteWorktreePath)
        && task.RepairSourceTaskId is null
        && task.SourceLandingOperationId is null
        && task.VerificationRound != VerificationRound.Interim;

    /// <summary>
    /// CARD-1076 D-5: re-arming remote preparation when the desktop worktree is already cut and
    /// the progress baseline is already captured. That claim runs no git — the push and mirror
    /// happen off the tick — so it takes no repository lease. A missing baseline still captures
    /// one, and that capture stays leased. <see cref="LaunchesPreparedMirror"/> is the launch.
    /// </summary>
    internal static bool RearmsPreparedWorktree(AgentTask task) =>
        !string.IsNullOrEmpty(task.RunnerId)
        && task.Workspace == WorkspaceMode.Worktree
        && !string.IsNullOrEmpty(task.WorktreePath)
        && string.IsNullOrEmpty(task.RemoteWorktreePath)
        && !string.IsNullOrEmpty(task.ProgressBaselineJson)
        && task.RepairSourceTaskId is null
        && task.SourceLandingOperationId is null
        && task.VerificationRound != VerificationRound.Interim;

    private static string ReleasedAnswerDeliveryKey(AgentTask task, AgentSession session) =>
        $"released-seat-answer:{task.ReleasedSeatAnswerId:D}:{task.Attempt}:{session.Id:D}:{SessionGeneration.Normalize(session.StartedAt):O}";

    /// <summary>Recover accepted input independently of the automatic release rollout. The
    /// task fields are the producer obligation; the normal queue owns typing and late receipts.</summary>
    internal async Task<int> RecoverReleasedSeatAnswersAsync(CancellationToken ct)
    {
        var ids = await _store.ListReleasedSeatAnswerTaskIdsAsync(ct);
        var recovered = 0;
        foreach (var id in ids)
        {
            try
            {
                var task = await _store.RequireTrackedTaskSingleAsync(id, ct);
                await _store.ReloadAsync(task, ct);
                if (task.ReleasedSeatAnswerTargetAttempt == task.Attempt + 1
                    && task.Status == AgentTaskStatus.Blocked)
                {
                    if (_terminalSeatRelease is not null && task.ReleasedSeatAnswerReleaseId is Guid releaseId)
                        await _terminalSeatRelease.ReconcileAcceptedAnswerAsync(releaseId, ct);
                    // Retry owns auth, quota, workspace and exact-release admission, including
                    // its queue gate. It consumes this accepted input without a new answer ID.
                    await _tasks.RetryAsync(task.Id, ct);
                    recovered++;
                    continue;
                }
                if (task.ReleasedSeatAnswerTargetAttempt != task.Attempt
                    || task.AgentSessionId is not Guid sessionId || task.DispatchedAt is null)
                    continue;
                using var claim = await AcquireReleasedAnswerClaimAsync(task, ct);
                await _store.ReloadAsync(task, ct);
                if (task.AgentSessionId != sessionId || task.ReleasedSeatAnswerTargetAttempt != task.Attempt
                    || task.ReleasedSeatAnswerId is null || task.ReleasedSeatAnswer is null) continue;
                var session = await _store.FindSessionUntrackedSingleAsync(sessionId, ct);
                if (session is null) continue;
                var key = ReleasedAnswerDeliveryKey(task, session);
                // Grok's rules owner queues the normal brief after its receipt. Share that
                // owner's advisory lock and bind its row, rather than creating a second brief.
                if (session.GrokRulesState != GrokRulesState.None)
                {
                    if (session.GrokRulesState != GrokRulesState.Ready) continue;
                    await using var rulesTx = await _store.BeginAsync(ct);
                    var lockKey = $"grok-rules-brief:{session.Id:N}";
                    await _store.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
                    var rulesBrief = await _store.FindRulesBriefTrackedAsync(sessionId, task.Id, ct);
                    if (rulesBrief is null)
                        await EnqueueReleasedSeatAnswerBriefAsync(task, session, ct);
                    else if (rulesBrief.ContentDigest is null)
                    {
                        rulesBrief.ContentDigest = key;
                        rulesBrief.ExecutionTaskId = task.Id;
                        await _store.SaveAsync(ct);
                    }
                    await rulesTx.CommitAsync(ct);
                }
                var row = await _store.FindReleasedAnswerReceiptAsync(sessionId, task.Id, key, ct);
                if (row is null)
                {
                    if (task.Status is AgentTaskStatus.Dispatched or AgentTaskStatus.Working
                        && session.Status is SessionStatus.Starting or SessionStatus.Running)
                        await EnqueueReleasedSeatAnswerBriefAsync(task, session, ct);
                    continue;
                }
                if (row.LastDeliveryGeneration is not DateTime generation
                    || !SessionGeneration.Equal(generation, session.StartedAt) || row.DeliveryAttempts == 0)
                    continue;
                if (!await _store.AnswerReceiptMatchesAsync(
                    sessionId, row.Body, row.LastDeliveryBaselineSequence, row.LastDeliveryStartedAt,
                    _answerReceiptClockToleranceSeconds, ct)) continue;

                // A queue status or a transport ack is never the consume marker. Clear only
                // this exact obligation under a task lock after matching the complete prompt.
                var answerId = task.ReleasedSeatAnswerId;
                var attempt = task.Attempt;
                await using var tx = await _store.BeginAsync(ct);
                await _store.ExecuteSqlAsync($"SELECT \"Id\" FROM \"AgentTasks\" WHERE \"Id\" = {id} FOR UPDATE", ct);
                await _store.ReloadAsync(task, ct);
                var currentSession = await _store.LockSessionForUpdateUntrackedAsync(sessionId, ct);
                if (task.ReleasedSeatAnswerId != answerId || task.Attempt != attempt
                    || task.AgentSessionId != sessionId || task.ReleasedSeatAnswerTargetAttempt != attempt
                    || currentSession is null || !SessionGeneration.Equal(generation, currentSession.StartedAt)) continue;
                task.ReleasedSeatAnswer = null;
                task.ReleasedSeatAnswerId = null;
                task.ReleasedSeatAnswerRoundId = null;
                task.ReleasedSeatAnswerReleaseId = null;
                task.ReleasedSeatAnswerTargetAttempt = null;
                task.ReleasedSeatAnswerAcceptedAt = null;
                task.ConcurrencyToken = Guid.NewGuid();
                await _store.SaveAsync(ct);
                await tx.CommitAsync(ct);
                recovered++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Admission refusal or an interrupted persistence boundary leaves the original
                // input owed. Never carry a failed tracked write into another candidate's save.
                _store.Discard();
                _logger.LogWarning(ex, "Released-seat answer recovery deferred for task {TaskId}", id);
            }
        }
        return recovered;
    }

    private async Task EnqueueReleasedSeatAnswerBriefAsync(AgentTask task, AgentSession session, CancellationToken ct)
    {
        string? parkedSha = null;
        string? parkedRef = null;
        Guid? parkedTranscript = null;
        if (task.ReleasedSeatAnswerReleaseId is Guid releaseId)
        {
            var parked = await _store.FindParkedReleaseSnapshotAsync(task.Id, task.Attempt - 1, releaseId, ct);
            parkedSha = parked?.SourceSha;
            parkedRef = parked?.FullRef;
            parkedTranscript = parked?.SessionId;
        }

        var reported = await RunnerBoundDelivery.ReportedBackendAsync(_runners, session.RunnerId, ct);
        await _queue.EnqueueAsync(session.Id,
            FitBriefForSession(task, session, parkedSourceSha: parkedSha, parkedFullRef: parkedRef,
                parkedTranscriptSessionId: parkedTranscript, reportedPtyBackend: reported),
            MessageSendMode.WhenIdle, ct,
            QueuedMessageOrigin.Delegation, conversationKey: $"released-seat-answer:{task.ReleasedSeatAnswerId:D}",
            sourceTaskId: task.Id, contentDigest: ReleasedAnswerDeliveryKey(task, session),
            executionDeadlineAt: task.ExecutionDeadlineAt, executionTaskId: task.Id);
    }

    private async Task<IDisposable?> AcquireReleasedAnswerClaimAsync(AgentTask task, CancellationToken ct)
    {
        if (task.ReleasedSeatAnswerId is null) return null;
        var sessionId = await _store.ReadReleasedAnswerSessionIdAsync(task.ReleasedSeatAnswerReleaseId, ct);
        if (sessionId is null) return null;
        var gate = _queue.GetLock(sessionId.Value);
        await gate.WaitAsync(ct);
        return new ReleasedAnswerClaim(gate);
    }

    private sealed class ReleasedAnswerClaim(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    internal Task<DispatchOneResult> DispatchOneAsync(AgentTask task, CancellationToken ct) =>
        DispatchOneAsync(task, new DesktopLaunchMemoryAdmission.Pass(), null, null, ct);

    private async Task<DispatchOneResult> DispatchOneAsync(
        AgentTask task, DesktopLaunchMemoryAdmission.Pass desktopMemoryPass, SiblingBaseGuard? siblingObservation,
        CardSiblingInspectionIntent? siblingIntent, CancellationToken ct, AdmissionCandidate? candidate = null)
    {
        using var span = AntiphonTrace.Span("dispatch.task");
        // CARD-0507 D-2: before the claim, so a task queued before the configuration changed
        // launches nothing; the tick's catch fails it with the code, role and key
        // (RolePolicyToolBundleDispatchTests.the_dispatcher_refuses_a_queued_review_before_the_claim_and_launches_nothing).
        InstructionBundles.ResolveRoleToolBundles(task.Role, _settings);
        _desktopMemoryHoldDetail = null;
        // CARD-1478: a new local worker below the fresh floor never reaches auth, the lease, or the claim.
        var (memoryHold, admissionMemory) = await CheckDesktopMemoryBeforeClaimAsync(task, desktopMemoryPass, ct);
        if (memoryHold is { } heldOnMemory)
            return heldOnMemory;

        // Runner RPCs share one budget and run before any row lock. A pinned profile cannot
        // change the task's kind, so the pre-claim answer is the one the claim applies.
        var claudeAuth = await ReadClaudeProviderAuthBeforeClaimAsync(task, ct);
        var grokAuth = await ReadGrokProviderAuthBeforeClaimAsync(task, ct);
        // Admission and landing read running claims under the same common-directory lease.
        // Held from the pre-claim preflight through the last leased crossing (the worktree cut, a
        // repair source, the SourceLanding validation); CARD-1430 D-4 releases it before the
        // baseline capture, so the launch commits with R free. Warm-agent and follow-up paths too.
        // CARD-0672 D-1 (invariant I-A): a runner session never writes the desktop checkout; only
        // the leased settlement sync moves it. So the launch of a prepared runner task - its own
        // worktree already cut, its mirror already recorded - mutates nothing a land relies on and
        // takes no lease. Every crossing that runs git (the worktree cut, a repair source, a
        // SourceLanding snapshot, an Interim recheck) still does.
        // CARD-1076 D-5: a re-arm whose worktree is already cut and whose baseline is already
        // captured also takes no lease. Anything else, including a re-arm that still has to
        // capture the baseline, still does.
        var needsLease = task.Workspace != WorkspaceMode.ReadOnly && !AgentTaskRoles.IsSpecialist(task.Role)
            && task.RepoPath is not null && !LaunchesPreparedMirror(task) && !RearmsPreparedWorktree(task);
        var preflight = needsLease ? await AntiphonTrace.Run("dispatch.worktree-preflight", () => _worktrees.PreflightAsync(task, ct)) : null;
        RepositoryLease? acquiredLease = null;
        if (needsLease && _repositoryLeases is not null)
        {
            var owner = new RepositoryLeaseOwnerTag(task.Id, RepositoryLeasePurposes.Dispatch);
            try
            {
                acquiredLease = preflight is not null
                    ? await _repositoryLeases.TryAcquirePreflightAsync(task.RepoPath!, preflight, owner, ct)
                    : await _repositoryLeases.TryAcquireAsync(task.RepoPath!, owner, ct);
            }
            catch (LandingGitCommandException ex) when (task.Workspace == WorkspaceMode.Worktree
                && ex.ExitCode == 128
                && ex.Command.StartsWith("git rev-parse", StringComparison.Ordinal))
            {
                // The lease resolves the common directory before EnsureGitRepositoryAsync can name
                // the field, so a path that is not a work tree would be stored as git_exit_128.
                throw new ValidationException("repoPath", "Path must be a git working tree.");
            }
        }

        await using var repositoryLease = acquiredLease;
        if (needsLease && repositoryLease is null)
            return DispatchOneResult.HeldOnLease;

        if (await RefuseParkedResumeAsync(task, needsLease, ct) is { } parkResume)
        {
            if (parkResume.Detail == ParkResumeHeld)
                return DispatchOneResult.HeldOnLease;
            await WarnParkResumeOncePerReasonAsync(task, parkResume, ct);
            return DispatchOneResult.NotClaimed;
        }

        using var claimInspection = siblingIntent is not null && _siblingInspection is not null
            ? _siblingInspection.Begin(siblingIntent.Repository, ct) : null;

        // Released-seat continuations claim under the source recipient's gate, in the same
        // order as answer/release (gate, then task row). New-session input uses a different gate.
        using var answerClaim = await AcquireReleasedAnswerClaimAsync(task, ct);

        // Import before the claim transaction. ReadEffective inside that transaction cannot
        // initialize, and dispatch must not take the create key under the parallel key.
        if (_dispatchConcurrency is not null && !AgentTaskRoles.IsSpecialist(task.Role))
            await _dispatchConcurrency.EnsureInitializedAsync(ct);

        // Transactional claim: re-read under the concurrency token so a second tick (or another
        // server instance) racing this one loses cleanly instead of double-launching a delegate.
        // A pass deadline can stop preflight. Once the claim starts, finish its launch and queue
        // handoff on the host shutdown token.
        ct.ThrowIfCancellationRequested();
        ct = candidate?.ShutdownToken ?? ct;
        using var claimSpan = AntiphonTrace.Span("dispatch.claim");
        await using var transaction = await _store.BeginAsync(ct);
        if (task.SpecialistInputPolicyJson is not null && task.AgentId is Guid physicalId)
        {
            // Same admission order as the specialized producer: counted-task lane, logical
            // owner, then task. Routing/identity edits cannot slip between claim and dispatch.
            await _store.AdvisoryLocks.AcquireAsync("antiphon.capacity.counted-tasks", ct);
            var ownerId = await _store.StandingSpecialistOwnerIdAsync(physicalId, ct);
            if (ownerId is Guid owner)
                await _store.LockAgentForUpdateAsync(owner, ct);
        }
        var claimTime = UtcNow();
        var claimed = await _store.ClaimQueuedTaskSkipLockedAsync(task.Id, task.ConcurrencyToken, claimTime, ct);
        if (claimed is null)
        {
            claimSpan?.Dispose();
            if (candidate is not null)
                candidate.SkipReason = "claim-unavailable";
            return DispatchOneResult.NotClaimed;
        }

        // FOR UPDATE reuses the tick's tracked instance; reload so Capture sees the locked row
        // (a pre-claim route edit) rather than the outer snapshot. PC-71.
        await _store.ReloadAsync(claimed, ct);
        claimSpan?.Dispose();
        if (await CancelClosedCardClaimAsync(claimed, ct))
            return DispatchOneResult.NotClaimed;
        if (claimed.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly
            && (string.IsNullOrWhiteSpace(claimed.RunnerId) || RunnerRequestIntent.IsDesktopAlias(claimed.RunnerId)))
        {
            await AbandonClaimAsync(claimed, ct);
            await RemoteWarnAsync(claimed, UtcNow(), "ref_only_requires_remote_runner", ct);
            return DispatchOneResult.NotClaimed;
        }
        if (preflight is not null && !DelegationWorktreeService.IsOrdinaryPreflightTask(claimed))
        {
            await transaction.RollbackAsync(ct);
            return DispatchOneResult.HeldOnLease;
        }
        if (siblingIntent is not null && siblingObservation is not null && claimInspection is not null)
        {
            var valid = false;
            try
            {
                var fallback = await _siblingInspection!.ConfiguredDefaultAsync(claimed, claimInspection, ct);
                valid = claimed.Status == AgentTaskStatus.Queued && claimed.RepoPath is not null
                    && claimed.WorktreePath is null && claimed.RepairSourceTaskId is null
                    && claimed.SourceLandingOperationId is null
                    && CardSiblingInspectionIntent.From(claimed, fallback) == siblingIntent;
                if (valid)
                {
                    var inventory = await new CardSiblingInventory(_store.SiblingInventory).ReadAsync(claimed, true, claimInspection, ct);
                    valid = CardSiblingInspectionService.MetadataOf(inventory) == siblingObservation.Metadata;
                }
                if (valid && siblingObservation.FrozenRefs is { } refs)
                    foreach (var reference in refs)
                    {
                        if (await claimInspection.CommitAsync(reference.Key) != reference.Value)
                        { valid = false; break; }
                    }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { valid = false; }
            if (!valid)
            {
                // CARD-1428 D-3: the tick re-inspects the same intent and keeps the lease waiter.
                await transaction.RollbackAsync(ct);
                return DispatchOneResult.SiblingObservationStale;
            }
        }

        if (claimed.ReleasedSeatAnswerId is not null
            && (claimed.ReleasedSeatAnswerTargetAttempt != claimed.Attempt
                || !await _store.ReleasedAnswerReleaseConfirmedAsync(
                    claimed.ReleasedSeatAnswerReleaseId, claimed.Id, claimed.Attempt - 1, ct)))
        {
            await transaction.RollbackAsync(ct);
            return DispatchOneResult.NotClaimed;
        }
        // CARD-0644 D-3. Revalidate the create-time pin before any checkout is cut. A queued
        // explicit Worktree that still names an existing agent is the conflict create should
        // have refused; a Shared/ReadOnly pin follows the agent's checkout if it has moved.
        if (claimed.AgentId is Guid pinnedAgentId && !claimed.Ephemeral)
        {
            if (claimed.Workspace == WorkspaceMode.Worktree)
            {
                await FailAsync(claimed,
                    "workspace_existing_agent_conflict: explicit Worktree is pinned to an existing agent and was not launched.",
                    ct);
                await CommitClaimWithoutLaunchAsync(claimed, ct);
                await ReleaseTaskConsumersAsync(claimed);
                return DispatchOneResult.NotClaimed;
            }

            var pinnedAgent = await _store.Tasks.FindAgentUntrackedAsync(pinnedAgentId, ct);
            if (pinnedAgent?.WorkerArchivedAt != null)
            {
                await FailAsync(claimed, "worker_archived: the pinned worker was archived before dispatch.", ct);
                await CommitClaimWithoutLaunchAsync(claimed, ct);
                await ReleaseTaskConsumersAsync(claimed);
                return DispatchOneResult.NotClaimed;
            }
            if (pinnedAgent is not null && !string.IsNullOrWhiteSpace(pinnedAgent.WorkingDirectory))
                claimed.WorkingDirectory = pinnedAgent.WorkingDirectory;
        }

        if (claimed.DispatchNotBeforeAt > UtcNow())
        {
            if (candidate is not null)
                candidate.SkipReason = "not-before";
            await transaction.RollbackAsync(ct);
            return DispatchOneResult.NotClaimed;
        }

        // CARD-0664 D-7: a first Worktree dispatch has no leaf yet; its key would be the repository
        // root, which no retirement matches. The leaf is fenced by the session and every re-dispatch.
        if (_workspaceUse is not null
            && !(claimed.Workspace == WorkspaceMode.Worktree && claimed.WorktreePath is null))
        {
            var path = WorkspacePath.DesktopLaunchDirectory(claimed);
            if (!string.IsNullOrWhiteSpace(path))
            {
                try
                {
                    // The journal commits this row on its own. A claim that is then held or fails leaves it to
                    // the still-queued task, and the next claim renews it, so retries never add up.
                    await _workspaceUse.RequireConsumerAsync(new WorkspaceReservationCommand(
                        WorkspaceReservationKey.ForTask(claimed.WorktreePath, claimed.WorkingDirectory, claimed.WorktreeBranch, claimed.RepoPath),
                        WorkspaceReservationKind.Launch, claimed.Id, ReplacesTaskLaunches: true), ct);
                }
                catch (WorkspaceAdmissionBusyException)
                {
                    await AbandonClaimAsync(claimed, ct);
                    return DispatchOneResult.HeldOnWorkspaceAdmission;
                }
            }
        }

        if (await ExpireClaimedOptionalWorkAsync(claimed, ct))
        {
            await CommitClaimWithoutLaunchAsync(claimed, ct);
            // CARD-0664 D-2: the claim admitted a Launch row above; the Canceled status is committed now.
            await ReleaseTaskConsumersAsync(claimed);
            return DispatchOneResult.NotClaimed;
        }
        var now = UtcNow();

        // CARD-0544 D-2/D-7: a queued Interim rechecks card policy, baseline, readiness and source
        // ancestry before anything launches. A loss holds this task; it never launches a
        // differently scoped replacement.
        if (claimed.VerificationRound == VerificationRound.Interim
            && await InterimHoldReasonAsync(claimed, ct) is { } interimHold)
        {
            await BlockAsync(claimed, interimHold, ct);
            await CommitClaimWithoutLaunchAsync(claimed, ct);
            LogCommittedBlock(claimed);
            await _eventBus.PublishToAllAsync(
                "AgentTaskChanged", new { taskId = claimed.Id, rootId = claimed.RootTaskId }, ct);
            return DispatchOneResult.NotClaimed;
        }

        // CARD-0136 / CARD-0336: a low reading warns on every dispatch path (reuse and spawn).
        if (claimed.SourceLandingOperationId is not null && (claimed.VerificationCleanupSealJson is not null
            || claimed.Workspace != WorkspaceMode.Worktree || claimed.AgentId is not null || _verification is null))
            throw new ConflictException("verification_dispatch_requires_fresh_unsealed_reservation");
        // Create-time is the refuse; Tick must not skip the task for the same verdict.
        if (_quotaGate is not null)
        {
            Agent? owner = null;
            if (claimed.AgentId is Guid oid)
                owner = await _store.Tasks.FindAgentUntrackedAsync(oid, ct);
            var quota = await _quotaGate.EvaluateAsync(
                claimed.AgentKind, SubscriptionUsageKey.For(owner, claimed.AgentKind), ct);
            if (quota is not null)
            {
                _store.Tasks.AddTaskEvent(new AgentTaskEvent
                {
                    Id = Guid.NewGuid(),
                    AgentTaskId = claimed.Id,
                    Type = AgentTaskEventType.Warning,
                    Detail = SubscriptionQuotaPolicy.FormatDispatchWarning(quota),
                    At = now,
                });
            }
        }

        if (claimed.Role == AgentTaskRole.Debug && _pickupStore is not null
            && await _pickupStore.ForTaskAsync(claimed.Id, ct) is not null)
            return await DispatchPickupAsync(claimed, now, candidate, ct);

        // Reuse before spawn: a warm delegate already sitting in this directory takes the task
        // without a cold start. Shared tasks only — a worktree task's directory doesn't exist yet.
        // CARD-0710: classify before reuse mutates the warm agent or the task.
        if (claimed.Workspace == WorkspaceMode.Shared)
        {
            if (await ClassifyRequiredPlatformAsync(claimed, claimed.RunnerId, ct) is { } reuseGate)
            {
                if (reuseGate.Block)
                {
                    await BlockAsync(claimed, reuseGate.Detail, ct);
                    await CommitClaimWithoutLaunchAsync(claimed, ct);
                    LogCommittedBlock(claimed);
                    return DispatchOneResult.NotClaimed;
                }

                await transaction.RollbackAsync(ct);
                return DispatchOneResult.HeldForAgent;
            }

            ReuseOutcome reuse;
            try
            {
                reuse = await TryReuseWarmAgentAsync(claimed, now, ct);
            }
            catch
            {
                await RollBackFailedLaunchAsync(claimed, ct);
                throw;
            }

            switch (reuse)
            {
                case ReuseOutcome.Reused:
                    LaunchCommit reuseLaunch;
                    try
                    {
                        await _store.SaveAsync(ct);
                        reuseLaunch = await ConsumeAndCommitLaunchAsync(
                            claimed, claimed.AgentSessionId!.Value, ct);
                        if (reuseLaunch == LaunchCommit.Refused)
                            return DispatchOneResult.NotClaimed;
                    }
                    catch
                    {
                        await RollBackFailedLaunchAsync(claimed, ct);
                        throw;
                    }

                    // The raw token is discarded only after the reuse commit. A hold leaves it
                    // with the still-queued task. LostAck committed too: the session is already
                    // Running, so the brief is delivered here rather than by interrupted-launch recovery.
                    if (candidate is not null)
                    {
                        candidate.ClaimCommitted = true;
                        candidate.LaunchAccepted = true;
                    }
                    AgentTaskService.RawTokens.TryRemove(claimed.Id, out _);
                    await DeliverReuseMessagesAsync(claimed, ct);
                    await _eventBus.PublishToAllAsync(
                        "AgentTaskChanged", new { taskId = claimed.Id, rootId = claimed.RootTaskId }, ct);
                    return DispatchOneResult.Dispatched;

                case ReuseOutcome.Expired:
                    await CommitClaimWithoutLaunchAsync(claimed, ct);
                    await ReleaseTaskConsumersAsync(claimed);
                    return DispatchOneResult.NotClaimed;
                case ReuseOutcome.WaitForAgent:
                    // The pinned agent is not Idle. For a pool delegate that means its last task
                    // did not release it (Blocked keeps the session for the answer); only a
                    // settle-and-release, a stop or a cancel changes that. Delivering the
                    // follow-up now would land it BETWEEN the running task's turns and corrupt
                    // both correlations — wait for the settle → pool handshake instead; the
                    // task stays queued and the tick loop traces the wait (CARD-0537).
                    await transaction.RollbackAsync(ct);
                    return DispatchOneResult.HeldForAgent;
                case ReuseOutcome.HeldOnParallel:
                    return DispatchOneResult.HeldOnParallel;
            }
        }

        // CARD-1478: reuse declined, or this task never had a warm process. Recheck the floor
        // before the program resolve, the session row, and the launch sink.
        if (DesktopMemoryApplies(claimed))
        {
            var (detail, _) = await _desktopMemory!.CheckAsync(
                _settings.DesktopLaunchMemoryFloorMb, admissionMemory, desktopMemoryPass, ct);
            if (detail is not null)
            {
                if (repositoryLease is not null)
                    await repositoryLease.DisposeAsync();
                await AbandonClaimAsync(claimed, ct);
                _desktopMemoryHoldDetail = detail;
                return DispatchOneResult.HeldOnMemory;
            }
        }

        // Resolved BEFORE anything with a side effect — no worktree is cut and no session row is
        // written for a kind this installation cannot launch (CARD-0084 S3), or for a pinned
        // standing agent's disabled / unvalidated profile (CARD-0140 S2). The reuse paths above
        // are deliberately outside it: they launch nothing, so a definition they would never use
        // must not be able to fail them. The outer tick catches the throw and fails the task with
        // the configuration gap named.
        var program = await ResolveDelegateProgramAsync(claimed, ct);

        // CARD-0324: registry-path Grok only. Profiles (gkp) authenticate differently.
        // Before the worktree so a missing store does not cut a throwaway checkout.
        // CARD-0647: a runner-bound task uses the pre-claim runner answer, not the desktop store.
        if (program.ProfileId is null
            && program.Kind == AgentKind.Grok
            && _agentRegistry.Settings.GrokCredentialProbeEnabled
            && (string.IsNullOrWhiteSpace(claimed.RunnerId)
                ? await TryFailGrokCredentialProbeAsync(claimed, program,
                    token => CommitClaimWithoutLaunchAsync(claimed, token), ct)
                : await TryFailRunnerGrokCredentialProbeAsync(claimed, grokAuth,
                    token => CommitClaimWithoutLaunchAsync(claimed, token), ct)))
        {
            return DispatchOneResult.NotClaimed;
        }

        if (claimed.RunnerId is not null && program.Kind == AgentKind.ClaudeCode
            && _phoneHome?.ClaudeAuthProbeEnabledFor(claimed.RunnerId) == true
            && await TryFailClaudeCredentialProbeAsync(claimed, claudeAuth,
                token => CommitClaimWithoutLaunchAsync(claimed, token), ct))
        {
            return DispatchOneResult.NotClaimed;
        }

        // Isolation is real, not declarative: a Worktree task gets its own `git worktree add`
        // BEFORE the session exists, and the delegate runs inside it. Branching from the merge
        // target keeps the eventual rebase-back linear.
        string? repairStartSha = null;
        List<string>? repairWarnings = null;
        if (claimed.RepairSourceTaskId is Guid)
        {
            var prep = await PrepareRepairSourceAsync(claimed, repositoryLease!, ct);
            if (prep.FailureReason is not null)
            {
                await FailAsync(claimed, prep.FailureReason, ct);
                await CommitClaimWithoutLaunchAsync(claimed, ct);
                await ReleaseTaskConsumersAsync(claimed);
                return DispatchOneResult.NotClaimed;
            }

            repairStartSha = prep.OwnerSha;
            repairWarnings = prep.Warnings;
        }

        WorktreeBaseDecision? baseDecision = null;
        string? previewChangeWarning = null;
        IReadOnlyList<string>? baseSelectionWarnings = null;
        if (claimed.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
            await new TaskWorkspaceContextResolver(_store.Tasks.TaskWorkspaceContexts, _store.UnitOfWork, _store.RowLocks).ResolveCurrentAsync(claimed, ct);
        var needsCheckout = claimed.Workspace == WorkspaceMode.Worktree && claimed.WorktreePath is null;
        var resumeClaim = false;
        if (needsCheckout)
        {
            CardWorktreeBaseSelection? selected = null;
            var adopting = await _worktrees.HasKeptTaskBranchAsync(claimed, ct);
            if (_baseResolver is not null && repairStartSha is null && !adopting
                && (claimed.RequestedWorktreeBaseMode != RequestedWorktreeBaseMode.Target
                    || claimed.WorktreeBasePreviewJson is not null))
            {
                selected = await _baseResolver.ResolveAsync(claimed, claimInspection, ct);
                if (selected.Decision == CardWorktreeBaseDecision.WaitForLand)
                {
                    await transaction.RollbackAsync(ct);
                    return DispatchOneResult.NotClaimed;
                }
                var previewedSource = PreviewedCardSource(claimed.WorktreeBasePreviewJson);
                if (selected.Decision == CardWorktreeBaseDecision.Ambiguous
                    || selected.Decision == CardWorktreeBaseDecision.Unknown
                        && (selected.SyncUnverified
                            || claimed.RequestedWorktreeBaseMode == RequestedWorktreeBaseMode.Task
                            || claimed.RequestedWorktreeBaseMode == RequestedWorktreeBaseMode.Auto
                                && selected.Incomplete
                                && (claimed.Role == AgentTaskRole.Review || previewedSource is not null)))
                {
                    await BlockAsync(claimed,
                        $"{selected.Reason}: candidates={selected.TotalCandidates} inspected={selected.InspectedCandidates} commands={selected.GitCommands}; "
                        + $"{string.Join(" ", selected.CandidateWarnings)} "
                        + (previewedSource is { } source
                            ? $"Previewed source {DelegationReportFormatter.Short(source.Id)} @ {source.Sha}. "
                            : "")
                        + "Resolve histories then retry, or cancel and recreate with --base-task <previewed task> "
                        + "/ --start-ref <previewed sha> / --fresh-worktree.", ct);
                    await CommitClaimWithoutLaunchAsync(claimed, ct);
                    LogCommittedBlock(claimed, selected.TotalCandidates, selected.InspectedCandidates, selected.GitCommands);
                    await ReleaseTaskConsumersAsync(claimed);
                    return DispatchOneResult.NotClaimed;
                }
            }
            var cardBase = selected?.Decision == CardWorktreeBaseDecision.Continue
                ? new ResolvedBase(selected.SourceSha!, WorktreeBaseSource.CardCurrent, null)
                : null;
            using (AntiphonTrace.Span("dispatch.worktree-create"))
            {
                if (claimed.DesktopWorkspaceKind == DesktopWorkspaceKind.Checkout
                    && claimed.TaskRefWorkspaceBindingId is null && claimed.WorktreeBranch is null
                    && claimed.WorktreeBaseSha is null && claimed.WorktreeBaseRef is null
                    && claimed.WorktreeBaseSource == WorktreeBaseSource.Unset
                    && claimed.ProgressBaselineJson is null && _refOnlyGate?.Admits(claimed) == true)
                {
                    if (_refOnlyProvisioner is null) throw new ConflictException("ref_only_preparation_unavailable");
                    await _refOnlyProvisioner.PlanAsync(claimed, repositoryLease!, repairStartSha,
                        cardBase, selected?.SourceTaskId, selected?.SourceBranch, ct);
                    baseDecision = new(new(claimed.WorktreeBaseRef!, claimed.WorktreeBaseSource, null), true);
                }
                else
                {
                    try
                    {
                        // For an ordinary first checkout the repository lease already excludes a
                        // competing cut. Keep the tracked changes private until we own this
                        // queued revision again. Special claims retain their other locks.
                        resumeClaim = preflight is not null && claimed.ReleasedSeatAnswerId is null
                            && claimed.SpecialistInputPolicyJson is null;
                        if (resumeClaim) await transaction.CommitAsync(ct);
                        baseDecision = await _worktrees.CreateForTaskAsync(claimed, repositoryLease!, ct,
                            repairStartSha, cardBase, selected?.SourceTaskId, selected?.SourceBranch);
                    }
                    catch (RunnerLaunchDeferredException)
                    {
                        // CARD-2463: the SourceLanding custody read runs before any snapshot is cut.
                        await AbandonClaimAsync(claimed, ct);
                        return DispatchOneResult.HeldOnRunnerRead;
                    }
                }
            }
            if (selected is not null)
            {
                previewChangeWarning = DescribeBasePreviewChange(claimed.WorktreeBasePreviewJson, selected);
                baseSelectionWarnings = selected.CandidateWarnings;
            }
            if (cardBase is not null) siblingObservation = null;
        }

        await using var resumed = resumeClaim ? await _store.BeginAsync(ct) : null;
        if (resumeClaim && !await ResumeQueuedClaimAsync(claimed, baseDecision?.RollbackCreationAsync, ct))
            return DispatchOneResult.NotClaimed;

        AgentTaskEvent? checkoutEvent = null;
        if (needsCheckout)
        {
            // The hard version of the orchestrator contract: a PreToolUse hook that refuses
            // Edit/Write with "delegate this instead". Only ever written into the task's OWN
            // worktree — a settings file in a shared directory changes every session there.
            var armed = claimed.DesktopWorkspaceKind == DesktopWorkspaceKind.Checkout
                && ShouldArmDenyHook(claimed, _settings)
                && await _worktrees.ArmDenyHookAsync(claimed, ct);

            // A baseline correction or remote preparation can leave this checkout queued.
            // Freeze the observations here, before any checkout commit, without notifying yet.
            var drafts = BuildDispatchWarningDrafts(claimed, siblingObservation, baseDecision,
                previewChangeWarning, baseSelectionWarnings);
            checkoutEvent = new AgentTaskEvent
            {
                Id = Guid.NewGuid(),
                AgentTaskId = claimed.Id,
                Type = AgentTaskEventType.Created,
                Detail = FormatWorktreeCreatedDetail(claimed, armed),
                InputBody = drafts.Count == 0 ? null : JsonSerializer.Serialize(drafts),
                At = now,
            };
            _store.Tasks.AddTaskEvent(checkoutEvent);
        }

        if (claimed.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly && ShouldArmDenyHook(claimed, _settings))
        {
            _store.Tasks.AddTaskEvent(new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = claimed.Id,
                Type = AgentTaskEventType.Held, Detail = "ref_only_remote_hook_unsupported", At = now });
            await CommitClaimWithoutLaunchAsync(claimed, ct);
            return DispatchOneResult.NotClaimed;
        }

        if (claimed.SourceLandingOperationId is not null)
            await _worktrees.ValidateVerificationAsync(claimed, repositoryLease!, ct);

        // CARD-0657 D-3: every ordinary runner-bound Worktree role needs the same source identity,
        // because its settlement synchronizes against it. Code keeps its existing capture rule.
        var needsBaseline = claimed.Workspace == WorkspaceMode.Worktree
            && (claimed.Role == AgentTaskRole.Code || RemoteWorkspaceService.IsEligible(claimed))
            && string.IsNullOrEmpty(claimed.ProgressBaselineJson)
            && _progressGit is not null;
        // CARD-2848: publish a new checkout while we still own it. A racing dispatcher
        // can then reuse it, and no stale attempt may roll it back. Keep special claims
        // with their ownership locks. A retry with a recorded checkout needs no write.
        var ordinaryRetry = !needsCheckout
            && claimed.ReleasedSeatAnswerId is null && claimed.SpecialistInputPolicyJson is null
            && claimed.RepairSourceTaskId is null && claimed.SourceLandingOperationId is null
            && claimed.VerificationRound != VerificationRound.Interim;
        var resumeAfterBaseline = needsBaseline && (resumeClaim || ordinaryRetry);
        if (resumeAfterBaseline)
        {
            if (needsCheckout)
            {
                claimed.ConcurrencyToken = Guid.NewGuid();
                await _store.SaveAsync(ct);
            }
            await _store.CommitCurrentAsync(ct);
            if (needsCheckout && candidate is not null)
                candidate.CheckoutCommitted(claimed.ConcurrencyToken);
        }

        // CARD-1430: baseline pins take their own short lease. A Shared claim still
        // keeps the repository lease through commit for the land writer search.
        if (claimed.Workspace == WorkspaceMode.Worktree && repositoryLease is not null)
            await repositoryLease.DisposeAsync();

        BaselineCapture? capture = null;
        if (needsBaseline)
        {
            if (claimed.Role == AgentTaskRole.Code)
                capture = await CaptureProgressBaselineAsync(claimed, now, ct);
            else
            {
                // A non-Code runner task is never failed, warned or held for this: its settlement
                // blocks with runner_sync_baseline_unavailable instead, and the report is kept.
                try
                {
                    capture = await CaptureProgressBaselineAsync(claimed, now, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    capture = new(null, null, ex.GetType().Name);
                }
                if (capture.FailureReason is not null)
                {
                    _logger.LogInformation(
                        "Task {ShortId}: runner source identity not captured ({Reason}); settlement will block",
                        DelegationReportFormatter.Short(claimed.Id), capture.FailureReason);
                    capture = capture with { FailureReason = null, Warning = null };
                }
            }
        }

        await using var finalClaim = resumeAfterBaseline ? await _store.BeginAsync(ct) : null;
        if (resumeAfterBaseline && !await ResumeQueuedClaimAsync(claimed, null, ct))
            return DispatchOneResult.NotClaimed;

        if (capture is not null)
        {
            if (capture.FailureReason is not null)
            {
                await FailAsync(claimed, capture.FailureReason, ct);
                await CommitClaimWithoutLaunchAsync(claimed, ct);
                await ReleaseTaskConsumersAsync(claimed);
                return DispatchOneResult.NotClaimed;
            }

            claimed.ProgressBaselineJson = capture.Json;
            if (capture.Warning is not null)
                (repairWarnings ??= []).Add(capture.Warning);
        }

        if (repairWarnings is { Count: > 0 })
        {
            foreach (var detail in repairWarnings)
            {
                _store.Tasks.AddTaskEvent(new AgentTaskEvent
                {
                    Id = Guid.NewGuid(),
                    AgentTaskId = claimed.Id,
                    Type = AgentTaskEventType.Warning,
                    Detail = detail,
                    At = now,
                });
            }
        }

        // CARD-0645: the launch policy refuses BEFORE remote prep, so a refused task never pushes
        // its branch or leaves a mirror on the runner. cardStart is false: a card-bound delegated
        // task is not a card start (its session has no CardId and runs in the task worktree); the
        // card-start refusal belongs to a standing agent's card spawn (AgentControlService).
        var (agent, freshAgent) = await AntiphonTrace.Run("dispatch.resolve-agent", () => ResolveAgentAsync(claimed, now, ct));
        if (_phoneHome?.IsRunnerBound(agent) == true)
        {
            _phoneHome.RefuseUnsupportedStart(
                agent,
                cardStart: false,
                delegatedTask: true,
                worktree: claimed.Workspace == WorkspaceMode.Worktree,
                sourceLanding: claimed.SourceLandingOperationId is not null,
                onAgent: false,
                backend: agent.SessionBackend,
                kind: program.Kind,
                customWrapper: null,
                remoteControl: false);
        }

        // CARD-0604 D-15. A runner-bound task needs three things before a session exists: the
        // runner must actually be connected, the branch must be on origin, and the runner must
        // hold a mirror of it at that exact commit. Any of those failing leaves the task QUEUED
        // - never a silent fall back to a local launch, which would run the work on the desktop
        // under a task the operator routed elsewhere.
        string? remoteCwd = null;
        if (claimed.RunnerId is { Length: > 0 } remoteRunner)
        {
            // CARD-0633 D-5: the push and mirror are network work and never run inside this
            // transaction (a silent runner held the row lock and the serial tick for the whole
            // mirror budget, CARD-0629). Commit the claim with the task still Queued - the desktop
            // worktree is recorded exactly once - and hand the network work to the preparer.
            // CARD-0727 D-7 / CARD-0750: a refusal at the second new-work check must never
            // start prep. The warning insert needs the task row, so release the claim first.
            var (prepared, warning) = PrepareRemoteWorkspace(claimed, remoteRunner);
            if (warning is not null)
            {
                await AbandonClaimAsync(claimed, ct);
                await RemoteWarnAsync(claimed, now, warning, ct);
                return DispatchOneResult.NotClaimed;
            }

            if (prepared is null && claimed.RemoteWorktreePath is null && claimed.SourceLandingOperationId is null
                && _remotePrep is not null && _remoteWorkspace is not null)
            {
                claimed.ConcurrencyToken = Guid.NewGuid();
                await _store.SaveAsync(ct);
                await _store.CommitCurrentAsync(ct);
                _leaseWaiters?.Clear(claimed.Id);
                if (repositoryLease is not null) await repositoryLease.DisposeAsync();
                _remotePrep.TryBegin(claimed.Id, claimed.RunnerId);
                return DispatchOneResult.HeldForRemotePrep;
            }

            if (prepared is null)
            {
                await AbandonClaimAsync(claimed, ct);
                return DispatchOneResult.NotClaimed;
            }

            remoteCwd = prepared;
        }
        else if (WindowsSlotCheckout.IsPending(claimed.WorktreePath))
        {
            // CARD-2140 S2: a direct task admitted to a desktop slot has no checkout until the direct runner
            // leases one. Commit the claim Queued and hand the push and lease to the preparer; never launch
            // in the sentinel. The recorded slot path replaces it and a later tick launches there.
            if (_remotePrep is null || _remoteWorkspace is null)
            {
                await AbandonClaimAsync(claimed, ct);
                return DispatchOneResult.NotClaimed;
            }
            claimed.ConcurrencyToken = Guid.NewGuid();
            await _store.SaveAsync(ct);
            await _store.CommitCurrentAsync(ct);
            _leaseWaiters?.Clear(claimed.Id);
            if (repositoryLease is not null) await repositoryLease.DisposeAsync();
            _remotePrep.TryBegin(claimed.Id, RunnerPlatformWire.DesktopId);
            return DispatchOneResult.HeldForRemotePrep;
        }

        // A pool delegate's environment is fixed for the life of its process. Record the task
        // scope at every cold launch (including a deliberate relaunch of an existing pool row),
        // so the warm-pool predicate can never hand that process work from another scope.
        // Pool delegates have no board-derived scope: null is intentionally global-only.
        // CARD-0260: the inherited-env snapshot is the other half of that honesty — a warm
        // process retains whatever LLM routing it launched with.
        // CARD-0167 S3 repair (Review e4b591eb D1): so is the provider-endpoint projection. The
        // warm-pool predicate compares the row's stamp, never a re-read of the current map, with
        // what a later task would launch with, so an endpoint set, cleared or changed after this
        // launch means a fresh process. Repair 2 (Review 6c08cd4b R1): the stamp is written by
        // BuildLaunchSpecAsync from the very map read the spec is built from, so a claim-time read
        // and the post-commit spec read can no longer disagree. Until that spec exists the row is
        // stamped unknown and matches nothing.
        if (agent.IsPoolDelegate)
        {
            agent.PoolProjectId = claimed.ProjectId;
            agent.LaunchEnvJson = string.IsNullOrWhiteSpace(claimed.InheritedLaunchEnvJson)
                ? "{}"
                : claimed.InheritedLaunchEnvJson;
            agent.PoolProviderProjectionJson = ProviderEndpointLayers.UnknownPoolProjection;
            agent.PoolClaudeEffort = null;
        }

        var cwd = WorkspacePath.DesktopLaunchDirectory(claimed);
        var session = new AgentSession
        {
            Id = Guid.NewGuid(),
            CardId = null,
            WorktreeId = null,
            DefinitionName = program.DefinitionName,
            // The program the pre-flight resolved, not a constant. This one assignment is what
            // makes every downstream reader — the brief's spill gate, the launch args, delivery,
            // the tailer — agree about whose composer is on the other end (CARD-0084 S3).
            AgentKind = program.Kind,
            // CARD-0160: snapshot from the resolved agent (pool delegate or standing).
            SessionBackend = agent.SessionBackend,
            Status = SessionStatus.Starting,
            // CARD-0490 D-8's split, kept by CARD-0604 D-15: Cwd stays the DESKTOP worktree, which
            // is what every landing, retirement and residue reader wants, and RunnerCwd is the
            // mirror the session actually runs in.
            Cwd = cwd,
            Cols = _settings.DefaultCols,
            Rows = _settings.DefaultRows,
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now,
            RunnerId = remoteCwd is null ? null : claimed.RunnerId,
            RunnerStoreId = remoteCwd is null ? null : _runners?.GetLiveStoreId(claimed.RunnerId),
            RunnerCwd = remoteCwd,
        };
        // G-20: the runner binding is all-or-none and is committed with the session row, before
        // the launch. A session launched on a runner whose owner row was never written is one
        // nobody can reconnect to, kill, or read a transcript from.
        if (remoteCwd is not null && session.RunnerStoreId is null)
        {
            await AbandonClaimAsync(claimed, ct);
            await RemoteWarnAsync(claimed, now,
                $"Runner '{claimed.RunnerId}' has no live store identity; the task stays Queued.", ct);
            return DispatchOneResult.NotClaimed;
        }

        // CARD-1471: a fresh pool agent is tracked only here, beside its session, once remote
        // preparation has a mirror. The preparation-only commit above (HeldForRemotePrep) never
        // persists an unbound agent, so the ready claim inserts the one row this save binds, and
        // every rollback/Clear path below drops the agent together with the session.
        if (freshAgent)
            _store.Add(agent);
        _store.Add(session);

        global::Antiphon.SessionRunner.Contracts.VerificationExecutionBinding? verificationBinding = null;
        if (claimed.SourceLandingOperationId is not null)
        {
            try
            {
                verificationBinding = await _verification!.ReserveAsync(claimed, session, ct);
            }
            catch (RunnerLaunchDeferredException)
            {
                // CARD-2463: nothing has launched. Snapshot creation recovers its own completed
                // creation, so the next claim reuses what this one cut.
                await AbandonClaimAsync(claimed, ct);
                return DispatchOneResult.HeldOnRunnerRead;
            }
        }

        claimed.AgentId = agent.Id;
        // Snapshotted, not joined: the ephemeral agent row is deleted when the task settles, and
        // the board must keep naming who ran the work.
        claimed.AgentName = agent.Name;
        claimed.AgentSessionId = session.Id;
        if (await ExpireClaimedOptionalWorkAsync(claimed, ct))
        {
            await AbandonClaimAsync(claimed, ct);
            // Rollback released the claim. A competing dispatcher may now own it, so the
            // recovery cancellation must be conditional again rather than saving a stale row.
            var expiredAt = UtcNow();
            var expiryToken = Guid.NewGuid();
            var canceled = await _store.CancelExpiredOptionalWorkAsync(claimed.Id, expiredAt, expiryToken, ct);
            // CARD-0664 D-2: the admission committed on its own scope and survived the rollback. Release
            // only when this cancel won; a competing dispatcher that owns the task keeps its rows.
            if (canceled > 0)
                await ReleaseTaskConsumersAsync(claimed);
            return DispatchOneResult.NotClaimed;
        }

        IReadOnlyList<Guid> capturedIntents = [];
        AgentTaskEvent finalDispatch;
        string shippedModel;
        var launch = LaunchCommit.Committed;
        try
        {
            // An existing agent is locked before the parallel key. A fresh insert has no row yet.
            if (!freshAgent)
                await LockPhysicalAgentAsync(agent.Id, ct);
            if (await RefuseParallelAsync(claimed, ct))
                return await FinishParallelHoldAsync(claimed, ct);
            claimed.Status = AgentTaskStatus.Dispatched;
            claimed.DispatchedAt = now;
            await ResolveCeilingAsync(claimed, ct);
            claimed.ConcurrencyToken = Guid.NewGuid();
            ArmFirstCheck(claimed, now);

            agent.PersistentSessionId = session.Id.ToString("D");
            agent.Status = AgentStatus.Running;
            agent.UpdatedAt = now;

            shippedModel = ShippedModelDisplay(claimed, agent, program);
            finalDispatch = new AgentTaskEvent
            {
                Id = Guid.NewGuid(),
                AgentTaskId = claimed.Id,
                AgentSessionId = session.Id,
                Type = AgentTaskEventType.Dispatched,
                ModelLevel = claimed.ModelLevel,
                Detail = $"Dispatched to agent '{agent.Name}' "
                    + $"({shippedModel}) in {claimed.WorkingDirectory}",
                At = now,
            };
            _store.Tasks.AddTaskEvent(finalDispatch);

            if (claimed.Workspace == WorkspaceMode.Worktree && claimed.SourceLandingOperationId is null)
            {
                if (_dispatchWarnings is null)
                    throw new InvalidOperationException("DispatchBaseWarningIntentService is required to persist dispatch-base warnings.");
                checkoutEvent ??= await _store.FindPendingCheckoutWarningsAsync(claimed.Id, ct);
                if (checkoutEvent?.InputBody is { } pending)
                {
                    // The task lock serializes consumers. A rolled-back launch leaves the drafts
                    // for the next claim, while a later retry of a launched task sees none.
                    var drafts = JsonSerializer.Deserialize<DispatchWarningDraft[]>(pending)!;
                    capturedIntents = await _dispatchWarnings.CaptureAsync(claimed, finalDispatch, drafts, ct);
                    checkoutEvent.InputBody = null;
                }
            }

            if (_landBoundary is not null)
                await _landBoundary.ReachedAsync("dispatch-warning-claim-before-commit", claimed.Id, finalDispatch.Id, ct);

            if (claimed.ReleasedSeatAnswerId is not null)
            {
                var resumeSessionId = session.Id;
                await _store.StampParkResumeSessionAsync(
                    claimed.Id, claimed.Attempt - 1, claimed.ReleasedSeatAnswerReleaseId, resumeSessionId, ct);
            }

            await _store.SaveAsync(ct);
            launch = await ConsumeAndCommitLaunchAsync(claimed, session.Id, ct);
            if (launch == LaunchCommit.Refused)
                return DispatchOneResult.NotClaimed;
        }
        catch
        {
            await RollBackFailedLaunchAsync(claimed, ct);
            throw;
        }

        if (candidate is not null)
            candidate.ClaimCommitted = true;
        if (launch == LaunchCommit.LostAck)
        {
            if (candidate is not null)
                candidate.LaunchAccepted = true;
            _leaseWaiters?.Clear(claimed.Id);
            if (repositoryLease is not null) await repositoryLease.DisposeAsync();
            return DispatchOneResult.Dispatched;
        }

        _leaseWaiters?.Clear(claimed.Id);
        if (repositoryLease is not null) await repositoryLease.DisposeAsync();
        if (_landBoundary is not null)
            await _landBoundary.ReachedAsync("dispatch-warning-claim-committed", claimed.Id, finalDispatch.Id, ct);

        // After the commit, so a pinned agent's attachments are read from a settled view. A fresh
        // pool delegate has none — its row was created moments ago in this same transaction — so
        // this is a lookup that costs nothing in the common case and is the whole point in the
        // pinned one (CARD-0058 slice 6).
        var attachedBundleKeys = await AgentBundleAttachments.LoadAsync(_store.Bundles, agent.Id, _logger, ct);
        var spec = await FinishDispatchedLaunchSpecAsync(
            claimed, agent, session, program, attachedBundleKeys, verificationBinding, remoteCwd,
            $"task {DelegationReportFormatter.Short(claimed.Id)} on agent '{agent.Name}'",
            ct);
        // CARD-1153 D-1: this invocation allocated the session id above and the claim has
        // committed; no launch sink has been called yet. A released-seat resume is not a cold
        // start and never prepares. Preparation is never a launch gate.
        if (claimed.ReleasedSeatAnswerId is null)
            await PrepareAbsenceEvidenceAsync(claimed, session, ct);
        try
        {
            if (_taskLaunchSink is not null)
                _taskLaunchSink.Enqueue(session.Id, agent.Id, session.StartedAt, spec);
            else
                _launchQueue.EnqueueInteractiveSession(session.Id, agent.Id, session.StartedAt, spec, remoteControlName: null, notes: null);
            if (candidate is not null)
                candidate.LaunchAccepted = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The claim and Starting session already committed. Preserve them for the same
            // interrupted-launch recovery used after a restart, and still persist the brief.
            _logger.LogWarning(ex, "Task {ShortId}: launch enqueue refused after the committed claim",
                DelegationReportFormatter.Short(claimed.Id));
            _store.Tasks.AddTaskEvent(new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = claimed.Id, Type = AgentTaskEventType.Warning,
                Detail = $"launch enqueue refused after the committed claim: {ex.Message}; the Starting session awaits interrupted-launch recovery",
                At = UtcNow(),
            });
            await _store.SaveAsync(ct);
        }
        await MaybeWarnOrchestratorWorkspaceAsync(claimed, agent, session.Id, ct);

        // The brief goes through the message QUEUE, never straight to the pty: that is the only path
        // that normalises line endings, wraps in a bracketed paste, and submits with a separate CR.
        // A raw multi-line write fragments into several turns (documented live miss).
        // session.AgentKind, not a constant: whose composer this brief is typed into decides whether
        // it may be typed at all (CARD-0084 S1). It is ClaudeCode on every spawn today; reading it
        // off the session is what makes a Grok delegate spill instead of arriving run-on.
        if (spec.GrokRulesPayload is null)
        {
        try
        {
            if (claimed.ReleasedSeatAnswerId is not null && claimed.ReleasedSeatAnswerTargetAttempt == claimed.Attempt)
                await EnqueueReleasedSeatAnswerBriefAsync(claimed, session, ct);
            else
                await EnsureLaunchBriefAsync(claimed, session.Id, session.StartedAt, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // CARD-1679 D-1: a timeout is a TaskCanceledException too; only the dispatcher's own
            // token means shutdown. The claim and the launch have committed, so nothing here fails the task.
            // The message row is persisted BEFORE the queue probes the runner for liveness, so a
            // runner that is briefly unreachable has not lost the brief — it delivers when the
            // session comes up. Failing the task here would turn a transient transport blip into a
            // permanent death for every task dispatched during it.
            _logger.LogWarning(
                ex, "Task {ShortId}: the brief is queued but could not be delivered yet",
                DelegationReportFormatter.Short(claimed.Id));
        }

        }

        await _eventBus.PublishToAllAsync(
            "AgentTaskChanged", new { taskId = claimed.Id, rootId = claimed.RootTaskId }, ct);
        _logger.LogInformation(
            "Dispatched task {ShortId} ({Kind}/{Role} at {Alias}) to session {SessionId} in {Dir}",
            DelegationReportFormatter.Short(claimed.Id), claimed.Kind, claimed.Role,
            shippedModel, session.Id, claimed.WorkingDirectory);

        if (_landBoundary is not null)
            await _landBoundary.ReachedAsync("dispatch-warning-after-dispatch", claimed.Id, finalDispatch.Id, ct);

        if (capturedIntents.Count > 0 && _scopeFactory is not null)
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var materializer = scope.ServiceProvider.GetRequiredService<DispatchBaseWarningIntentService>();
                foreach (var intentId in capturedIntents)
                    await materializer.MaterializeAsync(intentId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(
                    ex,
                    "Task {ShortId}: dispatch-base warning materialization will retry via the hosted scan",
                    DelegationReportFormatter.Short(claimed.Id));
            }
        }

        return DispatchOneResult.Dispatched;
    }

    private static string FormatWorktreeCreatedDetail(AgentTask claimed, bool armed)
    {
        var merge = claimed.MergeTargetRef is { } t
            ? $" (merges into {t})"
            : " (no merge target — branch left for review)";
        var from = claimed.WorktreeBaseSource == WorktreeBaseSource.Repair
                && claimed.WorktreeBaseRef is { } repairRef
                && claimed.RepairSourceTaskId is Guid owner
            ? $" from {repairRef} (repair of {DelegationReportFormatter.Short(owner)})"
            : claimed.WorktreeBaseSource == WorktreeBaseSource.CardCurrent
                && claimed.WorktreeBaseTaskId is Guid sourceId
                && claimed.WorktreeBaseSha is { } sourceSha
                ? $" from task {DelegationReportFormatter.Short(sourceId)} on {claimed.WorktreeBaseBranch} @ {sourceSha}"
            : claimed.WorktreeBaseRef is { } baseRef
                ? $" from {baseRef} ({claimed.WorktreeBaseSource})"
                : "";
        var hook = armed ? "; PreToolUse deny hook armed — direct edits are refused" : "";
        return claimed.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly
            ? $"Ref-only branch planned on {claimed.WorktreeBranch}{from}{merge}; no desktop checkout"
            : $"Worktree created at {claimed.WorktreePath} on {claimed.WorktreeBranch}{from}{merge}{hook}";
    }

    private static string? DescribeBasePreviewChange(string? previewJson, CardWorktreeBaseSelection actual)
    {
        if (previewJson is null) return null;
        try
        {
            using var document = JsonDocument.Parse(previewJson);
            var before = document.RootElement.GetProperty("decision");
            var oldDecision = (CardWorktreeBaseDecision)before.GetProperty("Decision").GetInt32();
            var oldSha = before.GetProperty("SourceSha").ValueKind == JsonValueKind.String
                ? before.GetProperty("SourceSha").GetString() : null;
            if (oldDecision == actual.Decision && string.Equals(oldSha, actual.SourceSha, StringComparison.OrdinalIgnoreCase))
                return null;
            return $"Worktree base changed after create preview: {oldDecision} {oldSha ?? "target"} -> "
                + $"{actual.Decision} {actual.SourceSha ?? actual.FallbackRef} ({actual.Reason ?? "Git/card state changed"}).";
        }
        catch (JsonException) { return "Worktree base preview could not be compared with launch; inspect task provenance."; }
    }

    private static (Guid Id, string Sha)? PreviewedCardSource(string? previewJson)
    {
        if (previewJson is null) return null;
        try
        {
            using var document = JsonDocument.Parse(previewJson);
            var decision = document.RootElement.GetProperty("decision");
            if ((CardWorktreeBaseDecision)decision.GetProperty("Decision").GetInt32()
                != CardWorktreeBaseDecision.Continue) return null;
            var id = decision.GetProperty("SourceTaskId").GetGuid();
            var sha = decision.GetProperty("SourceSha").GetString();
            return sha is null ? null : (id, sha);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        { return null; }
    }

    private static List<DispatchWarningDraft> BuildDispatchWarningDrafts(
        AgentTask claimed, SiblingBaseGuard? observation, WorktreeBaseDecision? decision,
        string? previewChangeWarning = null, IReadOnlyList<string>? baseSelectionWarnings = null)
    {
        var drafts = new List<DispatchWarningDraft>();
        if (previewChangeWarning is not null)
            drafts.Add(new DispatchWarningDraft("worktree-base-preview-changed", previewChangeWarning));
        if (baseSelectionWarnings is not null)
            for (var i = 0; i < baseSelectionWarnings.Count; i++)
                drafts.Add(new DispatchWarningDraft($"worktree-base-inspection-{i}", baseSelectionWarnings[i]));
        if (observation is not null)
        {
            if (observation.Reason is not null || observation.OmittedCandidates > 0)
                drafts.Add(new DispatchWarningDraft("sibling-inspection-incomplete",
                    $"Same-card warning inspection incomplete: {observation.Reason}; {observation.RawRows} raw, {observation.ExpensiveCandidates} candidates, {observation.InspectedCandidates} inspected, {observation.OmittedCandidates} omitted, {observation.GitCommands} commands."));
            foreach (var sibling in observation.Warnings)
            {
                drafts.Add(new DispatchWarningDraft(
                    DispatchBaseNotificationPayload.SiblingKey(sibling.TaskId),
                    sibling.WarningDetail(claimed.Id)));
            }

            if (observation.ObservedBaseRef is { } observed
                && claimed.WorktreeBaseRef is { } actual
                && !string.Equals(observed, actual, StringComparison.Ordinal))
            {
                drafts.Add(new DispatchWarningDraft(
                    DispatchBaseNotificationPayload.MismatchKey,
                    DispatchBaseNotificationPayload.MismatchDetail(
                        observed, actual, claimed.WorktreeBaseSource)));
            }
        }

        if (decision is { NewlyRecorded: true, Resolved.UnresolvedDefault: { } failed })
        {
            drafts.Add(new DispatchWarningDraft(
                DispatchBaseNotificationPayload.DefaultUnresolvedKey,
                DispatchBaseNotificationPayload.DefaultUnresolvedDetail(failed)));
        }

        return drafts;
    }

    /// <summary>
    /// CARD-0640. The spec both a first dispatch and a boot-wedge relaunch enqueue: the task's
    /// verification binding, profile-less key resolution, phone-home projection, and the Windows
    /// Grok argv guard. A relaunch that stops after <see cref="BuildLaunchSpecAsync"/> drops the
    /// binding and skips the guard.
    /// </summary>
    private async Task<AgentLaunchSpec> FinishDispatchedLaunchSpecAsync(
        AgentTask task,
        Agent agent,
        AgentSession session,
        DelegateProgram program,
        IReadOnlyList<string>? attachedBundleKeys,
        VerificationExecutionBinding? verificationBinding,
        string? remoteCwd,
        string resolveSubject,
        CancellationToken ct)
    {
        if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
        {
            var context = await new TaskWorkspaceContextResolver(_store.Tasks.TaskWorkspaceContexts, _store.UnitOfWork, _store.RowLocks).ResolveCurrentAsync(task, ct);
            if (!RefOnlyCommittedSource.BaselineMatches(task, context, TaskProgressJson.TryReadBaseline(task.ProgressBaselineJson))
                || string.IsNullOrWhiteSpace(remoteCwd) || remoteCwd != task.RemoteWorktreePath
                || session.RunnerCwd != remoteCwd || session.RunnerId != task.RunnerId
                || session.RunnerStoreId is null || session.RunnerStoreId == Guid.Empty
                || _runners?.GetLiveStoreId(task.RunnerId) != session.RunnerStoreId)
                throw new ConflictException("ref_only_execution_binding_required");
        }
        var spec = await BuildLaunchSpecAsync(task, agent, session, program, attachedBundleKeys, ct);
        spec = spec with { VerificationBinding = verificationBinding };
        // CARD-0115 S2 — this is the bottom-level path a pool delegate takes. The task's recorded
        // project scope wins; a task without one falls back to its pinned standing agent's board.
        // A pool delegate has neither a board nor a path-derived fallback: no trustworthy scope
        // means global-only resolution. The profile path already resolved keys inside
        // AgentLaunchResolution (CARD-0140 D5), so running this again would double-substitute.
        if (program.ProfileId is null && _apiKeyEnvResolver is not null)
        {
            var projectId = task.ProjectId
                ?? await _apiKeyEnvResolver.ResolveProjectIdAsync(agent.BoardId, ct);
            spec = await _apiKeyEnvResolver.ResolveSpecAsync(spec, projectId, resolveSubject, ct);
        }

        if (_phoneHome?.IsRunnerBound(agent) == true)
            spec = _phoneHome.Project(spec, agent, remoteCwd);
        spec = spec with { RequiredPlatform = WireRequiredPlatform(task.RequiredPlatform) };
        GrokLaunchArgs.EnsureWindowsRulesArgv(
            spec.Args, session.AgentKind, session.SessionBackend, spec.Env, $"Session {session.Id}");

        // Queued tasks survive a server restart, but the one-shot RawTokens cache does not.
        // A boot-wedge replacement also starts a fresh process after the original consumed it.
        // Repair only at this fresh-launch boundary: attaching or reusing a live session must
        // retain its existing credential. Persist the replacement hash before any launch sink
        // can observe the spec; a failed save must never launch an unauthenticated worker.
        if (!spec.Env.TryGetValue("ANTIPHON_TASK_TOKEN", out var launchToken)
            || string.IsNullOrWhiteSpace(launchToken)
            || AgentTaskService.HashToken(launchToken) != task.TokenHash)
        {
            var (token, hash) = AgentTaskService.NewToken();
            task.TokenHash = hash;
            await _store.SaveAsync(ct);
            spec = spec with
            {
                Env = new Dictionary<string, string>(spec.Env, StringComparer.Ordinal)
                {
                    ["ANTIPHON_TASK_TOKEN"] = token,
                },
            };
        }
        return spec;
    }

    private static string? WireRequiredPlatform(RequiredPlatform platform) => platform switch
    {
        RequiredPlatform.Windows => RunnerPlatformWire.Windows,
        RequiredPlatform.Linux => RunnerPlatformWire.Linux,
        _ => null,
    };

    /// <summary>
    /// Null when the frozen requirement can launch. Block is a known opposite platform.
    /// Hold is missing evidence, an unrecovered runner, or a runner that no longer advertises
    /// the enforcement feature.
    /// </summary>
    private async Task<(bool Block, string Detail)?> ClassifyRequiredPlatformAsync(
        AgentTask task, string? runnerId, CancellationToken ct)
    {
        if (task.RequiredPlatform == RequiredPlatform.Any || _runners is null)
            return null;
        RunnerDescriptor? described;
        try
        {
            described = await _runners.DescribeAsync(
                string.IsNullOrWhiteSpace(runnerId) ? null : runnerId, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Platform revalidation failed for task {ShortId}", DelegationReportFormatter.Short(task.Id));
            return (false, $"runner platform evidence for {task.RequiredPlatform} is not current");
        }

        var want = task.RequiredPlatform == RequiredPlatform.Windows
            ? RunnerPlatformWire.Windows
            : RunnerPlatformWire.Linux;
        var observed = RunnerPlatformWire.Normalize(described?.Platform);
        var name = RunnerRequestIntent.DisplayRunnerId(runnerId);
        if (observed is not null && !string.Equals(observed, want, StringComparison.Ordinal))
            return (true, $"runner_platform_mismatch: runner '{name}' is {observed} and cannot run a {task.RequiredPlatform} task.");
        if (observed is null || described is not { DispatchEligible: true })
            return (false, $"runner platform evidence for {task.RequiredPlatform} is not current on '{name}'");
        if (task.AgentSessionId is null
            && described.Capabilities?.Features?.Contains(RunnerPlatformWire.Feature) != true)
            return (false, $"runner '{name}' does not advertise {RunnerPlatformWire.Feature}");
        return null;
    }

    internal const string BootWedgeFailedReason =
        "boot prompt could not be delivered; no submission was confirmed within either submit window; "
        + "relaunched once and wedged again.";

    /// <summary>
    /// CARD-0299 S2. Spawn a fresh session for the same agent, re-enqueue the brief, restamp
    /// DispatchedAt so the 10-minute watchdog measures the relaunch. Does not Fail the task
    /// and does not delete the pool agent.
    /// </summary>
    internal Task RelaunchWedgedAsync(Guid taskId, Guid oldSessionId, CancellationToken ct, string cause = "boot-wedge") =>
        TryRelaunchAsync(taskId, oldSessionId, cause, null, ct);

    private async Task<bool> TryRelaunchAsync(
        Guid taskId, Guid oldSessionId, string cause, DeadSessionSnapshotRow? grokStart, CancellationToken ct)
    {
        var task = await _store.Tasks.FindTaskTrackedAsync(taskId, ct);
        if (task is null)
            return false;

        if (task.AgentId is not Guid agentId)
        {
            _logger.LogWarning(
                "Task {ShortId}: boot-wedge relaunch skipped — no agent on the task",
                DelegationReportFormatter.Short(task.Id));
            return false;
        }

        var agent = await _store.Tasks.FindAgentTrackedAsync(agentId, ct);
        if (agent is null)
        {
            _logger.LogWarning(
                "Task {ShortId}: boot-wedge relaunch skipped — agent {AgentId} is gone",
                DelegationReportFormatter.Short(task.Id), agentId);
            return false;
        }

        var now = UtcNow();
        DelegateProgram? program = null;
        try
        {
            program = await ResolveDelegateProgramAsync(task, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (grokStart is not null)
            {
                _logger.LogWarning(ex, "Could not resolve Grok for task {TaskId} after its startup deadline", taskId);
                return false;
            }
            _logger.LogWarning(
                ex, "Task {ShortId}: boot-wedge relaunch could not resolve a launch program; "
                + "the new session is still attached so the brief can be re-queued",
                DelegationReportFormatter.Short(task.Id));
        }

        var cwd = WorkspacePath.DesktopLaunchDirectory(task);
        // CARD-0312 S4: the relaunch is no longer Codex-only, so the last-resort definition name
        // is the OLD session's rather than the literal "codex" — a Grok relaunch that could not
        // resolve a program must not come back wearing Codex's name. Where the program resolves
        // (every production path) this changes nothing.
        // Review be0f8640: a runner-bound task's relaunch stays on its runner. The binding is the
        // old session's, all-or-none, exactly as dispatch committed it (G-20); a relaunch that
        // dropped it would re-run the brief on the desktop under a task routed to server2.
        var previous = await _store.ReadPreviousSessionBindingAsync(oldSessionId, ct);
        try
        {
            if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
            {
                var context = await new TaskWorkspaceContextResolver(_store.Tasks.TaskWorkspaceContexts, _store.UnitOfWork, _store.RowLocks).RequireRemoteExecutionAsync(task, ct);
                if (task.AgentSessionId != oldSessionId || previous is null
                    || previous.RunnerId != task.RunnerId || previous.RunnerCwd != context.ExecutionDirectory
                    || previous.RunnerStoreId is null || previous.RunnerStoreId == Guid.Empty
                    || _runners?.GetLiveStoreId(task.RunnerId) != previous.RunnerStoreId
                    || !RefOnlyCommittedSource.BaselineMatches(task, context,
                        TaskProgressJson.TryReadBaseline(task.ProgressBaselineJson)))
                    throw new ConflictException("ref_only_execution_binding_required");
            }
        }
        catch (ConflictException ex) when (grokStart is not null)
        {
            _logger.LogWarning(ex, "Task {TaskId} cannot replace the Grok launch without its remote workspace", taskId);
            return false;
        }
        if (grokStart is not null && (program?.Kind != AgentKind.Grok || previous is null))
            return false;
        var previousDefinition = previous?.DefinitionName;
        var session = new AgentSession
        {
            Id = Guid.NewGuid(),
            CardId = null,
            WorktreeId = null,
            DefinitionName = program?.DefinitionName
                ?? (string.IsNullOrWhiteSpace(previousDefinition) ? "codex" : previousDefinition),
            AgentKind = program?.Kind ?? task.AgentKind,
            SessionBackend = agent.SessionBackend,
            Status = SessionStatus.Starting,
            Cwd = cwd,
            Cols = _settings.DefaultCols,
            Rows = _settings.DefaultRows,
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now,
            RunnerId = previous?.RunnerId,
            RunnerStoreId = previous?.RunnerStoreId,
            RunnerCwd = previous?.RunnerCwd,
        };
        var limit = grokStart is null ? Math.Max(1, _settings.BootWedgeRelaunchLimit) : 1;
        // CARD-0640. Commit the new session with the same reservation the first dispatch makes,
        // before any spec is built. An unresolved earlier execution must not launch unbound.
        VerificationExecutionBinding? verificationBinding = null;
        await using (var transaction = await _store.BeginAsync(ct))
        {
            if (grokStart is not null && !await CanReplaceGrokStartAsync(task, agentId, grokStart, ct))
                return false;
            try
            {
                if (program is not null && task.SourceLandingOperationId is not null)
                {
                    if (_verification is null
                        || task.VerificationCleanupSealJson is not null
                        || task.Workspace != WorkspaceMode.Worktree)
                        throw new ConflictException("verification_dispatch_requires_fresh_unsealed_reservation");
                    verificationBinding = await _verification.ReserveAsync(task, session, ct);
                }

                _store.Add(session);
                task.AgentSessionId = session.Id;
                task.DispatchedAt = now;
                await ResolveCeilingAsync(task, ct);
                task.BootWedgeRelaunchCount++;
                task.ConcurrencyToken = Guid.NewGuid();
                agent.PersistentSessionId = session.Id.ToString("D");
                agent.Status = AgentStatus.Running;
                agent.UpdatedAt = now;
                // CARD-0167: only the new process's own spec can stamp its provider projection.
                if (agent.IsPoolDelegate)
                {
                    agent.PoolProviderProjectionJson = ProviderEndpointLayers.UnknownPoolProjection;
                    agent.PoolClaudeEffort = null;
                }
                _store.Tasks.AddTaskEvent(new AgentTaskEvent
                {
                    Id = Guid.NewGuid(),
                    AgentTaskId = task.Id,
                    Type = AgentTaskEventType.Warning,
                    Detail = $"{cause} relaunch {task.BootWedgeRelaunchCount}/{limit}",
                    At = now,
                });
                await _store.SaveAsync(ct);
                await transaction.CommitAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Refused reservations have not staged a session or changed the task. Keep
                // the tracked old dispatch so the sweep can settle its original failure.
                if (grokStart is not null && task.AgentSessionId == oldSessionId
                    && ex is ConflictException or RunnerLaunchDeferredException)
                {
                    _logger.LogWarning(ex, "Task {TaskId} cannot reserve a replacement Grok launch", taskId);
                    return false;
                }
                await transaction.RollbackAsync(CancellationToken.None);
                _store.Discard();
                // CARD-2463 Review f6f28f14 D-1: a custody read the server's own limiter refused is
                // refused here the same way. Nothing launched; the old session stays attached, so
                // the dead-session path still bounds the task (the outcome before CARD-2463).
                if (ex is ConflictException or RunnerLaunchDeferredException)
                {
                    _logger.LogWarning(
                        ex, "Task {ShortId}: boot-wedge relaunch refused an unbound session {SessionId}",
                        DelegationReportFormatter.Short(task.Id), session.Id);
                    // The rollback also discarded the relaunch event, so record why the old
                    // session stays attached; its later dead-session failure is otherwise unexplained.
                    _store.Tasks.AddTaskEvent(new AgentTaskEvent
                    {
                        Id = Guid.NewGuid(),
                        AgentTaskId = task.Id,
                        Type = AgentTaskEventType.Warning,
                        Detail = $"{cause} relaunch refused: {ex.Message}",
                        At = now,
                    });
                    await _store.SaveAsync(ct);
                    return true;
                }

                throw;
            }
        }

        var deferRulesBrief = false;
        if (program is { } resolved)
        {
            try
            {
                var attachedBundleKeys = await AgentBundleAttachments.LoadAsync(_store.Bundles, agent.Id, _logger, ct);
                var spec = await FinishDispatchedLaunchSpecAsync(
                    task, agent, session, resolved, attachedBundleKeys, verificationBinding, session.RunnerCwd,
                    $"task {DelegationReportFormatter.Short(task.Id)} {cause} relaunch on agent '{agent.Name}'",
                    ct);
                deferRulesBrief = spec.GrokRulesPayload is not null;
                if (_taskLaunchSink is not null)
                    _taskLaunchSink.Enqueue(session.Id, agent.Id, session.StartedAt, spec);
                else
                    _launchQueue.EnqueueInteractiveSession(session.Id, agent.Id, session.StartedAt, spec, remoteControlName: null, notes: null);
                await MaybeWarnOrchestratorWorkspaceAsync(task, agent, session.Id, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(
                    ex, "Task {ShortId}: boot-wedge relaunch could not start session {SessionId}",
                    DelegationReportFormatter.Short(task.Id), session.Id);
                // A committed Starting row belongs to interrupted-launch recovery. Never
                // bypass the rules barrier because spec construction or enqueue failed.
                if (grokStart is not null) return true;
            }
        }

        if (deferRulesBrief) return true;
        try
        {
            if (task.ReleasedSeatAnswerId is not null && task.ReleasedSeatAnswerTargetAttempt == task.Attempt)
                await EnqueueReleasedSeatAnswerBriefAsync(task, session, ct);
            else
                await EnsureLaunchBriefAsync(task, session.Id, session.StartedAt, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // CARD-1679 D-1: as on the fresh launch, a timeout is not shutdown.
            _logger.LogWarning(
                ex, "Task {ShortId}: boot-wedge relaunch brief is queued but could not be delivered yet",
                DelegationReportFormatter.Short(task.Id));
        }

        await _eventBus.PublishToAllAsync(
            "AgentTaskChanged", new { taskId = task.Id, rootId = task.RootTaskId }, ct);
        _logger.LogWarning(
            "Task {ShortId}: boot-wedge relaunch {Count}/{Limit} onto session {SessionId} (old {OldSessionId})",
            DelegationReportFormatter.Short(task.Id), task.BootWedgeRelaunchCount, limit,
            session.Id, oldSessionId);
        return true;
    }

    /// <summary>
    /// CARD-0299 S2 at the relaunch limit: Fail the task now (~40 s after dispatch on a double
    /// wedge) instead of waiting out the 10-minute watchdog.
    /// </summary>
    internal async Task FailWedgedAtLimitAsync(Guid taskId, Guid sessionId, CancellationToken ct)
    {
        var task = await _store.Tasks.FindTaskTrackedAsync(taskId, ct);
        if (task?.AgentSessionId != sessionId || task.Status != AgentTaskStatus.Dispatched
            || !await FailAndNotifyAsync(task, BootWedgeFailedReason, "boot-wedge", ct))
            return;
        try
        {
            await _sessions.KillAsync(sessionId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex, "Could not stop boot-wedged session {SessionId} for task {ShortId}",
                sessionId, DelegationReportFormatter.Short(task.Id));
        }
    }

    /// <summary>
    /// Schedule the first check-in on a delegate that has just started running (CARD-0047 §1.2):
    /// <c>NextCheckAt = DispatchedAt + ExpectedDurationMinutes</c>.
    ///
    /// <para>Only for <see cref="AgentTaskReplyTo.Session"/>. A task whose report lands on the board
    /// alone has nobody to deliver a check note to, so arming one would gather facts and throw them
    /// away — <see cref="AgentTask.NextCheckAt"/> stays null and the sweep never sees it.</para>
    ///
    /// <para>This is the ONLY thing <see cref="AgentTask.ExpectedDurationMinutes"/> does. It never
    /// feeds the stall clock, the delivery watchdog, or any status transition: past its expected
    /// duration a task is not late, it has merely reached the point where someone wanted a look.</para>
    /// </summary>
    private void ArmFirstCheck(AgentTask claimed, DateTime dispatchedAt)
    {
        if (!_settings.CheckEnabled || claimed.ReplyTo != AgentTaskReplyTo.Session)
            return;

        // RECURSION GUARD. An interpretation task is created with ReplyTo=None, so the line above
        // already declines it — this one is structural rather than incidental, because a future
        // change that gave interpretations a reply route would otherwise silently arm checks ON
        // checks, and each of those would create another interpretation task, forever.
        if (AgentTaskRoles.IsSpecialist(claimed.Role))
            return;

        var expected = Math.Clamp(claimed.ExpectedDurationMinutes, 1, 1440);
        claimed.NextCheckAt = dispatchedAt.AddMinutes(expected);
        claimed.CheckCount = 0;
    }

    /// <summary>
    /// The brief as it will actually be TYPED. A brief past
    /// <see cref="DelegationSettings.BriefInlineMaxBytes"/> is written to a file and replaced by a
    /// pointer, because handing a body of any size to a pty is how the 2026-08-10 and 2026-08-11
    /// live misses happened: a 5 203-character brief arrived spliced mid-word, and four briefs of
    /// 1 366-2 320 characters arrived as their last chunk alone, losing the head that carried the
    /// task — so the delegate could not tell what it had been asked to do.
    ///
    /// Note this gate is deliberately NOT <see cref="DelegationSettings.ReplyInlineMaxChars"/>: it
    /// was, and every one of those four briefs sat under it. A brief is not a deliverable, so the
    /// ceiling that governs reports is the wrong one to reuse here.
    ///
    /// A failed local spill normally falls back to the API goal. For a writable Merge that
    /// would deliver push instructions without the final-tree checks, so fail before enqueue.
    ///
    /// <para>Static and internal so the gate itself — not a copy of its arithmetic — can be driven
    /// end to end through a real ConPTY into a fake that CLIPS like the real TUI
    /// (<c>DelegationBriefCeilingPtyTests</c>, CARD-0028). A ceiling nobody has watched survive the
    /// transport is a number in a comment.</para>
    ///
    /// <para><paramref name="ceilings"/> is which pty is on the other end (CARD-0037). Null — every
    /// caller that has no <see cref="PtyDeliveryProfile"/>, which is every test that predates it —
    /// means the inbox conhost and the ceilings that shipped with it. The gate is never widened by
    /// omission.</para>
    ///
    /// <para><paramref name="agentKind"/> is whose COMPOSER is on the other end (CARD-0084 S1), a
    /// separate axis from the pseudoconsole. A kind whose composer is not trusted to keep the lines
    /// we type has an inline ceiling of 0, so its brief ALWAYS takes the spill path below and
    /// reaches it as a file with its structure intact, rather than as one run-on line whose paths
    /// and commands have grown the next line's first word. The gate is <b>default-deny — every kind
    /// except ClaudeCode</b> (CARD-0099 S2): measured for Grok, assumed for Codex and anything else
    /// whose composer nobody has put a canary on. Every production call site passes the session's
    /// own kind; the default keeps every test that predates this rendering byte-identical.</para>
    ///
    /// <para><paramref name="runnerCwd"/> is the mirror a runner-bound session actually runs in
    /// (CARD-0647). A spill then names that path and, via <paramref name="stageRemoteSpill"/>,
    /// travels in the Input frame so the runner writes it. The desktop
    /// <see cref="AgentTask.WorkingDirectory"/> is not written: the session cannot see it.</para>
    /// </summary>
    internal static string FitBriefForTyping(
        AgentTask task,
        DelegationSettings settings,
        PtyDeliveryCeilings? ceilings = null,
        ILogger? logger = null,
        AgentKind agentKind = AgentKind.ClaudeCode,
        bool refocus = false,
        string? runnerCwd = null,
        Action<PhoneHomeInputSpill>? stageRemoteSpill = null,
        string? parkedSourceSha = null,
        string? parkedFullRef = null,
        Guid? parkedTranscriptSessionId = null)
    {
        var limits = (ceilings ?? settings.CeilingsFor(PtyBackend.InboxConhost, "no pty profile — assuming the default backend"))
            .ForAgentKind(agentKind);
        if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly && string.IsNullOrWhiteSpace(runnerCwd))
            throw new ConflictException("ref_only_execution_binding_required");
        var brief = DelegationReportFormatter.BuildBrief(
            task, settings, limits.ReplyInlineMaxChars, refocus, parkedSourceSha, parkedFullRef,
            parkedTranscriptSessionId);
        if (SpecialistInputPolicy.Read(task.SpecialistInputPolicyJson) is { } inputPolicy)
        {
            if (!AgentTaskRoles.CarriesFullInlineInput(task.Role) || inputPolicy.TaskId != task.Id || refocus)
                throw new SpecialistInputUnsupportedException("Full-inline input is restricted to the owning Check task.");
            return inputPolicy.Fit(brief, agentKind, limits.Backend);
        }
        // UTF-8 bytes, not string.Length: the read quantum the TUI drops whole is measured in bytes,
        // and an em-dash costs 3 of them (CARD-0027).
        var briefBytes = System.Text.Encoding.UTF8.GetByteCount(brief);
        if (briefBytes <= limits.BriefInlineMaxBytes)
            return brief;

        string? spillPath = null;
        if (!string.IsNullOrWhiteSpace(runnerCwd))
        {
            var relative = ".antiphon/task-" + DelegationReportFormatter.Short(task.Id) + "-brief.md";
            // The runner starts the child in runnerCwd and stages this same relative path there.
            // An absolute cwd can make the pointer itself exceed the inbox write envelope.
            spillPath = relative;
            try
            {
                stageRemoteSpill?.Invoke(new PhoneHomeInputSpill(relative, brief));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning(
                    ex, "Task {ShortId}: could not stage the runner brief spill; the pointer still names the runner path",
                    DelegationReportFormatter.Short(task.Id));
            }
        }
        else
        {
            try
            {
                var absolute = Path.Combine(
                    task.WorkingDirectory,
                    ".antiphon",
                    $"task-{DelegationReportFormatter.Short(task.Id)}-brief.md");
                Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
                File.WriteAllText(absolute, brief);
                spillPath = absolute;
            }
            catch (Exception ex) when (ex is (IOException or UnauthorizedAccessException)
                && !DelegationReportFormatter.RequiresMergePreflight(task))
            {
                logger?.LogWarning(
                    ex, "Task {ShortId}: could not write the brief spill file; pointing at the API instead",
                    DelegationReportFormatter.Short(task.Id));
            }
        }

        logger?.LogInformation(
            "Task {ShortId}: brief is {Bytes:N0} UTF-8 bytes (> {Ceiling:N0} — {Ceilings}); delivering a pointer to {Where}",
            DelegationReportFormatter.Short(task.Id), briefBytes, limits.BriefInlineMaxBytes,
            limits, spillPath ?? "the API");

        return DelegationReportFormatter.BuildBriefPointer(
            task, settings, spillPath, brief.Length, agentKind,
            maxWireBytes: string.IsNullOrWhiteSpace(runnerCwd) ? null : limits.SingleWriteMaxBytes,
            // The row id is assigned when the queue binds the staged spill. Its GUID is
            // always the same length, so this projects the exact path length after binding.
            boundSpillPath: string.IsNullOrWhiteSpace(runnerCwd) ? null
                : TypedBodySpill.InboxRelativePath(Guid.Empty.ToString("D")));
    }

    /// <summary>
    /// CARD-0649 / CARD-1224. A runner-bound brief is typed by the runner's queue. A cached
    /// <c>UnixPty</c> report uses that arm. Every other report, including none, stays on the
    /// inbox ceiling so a desktop modern profile cannot queue a body the runner then replaces.
    /// A local session keeps <paramref name="processCeilings"/>.
    /// </summary>
    internal static PtyDeliveryCeilings? CeilingsForBrief(
        PtyDeliveryCeilings? processCeilings, string? runnerCwd, DelegationSettings settings,
        string? reportedPtyBackend = null) =>
        string.IsNullOrWhiteSpace(runnerCwd)
            ? processCeilings
            : RunnerBoundDelivery.ForRunner(settings, reportedPtyBackend);

    private string FitBriefForSession(AgentTask task, AgentSession session, bool refocus = false,
        string? parkedSourceSha = null, string? parkedFullRef = null, Guid? parkedTranscriptSessionId = null,
        string? reportedPtyBackend = null) =>
        FitBriefForTyping(
            task, _settings, CeilingsForBrief(_ptyProfile?.Ceilings, session.RunnerCwd, _settings, reportedPtyBackend),
            _logger, session.AgentKind, refocus,
            runnerCwd: session.RunnerCwd,
            stageRemoteSpill: string.IsNullOrWhiteSpace(session.RunnerCwd)
                ? null
                : spill => _queue.StageRemoteSpill(session.Id, session.RunnerCwd, spill),
            parkedSourceSha: parkedSourceSha,
            parkedFullRef: parkedFullRef,
            parkedTranscriptSessionId: parkedTranscriptSessionId);

    /// <summary>
    /// Which program a cold launch will start (CARD-0140 S2). For a pinned standing agent with a
    /// TUI profile this is a projection over that profile — and it throws here, before a worktree
    /// is cut or a session row is committed, so a disabled / unvalidated profile cannot leave a
    /// Starting session with no process (the CARD-0056 leak shape). Everything else is the registry
    /// path this method replaced: <c>(task.AgentKind, DefinitionNameForKind(task.AgentKind), null)</c>.
    /// </summary>
    internal readonly record struct DelegateProgram(
        AgentKind Kind,
        string DefinitionName,
        Guid? ProfileId,
        string? ModelArgumentName = null);

    internal async Task<DelegateProgram> ResolveDelegateProgramAsync(AgentTask task, CancellationToken ct)
    {
        if (task.AgentId is Guid pinnedId && _launchResolver is not null)
        {
            var agent = await _store.Tasks.FindAgentUntrackedAsync(pinnedId, ct);
            if (agent is { IsPoolDelegate: false, TuiProfileId: Guid profileId })
            {
                var profile = await _store.ReadDelegateProfileAsync(profileId, ct);
                if (profile is not null)
                {
                    if (!profile.IsEnabled)
                    {
                        throw new ConflictException(
                            "The selected runner profile is disabled.",
                            "profile_disabled");
                    }

                    if (profile.ActiveRevisionId is null)
                    {
                        throw new ConflictException(
                            "The selected runner profile has no active revision.",
                            "profile_not_validated");
                    }

                    var definitionName = profile.SourceDefinitionName ?? profile.DisplayName;
                    if (profile.Kind != task.AgentKind)
                    {
                        throw new ConflictException(
                            $"Task {DelegationReportFormatter.Short(task.Id)} is {task.AgentKind}, but "
                            + $"its pinned agent now runs {profile.Kind}. Recreate the task so it "
                            + "inherits the agent's current kind.");
                    }

                    return new DelegateProgram(
                        profile.Kind, definitionName, profileId, profile.ModelArgumentName);
                }
            }
        }

        return new DelegateProgram(
            task.AgentKind,
            _agentRegistry.DefinitionNameForKind(task.AgentKind),
            null);
    }

    /// <summary>
    /// Launch args and environment for a delegate. Three things make delegation work here: the tier
    /// as <c>--model &lt;alias&gt;</c>, the standing instructions as <c>--append-system-prompt</c>,
    /// and the ANTIPHON_* env block that lets the delegate call back without being told who it is.
    /// </summary>
    /// <param name="attachedBundleKeys">
    /// Bundles attached to the resolved agent (CARD-0058 slice 6), on top of what its role implies.
    /// A fresh pool delegate is born with none, so in the common case this is empty — it matters
    /// when a task is PINNED to a standing agent, which is how an agent that works the card API
    /// comes to carry <c>board-api</c> without widening the role map for every delegate of its role.
    /// Passed in rather than read off the entity: <c>agent.BundleAttachments</c> on an agent loaded
    /// without the include is empty, and empty is indistinguishable from "none attached".
    /// </param>
    internal AgentLaunchSpec BuildLaunchSpec(
        AgentTask task,
        Agent agent,
        AgentSession session,
        IReadOnlyList<string>? attachedBundleKeys = null,
        IReadOnlyDictionary<string, string>? projectDefaultEnv = null,
        IReadOnlyDictionary<AgentKind, ProviderEndpoint>? projectProviderEndpoints = null)
    {
        var extraArgs = ComposeDelegateArgs(task, agent, session, attachedBundleKeys, out var grokRulesPayload);
        var kind = session.AgentKind;

        return _agentRegistry.Resolve(
            // By KIND, not the default definition: the default is only the right answer while every
            // delegate is a Claude, and a missing definition throws rather than substituting one.
            // A pinned standing agent with a TUI profile is resolved earlier
            // (ResolveDelegateProgramAsync) and, from CARD-0140 S3, launched through
            // BuildLaunchSpecAsync; this registry path is the pool and the profile-less standing
            // case. Do not "fix" a missing profile by falling through to the installation default
            // — that is how a Grok task would launch Claude (CARD-0140 D2).
            _agentRegistry.DefinitionNameForKind(kind),
            new AgentLaunchOptions(
                // A Worktree task lives in its worktree — launching in the shared directory would
                // silently defeat the isolation the caller opted into.
                Cwd: WorkspacePath.DesktopLaunchDirectory(task),
                Cols: session.Cols,
                Rows: session.Rows,
                ExtraArgs: extraArgs,
                GrokRulesPayload: grokRulesPayload,
                CommandLineBudgetChars: _settings.CommandLineBudgetChars,
                // The agent's own launch env, merged BEFORE ExtraEnv so the ANTIPHON_* block below
                // always wins (CARD-0106 S2). A pool delegate's row carries "{}" and contributes
                // nothing; a pinned standing agent contributes whatever its settings say.
                AgentEnv: AgentLaunchEnv.ParseForAgent(agent),
                ExtraEnv: BuildEnv(task, agent, session),
                LaunchEnvOverride: AgentLaunchEnv.Parse(task.LaunchEnvOverrideJson),
                ProjectDefaultEnv: projectDefaultEnv,
                InheritedEnv: AgentLaunchEnv.Parse(task.InheritedLaunchEnvJson),
                // CARD-0167 S3: the project's per-kind endpoints (rank 3b) beside the project default
                // they share an identity with, and the agent's mode and own endpoint (rank 5b) read
                // off the row like AgentEnv. A pool delegate's row is Inherit with none of its own.
                ProjectProviderEndpoints: projectProviderEndpoints,
                AgentProviderEndpointMode: agent.ProviderEndpointMode,
                AgentProviderEndpoint: ProviderEndpoint.Parse(agent.ProviderEndpointJson),
                TierModelAlias: LaunchTierAlias(task, kind))) with
        {
            TaskLaunch = new(task.Id, task.Attempt),
        };
    }

    /// <summary>
    /// Profile-aware sibling of <see cref="BuildLaunchSpec"/> (CARD-0140 D6). The existing
    /// synchronous method keeps the unpinned pool-delegate contract byte-identical for the four
    /// suites that call it; this one takes the managed-profile funnel when
    /// <see cref="DelegateProgram.ProfileId"/> is set.
    /// </summary>
    internal async Task<AgentLaunchSpec> BuildLaunchSpecAsync(
        AgentTask task,
        Agent agent,
        AgentSession session,
        DelegateProgram program,
        IReadOnlyList<string>? attachedBundleKeys,
        CancellationToken ct)
    {
        if (program.ProfileId is null)
        {
            Guid? projectId = task.ProjectId;
            if (projectId is null && _apiKeyEnvResolver is not null)
                projectId = await _apiKeyEnvResolver.ResolveProjectIdAsync(agent.BoardId, ct);
            var defaults = _apiKeyEnvResolver is not null
                ? await _apiKeyEnvResolver.GetProjectDefaultEnvAsync(projectId, ct)
                : null;
            var endpoints = _apiKeyEnvResolver is not null
                ? await _apiKeyEnvResolver.GetProjectProviderEndpointsAsync(projectId, ct)
                : null;
            var spec = BuildLaunchSpec(task, agent, session, attachedBundleKeys, defaults, endpoints);
            // CARD-0167 S3 repair 2 (Review 6c08cd4b R1): the pool row's provider-projection stamp
            // comes from THIS map read, the one the spec was just built from, for the kind the
            // session launches as. Every launch of a pool row (cold dispatch and boot-wedge
            // relaunch) passes here, and a pool delegate never takes the profile branch below
            // (ResolveDelegateProgramAsync resolves a profile only for a standing agent). Saved
            // before the caller can enqueue the launch. Names, the URL and the {{key:NAME}}
            // placeholder only; the resolved value is never stored.
            if (agent.IsPoolDelegate)
            {
                // A kind that pins its warm model at this level (Codex Frontier) stamps it here;
                // TryReuseWarmAgentAsync requires the stamp.
                if (_kindIntegrations.For(spec.Kind).PinsWarmModel(task.ModelLevel))
                    session.EffectiveModelId = LaunchTierAlias(task, spec.Kind);
                agent.PoolClaudeEffort = spec.Kind == AgentKind.ClaudeCode
                    ? ClaudeLaunchArgs.ReadLaunchEffort(spec.Args) : null;
                agent.PoolProviderProjectionJson = ProviderEndpointLayers.PoolFingerprint(
                    session.AgentKind,
                    endpoints,
                    agent.ProviderEndpointMode,
                    ProviderEndpoint.Parse(agent.ProviderEndpointJson));
                await _store.SaveAsync(ct);
            }

            return spec;
        }

        // CARD-0182 D2 / CARD-0140 D4: an exact ModelId wins, so the tier alias is omitted and
        // the resolver appends the catalogue-validated model. Two --model flags would otherwise
        // reach the process. The alias is offered through TierModelAlias, never ExtraArgs, so a
        // blank ModelArgumentName can drop it. A blank ModelId still prefers an explicit
        // RequestedModelAlias over the tier ladder.
        var extraArgs = ComposeDelegateArgs(task, agent, session, attachedBundleKeys, out var grokRulesPayload);
        var tierModelAlias = string.IsNullOrWhiteSpace(agent.ModelId)
            ? LaunchTierAlias(task, session.AgentKind)
            : null;

        Guid? apiKeyProjectId = task.ProjectId;
        if (apiKeyProjectId is null && _apiKeyEnvResolver is not null)
            apiKeyProjectId = await _apiKeyEnvResolver.ResolveProjectIdAsync(agent.BoardId, ct);

        var resolved = await AgentLaunchResolution.ResolveForAgentAsync(
            agent,
            _agentRegistry,
            _launchResolver,
            new AgentLaunchOptions(
                Cwd: WorkspacePath.DesktopLaunchDirectory(task),
                Cols: session.Cols,
                Rows: session.Rows,
                ExtraArgs: extraArgs,
                GrokRulesPayload: grokRulesPayload,
                CommandLineBudgetChars: _settings.CommandLineBudgetChars,
                AgentEnv: AgentLaunchEnv.ParseForAgent(agent),
                ExtraEnv: BuildEnv(task, agent, session),
                ApiKeyProjectId: apiKeyProjectId,
                LaunchEnvOverride: AgentLaunchEnv.Parse(task.LaunchEnvOverrideJson),
                InheritedEnv: AgentLaunchEnv.Parse(task.InheritedLaunchEnvJson),
                TierModelAlias: tierModelAlias),
            ct,
            _apiKeyEnvResolver);

        // D7: the session entity is still tracked after the dispatch commit. Without these
        // stamps the drift badge and CARD-0136's usage reader cannot tell which revision a
        // delegate ran under.
        session.TuiProfileRevisionId = resolved.ProfileRevisionId;
        session.EffectiveModelId = resolved.EffectiveModelId;
        await _store.SaveAsync(ct);
        return resolved.Spec with { TaskLaunch = new(task.Id, task.Attempt) };
    }

    private static string? LaunchTierAlias(AgentTask task, AgentKind kind) =>
        string.IsNullOrWhiteSpace(task.RequestedModelAlias)
            ? TierAliasFor(kind, task.ModelLevel)
            : task.RequestedModelAlias.Trim();

    // The launch ladder: an integration's own ladder (Codex), Grok, Claude Code, otherwise none.
    private static string? TierAliasFor(AgentKind kind, AgentModelLevel level) =>
        ModelLevelAliases.ForLaunch(kind, level);

    private List<string> ComposeDelegateArgs(
        AgentTask task,
        Agent agent,
        AgentSession session,
        IReadOnlyList<string>? attachedBundleKeys,
        out GrokRulesPayload? grokRulesPayload)
    {
        grokRulesPayload = null;
        // WHICH PROGRAM is being launched, read off the session row the dispatch just wrote — the
        // same value BuildEnv, the brief's spill gate and the pool claim all key on, so there is one
        // answer to "what is on the other end of this pty" rather than four (CARD-0084 S3).
        var kind = session.AgentKind;
        var isGrok = kind == AgentKind.Grok;
        // Codex boundary: the kind's own launch flags and instruction channel (docs/agent-kinds.md).
        var integration = _kindIntegrations.For(kind);
        var contribution = integration.ComposeLaunch(new AgentKindLaunchContext(task.ModelLevel));

        var extraArgs = new List<string>();
        // --name is a Claude-only flag; grok.exe rejects it and Codex has no equivalent at all
        // (`codex --help`, cli 0.147.0), so those delegates are nameless on their command line and
        // identified the way everything else already identifies them — the task marker in the brief
        // and ANTIPHON_TASK_ID in the environment.
        if (!isGrok && !contribution.OmitsSessionName)
            extraArgs.AddRange(["--name", agent.Name]);
        // CARD-0182 D2: the tier alias is no longer appended here. Callers pass it as
        // TierModelAlias so only the resolver (profile path) or AgentRegistry.Resolve
        // (profile-less) can ever emit --model.
        extraArgs.AddRange(contribution.Args);

        if (isGrok)
        {
            // Explicit, because grok-4.7's own default AND the operator's config.toml are both
            // `high` — a Low-tier delegate would think at High, a Frontier one would never reach
            // xhigh (CARD-0289). Two argv elements, counted by the budget guard below.
            extraArgs.AddRange([
                GrokLaunchArgs.ReasoningEffortFlag,
                GrokLaunchArgs.ReasoningEffortForModel(task.ModelLevel, agent.ModelId),
            ]);
        }

        // Kind-explicit, not `!isGrok && !isCodex`: OpenCode/Raw must not inherit `--effort`.
        if (kind == AgentKind.ClaudeCode)
        {
            extraArgs.AddRange([
                ClaudeLaunchArgs.EffortFlag,
                // Task 8333e231: the role's Delegation:ClaudeEffortByRole entry wins over the tier.
                ClaudeLaunchArgs.Effort(task.ModelLevel, task.Role, _settings.ClaudeEffortByRole),
            ]);
        }

        // The role's standing instructions, composed from the repo's bundle files at LAUNCH
        // (CARD-0058). Two properties make this the right channel and neither is about size: the
        // system prompt is re-sent on every API call, so the rules survive compaction with no
        // conversational re-injection; and it is composed fresh every launch, so a rule edited in a PR
        // reaches every future delegate with nothing to reconcile. It is an ARGUMENT, never typed, so
        // no pty ceiling applies — the bound is the command line, guarded below.
        //
        // The brief keeps what is EPHEMERAL (the goal, today's known-red tests, what is already
        // landed); a bundle carrying any of that would be wrong tomorrow, for every agent at once.
        // That split is also why a warm-pool reuse composes nothing: it delivers a brief with no
        // launch at all (see ReuseOutcome), so a warm delegate keeps the bundles it started with until
        // it retires — bounded by PoolIdleRetireMinutes, and deliberately not "fixed" by typing
        // bundles into a live session.
        var bundles = InstructionBundles.ForDelegate(task.Kind, task.Role, attachedBundleKeys,
            InstructionBundles.ResolveRoleToolBundles(task.Role, _settings));
        var composed = task.MayPushMaster == true
            ? InstructionBundleComposer.Compose(bundles, null, null, InstructionBundles.Get,
                [.. InstructionFragments.All.Values.Select(InstructionFragments.WithMasterLanding)])
            : InstructionBundleComposer.Compose(bundles);
        var subject = $"Task {DelegationReportFormatter.Short(task.Id)} ({task.Kind}/{task.Role})";
        // Guarded BEFORE anything is added: over-budget throws at compose time and the launch fails
        // loudly. Truncating would run the delegate under half a contract with nothing to show it.
        if (!isGrok)
            InstructionBundleComposer.EnsureWithinCommandLineBudget(
                composed, extraArgs, _settings.CommandLineBudgetChars, subject);
        if (!composed.IsEmpty)
        {
            // Grok's system-prompt channel is --rules and Codex's is a `-c developer_instructions=`
            // config override; the flag differs but the contract does not — it is an ARGUMENT in all
            // three cases, so it survives compaction and no pty ceiling applies. Same branch
            // AgentControlService makes for a named Grok or Codex agent.
            // CARD-0382: budget first (D-T1), then refuse a Windows Grok payload that cannot ride argv.
            if (isGrok)
                grokRulesPayload = new(composed.Text, GrokRulesTransport.Version, Guid.NewGuid());
            else
                extraArgs.AddRange(integration.InstructionArgs(composed.Text)
                    ?? new[] { "--append-system-prompt", composed.Text });
            // Logged because a composition is otherwise invisible from everywhere else: the args are
            // not stored, and the agent row of a pool delegate is deleted when its task settles.
            _logger.LogInformation(
                "{Subject}: launching with instruction bundles {Bundles}",
                subject, string.Join(", ", composed.Stamps));
        }

        return extraArgs;
    }

    private static string ShippedModelDisplay(AgentTask task, Agent agent, DelegateProgram program)
    {
        if (program.ProfileId is not null && string.IsNullOrWhiteSpace(program.ModelArgumentName))
            return "none (profile owns the model)";
        if (program.ProfileId is not null && !string.IsNullOrWhiteSpace(agent.ModelId))
            return $"{agent.ModelId.Trim()} from agent ModelId";
        return ModelLevelAliases.For(program.Kind, task.ModelLevel);
    }

    /// <summary>
    /// The env contract. Because the caller's identity lives here, the delegate never has to know or
    /// pass it — parent linkage, depth accounting, fan-out caps and reply routing all follow from
    /// ANTIPHON_SESSION_ID and the token.
    /// </summary>
    internal Dictionary<string, string> BuildEnv(AgentTask task, Agent agent, AgentSession session)
    {
        var env = new Dictionary<string, string>
        {
            ["ANTIPHON_API"] = _settings.ApiBaseUrl,
            ["ANTIPHON_SESSION_ID"] = session.Id.ToString("D"),
            ["ANTIPHON_AGENT_ID"] = agent.Id.ToString("D"),
            ["ANTIPHON_TASK_ID"] = task.Id.ToString("D"),
            // CARD-0247 S2: the PreToolUse investigation hook arms on Orchestrator and
            // unarms on any other kind via ANTIPHON_TASK_ID (plan §3.1 rules 2 and 3).
            ["ANTIPHON_TASK_KIND"] = task.Kind.ToString(),
        };

        if (agent.IsPoolDelegate && RemoteWorkspaceService.BindsCheckpointWorktree(task))
        {
            var root = task.RemoteWorktreePath!;
            env["ANTIPHON_CHECKPOINT_WORKTREE"] = root;
            env["ANTIPHON_CHECKPOINT_HOLD_GIB"] = (_diskPressure?.CheckpointHoldGiB(task.RunnerId!, root) ?? 0)
                .ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        // Consume the creation-time token when it survived. The final fresh-launch boundary
        // replaces a lost/stale token and persists its hash before enqueue.
        if (AgentTaskService.RawTokens.TryRemove(task.Id, out var token))
            env["ANTIPHON_TASK_TOKEN"] = token;

        if (task.Kind == AgentTaskKind.Orchestrator)
            OrchestratorInstructionsLaunch.Apply(env, _settings);

        return env;
    }

    /// <summary>
    /// CARD-0604 D-15 / CARD-0633 D-5. Resolves the runner and returns the runner-side POSIX path
    /// the session runs in: the mirror <see cref="RemoteWorkspacePreparer"/> already recorded, or
    /// a SourceLanding snapshot. It performs no network work - the branch push and mirror happen
    /// off the tick. A warning refuses dispatch. With neither path nor warning, request a mirror.
    ///
    /// There is deliberately no local fallback: routing a task to a runner is an explicit choice,
    /// and quietly running it on the desktop instead is exactly the surprise that choice exists to
    /// prevent.
    /// </summary>
    private (string? Path, string? Warning) PrepareRemoteWorkspace(AgentTask claimed, string runnerId)
    {
        if (_remoteWorkspace is null || _runners is null
            || (_remotePrep is null && claimed.SourceLandingOperationId is null && claimed.RemoteWorktreePath is null))
        {
            return (null, "Remote workspaces are unavailable in this process; the task stays Queued.");
        }

        try
        {
            _runners.ResolveForNewWork(runnerId);
        }
        catch (HttpException ex) when (ex is ServiceUnavailableException or ConflictException)
        {
            if (ex.Code is PhoneHomeProblemTypes.RunnerDraining or PhoneHomeProblemTypes.RunnerRetired)
            {
                var state = _runners.DrainState(runnerId);
                return (null, DispatchHoldDetails.RunnerDraining(runnerId, state?.DrainReason, state?.RedirectTo));
            }
            return (null, $"RunnerUnavailable: runner '{runnerId}' is not dispatch-eligible ({ex.Message}); the task stays Queued.");
        }

        // CARD-0604 D-19 (Cut B). A SourceLanding Mutation has no mirror: its verification
        // snapshot was created ON the runner at the exact landed sha by the managed-creation
        // seam, and WorktreePath is already that runner-side POSIX path. Pushing a branch and
        // mirroring it here would create a SECOND runner-side worktree at a commit the custody
        // binding does not name, and the launch would then run outside the snapshot the receipt
        // is about.
        if (claimed.SourceLandingOperationId is not null)
        {
            if (claimed.WorktreePath is not { Length: > 0 } snapshot)
                return (null, "The remote verification snapshot was not created; the task stays Queued.");
            claimed.RemoteWorktreePath = snapshot;
        }

        return (claimed.RemoteWorktreePath is { Length: > 0 } recorded ? recorded : null, null);
    }

    private const string ParkResumeHeld = "park_resume_held";

    /// <summary>A refused parked resume. <see cref="EpisodeCreatedAt"/> is the park row's CreatedAt.</summary>
    private readonly record struct ParkedResumeRefusal(string Detail, DateTime EpisodeCreatedAt);

    /// <summary>
    /// Git for a parked continuation runs before the answer gate and the claim transaction.
    /// A prepared mirror skips the ordinary dispatch lease, so this acquires a short one
    /// around the inspection only. No park row is the historical release path.
    /// </summary>
    private async Task<ParkedResumeRefusal?> RefuseParkedResumeAsync(AgentTask task, bool needsLease, CancellationToken ct)
    {
        if (task.ReleasedSeatAnswerId is null || _remoteWorkspace is null) return null;
        var park = await _store.FindParkedResumeAsync(
            task.Id, task.Attempt - 1, task.ReleasedSeatAnswerReleaseId, ct);
        if (park is null) return null;

        var holdParkLease = !needsLease && _repositoryLeases is not null && task.RepoPath is not null;
        await using var parkLease = holdParkLease
            ? await _repositoryLeases!.TryAcquireAsync(
                task.RepoPath!, new RepositoryLeaseOwnerTag(task.Id, RepositoryLeasePurposes.Dispatch), ct)
            : null;
        if (holdParkLease && parkLease is null) return new ParkedResumeRefusal(ParkResumeHeld, park.CreatedAt);
        if (park.PublicationReceiptId is null)
            return new ParkedResumeRefusal("park_resume_refused:park_receipt_missing", park.CreatedAt);
        var reason = await _remoteWorkspace.RefuseParkResumeAsync(task, park, ct);
        return reason is null ? null : new ParkedResumeRefusal("park_resume_refused:" + reason, park.CreatedAt);
    }

    /// <summary>
    /// One warning per refusal reason for this park episode. A repeat of the newest in-episode
    /// warning is not inserted. The read and the insert are telemetry: a failure is logged and
    /// the dispatch outcome stays NotClaimed. A failed read is treated as no previous warning,
    /// so the insert is still attempted.
    /// </summary>
    private async Task WarnParkResumeOncePerReasonAsync(
        AgentTask task, ParkedResumeRefusal refusal, CancellationToken ct)
    {
        string? newest;
        try
        {
            newest = await _store.NewestWarningDetailSinceAsync(task.Id, refusal.EpisodeCreatedAt, ct);
        }
        catch (Exception ex) when (IsBestEffortWarningFailure(ex, ct))
        {
            _logger.LogWarning(ex,
                "Could not read park-resume warnings for task {Task}; recording the refusal anyway",
                task.Id);
            newest = null;
        }

        if (newest == refusal.Detail)
            return;

        try
        {
            await RemoteWarnAsync(task, UtcNow(), refusal.Detail, ct);
        }
        catch (Exception ex) when (IsBestEffortWarningFailure(ex, ct))
        {
            _logger.LogWarning(ex,
                "Could not record a park-resume refusal warning for task {Task}",
                task.Id);
        }
    }

    /// <summary>
    /// Caller cancellation is an <see cref="OperationCanceledException"/> observed while
    /// <paramref name="caller"/> is already canceled. A timeout or <see cref="System.Data.Common.DbException"/>,
    /// including an <see cref="OperationCanceledException"/> from any other token, is telemetry.
    /// </summary>
    private static bool IsBestEffortWarningFailure(Exception ex, CancellationToken caller) =>
        ex is not OperationCanceledException || !caller.IsCancellationRequested;

    /// <summary>
    /// Records a remote-dispatch warning on the task OUTSIDE the claim transaction, so it survives
    /// the rollback that returns the task to Queued. A warning that rolls back with the claim is a
    /// task that silently retries forever with nothing on the board to say why.
    /// </summary>
    private async Task RemoteWarnAsync(AgentTask claimed, DateTime now, string detail, CancellationToken ct)
    {
        if (_scopeFactory is null)
        {
            _logger.LogWarning("No scope factory: remote-dispatch warning for task {Task} was not recorded: {Detail}", claimed.Id, detail);
            return;
        }

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IAgentTaskDispatcherStore>();
            store.Tasks.AddTaskEvent(new AgentTaskEvent
            {
                Id = Guid.NewGuid(),
                AgentTaskId = claimed.Id,
                Type = AgentTaskEventType.Warning,
                Detail = detail,
                At = now,
            });
            await store.SaveAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not record a remote-dispatch warning for task {Task}", claimed.Id);
        }
    }

    /// <summary>
    /// The agent a claim will launch on: the pinned row when the task names one, otherwise a fresh
    /// pool delegate. CARD-1471: the fresh delegate is returned untracked (<c>Fresh</c> is true)
    /// and <see cref="DispatchOneAsync(AgentTask, CancellationToken)"/> adds it beside the session
    /// row after remote preparation has a mirror. Adding it here let the preparation-only commit
    /// persist an unbound agent whose slug the ready claim then collided with on IX_Agents_Slug.
    /// </summary>
    private async Task<(Agent Agent, bool Fresh)> ResolveAgentAsync(AgentTask task, DateTime now, CancellationToken ct)
    {
        if (task.AgentId is Guid pinned)
        {
            var existing = await _store.Tasks.FindAgentTrackedAsync(pinned, ct);
            if (existing is { WorkerArchivedAt: null })
            {
                // Reaching here means the reuse path declined this pin and a NEW session is about
                // to be launched on the row — including the one case that lands here on purpose, a
                // pinned pool delegate of the wrong kind (see TryReuseWarmAgentAsync). A pool
                // row must follow the session it is about to own, or the pool would go on offering
                // it as the kind it used to be. A standing agent's Kind is its own (CARD-0138):
                // nothing reads it, and restamping it from the task would undo the profile sync.
                if (existing.IsPoolDelegate)
                    existing.Kind = task.AgentKind;
                return (existing, false);
            }
        }

        // A fresh delegate when no warm one fits: clean context, and --model is a launch arg so a
        // new process is the only way to START a tier. It is born pool-eligible — when its task
        // settles it goes warm instead of dying, until the janitor retires it.
        var shortId = DelegationReportFormatter.Short(task.Id);
        var name = $"task-{shortId}";
        // BoardId is deliberately absent: pool delegates are boardless by design (CARD-0210).
        var agent = new Agent
        {
            Id = Guid.NewGuid(),
            Name = name,
            Slug = name,
            WorkingDirectory = WorkspacePath.DesktopLaunchDirectory(task),
            Details = $"Pool delegate for {task.Kind}/{task.Role} task {shortId}.",
            Status = AgentStatus.Idle,
            ModelLevel = task.ModelLevel,
            // Which program this delegate IS, for as long as it lives in the pool. A warm row with
            // the wrong kind here is worse than no row: the next task of that kind would claim it,
            // skip the cold start, and type its brief into a program that cannot read it.
            Kind = task.AgentKind,
            AlwaysOn = false,
            RemoteControlEnabled = false,
            IsPoolDelegate = true,
            // CARD-0604 D-15: a runner-bound task's delegate is born runner-bound, so the launch
            // policy and the warm-pool predicate both see one truth about where it runs.
            RunnerId = task.RunnerId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        return (agent, true);
    }

    /// <summary>
    /// CARD-1471: a failed dispatch save names what broke (constraint or table and SQLSTATE) in
    /// the persisted reason. Provider detail, statement parameters and connection strings are
    /// never copied; <see cref="TranscriptBindingIncidentStore.DescribeDbFailure"/> reads only the error identity.
    /// </summary>
    private string DispatchFailureDetail(Exception ex) => _store.DispatchFailureDetail(ex);

    private async Task<bool> RootIsOverBudgetAsync(Guid rootId, CancellationToken ct)
    {
        var spent = await _store.SumRootCostUsdAsync(rootId, ct);
        return spent >= _settings.MaxCostUsdPerRoot;
    }

    private async Task<string?> InterimHoldReasonAsync(AgentTask task, CancellationToken ct)
    {
        if (_interimPolicy is null)
            return InterimVerificationPolicy.BackstopUnreadyCode + ": interim verification is unavailable in this host";
        if (await _interimPolicy.RecheckQueuedAsync(task, ct) is { } refused)
            return refused;
        var admission = VerificationAdmission.TryRead(task.VerificationAdmissionJson);
        var owner = task.VerificationSubjectTaskId is Guid ownerId
            ? await _store.Tasks.FindTaskUntrackedAsync(ownerId, ct)
            : null;
        if (admission is null || owner?.WorktreeBranch is null || task.RepoPath is null || _progressGit is null)
            return InterimVerificationPolicy.BaselineInvalidCode
                + ": source ancestry cannot be established; commission a new Final review";
        var head = await _progressGit.RevParseCommitAsync(task.RepoPath,
            TaskCompletionProgressService.FullRef(owner.WorktreeBranch), ct);
        var related = head is { Succeeded: true, Sha: { } ownerSha }
            ? await _progressGit.IsAncestorAsync(task.RepoPath, admission.BaselineReviewedSha, ownerSha, ct)
            : null;
        return related == true
            ? null
            : InterimVerificationPolicy.BaselineInvalidCode
                + $": baseline {admission.BaselineReviewedSha} is not in the owner's source history; commission a new Final review";
    }

    private async Task BlockAsync(AgentTask task, string reason, CancellationToken ct)
    {
        if (task.Status == AgentTaskStatus.Blocked && task.FailureReason == reason) return;
        StageBlocked(task, reason);
        await _store.SaveAsync(ct);
        if (!_store.InTransaction) LogCommittedBlock(task);
    }

    private void LogCommittedBlock(AgentTask task, int? candidates = null, int? inspected = null, int? commands = null)
    {
        var code = DispatchInspectionDiagnostics.InspectionReason(task.FailureReason)
            ?? (task.FailureReason?.StartsWith("Run cost ceiling reached", StringComparison.Ordinal) == true
                ? "cost_ceiling" : "dispatch_blocked");
        _logger.LogInformation("Task {TaskId} card {CardId} attempt {Attempt} blocked: {ReasonCode}; candidates={Candidates} inspected={Inspected} commands={GitCommands}",
            task.Id, task.CardId, task.Attempt, code, candidates, inspected, commands);
    }

    private void StageBlocked(AgentTask task, string reason)
    {
        task.Status = AgentTaskStatus.Blocked;
        task.FailureReason = reason;
        task.ConcurrencyToken = Guid.NewGuid();
        _store.Tasks.AddTaskEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = task.Id,
            Type = AgentTaskEventType.Blocked,
            Detail = reason,
            At = UtcNow(),
        });
    }

    private enum RewalkOutcome
    {
        None = 0,
        Rerouted = 1,
        BlockedRunnerKind = 2,
        ClaimLost = 3,
        /// <summary>CARD-1513: Blocked on a held standing-agent model. Do not spawn.</summary>
        BlockedStandingAgent = 4,
    }

    /// <summary>
    /// CARD-1513. Blocks a queued chain task that would otherwise reroute and spawn onto a standing
    /// agent's held model. Kind, level, attempt and agent stay put, and the reason does not start
    /// with <see cref="ComplexityRoutingService.RoutingExhaustedPrefix"/>, so the routing-blocked
    /// resume does not requeue it onto the same model.
    /// </summary>
    private async Task BlockHeldStandingAgentAsync(
        AgentTask task,
        string currentAlias,
        RoutingCandidates.Candidate chosen,
        string agentModel,
        ModelAvailabilityHold hold,
        CancellationToken ct)
    {
        var reason = HeldStandingAgentDispatchReason(currentAlias, chosen, agentModel, hold);
        if (task.Status == AgentTaskStatus.Blocked
            && string.Equals(task.FailureReason, reason, StringComparison.Ordinal))
            return;
        task.AgentSessionId = null;
        StageBlocked(task, reason);
        await _tasks.EnqueueBlockedParentNoteAsync(task, reason, ct);
        await _store.SaveAsync(ct);
        _logger.LogInformation(
            "Task {ShortId} blocked: held standing agent model at dispatch",
            DelegationReportFormatter.Short(task.Id));
    }

    private static string HeldStandingAgentDispatchReason(
        string currentAlias,
        RoutingCandidates.Candidate chosen,
        string agentModel,
        ModelAvailabilityHold hold) =>
        AgentTaskService.HeldStandingAgentModelPrefix
        + $"{currentAlias} is held and the chain chose {chosen.Kind} {chosen.Alias}, but this task's "
        + $"standing agent launches {agentModel}, which is held "
        + (hold.DisabledUntil is { } until ? $"until {until:yyyy-MM-ddTHH:mm:ss}Z" : "with no end time")
        + ". Not rerouted. A human must decide: retry after the hold lapses, or cancel and re-dispatch "
        + "without the standing agent.";

    /// <summary>
    /// CARD-0659 D-5. Blocks a runner-bound task on an incompatible kind with the stable
    /// <c>runner_kind_unsupported</c> reason, leaving runner, kind, level and pin untouched. A task
    /// already Blocked for exactly this reason gets no second event. The parent's note is staged in
    /// the same save as the Blocked state, as every other routing-exhausted Block does: the queued
    /// message row is the durable outbox, so a crash after the save keeps both and a failed enqueue
    /// saves neither (review 5de2b154).
    /// </summary>
    private async Task BlockRunnerKindAsync(AgentTask task, string reason, CancellationToken ct)
    {
        if (task.Status == AgentTaskStatus.Blocked && string.Equals(task.FailureReason, reason, StringComparison.Ordinal))
            return;
        task.AgentSessionId = null;
        StageBlocked(task, reason);
        await _tasks.EnqueueBlockedParentNoteAsync(task, reason, ct);
        await _store.SaveAsync(ct);
        _logger.LogInformation(
            "Task {ShortId} blocked: runner {Runner} cannot run the chosen kind",
            DelegationReportFormatter.Short(task.Id), task.RunnerId);
    }

    /// <summary>
    /// CARD-0085: before a zero-transcript Failed is written, ask the working directory whether
    /// the work actually happened. Recovery needs both the helper (evidence) and the reply
    /// service (settlement it already owns); either missing leaves today's Failed in place so
    /// predating harnesses stay unchanged.
    /// </summary>
    private async Task<BindRefusalResult> TryRecoverBindRefusalAsync(
        AgentTask task, Guid sessionId, CancellationToken ct)
    {
        if (_replies is null || _bindRefusalRecovery is null)
            return BindRefusalResult.None;

        var session = await _store.Tasks.FindSessionUntrackedAsync(sessionId, ct);
        var knownSessionIds = await _store.ListAllSessionIdsAsync(ct);
        // CARD-0657: a runner task's work is on the runner; its own done report, as this server
        // received it, is the one evidence here that can name the pushed commit.
        var heldReport = await DelegateBindRefusalRecovery.ReadHeldDoneReportAsync(_store.BindRefusals, task, sessionId, ct);
        var scan = await _bindRefusalRecovery.TryFindAsync(task, session, knownSessionIds, ct, heldReport);
        if (scan.Recovery is { } evidence)
        {
            await _replies.RecoverFromBindRefusalAsync(task.Id, evidence, ct);
            // Settlement ran on a different scope/DbContext. This tracker still holds the pre-recovery
            // Dispatched entity; detach so a later SaveChanges in this tick cannot clobber Succeeded.
            _store.Detach(task);
            _logger.LogWarning(
                "Task {ShortId} recovered from an unbound session ({Evidence}); C1–C4 were not changed. "
                + "Session {SessionId} was not killed.",
                DelegationReportFormatter.Short(task.Id), evidence.Describe(), sessionId);
            return new BindRefusalResult(BindRefusalOutcome.Recovered, scan.UnreportedJsonlPath);
        }

        if (scan.UnreportedJsonlPath is { } path)
            return new BindRefusalResult(BindRefusalOutcome.UnreportedActivity, path);

        return BindRefusalResult.None;
    }

    private const string RepairSourceIdentityUnavailable = "repair_source_identity_unavailable";
    private const string RepairSourceOwnerRemoteAhead = "repair_source_owner_remote_ahead";
    private const string RepairSourceOwnerDiverged = "repair_source_owner_diverged";

    private sealed record RepairSourcePrep(string? OwnerSha, List<string> Warnings, string? FailureReason);

    private async Task<RepairSourcePrep> PrepareRepairSourceAsync(AgentTask task, RepositoryLease lease, CancellationToken ct)
    {
        var warnings = new List<string>();
        if (_progressGit is null || task.RepairSourceTaskId is not Guid ownerId || task.RepoPath is null)
            return new(null, warnings, "repair_source_identity_unavailable: progress git is not configured.");

        var owner = await _store.Tasks.FindTaskUntrackedAsync(ownerId, ct);
        if (owner is null || string.IsNullOrWhiteSpace(owner.WorktreeBranch))
            return new(null, warnings, "repair_source_identity_unavailable: owner is missing.");

        if (owner.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
            return await PrepareRefOnlyRepairSourceAsync(task, owner, lease, ct);

        var ownerRef = TaskCompletionProgressService.FullRef(owner.WorktreeBranch);
        var local = await _progressGit.RevParseCommitAsync(task.RepoPath, ownerRef, ct);
        if (!local.Succeeded || local.Sha is null)
        {
            return new(null, warnings,
                $"repair_source_identity_unavailable: {DelegationReportFormatter.Short(owner.Id)} {owner.WorktreePath}");
        }

        IReadOnlyList<LandingRegistration> registrations;
        try { registrations = await _progressGit.RegistrationsAsync(task.RepoPath, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(null, warnings,
                $"repair_source_identity_unavailable: {DelegationReportFormatter.Short(owner.Id)} {owner.WorktreePath}");
        }

        var matches = new List<LandingRegistration>();
        foreach (var entry in registrations)
        {
            if (string.Equals(entry.Branch, ownerRef, StringComparison.Ordinal))
                matches.Add(entry);
        }

        if (matches.Count != 1)
        {
            var paths = string.Join(", ", matches.Select(m => m.Path).DefaultIfEmpty(owner.WorktreePath));
            return new(null, warnings,
                $"repair_source_identity_unavailable: {DelegationReportFormatter.Short(owner.Id)} {paths}");
        }

        var registered = matches[0];
        if (!string.IsNullOrWhiteSpace(owner.WorktreePath))
        {
            var registeredCanon = await _progressGit.CanonicalDirectoryAsync(registered.Path, ct);
            var ownerCanon = await _progressGit.CanonicalDirectoryAsync(owner.WorktreePath, ct);
            if (!string.Equals(
                    Path.TrimEndingDirectorySeparator(registeredCanon),
                    Path.TrimEndingDirectorySeparator(ownerCanon),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                return new(null, warnings,
                    $"repair_source_identity_unavailable: {DelegationReportFormatter.Short(owner.Id)} {owner.WorktreePath}");
            }
        }

        var symbolic = await _progressGit.SymbolicHeadAsync(registered.Path, ct);
        if (!symbolic.Succeeded || !string.Equals(symbolic.FullRef, ownerRef, StringComparison.Ordinal))
        {
            return new(null, warnings,
                $"repair_source_identity_unavailable: {DelegationReportFormatter.Short(owner.Id)} {registered.Path}");
        }

        var observed = await _progressGit.ObserveExactRefUnderLeaseAsync(
            task.RepoPath, ownerRef, null, task.Id, lease, ct);
        var remote = new ProgressRemoteBaseline(observed.State, observed.Sha,
            observed.EndpointFingerprint, observed.Reason);
        if (remote.State == ProgressRemoteState.Present && remote.Sha is { } remoteSha && remoteSha != local.Sha)
        {
            var localBehind = await _progressGit.IsAncestorAsync(task.RepoPath, local.Sha, remoteSha, ct);
            if (localBehind is null)
                return new(null, warnings, $"{RepairSourceIdentityUnavailable}: owner ancestry could not be read.");
            if (localBehind.Value)
                return new(null, warnings, RepairSourceCurrencyReason(RepairSourceOwnerRemoteAhead, owner.Id,
                    local.Sha, remoteSha, "behind origin"));
            var remoteBehind = await _progressGit.IsAncestorAsync(task.RepoPath, remoteSha, local.Sha, ct);
            if (remoteBehind is null)
                return new(null, warnings, $"{RepairSourceIdentityUnavailable}: owner ancestry could not be read.");
            if (!remoteBehind.Value)
                return new(null, warnings, RepairSourceCurrencyReason(RepairSourceOwnerDiverged, owner.Id,
                    local.Sha, remoteSha, "diverged from origin"));
        }
        else if (remote.State == ProgressRemoteState.Unavailable)
            warnings.Add($"owner remote unobserved ({remote.Reason ?? "source_remote_unreadable"}); repair base is the desktop ref {local.Sha}.");

        warnings.Add($"occupied source {ownerRef} at {owner.WorktreePath ?? registered.Path}; routing to an isolated branch at {local.Sha}.");
        var dirty = await _progressGit.RunAsync(registered.Path,
            ["status", "--porcelain", "--untracked-files=all"], ct);
        if (dirty.Succeeded && dirty.Output.Trim().Length > 0)
            warnings.Add("snapshot excludes uncommitted source files.");

        return new(local.Sha, warnings, null);
    }

    private async Task<RepairSourcePrep> PrepareRefOnlyRepairSourceAsync(
        AgentTask task, AgentTask owner, RepositoryLease lease, CancellationToken ct)
    {
        var warnings = new List<string>();
        if (_landingGit is null || _progressGit is null || _repositoryLeases is null)
            return new(null, warnings, RepairSourceIdentityUnavailable + ": ref-only source services are unavailable.");
        try
        {
            var baseline = TaskProgressJson.TryReadBaseline(owner.ProgressBaselineJson);
            if (baseline is not { SchemaVersion: 2 })
                throw new ConflictException("ref_only_baseline_identity_mismatch");
            var strategy = new RefOnlyDesktopWorkspaceService(new TaskWorkspaceContextResolver(_store.Tasks.TaskWorkspaceContexts, _store.UnitOfWork, _store.RowLocks),
                _landingGit, _progressGit, _repositoryLeases);
            var source = await strategy.InspectAsync(owner, baseline.Primary, null, ct);
            var repo = await _progressGit.CanonicalDirectoryAsync(task.RepoPath!, ct);
            if (!WorkspaceReservationKey.PathsEqual(repo, source.Context.GitWorkingDirectory)
                || !_repositoryLeases.Owns(lease, source.Context.CommonDirectory!))
                throw new ConflictException("ref_only_repository_lease_required");
            var observed = await _progressGit.ObserveExactRefUnderLeaseAsync(repo, source.Context.FullRef,
                baseline.Primary.Remote.EndpointFingerprint, task.Id, lease, ct);
            if (observed.State == ProgressRemoteState.Present && observed.Sha is { } remote && remote != source.Sha)
            {
                var behind = await _progressGit.IsAncestorAsync(repo, source.Sha, remote, ct);
                if (behind is null) throw new ConflictException(RepairSourceIdentityUnavailable);
                if (behind.Value)
                    return new(null, warnings, RepairSourceCurrencyReason(RepairSourceOwnerRemoteAhead,
                        owner.Id, source.Sha, remote, "behind origin"));
                var ahead = await _progressGit.IsAncestorAsync(repo, remote, source.Sha, ct);
                if (ahead is null) throw new ConflictException(RepairSourceIdentityUnavailable);
                if (!ahead.Value)
                    return new(null, warnings, RepairSourceCurrencyReason(RepairSourceOwnerDiverged,
                        owner.Id, source.Sha, remote, "diverged from origin"));
            }
            else if (observed.State == ProgressRemoteState.Unavailable)
            {
                if (observed.Reason is "source_remote_endpoint_changed" or "source_remote_endpoint_ambiguous")
                    throw new ConflictException(observed.Reason);
                warnings.Add($"owner remote unobserved ({observed.Reason ?? "source_remote_unreadable"}); repair base is the owned ref {source.Sha}.");
            }
            var checkedSource = await strategy.InspectAsync(owner, baseline.Primary, source.Context, ct);
            if (checkedSource.Sha != source.Sha) throw new ConflictException("ref_only_source_changed");
            warnings.Add($"ref-only source {source.Context.FullRef}; routing to an isolated branch at {source.Sha}.");
            return new(source.Sha, warnings, null);
        }
        catch (ConflictException ex)
        {
            return new(null, warnings, RepairSourceIdentityUnavailable + ": " + ex.Message);
        }
    }

    private static string RepairSourceCurrencyReason(string code, Guid ownerId, string local, string remote,
        string relationship) => $"{code}: owner {DelegationReportFormatter.Short(ownerId)} local={local} remote={remote}. "
            + $"The desktop mirror is {relationship}; dispatch --worktree --start-ref {remote} and land it with "
            + $"land <owner> --from-task <repair> after Review.";

    private async Task<bool> ResumeQueuedClaimAsync(AgentTask claimed, Func<Task>? rollbackCreation, CancellationToken ct)
    {
        if (await _store.ClaimQueuedTaskSkipLockedAsync(claimed.Id, claimed.ConcurrencyToken, UtcNow(), ct) is null)
        {
            // A cancel, refinement or competing claim won. Only an unpublished creation
            // under the original repository lease grants rollback authority.
            await AbandonClaimAsync(claimed, ct);
            if (rollbackCreation is not null) await rollbackCreation();
            return false;
        }
        return !await CancelClosedCardClaimAsync(claimed, ct, rollbackCreation);
    }

    private sealed record BaselineCapture(string? Json, string? Warning, string? FailureReason);

    private async Task<BaselineCapture> CaptureProgressBaselineAsync(AgentTask task, DateTime capturedAt, CancellationToken ct)
    {
        if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
        {
            var context = await new TaskWorkspaceContextResolver(_store.Tasks.TaskWorkspaceContexts, _store.UnitOfWork, _store.RowLocks).ResolveCurrentAsync(task, ct);
            return RefOnlyCommittedSource.BaselineMatches(task, context, TaskProgressJson.TryReadBaseline(task.ProgressBaselineJson))
                ? new(task.ProgressBaselineJson, null, null)
                : new(null, null, "ref_only_baseline_identity_mismatch");
        }
        if (_progressGit is null || task.RepoPath is null || task.WorktreePath is null || task.WorktreeBranch is null)
            return new(null, null, "repair_source_identity_unavailable");

        var repo = await _progressGit.CanonicalDirectoryAsync(task.RepoPath, ct);
        var common = await _progressGit.CommonDirectoryAsync(repo, ct);
        var primaryRef = TaskCompletionProgressService.FullRef(task.WorktreeBranch);
        // CARD-2140 S3b-3: a direct slot task has no checkout before its slot is leased. Its baseline is the branch the
        // admission minted in the repository, with no registered checkout; completion reads its pushed tip.
        var directSlot = WindowsSlotCheckout.IsDirectPending(task);
        var primarySha = directSlot
            ? await _progressGit.RevParseCommitAsync(repo, primaryRef, ct)
            : await _progressGit.RevParseCommitAsync(task.WorktreePath, "HEAD", ct);
        if (!primarySha.Succeeded || primarySha.Sha is null)
            return new(null, null, "repair_source_identity_unavailable");

        var primaryRemote = await ObserveRemoteForBaselineAsync(repo, primaryRef, task.Id, ct);
        var primary = new ProgressSourceBaseline(
            repo, common, task.Id, directSlot ? null : task.WorktreePath, primaryRef, primarySha.Sha, primaryRemote);

        ProgressSourceBaseline? repair = null;
        string? warning = null;
        var pinNotes = new List<string>();
        if (task.RepairSourceTaskId is Guid ownerId)
        {
            var owner = await _store.Tasks.FindTaskUntrackedAsync(ownerId, ct);
            if (owner?.WorktreeBranch is null)
                return new(null, null, $"repair_source_identity_unavailable: {DelegationReportFormatter.Short(ownerId)}");
            var ownerRef = TaskCompletionProgressService.FullRef(owner.WorktreeBranch);
            var ownerSha = await _progressGit.RevParseCommitAsync(repo, ownerRef, ct);
            if (!ownerSha.Succeeded || ownerSha.Sha is null)
                return new(null, null, $"repair_source_identity_unavailable: {DelegationReportFormatter.Short(ownerId)} {owner.WorktreePath}");
            var ownerRemote = await ObserveRemoteForBaselineAsync(repo, ownerRef, task.Id, ct);
            if (ownerRemote.State == ProgressRemoteState.Unavailable)
                warning = $"progress=unavailable; reason={ownerRemote.Reason ?? "source_remote_unreadable"}";
            repair = new ProgressSourceBaseline(
                repo, common, owner.Id, owner.WorktreePath, ownerRef, ownerSha.Sha, ownerRemote);
            await RecordPinAsync("repair-local", ownerSha.Sha);
            if (ownerRemote is { State: ProgressRemoteState.Present, Sha: { } ownerRemoteSha })
                await RecordPinAsync("repair-remote", ownerRemoteSha);
        }

        await RecordPinAsync("primary-local", primarySha.Sha);
        if (primaryRemote is { State: ProgressRemoteState.Present, Sha: { } primaryRemoteSha })
            await RecordPinAsync("primary-remote", primaryRemoteSha);

        if (pinNotes.Count > 0)
        {
            var pinWarning = string.Join("; ", pinNotes);
            warning = warning is null ? pinWarning : $"{warning}; {pinWarning}";
        }

        var snapshot = new ProgressBaselineSnapshot(1, capturedAt, capturedAt, primary, repair);
        return new(TaskProgressJson.SerializeBaseline(snapshot), warning, null);

        async Task RecordPinAsync(string name, string sha)
        {
            var pinned = await _progressGit.PinBaselineAsync(repo, task.Id, name, sha, ct);
            if (!pinned.Succeeded)
                pinNotes.Add($"baseline pin failed: {name} reason={pinned.Reason ?? "pin_failed"}");
        }
    }

    private async Task<ProgressRemoteBaseline> ObserveRemoteForBaselineAsync(
        string repo, string fullRef, Guid taskId, CancellationToken ct)
    {
        var observed = await _progressGit!.ObserveExactRefAsync(repo, fullRef, null, taskId, ct);
        return new ProgressRemoteBaseline(observed.State, observed.Sha, observed.EndpointFingerprint, observed.Reason);
    }

    /// <summary>
    /// Non-arm-2 watchdog failure (CARD-2145). <see cref="AgentTask.ConcurrencyToken"/> is not an
    /// EF concurrency token, so the update compares the status, token, session, and attempt
    /// captured from the tracked row. Zero rows rolls back with no event, notification, release,
    /// or kill. The captured session and attempt are written with the failure, so dropping either
    /// comparison restores the sweep's snapshot. The tracked Dispatched snapshot is marked and
    /// then detached before the in-transaction save, the same gate as arm 2, so that save cannot
    /// write it back.
    /// </summary>
    private async Task<bool> TryFailNeverStartedConditionalAsync(
        AgentTask task, string reason, Guid notificationId,
        AgentTaskStatus capturedStatus, Guid capturedToken, Guid? capturedSessionId, int capturedAttempt,
        CancellationToken ct)
    {
        var now = UtcNow();
        var newToken = Guid.NewGuid();
        var release = false;
        await using (var tx = await _store.BeginAsync(ct))
        {
            var updated = await _store.FailNeverStartedConditionalAsync(
                task.Id, capturedStatus, capturedToken, capturedSessionId, capturedAttempt, reason, now, newToken, ct);
            if (updated != 1)
            {
                await tx.RollbackAsync(ct);
                _logger.LogInformation(
                    "Task {ShortId}: never-started conditional update matched no row; leaving the current attempt",
                    DelegationReportFormatter.Short(task.Id));
                // Zero rows stop here. The write stays in the else, so this is the only exit.
                return false;
            }
            else
            {
                // ExecuteUpdate does not refresh the tracker. Mark the Dispatched snapshot, then
                // detach it before SaveChanges so only the event and notification commit.
                // In-memory Failed fields are assigned only while detached, so a tracked snapshot
                // stays the attempt the sweep read.
                _store.Detach(task);
                task.Status = AgentTaskStatus.Failed;
                task.FailureReason = reason;
                task.FailureCode = null;
                task.CompletedAt = now;
                task.ConcurrencyToken = newToken;

                await StageFailureAsync(task, reason, now, notificationId, warning: null, git: null, ct);
                await _store.SaveAsync(ct);
                await tx.CommitAsync(ct);
                release = true;
            }
        }

        if (release)
        {
            _store.AttachIfDetached(task);
            await ReleaseFailedTaskAsync(task);
        }

        return true;
    }

    /// <summary>
    /// Arm 2's failure commit (CARD-0714). <see cref="AgentTask.ConcurrencyToken"/> is not an EF
    /// concurrency token, so the update itself compares status, token, session, dispatch time
    /// and reply watermark. Zero rows rolls back with no event, notification, release or kill.
    /// </summary>
    private async Task<bool> TryFailArm2ConditionalAsync(
        AgentTask task, string reason, Guid notificationId, Arm2Attempt observed, CancellationToken ct)
    {
        var addedBefore = _store.CaptureAddedEntities();
        try
        {
            if (!await WriteArm2FailureAsync(task, reason, notificationId, observed, ct))
                return false;
        }
        catch
        {
            // CARD-2866: the Failed event and the caller's notice outlive the rollback in the tracker, and the next
            // task's save would tell the caller that a task failed which still runs.
            await DiscardUncommittedHoldAsync(task, addedBefore);
            throw;
        }

        _queue.SupervisionChanged(task.Id);
        _store.Attach(task);
        await ReleaseTaskConsumersAsync(task);
        return true;
    }

    private async Task<bool> WriteArm2FailureAsync(
        AgentTask task, string reason, Guid notificationId, Arm2Attempt observed, CancellationToken ct)
    {
        var now = UtcNow();
        var newToken = Guid.NewGuid();
        await using var tx = await _store.BeginAsync(ct);
        var updated = await _store.FailArm2ConditionalAsync(
            observed.TaskId, observed.Token, observed.SessionId, observed.DispatchedAt, observed.RepliedAtSequence,
            reason, now, newToken, ct);
        if (updated != 1)
        {
            await tx.RollbackAsync(ct);
            _logger.LogInformation(
                "Task {ShortId}: arm 2 conditional update matched no row; leaving the current attempt",
                DelegationReportFormatter.Short(observed.TaskId));
            return false;
        }

        _store.Detach(task);
        task.Status = AgentTaskStatus.Failed;
        task.FailureReason = reason;
        task.CompletedAt = now;
        task.ConcurrencyToken = newToken;

        var failedEvent = new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = task.Id,
            Type = AgentTaskEventType.Failed,
            Detail = reason.Length <= 4000 ? reason : reason[..4000],
            At = now,
        };
        _store.Tasks.AddTaskEvent(failedEvent);
        await TaskSupervisionNoticeWriter.RecordFailureAsync(_store.Replies.SupervisionNotices, task, failedEvent, now, ct);
        if (task.ReplyTo == AgentTaskReplyTo.Session && task.ParentSessionId is not null)
        {
            var note = DelegationReportFormatter.BuildCompletionNote(
                task, _settings, reason, land: await LandCompletionFacts.LoadAsync(_store.Tasks.LandCompletion, task, ct));
            _store.Add(new AgentTaskLandNotification
            {
                Id = notificationId,
                TaskId = task.Id,
                SourceEventId = failedEvent.Id,
                Kind = LandNotificationKind.DeliveryFailure,
                ReplyTo = task.ReplyTo,
                ParentSessionId = task.ParentSessionId,
                Body = note.Body,
                ContentDigest = DelegationNoteDigest.Compute(reason),
                CreatedAt = now,
                NextAttemptAt = now,
                State = LandNotificationState.Queued,
            });
        }

        await _store.SaveAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private async Task<AgentTaskLandNotification?> FailAsync(
        AgentTask task, string reason, CancellationToken ct, AgentTaskFailureCode? failureCode = null,
        string? warning = null, string? git = null)
    {
        var now = UtcNow();
        task.Status = AgentTaskStatus.Failed;
        task.FailureReason = reason;
        task.FailureCode = failureCode;
        task.CompletedAt = now;
        task.ConcurrencyToken = Guid.NewGuid();
        var notification = await StageFailureAsync(task, reason, now, null, warning, git, ct);
        await _store.SaveAsync(ct);
        // CARD-0664 D-2: outside a claim transaction the Failed status is committed now; inside
        // one, the claim path calls ReleaseTaskConsumersAsync after its own commit.
        if (!_store.InTransaction)
            await ReleaseFailedTaskAsync(task);
        return notification;
    }

    private async Task<AgentTaskLandNotification?> StageFailureAsync(
        AgentTask task, string reason, DateTime now, Guid? deliveryFailureNotificationId,
        string? warning, string? git, CancellationToken ct)
    {
        var failedEvent = new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = task.Id,
            Type = AgentTaskEventType.Failed,
            Detail = reason.Length <= 4000 ? reason : reason[..4000],
            At = now,
        };
        _store.Tasks.AddTaskEvent(failedEvent);
        await TaskSupervisionNoticeWriter.RecordFailureAsync(_store.Replies.SupervisionNotices, task, failedEvent, now, ct);
        AgentTaskLandNotification? notification = null;
        if (task.ReplyTo == AgentTaskReplyTo.Session && task.ParentSessionId is not null)
        {
            var note = DelegationReportFormatter.BuildCompletionNote(task, _settings, reason, warning: warning, git: git,
                land: await LandCompletionFacts.LoadAsync(_store.Tasks.LandCompletion, task, ct));
            notification = new AgentTaskLandNotification
            {
                Id = deliveryFailureNotificationId ?? Guid.NewGuid(), TaskId = task.Id, SourceEventId = failedEvent.Id,
                Kind = LandNotificationKind.DeliveryFailure, ReplyTo = task.ReplyTo,
                ParentSessionId = task.ParentSessionId, Body = note.Body,
                ContentDigest = DelegationNoteDigest.Compute(reason),
                CreatedAt = now, NextAttemptAt = now, State = LandNotificationState.Queued,
            };
            _store.Add(notification);
            // The outbox owns delivery independently of optional checks and their budget.
            // Do not leave a legacy reminder armed to submit this same failure again.
            task.NextCheckAt = null;
        }
        return notification;
    }

    private async Task ReleaseFailedTaskAsync(AgentTask task)
    {
        await ReleaseTaskConsumersAsync(task);
        // CARD-1488/1497: a Failed task leaves no lease waiter, closing-line nudge or parent wait note.
        await TerminalTaskResidue.RetireAsync(task, _store.Tasks.TerminalResidue, _queue, _leaseWaiters, _logger, CancellationToken.None);
    }

    /// <summary>CARD-0664 D-2/D-3: best-effort release of a failed task's Launch rows after its commit.</summary>
    private Task ReleaseTaskConsumersAsync(AgentTask task)
    {
        _queue.SupervisionChanged(task.Id);
        _queue.CompletionSettled(task);
        return _workspaceUse?.ReleaseTaskConsumersAsync(task.Id, CancellationToken.None) ?? Task.CompletedTask;
    }

    /// <summary>
    /// CARD-0505. Takes the parallel advisory key inside the claim transaction and decides
    /// dispatch. LegacyOpen still takes the key; specialists and a missing service skip it.
    /// The candidate is still Queued, so it is not part of the parallel population.
    /// </summary>
    private async Task<bool> RefuseParallelAsync(AgentTask claimed, CancellationToken ct)
    {
        _refusedParallel = null;
        if (_dispatchConcurrency is null || AgentTaskRoles.IsSpecialist(claimed.Role))
            return false;
        if (!_store.InTransaction)
            throw new InvalidOperationException("Dispatch concurrency parallel admission requires the claim transaction.");
        await _store.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(hashtext({DispatchConcurrencyPolicy.ParallelAdvisoryKey}))", ct);
        var policy = await _dispatchConcurrency.ReadEffectiveAsync(claimed.ProjectId, ct);
        var population = DispatchConcurrencyPolicy.Count(await LoadDispatchPopulationAsync(ct), claimed.ProjectId);
        var decision = DispatchConcurrencyPolicy.DecideDispatch(policy, population, claimed.Role);
        if (decision.Admit)
            return false;
        _refusedParallel = decision;
        return true;
    }

    private Task<List<TaskPopulationRow>> LoadDispatchPopulationAsync(CancellationToken ct) =>
        _store.ListDispatchPopulationAsync(ct);

    private Task<AgentTask?> LockPreviousTokenOwnerAsync(AgentTask claimed, Guid sessionId, CancellationToken ct) =>
        _store.LockPreviousTokenOwnerAsync(sessionId, claimed.Id, ct);

    private static string FormatParallelHold(DispatchDecision decision)
    {
        var primary = decision.Exceeded.First(item =>
            item.Population == decision.Population && item.Axis == decision.Axis);
        var role = primary.Axis == DispatchConcurrencyPolicy.AxisRole && primary.Role is { Length: > 0 }
            ? $" role={primary.Role}"
            : string.Empty;
        var holders = string.Join(",", decision.ListedOccupantIds.Select(DelegationReportFormatter.Short));
        return "Held: dispatch concurrency parallel limit"
            + $" population={decision.Population} axis={decision.Axis}" + role
            + $" count={decision.Count} limit={decision.Limit} source={primary.Source}"
            + $" globalRevision={decision.Policy.GlobalRevision} projectRevision={decision.Policy.ProjectRevision}"
            + $" holders={holders}";
    }

    private async Task<ReuseOutcome> FinishParallelReuseAsync(AgentTask claimed, CancellationToken ct)
    {
        await FinishParallelHoldAsync(claimed, ct);
        return ReuseOutcome.HeldOnParallel;
    }

    private static bool StillWarm(Agent agent, Guid sessionId) =>
        agent.Status == AgentStatus.Idle
        && agent.PoolIdleSince is not null
        && Guid.TryParse(agent.PersistentSessionId, out var persisted)
        && persisted == sessionId;

    private Task LockPhysicalAgentAsync(Guid agentId, CancellationToken ct) =>
        _store.ExecuteSqlAsync($"""
            SELECT "Id" FROM "Agents" WHERE "Id" = {agentId} FOR UPDATE
            """, ct);

    private Task LockSessionKeyShareAsync(Guid sessionId, CancellationToken ct) =>
        _store.ExecuteSqlAsync($"""
            SELECT "Id" FROM "AgentSessions" WHERE "Id" = {sessionId} FOR KEY SHARE
            """, ct);

    /// <summary>
    /// Roll back the claim and refresh its task before callers use it after rollback.
    /// A rollback that itself throws (lost commit acknowledgement) still gets a fresh read.
    /// </summary>
    private async Task AbandonClaimAsync(AgentTask claimed, CancellationToken ct)
    {
        var candidate = _activeAdmissionCandidate;
        // Direct callers can retain tracked entities. Admission owns a queue snapshot and
        // reattaches the following candidates as needed, without rereading the whole queue.
        var reload = candidate is null
            ? _store.TrackedClaimReloadEntities()
            : [claimed];
        if (_store.InTransaction)
        {
            try
            {
                await _store.RollbackCurrentAsync(ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Capacity claim rollback failed");
            }

            try
            {
                await _store.DisposeCurrentAsync();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Capacity claim transaction dispose failed");
            }
        }

        if (candidate is null)
            _store.Discard();
        else
            candidate.ResetTracking();
        if (ct.IsCancellationRequested)
            return;
        foreach (var tracked in reload)
            await _store.ReloadAsync(tracked, ct);
    }

    private async Task CommitClaimWithoutLaunchAsync(AgentTask claimed, CancellationToken ct)
    {
        if (!_store.InTransaction)
            throw new InvalidOperationException("A non-launch claim exit requires the claim transaction.");
        await _store.SaveAsync(ct);
        if (_capacityRecovery is { IsEnabled: true }
            && await FindUnfinishedCapacityWaitAsync(claimed, ct) is { } wait)
        {
            await _capacityRecovery.ReleaseClaimReservationOnAsync(
                _store.Tasks.CapacityRecovery, claimed.Id, wait.ExecutionKind, "claim-not-launched", ct,
                _activeAdmissionCandidate?.Reservation);
        }

        await _store.CommitCurrentAsync(ct);
    }

    /// <summary>
    /// CARD-1593. A deterministic non-Postgres commit fault stays queued once, because the
    /// commit may still land. The next fault since the last dispatch or retry fails it.
    /// </summary>
    internal const int NonPostgresCommitFaultBound = 2;

    internal const string NonPostgresCommitFaultMarker = "capacity non-postgres commit fault";

    private async Task<LaunchCommit> ConsumeAndCommitLaunchAsync(
        AgentTask claimed, Guid sessionId, CancellationToken ct)
    {
        if (_landBoundary is not null)
            await _landBoundary.ReachedAsync("capacity-consume-before", claimed.Id, sessionId, ct);
        if (_capacityRecovery is { IsEnabled: true }
            && await FindUnfinishedCapacityWaitAsync(claimed, ct) is { } wait)
        {
            var redemption = await _capacityRecovery.RedeemOnAsync(
                _store.Tasks.CapacityRecovery, wait.Id, wait.ActionKey, wait.ExecutionKind,
                CapacityRedemptionPath.Dispatch, ct, consume: true, launchSessionId: sessionId,
                expectedGrantVersion: _activeAdmissionCandidate?.Reservation?.GrantVersion);
            if (!redemption.Ok)
            {
                await AbandonClaimAsync(claimed, ct);
                await using var diagnostics = await _store.BeginAsync(ct);
                if (await IsQueuedRevisionUnlockedAsync(claimed.Id,
                        _activeAdmissionCandidate?.ClaimRevision ?? claimed.ConcurrencyToken, ct))
                    await WarnCapacityConsumeRefusedAsync(claimed, redemption.Reason ?? "refused", ct);
                await diagnostics.CommitAsync(ct);
                return LaunchCommit.Refused;
            }
        }

        if (!_store.InTransaction)
            throw new InvalidOperationException("Capacity consume requires the claim transaction.");
        try
        {
            await _store.CommitCurrentAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            using var recoveryDeadline = new CancellationTokenSource(AdmissionDiagnosticBudget, _timeProvider);
            using var recovery = CancellationTokenSource.CreateLinkedTokenSource(ct, recoveryDeadline.Token);
            var token = recovery.Token;
            AgentTask? stored;
            try
            {
                await AbandonClaimAsync(claimed, token);
                stored = await _store.Tasks.FindTaskUntrackedSingleOrDefaultAsync(claimed.Id, token);
            }
            catch (Exception recoveryFailure) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(
                    "Could not reconcile commit acknowledgement for task {ShortId} ({ErrorType})",
                    DelegationReportFormatter.Short(claimed.Id), recoveryFailure.GetType().Name);
                throw new TimeoutException("The launch commit could not be reconciled.");
            }
            if (stored is null)
                throw;
            // An exact committed session owns recovery even when the original COMMIT lost its ack.
            if (stored.Status == AgentTaskStatus.Dispatched && stored.AgentSessionId == sessionId)
                return LaunchCommit.LostAck;

            if (IsAdmissionStorageFailure(ex)
                || stored.Status != AgentTaskStatus.Queued
                || stored.ConcurrencyToken != (_activeAdmissionCandidate?.ClaimRevision ?? claimed.ConcurrencyToken)
                || await NonPostgresCommitFaultsSinceDispatchOrRetryAsync(claimed.Id, token) + 1
                    >= NonPostgresCommitFaultBound)
                throw;

            await using var diagnostics = await _store.BeginAsync(token);
            if (await IsQueuedRevisionUnlockedAsync(claimed.Id, stored.ConcurrencyToken, token))
            {
                await RecordNonPostgresCommitFaultAsync(claimed, token);
                await WarnCapacityConsumeRefusedAsync(claimed, CapacityFailureLabel(ex), token);
            }
            await diagnostics.CommitAsync(token);
            return LaunchCommit.Refused;
        }

        return LaunchCommit.Committed;
    }

    /// <summary>
    /// Roll back before the admission pass classifies the exception. Only the atomic failure
    /// transition can release a still-queued task's reservation.
    /// </summary>
    private Task RollBackFailedLaunchAsync(AgentTask claimed, CancellationToken ct) =>
        !_store.InTransaction ? Task.CompletedTask : AbandonClaimAsync(claimed, ct);

    private Task WarnCapacityConsumeRefusedAsync(AgentTask claimed, string reason, CancellationToken ct) =>
        WarnOnceAsync(claimed, $"capacity consume refused: {reason}", ct);

    private async Task WarnOnceAsync(AgentTask claimed, string detail, CancellationToken ct)
    {
        if (await _store.HasWarningDetailAsync(claimed.Id, detail, ct))
            return;
        _store.Tasks.AddTaskEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = claimed.Id,
            Type = AgentTaskEventType.Warning,
            Detail = detail,
            At = UtcNow(),
        });
        await _store.SaveAsync(ct);
    }

    private async Task<int> NonPostgresCommitFaultsSinceDispatchOrRetryAsync(Guid taskId, CancellationToken ct)
    {
        // Dispatched or Retried. There is no Reopened task event; a card reopen does not requeue.
        var anchorAt = await _store.LatestDispatchOrRetryAtAsync(taskId, ct);
        return await _store.CountWarningsSinceAsync(taskId, NonPostgresCommitFaultMarker, anchorAt, ct);
    }

    private async Task RecordNonPostgresCommitFaultAsync(AgentTask claimed, CancellationToken ct)
    {
        _store.Tasks.AddTaskEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = claimed.Id,
            Type = AgentTaskEventType.Warning,
            Detail = NonPostgresCommitFaultMarker,
            At = UtcNow(),
        });
        await _store.SaveAsync(ct);
    }

    private string CapacityFailureLabel(Exception ex) => _store.CapacityFailureLabel(ex);

    private async Task<DispatchOneResult> FinishParallelHoldAsync(AgentTask claimed, CancellationToken ct)
    {
        var decision = _refusedParallel
            ?? throw new InvalidOperationException("Parallel hold is missing its decision.");
        _refusedParallel = null;
        var detail = FormatParallelHold(decision);
        var taskId = claimed.Id;
        await AbandonClaimAsync(claimed, ct);
        var previous = await _store.NewestHeldDetailAsync(taskId, ct);
        if (!string.Equals(previous, detail, StringComparison.Ordinal))
        {
            _store.Tasks.AddTaskEvent(new AgentTaskEvent
            {
                Id = Guid.NewGuid(),
                AgentTaskId = taskId,
                Type = AgentTaskEventType.Held,
                Detail = detail,
                At = UtcNow(),
            });
            await _store.SaveAsync(ct);
        }

        return DispatchOneResult.HeldOnParallel;
    }

    private enum LaunchCommit
    {
        Committed = 0,
        Refused = 1,
        LostAck = 2,
    }

    internal enum ReuseOutcome
    {
        /// <summary>No warm agent fits — spawn a fresh delegate (the pre-pool path).</summary>
        SpawnFresh = 0,

        /// <summary>A warm delegate took the task; its session gets the brief, no launch.</summary>
        Reused = 1,

        /// <summary>The pinned agent is mid-task; leave the task queued until it goes warm.</summary>
        WaitForAgent = 2,
        Expired = 3,

        /// <summary>CARD-0505: the parallel cap refused the claim. The task stays Queued.</summary>
        HeldOnParallel = 4,
    }

    /// <summary>
    /// Try to place the task on an agent that already exists. Pinned first (a follow-up, or a
    /// retried pin): a warm pool delegate is taken over, a busy one is waited for. Unpinned Shared
    /// tasks then shop the pool: same directory, same tier, live session — honouring each warm
    /// agent's reservation window, during which it answers only to the run that just used it.
    /// </summary>
    internal async Task<ReuseOutcome> TryReuseWarmAgentAsync(AgentTask claimed, DateTime now, CancellationToken ct)
    {
        // A reused process cannot change its environment. Honouring an override by reusing
        // anyway would mark the task running with the operator's overlay silently ignored.
        if (AgentLaunchEnv.Parse(claimed.LaunchEnvOverrideJson).Count > 0)
        {
            _logger.LogInformation(
                "Task {ShortId} carries a launch-env override — declining warm reuse so a fresh process can apply it",
                DelegationReportFormatter.Short(claimed.Id));
            return ReuseOutcome.SpawnFresh;
        }

        // CARD-0167 S3: the project's endpoints, read once, so the warm-pool predicate can compare
        // each candidate's projection with what this task would launch with.
        var projectEndpoints = await ProjectProviderEndpointsAsync(claimed.ProjectId, ct);
        // A pre-upgrade Frontier process can survive a server restart. Require the launch slug
        // here so the new ladder cannot hand work to the previous model or an unstamped session.
        var warmKind = _kindIntegrations.For(claimed.AgentKind);
        var expectedWarmModel = warmKind.PinsWarmModel(claimed.ModelLevel)
            ? warmKind.LevelModel(claimed.ModelLevel)
            : null;

        Agent? agent = null;

        if (claimed.AgentId is Guid pinnedId)
        {
            var pinned = await _store.Tasks.FindAgentTrackedAsync(pinnedId, ct);
            // Retired between create and dispatch — the spawn path falls back to a fresh delegate.
            if (pinned is null || pinned.WorkerArchivedAt != null)
                return ReuseOutcome.SpawnFresh;

            if (await _store.HasOpenReservationAsync(pinnedId, ct))
                return ReuseOutcome.WaitForAgent;

            // A STANDING agent (a user's own, or a supervised specialist) is not pool furniture and
            // has its own rules — see PlaceOnStandingAgentAsync.
            if (!pinned.IsPoolDelegate)
                return await PlaceOnStandingAgentAsync(claimed, pinned, now, ct);

            if (await LiveSessionIdOfAsync(pinned, ct) is null)
                return ReuseOutcome.SpawnFresh;

            // CARD-0221: a recovered Worktree delegate is Idle so the janitor can see it, but it
            // must never be handed to a Shared task — even if the directories happened to match.
            if (claimed.Workspace == WorkspaceMode.Shared
                && IsWorktreeWorkingDirectory(pinned.WorkingDirectory))
            {
                _logger.LogInformation(
                    "Task {ShortId} is pinned to worktree delegate '{Agent}' — declining reuse so a Shared task cannot inherit it",
                    DelegationReportFormatter.Short(claimed.Id), pinned.Name);
                return ReuseOutcome.SpawnFresh;
            }

            // A warm delegate of the wrong PROGRAM cannot run this task at all, so waiting for it
            // to free up would wait forever. The spawn path takes it instead — which relaunches
            // this same row on a session of the right kind (ResolveAgentAsync restamps
            // Agent.Kind), rather than typing a Grok brief into a live Claude.
            if (pinned.Kind != claimed.AgentKind)
            {
                _logger.LogInformation(
                    "Task {ShortId} is pinned to '{Agent}' but wants {Wanted} and the agent is {Actual} — relaunching it",
                    DelegationReportFormatter.Short(claimed.Id), pinned.Name, claimed.AgentKind, pinned.Kind);
                return ReuseOutcome.SpawnFresh;
            }

            // This process was launched with the pool row's recorded scope. A live environment
            // cannot be re-resolved for a new brief, so a differently-scoped pin must take the
            // same cold-launch path as a kind mismatch. ResolveAgentAsync keeps the row but the
            // spawn path gives it a fresh session and restamps PoolProjectId.
            if (pinned.PoolProjectId != claimed.ProjectId)
            {
                _logger.LogInformation(
                    "Task {ShortId} is pinned to warm delegate '{Agent}' with pool scope {ActualScope}, but needs {WantedScope} — relaunching it",
                    DelegationReportFormatter.Short(claimed.Id), pinned.Name,
                    pinned.PoolProjectId, claimed.ProjectId);
                return ReuseOutcome.SpawnFresh;
            }

            if (!InheritedEnvMatchesPool(pinned, claimed, projectEndpoints))
            {
                _logger.LogInformation(
                    "Task {ShortId} is pinned to warm delegate '{Agent}' whose inherited env does not match this task — relaunching it",
                    DelegationReportFormatter.Short(claimed.Id), pinned.Name);
                return ReuseOutcome.SpawnFresh;
            }

            if (pinned.Status != AgentStatus.Idle || pinned.PoolIdleSince is null)
                return ReuseOutcome.WaitForAgent;

            // Only a FREE pinned delegate reaches this: a busy one is waited for above, never
            // replaced by a second session mid-task (CARD-1481 repair). A requested alias is a
            // launch argument, on this claim or on any task this row already ran.
            if (!PoolDelegateRelease.MayWarmPool(claimed.RequestedModelAlias)
                || await _store.HasRequestedAliasTaskAsync(pinned.Id, ct))
            {
                _logger.LogInformation(
                    "Task {ShortId} is pinned to pool delegate '{Agent}' with requested alias {Alias} — relaunching so --model matches the task",
                    DelegationReportFormatter.Short(claimed.Id), pinned.Name, claimed.RequestedModelAlias);
                return ReuseOutcome.SpawnFresh;
            }

            if (!ClaudeEffortMatchesPool(pinned, claimed))
                return ReuseOutcome.SpawnFresh;

            agent = pinned;
        }
        else if (!PoolDelegateRelease.MayWarmPool(claimed.RequestedModelAlias))
        {
            _logger.LogInformation(
                "Task {ShortId} requested alias {Alias} — declining warm reuse so a fresh process can launch it",
                DelegationReportFormatter.Short(claimed.Id), claimed.RequestedModelAlias);
            return ReuseOutcome.SpawnFresh;
        }
        else if (_settings.PoolEnabled)
        {
            var reservationCutoff = now.AddMinutes(-Math.Max(0, _settings.PoolReservedForCallerMinutes));
            var warm = await _store.ListWarmPoolAgentsAsync(
                claimed.ModelLevel, claimed.ProjectId, claimed.AgentKind, claimed.RunnerId, ct);

            var candidates = warm
                .Where(a => SameDirectory(a.WorkingDirectory, claimed.WorkingDirectory))
                .Where(a => claimed.Workspace != WorkspaceMode.Shared
                    || !IsWorktreeWorkingDirectory(a.WorkingDirectory))
                .Where(a => InheritedEnvMatchesPool(a, claimed, projectEndpoints))
                .Where(a => ClaudeEffortMatchesPool(a, claimed))
                .Where(a => a.PoolReservedForRootTaskId == claimed.RootTaskId
                    || a.PoolIdleSince <= reservationCutoff)
                .ToList();
            var candidateSessions = candidates
                .Select(a => Guid.TryParse(a.PersistentSessionId, out var id) ? (Guid?)id : null)
                .OfType<Guid>().Distinct().ToList();
            if (expectedWarmModel is not null && candidateSessions.Count != 0)
            {
                candidateSessions = await _store.ListSessionsWithEffectiveModelAsync(
                    candidateSessions, expectedWarmModel, ct);
                var matchingSessions = candidateSessions.ToHashSet();
                candidates.RemoveAll(a => !Guid.TryParse(a.PersistentSessionId, out var id) || !matchingSessions.Contains(id));
            }
            var working = await _store.IsWorkingBatchAsync(candidateSessions, ct);
            agent = candidates
                .Where(a => !Guid.TryParse(a.PersistentSessionId, out var id)
                    || !working.GetValueOrDefault(id))
                // Same-run context first — that agent has just read the code this run cares
                // about; then the freshest context.
                .OrderByDescending(a => a.PoolReservedForRootTaskId == claimed.RootTaskId)
                .ThenByDescending(a => a.PoolIdleSince)
                .FirstOrDefault();
        }

        if (agent is null)
            return ReuseOutcome.SpawnFresh;

        var sessionId = await LiveSessionIdOfAsync(agent, ct, expectedWarmModel);
        if (sessionId is not Guid session)
            return ReuseOutcome.SpawnFresh;

        if (claimed.AgentKind == AgentKind.Grok)
        {
            var installed = await _store.Sessions.RequireSessionUntrackedAsync(session, ct);
            var desired = InstructionBundleComposer.Compose(InstructionBundles.ForDelegate(claimed.Kind, claimed.Role,
                await AgentBundleAttachments.LoadAsync(_store.Bundles, agent.Id, _logger, ct),
                InstructionBundles.ResolveRoleToolBundles(claimed.Role, _settings)));
            var receipt = GrokRulesRefreshService.Receipt(installed);
            if (!desired.IsEmpty && !GrokRulesRefreshService.CanReuse(installed, desired.Text))
                return ReuseOutcome.SpawnFresh;
            if (desired.IsEmpty && receipt is not null) return ReuseOutcome.SpawnFresh;
        }

        // Previous owner, then the live session, then the agent. Recheck before any mutation
        // so a stop that already holds the session meets this claim in the same order.
        var previous = await LockPreviousTokenOwnerAsync(claimed, session, ct);
        await LockSessionKeyShareAsync(session, ct);
        if (!await SessionIsLiveAsync(session, ct))
        {
            await _store.ReloadAsync(agent, ct);
            if (claimed.AgentId == agent.Id && await LiveSessionIdOfAsync(agent, ct) is not null)
                return ReuseOutcome.WaitForAgent;
            return ReuseOutcome.SpawnFresh;
        }

        await LockPhysicalAgentAsync(agent.Id, ct);
        await _store.ReloadAsync(agent, ct);
        if (agent.WorkerArchivedAt != null)
            return ReuseOutcome.SpawnFresh;
        if (!StillWarm(agent, session))
        {
            // A pin whose session is still live is busy, which is the base wait. A stop ends
            // that session, and base then spawns; a pool pick always spawns.
            if (claimed.AgentId == agent.Id && await LiveSessionIdOfAsync(agent, ct) is not null)
                return ReuseOutcome.WaitForAgent;
            return ReuseOutcome.SpawnFresh;
        }

        agent.Status = AgentStatus.Running;
        agent.PoolIdleSince = null;
        agent.PoolReservedForRootTaskId = null;
        agent.UpdatedAt = now;

        claimed.AgentId = agent.Id;
        claimed.AgentName = agent.Name;
        claimed.AgentSessionId = session;
        if (await ExpireClaimedOptionalWorkAsync(claimed, ct))
            return ReuseOutcome.Expired;
        // The parallel key is last. Removal of the unused raw token waits until the caller commits.
        if (await RefuseParallelAsync(claimed, ct))
            return await FinishParallelReuseAsync(claimed, ct);
        claimed.Status = AgentTaskStatus.Dispatched;
        claimed.DispatchedAt = now;
            await ResolveCeilingAsync(claimed, ct);
        claimed.ConcurrencyToken = Guid.NewGuid();
        ArmFirstCheck(claimed, now);

        // The session's environment still holds the PREVIOUS task's raw token — env can't change
        // on a live process. So the previous task's hash moves to THIS task: the delegate keeps
        // presenting the same bearer, and the server now resolves it to the work it is actually
        // doing. The task's own unused token is discarded after commit.
        if (previous is not null)
        {
            claimed.TokenHash = previous.TokenHash;
            previous.TokenHash = null;
        }

        _store.Tasks.AddTaskEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = claimed.Id,
            AgentSessionId = session,
            Type = AgentTaskEventType.Dispatched,
            ModelLevel = claimed.ModelLevel,
            Detail = $"Reused warm delegate '{agent.Name}' "
                + $"({ModelLevelAliases.For(claimed.AgentKind, claimed.ModelLevel)}) "
                + $"in {claimed.WorkingDirectory} — no cold start"
                + (previous is not null && previous.RootTaskId != claimed.RootTaskId
                    ? "; unrelated to its last task, focused /compact first"
                    : string.Empty),
            At = now,
        });

        _logger.LogInformation(
            "Task {ShortId} reusing warm delegate '{Agent}' (session {SessionId})",
            DelegationReportFormatter.Short(claimed.Id), agent.Name, session);
        return ReuseOutcome.Reused;
    }

    /// <summary>
    /// A pool process keeps its launch effort. Unknown stamps fail closed; standing seats and
    /// busy pins are handled before this comparison. Other providers retain their own gates.
    /// </summary>
    private bool ClaudeEffortMatchesPool(Agent agent, AgentTask task) =>
        task.AgentKind != AgentKind.ClaudeCode
        || (agent.PoolClaudeEffort is not null && string.Equals(agent.PoolClaudeEffort,
            ClaudeLaunchArgs.Effort(task.ModelLevel, task.Role, _settings.ClaudeEffortByRole),
            StringComparison.Ordinal));

    /// <summary>Match the candidate's inherited environment and provider projection.</summary>
    private bool InheritedEnvMatchesPool(
        Agent agent, AgentTask task, IReadOnlyDictionary<AgentKind, ProviderEndpoint>? projectEndpoints) =>
        InheritedEnvMatchesPool(agent, task, projectEndpoints, _settings.LlmEnvInheritance.Names);

    /// <summary>
    /// CARD-0167 S3: the pure predicate behind the warm-pool match, in two halves. CARD-0260's:
    /// the candidate's stored inherit-list snapshot against the task's, on the inherit-list names.
    /// Then (repair of Review e4b591eb D1) the provider-endpoint projection the candidate's process
    /// was LAUNCHED with (<see cref="Agent.PoolProviderProjectionJson"/>, stamped by every launch
    /// of the row from that launch's own map read; repair 2) against the projection this task would launch with NOW (the project's entry for the
    /// task's kind, as a fresh pool row in Inherit mode would get it). The current map is read for
    /// the task side only: a process launched with no endpoint never serves a task that expects
    /// one, a process launched through F never serves a task after F is cleared or changed, and a
    /// row that predates the stamp reads as launched with nothing. The comparison is Ordinal on
    /// the canonical fingerprint, so a Codex endpoint that differs only in its <c>-c</c> argv tail
    /// is a mismatch too. Placeholders compare as NAMES; nothing is resolved here.
    /// </summary>
    internal static bool InheritedEnvMatchesPool(
        Agent agent,
        AgentTask task,
        IReadOnlyDictionary<AgentKind, ProviderEndpoint>? projectEndpoints,
        IReadOnlyList<string> names)
    {
        if (!AgentLaunchEnv.ProjectionsEqual(
                AgentLaunchEnv.Parse(agent.LaunchEnvJson),
                AgentLaunchEnv.Parse(task.InheritedLaunchEnvJson),
                names))
        {
            return false;
        }

        var taskWouldGet = ProviderEndpointLayers.PoolFingerprint(
            task.AgentKind, projectEndpoints, ProviderEndpointMode.Inherit, agentEndpoint: null);
        return string.Equals(agent.PoolProviderProjectionJson, taskWouldGet, StringComparison.Ordinal);
    }

    /// <summary>The project's per-kind endpoints for the warm-pool predicate; none for a global-only task.</summary>
    private async Task<IReadOnlyDictionary<AgentKind, ProviderEndpoint>> ProjectProviderEndpointsAsync(
        Guid? projectId, CancellationToken ct)
    {
        if (projectId is not { } id)
            return ProviderEndpoint.NoEndpoints;

        var json = await _store.ReadProjectProviderEndpointsJsonAsync(id, ct);
        return ProviderEndpoint.ParseMap(json);
    }

    /// <summary>
    /// Standing agents keep the env the operator configured. When that disagrees with the
    /// task's inherited snapshot, record the differing NAMES (never values) so the mismatch
    /// is visible. Empty inherited (follow-up / pin skip) is not a mismatch to warn about.
    /// </summary>
    private void WarnIfStandingInheritedEnvDiffers(AgentTask claimed, Agent standing, DateTime now)
    {
        var names = _settings.LlmEnvInheritance.Names;
        var inherited = AgentLaunchEnv.Parse(claimed.InheritedLaunchEnvJson);
        if (AgentLaunchEnv.FilterTo(inherited, names).Count == 0)
            return;

        var differing = AgentLaunchEnv.DifferingNames(
            inherited,
            AgentLaunchEnv.Parse(standing.LaunchEnvJson),
            names);
        if (differing.Count == 0)
            return;

        _store.Tasks.AddTaskEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = claimed.Id,
            Type = AgentTaskEventType.Warning,
            Detail = $"Standing agent '{standing.Name}' launch env differs from inherited on: "
                + string.Join(", ", differing),
            At = now,
        });
    }

    /// <summary>
    /// Place a task pinned to a STANDING agent — a user's own agent, or a supervised specialist like
    /// the check interpreter (CARD-0047 slice 4A). The general capability behind "run this on my
    /// standing agent".
    ///
    /// <para>Until this existed, every pinned non-pool agent fell through to <c>SpawnFresh</c>, which
    /// creates a SECOND session and overwrites <see cref="Agent.PersistentSessionId"/>. For an
    /// AlwaysOn agent that is not merely wasteful — it points the row at a session the supervisor
    /// never started while the one it did start keeps running, so the two fight over the row for as
    /// long as both live.</para>
    ///
    /// <para>So: a live session takes the work, and NOTHING on the agent row is written.
    /// <c>PersistentSessionId</c> belongs to whoever launched the session, and
    /// <c>Status</c>/<c>PoolIdleSince</c>/<c>PoolReservedForRootTaskId</c> belong to the pool — a
    /// standing agent is in neither's gift.</para>
    ///
    /// <para>No live session and <see cref="Agent.AlwaysOn"/> means the supervisor is already on it
    /// (its sweep ensures every AlwaysOn agent that is not user-suspended has a session), so the task
    /// waits rather than racing it. A standing agent that nothing supervises keeps today's
    /// <c>SpawnFresh</c> behaviour — there is no one else to bring it up. From CARD-0140 the fresh
    /// session's program is the agent's own TUI profile (via <see cref="ResolveDelegateProgramAsync"/>),
    /// not the task-kind registry default that used to launch <c>claude.exe</c> under a Codex
    /// agent's name.</para>
    /// </summary>
    private async Task<ReuseOutcome> PlaceOnStandingAgentAsync(
        AgentTask claimed, Agent standing, DateTime now, CancellationToken ct)
    {
        if (claimed.SpecialistInputPolicyJson is not null) await _store.ReloadAsync(standing, ct);
        if (await _store.ClosesSeatAsync(standing.Id, ct))
            return ReuseOutcome.WaitForAgent;

        if (await LiveSessionIdOfAsync(standing, ct) is not Guid session)
            return standing.AlwaysOn ? ReuseOutcome.WaitForAgent : ReuseOutcome.SpawnFresh;

        // The standing agent's own row is not the evidence here. CARD-0138 keeps that column in
        // sync with the attached TUI profile, but the LIVE SESSION is still strictly better: it
        // names the program that is actually running. Only when that session names a delegate
        // kind: a legacy or hand-seeded row carries the enum's zero (Raw), which is absence of
        // evidence and must not refuse a dispatch (CARD-0084 S3).
        var live = await _store.Tasks.FindSessionUntrackedAsync(session, ct);
        var sessionKind = live?.AgentKind;
        if (sessionKind is { } running
            && running != claimed.AgentKind
            && AgentTaskService.DelegatableKinds.Contains(running))
        {
            // Loud, not queued: the pin names an agent that runs a different program, and no amount
            // of waiting changes that. Delivering anyway would type the brief into the wrong TUI.
            throw new SpecialistIdentityMismatchException(
                $"Task {DelegationReportFormatter.Short(claimed.Id)} runs on {claimed.AgentKind}, but "
                + $"it is pinned to agent '{standing.Name}' whose live session {session:D} is "
                + $"{running}. Pin it to a {claimed.AgentKind} agent, or create the task without a "
                + "kind so it runs on a fresh delegate.");
        }

        var adoptLegacyGeneration = false;
        if (claimed.SpecialistModelAlias is { } expectedAlias)
        {
            if (claimed.SpecialistInputPolicyJson is not null
                && await StandingSpecialistSeatPolicy.StartRefusalAsync(_store.Sessions.SpecialistSeatPolicy, standing, _settings, true, ct) is { } refusal)
                throw new SpecialistIdentityMismatchException(refusal);
            var currentAlias = DispatchModelAlias.Resolve(standing.Kind, standing.ModelLevel, standing.ModelId);
            if (standing.Kind != claimed.AgentKind || standing.ModelLevel != claimed.ModelLevel
                || !string.Equals(standing.ModelId, claimed.SpecialistModelId, StringComparison.Ordinal)
                || !string.Equals(live?.EffectiveModelId, claimed.SpecialistEffectiveModelId, StringComparison.Ordinal)
                || !string.Equals(currentAlias, expectedAlias, StringComparison.Ordinal)
                || (live?.EffectiveModelId is { } actualModel
                    && DispatchModelAlias.Resolve(claimed.AgentKind, claimed.ModelLevel, actualModel) != expectedAlias))
                throw new SpecialistIdentityMismatchException(
                    $"Specialist task {DelegationReportFormatter.Short(claimed.Id)} on '{standing.Name}' selected "
                    + $"{claimed.AgentKind}/{claimed.ModelLevel}/{expectedAlias}; current seat is "
                    + $"{standing.Kind}/{standing.ModelLevel}/{currentAlias}, live model {live?.EffectiveModelId ?? "unrecorded"}.");
            if (claimed.SpecialistSessionId is { } expectedSession)
            {
                var generationChanged = session != expectedSession
                    || live?.StartedAt != claimed.SpecialistSessionStartedAt;
                var profileChanged = live?.TuiProfileRevisionId != claimed.SpecialistProfileRevisionId;
                var canAdopt = generationChanged && CanAdoptLegacyCheckGeneration(claimed, standing, now);
                if (canAdopt && !profileChanged && live?.Status != SessionStatus.Running)
                    return ReuseOutcome.WaitForAgent;
                if (profileChanged || (generationChanged && !canAdopt))
                    throw new SpecialistIdentityMismatchException(
                        $"Specialist task {DelegationReportFormatter.Short(claimed.Id)} on '{standing.Name}' selected session "
                        + $"{expectedSession:D} at {claimed.SpecialistSessionStartedAt:O}; current session "
                        + $"{session:D} at {live?.StartedAt:O} has a different execution generation/profile.");
                adoptLegacyGeneration = generationChanged;
            }
        }

        // One task at a time on the LIVE composer. A brief delivered while the agent is mid-task
        // lands BETWEEN the running task's turns and corrupts both correlations — the same
        // invariant the warm pool holds. Occupancy is that session, not "any Dispatched row on
        // this agent": a Dispatched task whose AgentSessionId is a previous AlwaysOn generation
        // (or a dead session) must not block. That is the CARD-0079 zombie.
        var busy = await _store.SessionHasOtherOpenTaskAsync(standing.Id, claimed.Id, session, ct);
        if (busy)
            return ReuseOutcome.WaitForAgent;

        if (await ExpireClaimedOptionalWorkAsync(claimed, ct))
            return ReuseOutcome.Expired;
        // Previous owner, then the live session, then the agent. The same order as warm
        // reuse. Answer recovery locks that owner and then the session, so a KEY SHARE
        // taken first deadlocks against it. The agent lock serialises two specialists:
        // they skip the parallel key and the claim-start agent lock.
        var previous = await LockPreviousTokenOwnerAsync(claimed, session, ct);
        await LockSessionKeyShareAsync(session, ct);
        if (!await SessionIsLiveAsync(session, ct))
            return standing.AlwaysOn ? ReuseOutcome.WaitForAgent : ReuseOutcome.SpawnFresh;
        await LockPhysicalAgentAsync(standing.Id, ct);
        if (await RefuseParallelAsync(claimed, ct))
            return await FinishParallelReuseAsync(claimed, ct);
        if (previous is not null
            && (previous.Status == AgentTaskStatus.Dispatched
                || previous.Status == AgentTaskStatus.Working
                || previous.Status == AgentTaskStatus.Blocked))
            return ReuseOutcome.WaitForAgent;
        // The unlocked occupancy read above can admit both placers. Recheck after the
        // locks and before the hash moves, so the loser sees the committed occupant.
        if (await _store.SessionHasOtherOpenTaskAsync(standing.Id, claimed.Id, session, ct))
            return ReuseOutcome.WaitForAgent;
        WarnIfStandingInheritedEnvDiffers(claimed, standing, now);

        claimed.AgentName = standing.Name;
        claimed.AgentSessionId = session;
        if (adoptLegacyGeneration && claimed.SpecialistSessionId is { } oldSession)
        {
            _store.Tasks.AddTaskEvent(new AgentTaskEvent
            {
                Id = Guid.NewGuid(),
                AgentTaskId = claimed.Id,
                Type = AgentTaskEventType.Warning,
                Detail = $"Legacy Check adopted standing session generation {oldSession:D} "
                    + $"at {claimed.SpecialistSessionStartedAt:O} -> {session:D} at {live!.StartedAt:O}.",
                At = now,
            });
            claimed.SpecialistSessionId = session;
            claimed.SpecialistSessionStartedAt = live!.StartedAt;
        }
        claimed.Status = AgentTaskStatus.Dispatched;
        claimed.DispatchedAt = now;
            await ResolveCeilingAsync(claimed, ct);
        claimed.ConcurrencyToken = Guid.NewGuid();
        ArmFirstCheck(claimed, now);

        // The live process still presents the previous task's raw token — env can't change.
        // Move that hash onto this task and clear it on the previous row in the same save,
        // so the assignment endpoint resolves the bearer to the work now on the session.
        // This task's unused token is discarded after the caller commits.
        if (previous is not null)
        {
            claimed.TokenHash = previous.TokenHash;
            previous.TokenHash = null;
        }

        _store.Tasks.AddTaskEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = claimed.Id,
            AgentSessionId = session,
            Type = AgentTaskEventType.Dispatched,
            ModelLevel = claimed.ModelLevel,
            Detail = $"Delivered into standing agent '{standing.Name}'s live session",
            At = now,
        });

        _logger.LogInformation(
            "Task {ShortId} delivered into standing agent '{Agent}'s live session {SessionId}",
            DelegationReportFormatter.Short(claimed.Id), standing.Name, session);
        return ReuseOutcome.Reused;
    }

    private bool CanAdoptLegacyCheckGeneration(AgentTask task, Agent standing, DateTime now) =>
        task.Role == StandingSpecialistSeatPolicy.Role
        && task.SpecialistInputPolicyJson is null
        && task.SpecialistSessionStartedAt is not null
        && task.AgentId == standing.Id
        && string.Equals(standing.Slug, CheckInterpreterProvisioner.Slug(_settings), StringComparison.OrdinalIgnoreCase)
        && standing.AlwaysOn
        && !standing.IsPoolDelegate
        && (standing.StandingSpecialistRole is null or StandingSpecialistSeatPolicy.Role)
        && (standing.StandingSpecialistOwnerId is null || standing.StandingSpecialistOwnerId == standing.Id)
        && (task.ExecutionDeadlineAt is null || task.ExecutionDeadlineAt > now);

    /// <summary>
    /// The brief for a reused session — preceded, when the new work is UNRELATED to what the
    /// session last did, by a focused /compact: shrink the old context down to whatever could help
    /// the new task before the task arrives. Same-run follow-ups skip it — their old context is
    /// exactly the value being reused.
    ///
    /// <para>Each enqueue is independently fault-isolated (CARD-0077). The compact delivers
    /// INLINE on a live idle session (measured 106 s on the live miss), and a single try around
    /// both calls used to lose the brief silently: a non-OCE throw logged a false "queued"
    /// claim, and an HttpClient timeout (TaskCanceledException, an OCE subclass) escaped the
    /// catch entirely. A failure in either is logged accurately and raised as an incident; the
    /// other still runs.</para>
    /// </summary>
    internal async Task DeliverReuseMessagesAsync(AgentTask task, CancellationToken ct)
    {
        if (task.AgentSessionId is not Guid session)
            return;

        var previousRoot = await _store.PreviousSessionRootAsync(session, task.Id, task.DispatchedAt, ct);

        // The live session's own kind (CARD-0084 S1 / CARD-0117 S3). Looked up BEFORE the compact
        // so a kind that does not implement /compact as housekeeping never receives one. A missing
        // session row is not evidence and sends nothing; the brief's own rendering keeps the
        // existing ?? ClaudeCode default so no current rendering changes.
        var sessionRow = await _store.ReadReuseSessionColumnsAsync(session, ct);
        var sessionKind = sessionRow?.AgentKind;

        // A specialist task NEVER compacts its session. Every run is its own root, so the
        // "unrelated work" test is true of every single one — and it is exactly wrong here: the
        // specialist's work is homogeneous, and the accumulated experience of reading bundles is
        // the whole reason it is a standing agent rather than a fresh Claude per check.
        var unrelated = !AgentTaskRoles.IsSpecialist(task.Role)
            && previousRoot is not null && previousRoot != task.RootTaskId;

        var compact = sessionKind is AgentKind kind
            ? ProviderContractCatalog.For(kind).RefocusCompact
            : null;
        var compactSupported = compact is { State: AgentTuiCapabilityState.Supported, Command: not null };

        if (unrelated && compactSupported && task.DispatchedAt is DateTime dispatched
            && sessionRow is not null && sessionKind is AgentKind refocusKind)
        {
            // One line: a slash command is parsed from the submitted composer text, and the
            // focus argument tells the summariser what the surviving context must serve.
            // Type only the catalog's declared Command — never a guessed body.
            await TryEnqueueReuseAsync(
                task, session,
                DispatchRefocusIdentity.Body(compact!.Command!, task.Goal),
                "refocus compact", DispatchRefocusIdentity.Key(new DispatchBriefEnsureRequest(
                    task.Id, task.Attempt, session, dispatched, sessionRow.StartedAt), refocusKind), ct);
        }

        var refocus = unrelated && !compactSupported;
        if (ReuseEnqueueOverride is not null)
        {
            var briefKind = sessionKind ?? AgentKind.ClaudeCode;
            var reported = await RunnerBoundDelivery.ReportedBackendAsync(_runners, sessionRow?.RunnerId, ct);
            var brief = FitBriefForTyping(
                task, _settings, CeilingsForBrief(_ptyProfile?.Ceilings, sessionRow?.RunnerCwd, _settings, reported),
                _logger, briefKind,
                refocus: refocus,
                runnerCwd: sessionRow?.RunnerCwd,
                stageRemoteSpill: string.IsNullOrWhiteSpace(sessionRow?.RunnerCwd)
                    ? null
                    : spill => _queue.StageRemoteSpill(session, sessionRow!.RunnerCwd!, spill));
            await TryEnqueueReuseAsync(task, session, brief, "brief", null, ct);
            return;
        }

        await TryEnsureReuseBriefAsync(task, session, sessionRow?.StartedAt, refocus, ct);
    }

    internal async Task EnsureLaunchBriefAsync(
        AgentTask task, Guid sessionId, DateTime? sessionStartedAt, CancellationToken ct, bool refocus = false)
    {
        if (task.DispatchedAt is not DateTime dispatched || sessionStartedAt is not DateTime started)
        {
            _logger.LogWarning(
                "Task {ShortId}: brief ensure skipped; dispatch time or session generation is missing",
                DelegationReportFormatter.Short(task.Id));
            return;
        }

        await _queue.EnsureDispatchBriefAsync(new DispatchBriefEnsureRequest(
            task.Id, task.Attempt, sessionId, dispatched, started, refocus), ct);
    }

    private async Task TryEnsureReuseBriefAsync(
        AgentTask task, Guid session, DateTime? sessionStartedAt, bool refocus, CancellationToken ct)
    {
        try
        {
            await EnsureLaunchBriefAsync(task, session, sessionStartedAt, ct, refocus);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex, "Task {ShortId}: reuse brief was not queued ({Message})",
                DelegationReportFormatter.Short(task.Id), ex.Message);
            await RecordReuseEnqueueFailedAsync(task, session, "brief", ex, ct);
        }
    }

    /// <summary>
    /// CARD-0077 test seam. Production is null and uses <see cref="SessionMessageQueueService"/>.
    /// Tests set this to throw on one body without losing the other.
    /// </summary>
    internal Func<Guid, string, CancellationToken, Task>? ReuseEnqueueOverride { get; set; }

    private async Task TryEnqueueReuseAsync(
        AgentTask task, Guid session, string body, string what, string? conversationKey, CancellationToken ct)
    {
        try
        {
            if (ReuseEnqueueOverride is { } enqueue)
                await enqueue(session, body, ct);
            else
                await _queue.EnqueueAsync(
                    session, body, MessageSendMode.WhenIdle, ct, QueuedMessageOrigin.Delegation,
                    conversationKey: conversationKey,
                    executionDeadlineAt: task.ExecutionDeadlineAt, executionTaskId: task.Id);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Not "queued but could not be delivered yet": EnqueueAsync persists then delivers
            // inline, so a throw here means this row may not exist at all. The spawn path's
            // "rows are persisted before the runner is probed" contract does not hold here.
            _logger.LogWarning(
                ex, "Task {ShortId}: reuse {What} was not queued ({Message})",
                DelegationReportFormatter.Short(task.Id), what, ex.Message);
            await RecordReuseEnqueueFailedAsync(task, session, what, ex, ct);
        }
    }

    private async Task RecordReuseEnqueueFailedAsync(
        AgentTask task, Guid session, string what, Exception ex, CancellationToken ct)
    {
        if (task.AgentId is not Guid agentId)
            return;

        var message =
            $"Reuse {what} was not queued for task {DelegationReportFormatter.Short(task.Id)}: {ex.Message}";
        _store.Tasks.AddIncident(new AgentIncident
        {
            Id = Guid.NewGuid(),
            AgentId = agentId,
            SessionId = session,
            Kind = AgentIncidentKind.DeliveryTransportFailed,
            Severity = AlertSeverity.Warning,
            Message = message,
            FailureReason = ex.GetType().Name,
            CreatedAt = UtcNow(),
        });
        await _store.SaveAsync(ct);
    }

    internal Task<int> RecoverBlockedTaskSyncAsync(CancellationToken ct) =>
        _blockedTaskSync?.SweepAsync(ct) ?? Task.FromResult(0);

    /// <summary>CARD-1082 D-5. Fast-forward accepted settlement sync debt. Absent, the tick does nothing.</summary>
    internal Task<int> RecoverSettlementSyncAsync(CancellationToken ct) =>
        _settlementSync?.SweepAsync(ct) ?? Task.FromResult(0);

    /// <summary>
    /// CARD-0691 D-1: release enforced by state. A pool delegate that is not Stopped, has no pool
    /// state (<c>PoolIdleSince</c> null), no open task, no SourceLanding task, a live session, and
    /// whose newest task completed more than <see cref="DelegationSettings.PoolReleaseGraceSeconds"/>
    /// ago was forgotten by whichever terminal writer settled it (a reported failure before D-2, a
    /// cancel whose kill threw, ...). Apply settlement's own rule (<see cref="PoolDelegateRelease"/>):
    /// a Shared delegate with a Starting/Running session goes warm, anything else is killed and its
    /// row removed only once the session is terminal. A mid-turn session is deferred, like the
    /// janitor defers one. The grace keeps this off a settlement in flight, which releases itself.
    /// </summary>
    internal async Task<int> ReleaseUnownedPoolDelegatesAsync(CancellationToken ct)
    {
        if (_terminalSeatRelease is not null)
        {
            await _terminalSeatRelease.DiscoverScheduledAsync(ct);
            await _terminalSeatRelease.ReclaimScheduledAsync(ct);
        }
        if (_settings.PoolReleaseGraceSeconds <= 0)
            return 0;

        var candidates = (await _store.ListUnownedPoolCandidatesAsync(ct))
            .Select(a => (Agent: a, SessionId: Guid.TryParse(a.PersistentSessionId, out var sid) ? sid : (Guid?)null))
            .Where(c => c.SessionId.HasValue)
            .Select(c => (c.Agent, SessionId: c.SessionId!.Value))
            .ToList();
        if (candidates.Count == 0)
            return 0;

        var sessionIds = candidates.Select(c => c.SessionId).Distinct().ToList();
        var liveStatus = await _store.ListLiveSessionStatusesAsync(sessionIds, ct);
        candidates = candidates.Where(c => liveStatus.ContainsKey(c.SessionId)).ToList();
        if (candidates.Count == 0)
            return 0;

        var agentIds = candidates.Select(c => c.Agent.Id).ToList();
        var owned = (await _store.ListPoolReleaseTasksAsync(agentIds, ct))
            .GroupBy(t => t.AgentId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var now = UtcNow();
        var cutoff = now.AddSeconds(-_settings.PoolReleaseGraceSeconds);
        var due = candidates
            .Select(c => (c.Agent, c.SessionId, Tasks: owned.GetValueOrDefault(c.Agent.Id)))
            .Where(c => c.Tasks is { Count: > 0 }
                && !c.Tasks.Any(t => t.Sourced)
                && !c.Tasks.Any(t => t.Status is AgentTaskStatus.Queued or AgentTaskStatus.Dispatched
                    or AgentTaskStatus.Working or AgentTaskStatus.Blocked))
            .Select(c => (c.Agent, c.SessionId,
                Newest: c.Tasks!.Where(t => t.CompletedAt != null).MaxBy(t => t.CompletedAt)))
            .Where(c => c.Newest is not null && c.Newest.CompletedAt <= cutoff)
            .ToList();
        if (due.Count == 0)
            return 0;

        var working = await _store.IsWorkingBatchAsync(
            due.Select(d => d.SessionId).Distinct().ToList(), ct);
        var dueIds = due.Select(d => d.Agent.Id).ToList();
        var incidentAgentIds = (await _store.ListIncidentAgentIdsAsync(dueIds, ct)).ToHashSet();

        var acted = 0;
        foreach (var (agent, sessionId, newest) in due)
        {
            var settled = DelegationReportFormatter.Short(newest!.Id);
            if (working.GetValueOrDefault(sessionId))
            {
                _logger.LogWarning(
                    "Pool release of delegate '{Name}' deferred: session {SessionId} is mid-turn although task {ShortId} settled {Status} at {At:O}",
                    agent.Name, sessionId, settled, newest.Status, newest.CompletedAt);
                continue;
            }

            if (_settings.PoolEnabled && newest.Workspace == WorkspaceMode.Shared
                && liveStatus[sessionId] is SessionStatus.Starting or SessionStatus.Running
                && PoolDelegateRelease.MayWarmPool(newest.RequestedModelAlias))
            {
                PoolDelegateRelease.PoolWarm(agent, newest.RootTaskId, now);
                _logger.LogWarning(
                    "Pool release sweep pooled delegate '{Name}' warm: task {ShortId} settled {Status} at {At:O} and nothing released it (CARD-0691)",
                    agent.Name, settled, newest.Status, newest.CompletedAt);
                acted++;
                continue;
            }

            // Shared pooling retains ownership. An unpooled remote Shared seat needs the
            // same conditional protection as a Worktree seat before the destructive arm.
            if (_terminalSeatRelease is not null
                && await _terminalSeatRelease.TryHandleTaskAsync(newest.Id, ct)) continue;

            // An interrupted settlement can leave the agent outside the idle pool. Give it
            // the same guarded retirement as RemoveEphemeralAgentAsync, never a raw stop.
            if (newest.Status is AgentTaskStatus.Failed or AgentTaskStatus.Canceled
                || newest.Workspace == WorkspaceMode.Worktree && newest.CompletedAt <= now - FinishedIdleLimit)
            {
                PoolDelegateRelease.MarkIdleForJanitor(agent, now);
                acted++;
                continue;
            }

            var outcome = await PoolDelegateRelease.KillAndVerifyAsync(
                _store.Tasks.PoolRelease, agent, sessionId, _sessions.KillAsync, _logger, _runtime, ct);
            if (outcome == PoolDelegateRelease.KillOutcome.SessionTerminal)
            {
                FinishPoolRetire(agent, incidentAgentIds.Contains(agent.Id), now);
                _logger.LogWarning(
                    "Pool release sweep retired delegate '{Name}': task {ShortId} settled {Status} at {At:O} and nothing released it (CARD-0691)",
                    agent.Name, settled, newest.Status, newest.CompletedAt);
            }
            else
            {
                PoolDelegateRelease.MarkIdleForJanitor(agent, now);
                await PoolDelegateRelease.RecordUnresolvedOnceAsync(_store.Tasks.PoolRelease, agent.Id, sessionId,
                    $"The pool-release sweep killed session {sessionId} of delegate {agent.Name} (task {settled} settled "
                    + $"{newest.Status}) and it is still live; the row is kept Idle for the janitor.", now, ct);
                _logger.LogWarning(
                    "Pool release sweep kept delegate '{Name}' Idle for the janitor: session {SessionId} is still live after the kill",
                    agent.Name, sessionId);
            }
            acted++;
        }

        if (acted > 0)
            await _store.SaveAsync(ct);
        return acted;
    }

    /// <summary>
    /// Retire warm delegates that outstayed their welcome: idle past the TTL, or beyond the
    /// per-directory cap (oldest first). This bound is what makes "keep Claudes warm" a trade
    /// instead of a leak.
    ///
    /// <para>CARD-0221: rows that carry an <see cref="AgentIncident"/> are left <c>Stopped</c>
    /// instead of deleted (incidents cascade with the agent). A second pass sweeps pool delegates
    /// whose session is already terminal and who have no open task — the eight CARD-0085 Worktree
    /// rows that recovery used to abandon as <c>Running</c>.</para>
    ///
    /// <para>CARD-1719: a Failed owner whose recorded mirror is clean and equal to origin is
    /// released through <see cref="RunnerSlotService.ReleaseForGhostSweepAsync"/> after
    /// <see cref="GhostSeatRelease.IdleMinutes"/> when the qualified coordinator does not own
    /// the task. A dirty, unpushed or unknown mirror keeps the seat.</para>
    /// </summary>
    internal async Task<int> RetireIdleWarmAgentsAsync(CancellationToken ct)
    {
        var pool = await _store.ListRetirablePoolAgentsAsync(ct);
        if (pool.Count == 0)
            return 0;

        // A remote seat's idle TTL is never stronger authority than the conditional
        // coordinator. Exclude held seats from both retirement and stale-row deletion.
        if (_terminalSeatRelease is { AutomaticEnabled: true })
        {
            var poolIds = pool.Select(a => a.Id).ToArray();
            var remoteTasks = await _store.ListWarmPoolRunnerTasksNewestFirstAsync(poolIds, ct);
            foreach (var task in remoteTasks.Where(_terminalSeatRelease.OwnsAutomaticPath)
                .DistinctBy(t => t.AgentId))
            {
                await _terminalSeatRelease.TryHandleTaskAsync(task.Id, ct);
                pool.RemoveAll(a => a.Id == task.AgentId);
            }
        }

        var now = UtcNow();
        var cutoff = now.AddMinutes(-Math.Max(1, _settings.PoolIdleRetireMinutes));
        var warm = pool
            .Where(a => a.Status == AgentStatus.Idle && a.PoolIdleSince != null)
            .ToList();
        var retire = new HashSet<Agent>(warm.Where(a => !_settings.PoolEnabled || a.PoolIdleSince <= cutoff));

        // Per (directory, KIND), not per directory: the cap bounds how many warm processes of one
        // program sit in one place, and two programs are two pools. Counting them together would
        // let three warm Claudes evict the only warm Grok in that directory — retiring the delegate
        // no Claude task could ever have used, and leaving the cap spent on rows the Grok tasks
        // there cannot claim.
        foreach (var surplus in warm
            .GroupBy(a => (
                Directory: PoolDirectoryKey(a.WorkingDirectory),
                a.Kind))
            .SelectMany(g => g.OrderByDescending(a => a.PoolIdleSince)
                .Skip(Math.Max(0, _settings.PoolMaxIdlePerDirectory))))
        {
            retire.Add(surplus);
        }

        var parsed = pool
            .Select(a => (
                Agent: a,
                SessionId: Guid.TryParse(a.PersistentSessionId, out var sid) ? sid : (Guid?)null))
            .ToList();
        var sessionIds = parsed
            .Where(p => p.SessionId.HasValue)
            .Select(p => p.SessionId!.Value)
            .Distinct()
            .ToList();
        var liveSessionIds = new HashSet<Guid>();
        // CARD-0691 D-3: the stale arm removes rows without a kill, so it may only take a row whose
        // session is terminal. Created and Stopping (a kill that threw) are not.
        var unfinishedSessionIds = new HashSet<Guid>();
        var sessionStartedAt = new Dictionary<Guid, DateTime>();
        var sessionStatus = new Dictionary<Guid, SessionStatus>();
        var sessionRunnerIds = new Dictionary<Guid, string?>();
        if (sessionIds.Count > 0)
        {
            foreach (var row in await _store.ListUnfinishedSessionsAsync(sessionIds, ct))
            {
                unfinishedSessionIds.Add(row.Id);
                sessionStartedAt[row.Id] = row.StartedAt;
                sessionStatus[row.Id] = row.Status;
                sessionRunnerIds[row.Id] = row.RunnerId;
                if (row.Status is SessionStatus.Starting or SessionStatus.Running)
                    liveSessionIds.Add(row.Id);
            }
        }

        var agentIds = pool.Select(a => a.Id).ToList();
        var busyAgentIds = (await _store.ListBusyAgentIdsAsync(agentIds, ct)).ToHashSet();
        var sourcedOwnerIds = (await _store.ListSourcedOwnerIdsAsync(agentIds, ct)).ToHashSet();

        // CARD-1610: Working is kept however old the transcript is. A Created/Stopping session, a
        // Running session with no proved generation, or a remote inventory that has not answered
        // cannot prove idle. Only the current Failed owner of a proved generation is held.
        var uncertainSessionIds = new HashSet<Guid>();
        foreach (var sid in unfinishedSessionIds)
        {
            var live = liveSessionIds.Contains(sid);
            var started = sessionStartedAt.GetValueOrDefault(sid);
            if (!live
                || (live && started == default)
                || _runtime?.RemoteInventoryPending(sessionRunnerIds.GetValueOrDefault(sid)) == true)
                uncertainSessionIds.Add(sid);
        }

        var ownerSessions = new Dictionary<Guid, (SessionStatus Status, DateTime StartedAt)>(unfinishedSessionIds.Count);
        foreach (var sid in unfinishedSessionIds)
            ownerSessions[sid] = (sessionStatus[sid], sessionStartedAt[sid]);
        var terminalOwners = await FailedTaskSessionOwnership.CurrentOwnersAsync(
            _store.Tasks.FailedOwnership, ownerSessions, includeSettled: true, ct);
        // Only Failed owners have the unconditional TTL hold and FailedTaskSessionHeld item.
        var failedLiveSessionIds = terminalOwners.Where(pair => pair.Value.Status == AgentTaskStatus.Failed)
            .Select(pair => pair.Key).ToHashSet();

        // Protect in both the TTL and cap arms. Query the whole warm set so a protected cap
        // member is replaced by the next oldest idle member, never another worker.
        var warmSessions = parsed.Where(p => warm.Contains(p.Agent) && p.SessionId.HasValue)
            .Select(p => p.SessionId!.Value).Distinct().ToList();
        var workingSessions = await _store.IsWorkingBatchAsync(warmSessions, ct);
        // Absent transcript evidence does not prove idle. Zero rows and rows with no turn
        // boundary are retained on this TTL pass, the cap pass, and the pre-kill recheck.
        var missingTurnBoundary = await SessionsWithoutTurnBoundaryAsync(warmSessions, ct);
        var lastTranscript = warmSessions.Count == 0
            ? new Dictionary<Guid, DateTime>()
            : await _store.LatestTranscriptAtBySessionAsync(warmSessions, ct);
        var protectedAgents = parsed.Where(p => p.SessionId is Guid sid
                && (busyAgentIds.Contains(p.Agent.Id)
                    || (liveSessionIds.Contains(sid) && workingSessions.GetValueOrDefault(sid))
                    || uncertainSessionIds.Contains(sid)
                    || failedLiveSessionIds.Contains(sid)
                    || missingTurnBoundary.Contains(sid)))
            .Select(p => p.Agent).ToHashSet();
        var acted = 0;
        // Before the protected loop stamps PoolIdleSince to now. Completion and fresh session
        // activity bound the idle clock. Scan terminal owners outside the TTL retire set (production TTL is
        // 60 minutes). AutomaticEnabled off does not own these seats; OwnsAutomaticPath does.
        acted += await ReleaseTerminalPoolSeatsAsync(
            parsed, terminalOwners, sessionStatus, sessionRunnerIds, sessionStartedAt, uncertainSessionIds,
            missingTurnBoundary, workingSessions, busyAgentIds, sourcedOwnerIds, retire, protectedAgents, now, ct);
        warm.RemoveAll(a => a.Status == AgentStatus.Stopped);
        foreach (var agent in retire.Where(protectedAgents.Contains).ToList())
        {
            retire.Remove(agent);
            if (sourcedOwnerIds.Contains(agent.Id))
                continue;
            agent.PoolIdleSince = now;
            if (!Guid.TryParse(agent.PersistentSessionId, out var sid))
            {
                acted++;
                continue;
            }

            if (workingSessions.GetValueOrDefault(sid) && lastTranscript.TryGetValue(sid, out var at))
            {
                _logger.LogWarning(
                    "Deferred retirement of warm delegate '{Name}': session {Id} is mid-turn (last transcript {At:O}). Detection only; the session is never killed.",
                    agent.Name, sid, at);
            }
            else
            {
                _logger.LogWarning(
                    "Deferred retirement of warm delegate '{Name}': session {Id} is retained (idle or safe release unproved).",
                    agent.Name, sid);
            }

            acted++;
        }
        foreach (var group in warm.GroupBy(a => (Directory: PoolDirectoryKey(a.WorkingDirectory), a.Kind)))
        {
            var needed = group.Count() - Math.Max(0, _settings.PoolMaxIdlePerDirectory)
                - group.Count(retire.Contains);
            foreach (var extra in group.Where(a => !retire.Contains(a) && !protectedAgents.Contains(a))
                .OrderBy(a => a.PoolIdleSince).Take(Math.Max(0, needed)))
                retire.Add(extra);
        }

        var stale = new HashSet<Agent>();
        foreach (var row in parsed)
        {
            if (retire.Contains(row.Agent))
                continue;
            if (row.SessionId is Guid sid && unfinishedSessionIds.Contains(sid))
                continue;
            if (busyAgentIds.Contains(row.Agent.Id))
                continue;
            if (sourcedOwnerIds.Contains(row.Agent.Id))
                continue;
            if (!await PoolDelegateRelease.IsSessionTerminalAsync(_store.Tasks.PoolRelease, row.SessionId, _runtime, ct))
                continue;
            stale.Add(row.Agent);
        }

        acted += await RecordPooledWorkingPastTtlAsync(
            pool, sessionStartedAt, liveSessionIds, workingSessions, busyAgentIds, failedLiveSessionIds,
            lastTranscript, now, ct);

        var incidentAgentIds = (await _store.ListIncidentAgentIdsAsync(agentIds, ct)).ToHashSet();

        var retireSessionIds = retire
            .Select(agent => Guid.TryParse(agent.PersistentSessionId, out var sid) ? sid : (Guid?)null)
            .Where(sid => sid.HasValue)
            .Select(sid => sid!.Value)
            .Distinct()
            .ToList();
        var recheckWorking = await _store.IsWorkingBatchAsync(retireSessionIds, ct);
        var recheckRows = new List<(Guid Id, SessionStatus Status, DateTime StartedAt, string? RunnerId)>();
        if (retireSessionIds.Count > 0)
        {
            foreach (var row in await _store.ListUnfinishedSessionsAsync(retireSessionIds, ct))
            {
                recheckRows.Add((row.Id, row.Status, row.StartedAt, row.RunnerId));
            }
        }
        var recheckUnfinished = recheckRows
            .Where(s => s.Status is SessionStatus.Created or SessionStatus.Stopping
                || s.StartedAt == default
                || _runtime?.RemoteInventoryPending(s.RunnerId) == true
                || (s.Status is SessionStatus.Starting or SessionStatus.Running
                    && recheckWorking.GetValueOrDefault(s.Id)))
            .Select(s => s.Id)
            .ToHashSet();
        var recheckSessions = recheckRows.ToDictionary(
            s => s.Id,
            s => (Status: s.Status, StartedAt: s.StartedAt));
        var recheckFailed = await FailedTaskSessionOwnership.CurrentOwnersAsync(
            _store.Tasks.FailedOwnership, recheckSessions, ct);
        var recheckMissingBoundary = await SessionsWithoutTurnBoundaryAsync(retireSessionIds, ct);

        foreach (var agent in retire)
        {
            if (sourcedOwnerIds.Contains(agent.Id))
                continue;
            if (Guid.TryParse(agent.PersistentSessionId, out var sid)
                && (recheckUnfinished.Contains(sid) || recheckFailed.ContainsKey(sid)
                    || _runtime?.HasPendingTerminalInput(sid) == true
                    || recheckMissingBoundary.Contains(sid) || recheckWorking.GetValueOrDefault(sid)))
            {
                agent.PoolIdleSince = now;
                _logger.LogWarning(
                    "Deferred retirement of warm delegate '{Name}': session {Id} is retained on recheck. Detection only; the session is never killed.",
                    agent.Name, sid);
                acted++;
                continue;
            }

            var idleSince = agent.PoolIdleSince;
            if (!await KillPooledSessionAsync(agent, ct))
            {
                await KeepAfterUntakenKillAsync(agent, now, ct);
                acted++;
                continue;
            }
            FinishPoolRetire(agent, incidentAgentIds.Contains(agent.Id), now);
            _logger.LogInformation(
                "Retired warm delegate '{Name}' from {Dir} (idle since {Since:O})",
                agent.Name, agent.WorkingDirectory, idleSince);
            acted++;
        }

        foreach (var agent in stale)
        {
            if (sourcedOwnerIds.Contains(agent.Id))
                continue;
            // Recheck immediately before removal: a Failed row may have been re-adopted, and a
            // remote runner may have lost its inventory since candidate selection.
            var sessionId = Guid.TryParse(agent.PersistentSessionId, out var parsedId) ? parsedId : (Guid?)null;
            if (!await PoolDelegateRelease.IsSessionTerminalAsync(_store.Tasks.PoolRelease, sessionId, _runtime, ct))
                continue;
            FinishPoolRetire(agent, incidentAgentIds.Contains(agent.Id), now);
            _logger.LogInformation(
                "Swept stale pool delegate '{Name}' (session not live, no open task)",
                agent.Name);
            acted++;
        }

        acted += await ReconcileSourcedUnresolvedReleaseAsync(pool, sourcedOwnerIds, incidentAgentIds, now, ct);

        if (acted > 0)
            await _store.SaveAsync(ct);
        return acted;
    }

    /// <summary>
    /// Sourced killSession:false recovery keeps the pool row assigned to the terminal task.
    /// Authorized stop runs only after every attempt has an imported Exited/NeverStarted receipt
    /// or the fenced NeverReserved empty history; cleanup itself never kills.
    /// </summary>
    private async Task<int> ReconcileSourcedUnresolvedReleaseAsync(
        List<Agent> pool, HashSet<Guid> sourcedOwnerIds, HashSet<Guid> incidentAgentIds, DateTime now,
        CancellationToken ct)
    {
        if (sourcedOwnerIds.Count == 0)
            return 0;
        var owned = await _store.ListTerminalSourcedTasksAsync(sourcedOwnerIds, ct);
        var acted = 0;
        foreach (var task in owned)
        {
            if (task.AgentId is not Guid agentId)
                continue;
            var agent = pool.FirstOrDefault(a => a.Id == agentId);
            if (agent is null)
                continue;
            if (!await SourcedReleaseIsAuthorizedAsync(task, ct))
                continue;
            if (!await KillPooledSessionAsync(agent, ct))
            {
                await KeepAfterUntakenKillAsync(agent, now, ct);
                acted++;
                continue;
            }
            FinishPoolRetire(agent, incidentAgentIds.Contains(agent.Id), now);
            if (task.VerificationCleanupResidue == "verification_release_unresolved")
                task.VerificationCleanupResidue = "verification_release_stopped";
            acted++;
        }
        return acted;
    }

    private async Task<bool> SourcedReleaseIsAuthorizedAsync(AgentTask task, CancellationToken ct)
    {
        var executions = await _store.ListVerificationExecutionsUntrackedAsync(task.Id, ct);
        if (executions.Count == 0)
        {
            if (task.VerificationCleanupSealJson is null)
                return false;
            try
            {
                return JsonSerializer.Deserialize<VerificationCleanupSeal>(task.VerificationCleanupSealJson)
                    ?.NeverReserved == true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        return executions.All(e => e.ReceiptBytes is { Length: > 0 }
            && e.CustodyReason is "Exited" or "NeverStarted");
    }

    /// <summary>
    /// Sessions whose idle state is unproved: no transcript rows, or rows and no turn boundary.
    /// Both are retained by the TTL pass, the cap pass, and the pre-kill recheck. The two reads
    /// return session ids only; row text is filtered in SQL and is not selected.
    /// </summary>
    internal async Task<HashSet<Guid>> SessionsWithoutTurnBoundaryAsync(
        IReadOnlyCollection<Guid> sessionIds, CancellationToken ct)
    {
        var missing = new HashSet<Guid>();
        if (sessionIds.Count == 0)
            return missing;
        var ids = sessionIds as List<Guid> ?? sessionIds.ToList();
        var entries = _store.UntrackedTranscripts();
        var withAnyRow = (await _store.MaterializeIdsAsync(SessionsWithAnyTranscriptRow(entries, ids), ct)).ToHashSet();
        var withBoundary = (await _store.MaterializeIdsAsync(SessionsWithTurnBoundaryRow(entries, ids), ct)).ToHashSet();
        foreach (var id in ids)
        {
            // Zero rows (!withAnyRow) and rows without a boundary are both absent evidence.
            if (!withAnyRow.Contains(id) || !withBoundary.Contains(id))
                missing.Add(id);
        }

        return missing;
    }

    /// <summary>
    /// Session ids that have at least one transcript row. The select list is the id only.
    /// </summary>
    internal static IQueryable<Guid> SessionsWithAnyTranscriptRow(
        IQueryable<TranscriptEntry> entries, IReadOnlyCollection<Guid> sessionIds)
    {
        var ids = sessionIds as List<Guid> ?? sessionIds.ToList();
        return entries
            .Where(entry => ids.Contains(entry.AgentSessionId))
            .Select(entry => entry.AgentSessionId)
            .Distinct();
    }

    /// <summary>
    /// Session ids that have a turn boundary. Matches IsTurnBoundary and
    /// TranscriptWorkingStateQuery.EndPredicate. The predicate is inlined because a
    /// StringComparison argument does not translate. Text is a filter, not a selected column.
    /// </summary>
    internal static IQueryable<Guid> SessionsWithTurnBoundaryRow(
        IQueryable<TranscriptEntry> entries, IReadOnlyCollection<Guid> sessionIds)
    {
        var ids = sessionIds as List<Guid> ?? sessionIds.ToList();
        return entries
            .Where(entry => ids.Contains(entry.AgentSessionId)
                && (entry.Kind == TranscriptKinds.TurnEnd
                    || entry.Kind == TranscriptKinds.SessionRestartBoundary
                    || (entry.Kind == TranscriptKinds.CompactBoundary
                        && entry.Text != null
                        && entry.Text.Contains("(manual)"))
                    || (entry.Kind == TranscriptKinds.UserPrompt
                        && entry.Text != null
                        && entry.Text.StartsWith("[Request interrupted"))))
            .Select(entry => entry.AgentSessionId)
            .Distinct();
    }

    /// <summary>
    /// Kill the delegate's session; true when it is verified terminal afterwards (CARD-0691 D-3), so
    /// the row may go. A row with no session id has nothing to kill and is terminal.
    /// </summary>
    private async Task<bool> KillPooledSessionAsync(Agent agent, CancellationToken ct)
    {
        var sessionId = Guid.TryParse(agent.PersistentSessionId, out var sid) ? sid : (Guid?)null;
        return await PoolDelegateRelease.KillAndVerifyAsync(_store.Tasks.PoolRelease, agent, sessionId, _sessions.KillAsync, _logger, _runtime, ct)
            == PoolDelegateRelease.KillOutcome.SessionTerminal;
    }

    /// <summary>
    /// CARD-0691 D-3: the janitor's kill did not end the session, so the row — the process's only
    /// owner — stays. Count the retry and come back at the next TTL; once
    /// <see cref="DelegationSettings.PoolReleaseMaxKillRetries"/> kills have not taken, record
    /// <see cref="AgentIncidentKind.DelegateReleaseUnresolved"/> and leave the row Stopped so it
    /// stops churning while staying visible.
    /// </summary>
    private async Task KeepAfterUntakenKillAsync(Agent agent, DateTime now, CancellationToken ct)
    {
        var retries = (agent.PoolKillRetries ?? 0) + 1;
        agent.PoolKillRetries = retries;
        var sessionId = Guid.TryParse(agent.PersistentSessionId, out var sid) ? sid : (Guid?)null;
        if (retries < Math.Max(1, _settings.PoolReleaseMaxKillRetries))
        {
            PoolDelegateRelease.MarkIdleForJanitor(agent, now);
            _logger.LogWarning(
                "Kept pool delegate '{Name}': session {SessionId} stop unconfirmed after attempt {Retry}, retrying at the next idle TTL",
                agent.Name, sessionId, retries);
            return;
        }

        await PoolDelegateRelease.RecordUnresolvedOnceAsync(_store.Tasks.PoolRelease, agent.Id, sessionId,
            $"The pool janitor could not confirm that session {sessionId} of delegate {agent.Name} stopped after "
            + $"{retries} attempts. The delegate is marked Stopped and retains its session for an operator.", now, ct);
        agent.Status = AgentStatus.Stopped;
        agent.PoolIdleSince = null;
        agent.PoolReservedForRootTaskId = null;
        agent.UpdatedAt = now;
        _logger.LogError(
            "Gave up retiring pool delegate '{Name}': session {SessionId} stop unconfirmed after {Retries} attempts (CARD-0691)",
            agent.Name, sessionId, retries);
    }

    private void FinishPoolRetire(Agent agent, bool hasIncident, DateTime now)
    {
        if (hasIncident)
        {
            agent.Status = AgentStatus.Stopped;
            agent.PoolIdleSince = null;
            agent.PoolReservedForRootTaskId = null;
            agent.UpdatedAt = now;
            return;
        }

        _store.Remove(agent);
    }

    /// <summary>
    /// Antiphon worktree leaf: <c>card-task-</c> plus 8 hex. A recovered Worktree delegate sits
    /// Idle in one of these so the janitor can see it; reuse must not hand it to a Shared task.
    /// </summary>
    internal static bool IsWorktreeWorkingDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (name.Length != 18 || !name.StartsWith("card-task-", StringComparison.OrdinalIgnoreCase))
            return false;
        for (var i = 10; i < 18; i++)
        {
            if (!char.IsAsciiHexDigit(name[i]))
                return false;
        }

        return true;
    }

    private async Task<Guid?> LiveSessionIdOfAsync(Agent agent, CancellationToken ct, string? expectedModelId = null)
    {
        if (!Guid.TryParse(agent.PersistentSessionId, out var sessionId))
            return null;

        return await SessionIsLiveAsync(sessionId, ct, expectedModelId) ? sessionId : null;
    }

    private Task<bool> SessionIsLiveAsync(Guid sessionId, CancellationToken ct, string? expectedModelId = null) =>
        _store.SessionIsLiveAsync(sessionId, expectedModelId, ct);

    private static string PoolDirectoryKey(string path)
    {
        var key = WorkingDirectoryIdentity.CasePreservingKey(path);
        // Preserve the janitor's existing Windows grouping. Linux paths keep their case.
        return WorkingDirectoryIdentity.IsWindowsPath(path) ? key.ToUpperInvariant() : key;
    }

    private static bool SameDirectory(string a, string b) =>
        WorkingDirectoryIdentity.Same(a, b, preserveWindowsOrdinalCase: true);

    /// <summary>
    /// Whether an orchestrator's worktree gets the PreToolUse deny hook. The per-task choice wins;
    /// otherwise config. Workers never get it — their whole job is to edit.
    /// </summary>
    internal static bool ShouldArmDenyHook(AgentTask task, DelegationSettings settings) =>
        task.Kind == AgentTaskKind.Orchestrator
        && task.Workspace == WorkspaceMode.Worktree
        && (task.DenyDirectEdits ?? settings.OrchestratorDenyHookEnabled);

    /// <summary>
    /// The repo's declared areas, or an empty map when nothing is registered to read one (a
    /// harness that predates CARD-0063 S2) — in which case a name compares as an opaque label,
    /// exactly as in S1.
    /// </summary>
    private AreaMap AreasFor(string? repoPath) => _areas?.Load(repoPath) ?? AreaMap.Empty;

    /// <summary>
    /// Advisory lease check: same repo and overlapping scopes. Kept as a two-tuple entry point for
    /// the unit tests that exercise the comparison alone; the parse-and-compare rules live in
    /// <see cref="ScopeResolver"/>.
    /// </summary>
    internal static bool ScopesIntersect((string Key, string Scope) a, (string Key, string Scope) b) =>
        SameRepo(a.Key, b.Key) && ScopeResolver.Intersects(a.Scope, b.Scope);

    /// <inheritdoc cref="ScopesIntersect((string, string), (string, string))"/>
    internal static bool ScopesIntersect(
        (string Key, string Scope) a, (string Key, string Scope) b, AreaMap map) =>
        SameRepo(a.Key, b.Key)
        && ScopeResolver.Intersects(
            ScopeResolver.Resolve(a.Scope, map), ScopeResolver.Resolve(b.Scope, map));

    private static bool SameRepo(string a, string b) =>
        WorkingDirectoryIdentity.Same(a, b, preserveWindowsOrdinalCase: true);

    private DateTime UtcNow() => _timeProvider.GetUtcNow().UtcDateTime;

    private TimeSpan CommitRecoveryHold => TimeSpan.FromMinutes(_settings.CommitRecoveryHoldMinutes);
}
