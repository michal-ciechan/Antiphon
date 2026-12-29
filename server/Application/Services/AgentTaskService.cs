using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Creates and queries delegated tasks. Everything that decides WHAT a delegate will be — its tier,
/// its directory, whether it may itself delegate — happens here, at creation, so the dispatcher only
/// has to execute an already-authorised decision. Persistence goes through <see cref="IAgentTaskStore"/>
/// on the caller's context.
/// </summary>
public sealed class AgentTaskService
{
    private readonly IAgentTaskStore _store;
    private readonly DelegationWorkspaceResolver _workspace;
    private readonly DelegationSettings _settings;
    private readonly IEventBus _eventBus;
    private readonly IDelegateSessionStopper _sessions;
    private readonly ILaunchOwnership? _launchOwnership;
    private readonly AgentSessionRuntime? _runtime;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AgentTaskService> _logger;
    // CARD-0136. Optional so every harness that predates this card keeps constructing this.
    private readonly SubscriptionQuotaGate? _quotaGate;
    // CARD-0022. Same optional contract: absent, create does not consult model holds.
    private readonly ModelAvailability? _modelAvailability;
    // CARD-0063 S2. Optional for the same reason; absent, every scope name is an opaque label.
    private readonly AreaMapLoader? _areas;
    // CARD-0263 S2. Optional so focused harnesses without API-key plumbing retain their setup.
    private readonly ApiKeyEnvResolver? _apiKeyEnvResolver;
    // CARD-0305. Same optional contract: absent, create resolves routing exactly as it does today
    // and no pin is ever consulted.
    private readonly RoutingPinService? _routingPins;
    // CARD-0090. Same optional contract: absent, -Complexity is 422 (no walker to consult).
    private readonly ComplexityRoutingService? _complexityRouting;
    // CARD-0324. Optional so predating harnesses keep constructing this; absent, the
    // create-time Grok store probe uses the shipped default (enabled).
    private readonly AgentRegistrySettings? _registrySettings;
    // CARD-0033. Optional so predating harnesses keep constructing this; absent, blocked
    // progress degrades to Unavailable rather than failing the drawer GET.
    private readonly DelegateCheckProbe? _checkProbe;
    // CARD-0352 S3. Optional so predating harnesses keep constructing this; absent, create
    // never queues a title diagnosis.
    private readonly DiagnoseQueue? _diagnoseQueue;
    // CARD-0147. Optional so every harness that predates this card keeps constructing this;
    // absent, create does not consult the fleet/role cap.
    private readonly DelegationOpenGate? _openGate;
    private readonly DispatchConcurrencySettingsService? _dispatchConcurrency;
    private readonly CapacityRecoveryService? _capacityRecovery;
    private readonly SourceLandingAdmission? _sourceLanding;
    private readonly ILandingGit? _landingGit;
    private readonly IGitWorkspace? _workspaceGit;
    // CARD-0544. Optional so predating harnesses keep constructing this; absent, an explicit
    // Interim request is refused as unready and Final (the default) is unaffected.
    private readonly InterimVerificationPolicy? _interimPolicy;
    private readonly WorkspaceUseAdmission? _workspaceUse;
    private readonly PhoneHomeLaunchPolicy? _phoneHome;
    // CARD-0647. Optional. A runner-bound Grok create asks this directory; absent, the
    // runner store cannot be measured and the desktop store is not consulted instead.
    private readonly ISessionRunnerDirectory? _runners;
    // CARD-0644 D-4. Optional so harnesses that never continue a retired worktree keep constructing
    // this. Absent, a retired Worktree tip cannot be proven and create refuses rather than guessing.
    private readonly DelegationWorktreeService? _worktrees;
    private readonly StartRefAvailability? _startRefs;
    private readonly CompletionNoteFlushQueue? _completionNotes;
    private readonly RunnerDefaultSettingsService? _runnerDefaults;
    private readonly AgentTaskWorktreeBaseResolver? _baseResolver;
    // CARD-0659 D-2. Built from the dependencies above, not injected: a harness without a
    // phone-home policy or directory simply never selects a runner.
    private readonly DefaultRunnerRoutingPolicy _defaultRunner;
    private readonly SessionMessageQueueService? _messageQueue;
    private readonly IAgentTaskReplyStore? _replyStore;
    private readonly AgentTaskReplyService? _replies;
    // CARD-1610. Optional. Absent, a Failed task's detail cannot tell a fresh listed seat from
    // an unconfirmed one and reports the release as unknown.
    private readonly SeatOccupancyState? _seats;
    private readonly IAgentKindIntegrations _kindIntegrations;
    // CARD-0440. Optional so predating harnesses keep constructing this; absent, no registered
    // project path is a dispatch root and only AllowedRoots and the caller's own tree count.
    private readonly IRegisteredProjectRootStore? _projectRoots;

    public AgentTaskService(
        IAgentTaskStore store,
        DelegationWorkspaceResolver workspace,
        IOptions<DelegationSettings> settings,
        IEventBus eventBus,
        IDelegateSessionStopper sessions,
        TimeProvider timeProvider,
        ILogger<AgentTaskService> logger,
        SubscriptionQuotaGate? quotaGate = null,
        AreaMapLoader? areas = null,
        ApiKeyEnvResolver? apiKeyEnvResolver = null,
        ModelAvailability? modelAvailability = null,
        RoutingPinService? routingPins = null,
        ComplexityRoutingService? complexityRouting = null,
        IOptions<AgentRegistrySettings>? registrySettings = null,
        DelegateCheckProbe? checkProbe = null,
        DiagnoseQueue? diagnoseQueue = null,
        DelegationOpenGate? openGate = null,
        CapacityRecoveryService? capacityRecovery = null,
        SourceLandingAdmission? sourceLanding = null,
        ILandingGit? landingGit = null,
        IGitWorkspace? workspaceGit = null,
        InterimVerificationPolicy? interimPolicy = null,
        WorkspaceUseAdmission? workspaceUse = null,
        // CARD-0604 D-15: optional like the rest. A harness without it cannot create a
        // runner-bound task at all, which is the safe direction.
        PhoneHomeLaunchPolicy? phoneHome = null,
        // CARD-0647. Optional. A runner-bound Grok create asks this directory; absent, the
        // runner store cannot be measured and the desktop store is not consulted instead.
        ISessionRunnerDirectory? runners = null,
        DelegationWorktreeService? worktrees = null,
        // CARD-0666. Optional. Absent, a caller start ref is checked only at dispatch, locally.
        StartRefAvailability? startRefs = null,
        AgentSessionRuntime? runtime = null,
        CompletionNoteFlushQueue? completionNotes = null,
        RunnerDefaultSettingsService? runnerDefaults = null,
        AgentTaskWorktreeBaseResolver? baseResolver = null,
        SessionMessageQueueService? messageQueue = null,
        IServiceScopeFactory? seatReleaseScopes = null,
        DispatchConcurrencySettingsService? dispatchConcurrency = null,
        SeatOccupancyState? seats = null,
        // CARD-1488. Optional: absent, a cancel has no lease waiter to drop.
        RepositoryLeaseWaiters? leaseWaiters = null,
        // CARD-1470/1467. Optional: absent, the land status has no live memory-floor wait to show.
        LandVerificationWaits? landWaits = null,
        // Codex boundary: optional for hand-built harnesses, which get the launch-only default.
        IAgentKindIntegrations? kindIntegrations = null,
        IRegisteredProjectRootStore? projectRoots = null,
        IAgentTaskReplyStore? replyStore = null,
        // CARD-2798. Optional for hand-built harnesses; absent, a requeue asks no runner.
        EarlierSessionGuard? earlierSessions = null,
        AgentTaskReplyService? replies = null,
        ILaunchOwnership? launchOwnership = null)
    {
        _launchOwnership = launchOwnership;
        _earlierSessions = earlierSessions;
        _replies = replies;
        _replyStore = replyStore;
        _projectRoots = projectRoots;
        _kindIntegrations = kindIntegrations ?? AgentKindIntegrations.Default;
        _landWaits = landWaits;
        _leaseWaiters = leaseWaiters;
        _seats = seats;
        _dispatchConcurrency = dispatchConcurrency;
        _seatReleaseScopes = seatReleaseScopes;
        _messageQueue = messageQueue;
        _baseResolver = baseResolver;
        _startRefs = startRefs;
        _completionNotes = completionNotes;
        _runnerDefaults = runnerDefaults;
        _worktrees = worktrees;
        _runners = runners;
        _phoneHome = phoneHome;
        _workspaceUse = workspaceUse;
        _interimPolicy = interimPolicy;
        _areas = areas;
        _store = store;
        _workspace = workspace;
        _settings = settings.Value;
        _eventBus = eventBus;
        _sessions = sessions;
        _runtime = runtime;
        _timeProvider = timeProvider;
        _logger = logger;
        _quotaGate = quotaGate;
        _apiKeyEnvResolver = apiKeyEnvResolver;
        _modelAvailability = modelAvailability;
        _routingPins = routingPins;
        _complexityRouting = complexityRouting;
        _registrySettings = registrySettings?.Value;
        _checkProbe = checkProbe;
        _diagnoseQueue = diagnoseQueue;
        _openGate = openGate;
        _capacityRecovery = capacityRecovery;
        _sourceLanding = sourceLanding;
        _landingGit = landingGit;
        _workspaceGit = workspaceGit;
        _defaultRunner = new DefaultRunnerRoutingPolicy(_settings, phoneHome, runners);
    }

    private readonly EarlierSessionGuard? _earlierSessions;
    private readonly IServiceScopeFactory? _seatReleaseScopes;
    private readonly RepositoryLeaseWaiters? _leaseWaiters;
    private readonly LandVerificationWaits? _landWaits;

    /// <summary>
    /// Who is calling. Resolved from the bearer token by <see cref="AuthenticateAsync"/> — a manual
    /// (UI) caller has no task and no parent session.
    /// </summary>
    public sealed record Caller(
        AgentTask? Task,
        Guid? SessionId,
        string WorkingDirectory,
        Guid? CapabilityId = null,
        string? CapabilityName = null,
        Guid? ProjectId = null,
        Guid? BoardId = null,
        IReadOnlyList<string>? ExtraAllowedRoots = null,
        bool IsOperator = false,
        string? OwnerLogin = null)
    {
        /// <summary>Only an orchestrator (or the UI) may create tasks. A worker gets 403.</summary>
        public bool MayDelegate => Task is null || Task.Kind == AgentTaskKind.Orchestrator;
        // Only authentication of a running standing session sets this. A reply address is not a credential.
        internal Guid? AuthenticatedStandingAgentId { get; init; }
        public TaskWorkspaceContext? WorkspaceContext { get; init; }
        public string? FrozenSourceSha { get; init; }
    }

    /// <summary>
    /// Resolve a delegate's bearer token to its task. The token is hashed at rest, so a leaked
    /// database row can't be replayed as a credential.
    /// </summary>
    public async Task<Caller> AuthenticateAsync(string? token, CancellationToken ct)
    {
        var hash = RequireDelegationTokenHash(token);
        var task = await _store.FindTaskByTokenHashAsync(hash, ct);
        if (task is not null)
        {
            if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
            {
                var context = await new TaskWorkspaceContextResolver(_store.TaskWorkspaceContexts, _store.UnitOfWork, _store.RowLocks).RequireRemoteExecutionAsync(task, ct);
                var baseline = TaskProgressJson.TryReadBaseline(task.ProgressBaselineJson);
                if (_landingGit is null || !RefOnlyCommittedSource.BaselineMatches(task, context, baseline))
                    throw new ConflictException("The recorded source cannot be proven.", "ref_only_source_unavailable");
                TaskWorkspaceContextResolver.RequireRepositoryIdentity(context,
                    await _landingGit.CommonDirectoryAsync(context.GitWorkingDirectory, ct));
                if ((await _landingGit.RegistrationsAsync(context.GitWorkingDirectory, ct)).Any(r => r.Branch == context.FullRef))
                    throw new ConflictException("The source ref has a checkout.", "ref_only_source_checkout_attached");
                var direct = await _landingGit.RunAsync(context.GitWorkingDirectory, ["symbolic-ref", "-q", context.FullRef], ct);
                var repository = _landingGit.Open(context.GitWorkingDirectory);
                string? sha;
                try { sha = await repository.ResolveCommitAsync(context.FullRef, ct); }
                catch (Antiphon.GitApi.GitCommandException) { sha = null; }
                if (direct.ExitCode != 1 || sha is null)
                    throw new ConflictException("The recorded source cannot be proven.", "ref_only_source_unavailable");
                bool ancestor;
                try { ancestor = await repository.IsAncestorAsync(context.BaseSha!, sha, ct); }
                catch (Antiphon.GitApi.GitCommandException) { ancestor = false; }
                if (!ancestor)
                    throw new ConflictException("The recorded source changed lineage.", "ref_only_source_unavailable");
                return new Caller(task, task.AgentSessionId, context.ExecutionDirectory!)
                { WorkspaceContext = context, FrozenSourceSha = sha };
            }
            // A worktree caller's directory IS its worktree — children it spawns without -Dir must
            // land where it actually works, or their edits bypass its branch entirely.
            var taskDir = task.WorktreePath ?? task.WorkingDirectory;
            return new Caller(task, task.AgentSessionId, OrchestratorWorkspaceMarkerPaths.FollowMarkerOrSelf(taskDir));
        }

        // Session-scoped token: a standing agent session (an always-on orchestrator) delegating on
        // its own behalf. No parent task — Caller.MayDelegate is true via Task is null — and the
        // session id makes ReplyTo=Session routing work, so reports return to the calling session
        // instead of landing silently on the board.
        var session = await _store.FindSessionByDelegationHashAsync(hash, ct);
        if (session is not null)
        {
            return new Caller(null, session.Id, OrchestratorWorkspaceMarkerPaths.FollowMarkerOrSelf(session.Cwd))
            {
                AuthenticatedStandingAgentId = session.Status == SessionStatus.Running ? session.StandingAgentId : null,
            };
        }

        // CARD-0398: a named Delegation Capability principal. Same header, hashed at rest.
        // RevokedAt is read from the row on every call — there is no hash cache that could
        // survive revoke. LastUsedAt is stamped only after this arm succeeds.
        var capability = await _store.FindCapabilityByTokenHashAsync(hash, ct);
        if (capability is null)
            throw new ForbiddenException("Delegation token is not recognised.");
        if (capability.RevokedAt is not null)
            throw new ForbiddenException("capability revoked");

        var roots = DelegationCapabilityRoots.Parse(capability.RootsJson);
        if (roots.Count == 0)
            throw new ForbiddenException("Delegation token is not recognised.");

        capability.LastUsedAt = UtcNow();
        await _store.SaveAsync(ct);

        var extra = roots.Count > 1 ? roots.Skip(1).ToList() : (IReadOnlyList<string>)[];
        return new Caller(
            null,
            null,
            OrchestratorWorkspaceMarkerPaths.FollowMarkerOrSelf(roots[0]),
            capability.Id,
            capability.Name,
            capability.ProjectId,
            capability.BoardId,
            extra);
    }

    private static string RequireDelegationTokenHash(string? token) =>
        string.IsNullOrWhiteSpace(token)
            ? throw new ForbiddenException("A delegation token is required (ANTIPHON_TASK_TOKEN).")
            : HashToken(token);

    internal sealed record TaskAssignment(Guid? TaskId, int? Attempt, string State);

    internal async Task<TaskAssignment> ReadCurrentAssignmentAsync(string? token, CancellationToken ct)
    {
        var hash = RequireDelegationTokenHash(token);
        var row = await _store.ReadAssignmentByTokenHashAsync(hash, ct);
        if (row is not null)
        {
            if (IsSettled(row.Status) || row.Session is SessionStatus.Stopped or SessionStatus.Stopping or SessionStatus.Failed)
                return new(null, null, "ended");
            return row.Session is (SessionStatus.Created or SessionStatus.Starting or SessionStatus.Running)
                && row.Status is (AgentTaskStatus.Dispatched or AgentTaskStatus.Working or AgentTaskStatus.Blocked)
                ? new(row.Id, row.Attempt, row.Status.ToString())
                : new(null, null, "unassigned");
        }

        if (await _store.DelegationHashMatchesSessionAsync(hash, ct))
            return new(null, null, "not-applicable");
        throw new ForbiddenException("Delegation token is not recognised.");
    }

    /// <summary>
    /// Create a task. <paramref name="caller"/> is the authenticated creator: an orchestrator
    /// delegating downward, or the UI acting on a human's behalf.
    /// </summary>
    /// <summary>Internal caller-action admission; HTTP authorization belongs to the B-2 component.</summary>
    public Task<AgentTaskCreatedDto> CreateAsync(CreateAgentTaskRequest request, Caller caller,
        Guid handoffActionId, CancellationToken ct, bool acceptSpend = false,
        WorkspaceAdmissionWaitPolicy admissionWait = WorkspaceAdmissionWaitPolicy.Background) =>
        CreateCoreAsync(request, caller, handoffActionId, ct, admissionWait, acceptSpend);

    public Task<AgentTaskCreatedDto> CreateAsync(
        CreateAgentTaskRequest request,
        Caller caller,
        CancellationToken ct,
        WorkspaceAdmissionWaitPolicy admissionWait = WorkspaceAdmissionWaitPolicy.Background) =>
        CreateCoreAsync(request, caller, null, ct, admissionWait);

    internal async Task<AgentTaskCreatedDto> CreateReviewPackTaskAsync(
        CreateAgentTaskRequest request, Caller caller, Guid taskId, ReviewPackTaskBinding binding,
        WorkspaceAdmissionWaitPolicy admissionWait, CancellationToken ct)
    {
        if (taskId != ReviewPackTaskIdentity.ForAttempt(binding.RunId, binding.Iteration, binding.Group, binding.NodeId, binding.Attempt)
            || !await _store.ReviewerExecutionIsCurrentAsync(binding.RunId, binding.Iteration, binding.Group, binding.NodeId, ct))
            throw new ConflictException("The reviewer task requires a current review execution.", "review_reviewer_closed");

        return await CreateCoreAsync(request, caller, null, ct, admissionWait, reservedTaskId: taskId, reviewerBinding: binding);
    }

    internal Task<AgentTaskCreatedDto> CreateReviewModelCallTaskAsync(CreateAgentTaskRequest request, Caller caller,
        ReviewArtifactLocation location, int attempt, CancellationToken ct) =>
        CreateCoreAsync(request, caller, null, ct, WorkspaceAdmissionWaitPolicy.Background,
            reviewerBinding: new ReviewPackTaskBinding(location.RunId, location.Iteration, "", location.ExecutionId, attempt));

    internal Task<AgentTaskCreatedDto> CreateReviewPickupAsync(CreateAgentTaskRequest request, Caller caller,
        Func<AgentTask, CancellationToken, Task> stage, CancellationToken ct) =>
        CreateCoreAsync(request, caller, null, ct, WorkspaceAdmissionWaitPolicy.Background, pickup: stage);

    private async Task<AgentTaskCreatedDto> CreateCoreAsync(
        CreateAgentTaskRequest request, Caller caller, Guid? handoffActionId, CancellationToken ct,
        WorkspaceAdmissionWaitPolicy admissionWait, bool acceptSpend = false, Guid? reservedTaskId = null,
        ReviewPackTaskBinding? reviewerBinding = null,
        Func<AgentTask, CancellationToken, Task>? pickup = null)
    {
        if (request.MayPushMaster && (caller.AuthenticatedStandingAgentId is not Guid agentId
            || caller.SessionId is not Guid callerSessionId
            || !await _store.IsStandingOrchestratorSessionAsync(agentId, callerSessionId, InstructionBundles.Orchestrator, ct)))
            throw new ForbiddenException("Only a standing orchestrator credential may grant a master push.",
                "master_push_principal_denied");

        if (handoffActionId is not null && !acceptSpend)
            throw new ConflictException("The caller must explicitly accept this child request's spend.", "handoff_spend_held");
        if (handoffActionId is not null && (request.IgnoreConcurrencyLimit || request.IgnoreSubscriptionQuota
            || request.IgnoreModelDisabled || request.IgnoreRoutingPin || request.AllowUnauthenticatedProvider))
            throw new ConflictException("The caller pilot cannot override admission policy.", "handoff_override_held");
        // Hash the caller's original request, before defaults/routing rewrite it. Object properties
        // (including environment dictionaries) are sorted; argument insertion order is not identity.
        var handoffDigest = handoffActionId is not null ? HandoffRequestDigest(request) : null;
        if (handoffActionId is not null && (request.Kind != AgentTaskKind.Worker
            || AgentTaskRoles.IsSpecialist(request.Role) || request.AgentId is not null
            || request.Agent is not null || request.FollowUpOnTask is not null))
            throw new ValidationException("handoffActionId", "A handoff requires a fresh worker task.", "handoff_requires_fresh_task");
        if (handoffActionId is not null && _store.InTransaction)
            throw new ConflictException("Handoff admission must own its transaction.", "handoff_transaction_owned");
        if (string.IsNullOrWhiteSpace(request.Goal))
            throw new ValidationException(nameof(request.Goal), "A goal is required.");
        if (request.Goal.Length > 20_000)
            throw new ValidationException(nameof(request.Goal), "A goal must not exceed 20,000 characters.");

        // CARD-0507 D-2: a misconfigured role tool bundle is a 422 before any row is written
        // (RolePolicyToolBundleDispatchTests.create_refuses_a_review_whose_role_names_an_unknown_tool_bundle_and_writes_nothing).
        InstructionBundles.ResolveRoleToolBundles(request.Role, _settings);

        // CARD-0659 D-1. Snapshot what the caller said about the host before anything rewrites the
        // request: omitted is automatic, `local` is an explicit desktop (stored as null, so it
        // never trips the remote-only guards or CARD-0644's agent-pin reuse below), anything else
        // is an explicit runner. The original process intent is kept too — a pin or follow-up the
        // caller named excludes the default even when a later step degrades it to a fresh task.
        var runnerIntent = RunnerRequestIntent.Parse(request.RunnerId);
        request = request with { RunnerId = runnerIntent.RemoteRunnerId };
        TaskWorkspaceContext? refOnlyParent = null;
        if (caller.Task is { DesktopWorkspaceKind: DesktopWorkspaceKind.RefOnly } recordedParent)
        {
            if (!caller.MayDelegate)
                throw new ForbiddenException("A worker cannot create delegates.");
            refOnlyParent = await new TaskWorkspaceContextResolver(_store.TaskWorkspaceContexts, _store.UnitOfWork, _store.RowLocks).RequireRemoteExecutionAsync(recordedParent, ct);
            if (caller.WorkspaceContext != refOnlyParent || !GitObjectId.IsFull(caller.FrozenSourceSha))
                throw new ConflictException("The caller's recorded source changed.", "ref_only_source_unavailable");
            if (request.Workspace is WorkspaceMode.Shared or WorkspaceMode.ReadOnly
                || runnerIntent.Source == RunnerRequestSource.ExplicitLocal
                || request.AgentId is not null || request.Agent is not null || request.FollowUpOnTask is not null)
                throw new ConflictException("A ref-only caller must create an independent remote Worktree.",
                    "ref_only_child_requires_worktree");
            // A remote execution path is not a desktop filesystem root. Only the bound object
            // repository is inherited for a fresh child; it grants no Shared edit authority.
            if (request.WorkingDirectory is null || request.WorkingDirectory == refOnlyParent.ExecutionDirectory)
                request = request with { WorkingDirectory = refOnlyParent.GitWorkingDirectory };
            if (request.WorktreeBaseRequestedRef is null && request.WorktreeBaseTask is null
                && request.RepairSourceTaskId is null && request.SourceLandingOperationId is null && !request.FreshWorktree)
                request = request with { WorktreeBaseRequestedRef = caller.FrozenSourceSha };
            if (runnerIntent.Source == RunnerRequestSource.Unset)
            {
                runnerIntent = RunnerRequestIntent.Parse(recordedParent.RunnerId);
                request = request with { RunnerId = runnerIntent.RemoteRunnerId };
            }
        }
        var askedForExistingProcess = request.AgentId is not null
            || !string.IsNullOrWhiteSpace(request.Agent)
            || !string.IsNullOrWhiteSpace(request.FollowUpOnTask);

        // CARD-0544 D-1: syntax first, before any other mode check, follow-up or pin can rewrite the
        // shape. Omitted is Final on Code/Review; an explicit round anywhere else, or an Interim
        // outside the supported Worker Code/Worktree and Review/ReadOnly shapes, never reaches admission.
        var verificationRound = InterimVerificationPolicy.ResolveRound(request);

        // CARD-2526 D-1/D-3. A declared Review subject needs a fresh Worker Review Worktree cut at an explicit base, and
        // never competes with a follow-up, pin, RepairSource, SourceLanding or Interim round. Before those checks, so the
        // caller is told what a declared Review needs rather than which other rule it tripped.
        if (request.ReviewSubjectTaskId is not null
            && (request.Kind != AgentTaskKind.Worker || request.Role != AgentTaskRole.Review
                || EffectiveRequestedWorkspace(request) != WorkspaceMode.Worktree
                || request.WorktreeBaseRequestedRef is null && request.WorktreeBaseTask is null
                || !string.IsNullOrWhiteSpace(request.FollowUpOnTask)
                || request.AgentId is not null || !string.IsNullOrWhiteSpace(request.Agent)
                || request.RepairSourceTaskId is not null || request.SourceLandingOperationId is not null
                || verificationRound == VerificationRound.Interim))
            throw new ValidationException(nameof(request.ReviewSubjectTaskId),
                "ReviewSubject requires a fresh Worker Review with --worktree --start-ref <sha> (or --base-task), "
                + "without a follow-up, agent pin, RepairSource, SourceLanding or Interim round.",
                "review_subject_mode");

        if (verificationRound == VerificationRound.Interim)
        {
            InterimVerificationPolicy.RequireInterimShape(request.Kind, request.Role, EffectiveRequestedWorkspace(request));
            if (request.AgentId is not null || request.Agent is not null)
                throw new ValidationException(nameof(request.VerificationRound),
                    "Interim cannot run on a pinned agent.", InterimVerificationPolicy.RoundRoleCode);
            InterimVerificationPolicy.RequireExplicitIdentities(
                request.VerificationSubjectTaskId, request.VerificationBaselineOutcomeId, request.VerificationSelection);
        }

        if (request.RepairSourceTaskId is not null
            && (request.Kind != AgentTaskKind.Worker || request.Role != AgentTaskRole.Code
                || request.Workspace is { } repairWorkspace && repairWorkspace != WorkspaceMode.Worktree
                || request.AgentId is not null || request.Agent is not null
                || request.FollowUpOnTask is not null || request.SourceLandingOperationId is not null))
            throw new ValidationException(nameof(request.RepairSourceTaskId),
                "RepairSource requires a fresh Worker/Code Worktree without an agent pin, follow-up or SourceLanding.",
                "repair_source_mode");

        // CARD-0613 D-1/D-2. Syntax BEFORE mode, and both before any admission that can create a
        // row, launch a process or touch the repository: an invalid selector that only refuses at
        // provisioning is a queued task nobody asked for. A start ref never competes with the
        // authoritative structured bases (Repair, SourceLanding) and never moves an existing
        // checkout, so it needs a freshly requested Worktree of its own.
        var startRef = request.WorktreeBaseRequestedRef;
        var explicitBaseTask = request.WorktreeBaseTask is not null;
        if (explicitBaseTask && string.IsNullOrWhiteSpace(request.WorktreeBaseTask))
            throw new ValidationException(nameof(request.WorktreeBaseTask),
                "BaseTask must be a task id or 8-character short id.", "worktree_base_source_invalid");
        if (explicitBaseTask && request.FreshWorktree)
            throw new ValidationException(nameof(request.WorktreeBaseTask),
                "BaseTask and FreshWorktree are mutually exclusive.", "worktree_base_mode");
        if ((explicitBaseTask || request.FreshWorktree)
            && (EffectiveRequestedWorkspace(request) != WorkspaceMode.Worktree
                || request.AgentId is not null || !string.IsNullOrWhiteSpace(request.Agent)
                || !string.IsNullOrWhiteSpace(request.FollowUpOnTask)
                || request.RepairSourceTaskId is not null || request.SourceLandingOperationId is not null
                || startRef is not null))
            throw new ValidationException(nameof(request.WorktreeBaseTask),
                "BaseTask or FreshWorktree requires a fresh Worktree without an agent pin, follow-up, StartRef, RepairSource or SourceLanding.",
                "worktree_base_mode");
        if (startRef is not null)
        {
            RequireValidStartRef(startRef);
            if (EffectiveRequestedWorkspace(request) != WorkspaceMode.Worktree
                || request.AgentId is not null || !string.IsNullOrWhiteSpace(request.Agent)
                || !string.IsNullOrWhiteSpace(request.FollowUpOnTask)
                || request.RepairSourceTaskId is not null
                || request.SourceLandingOperationId is not null)
            {
                throw new ValidationException(nameof(request.WorktreeBaseRequestedRef),
                    "A start ref requires a fresh Worktree (the default) without an agent pin, "
                    + "follow-up, RepairSource or SourceLanding.",
                    "worktree_start_ref_mode");
            }
        }

        if (request.SourceLandingOperationId is not null
            && (request.Kind != AgentTaskKind.Worker || request.Role != AgentTaskRole.Mutation
                || EffectiveRequestedWorkspace(request) != WorkspaceMode.Worktree || request.MergeTargetRef is not null
                || request.AgentId is not null || request.Agent is not null || request.FollowUpOnTask is not null))
            throw new ValidationException(nameof(request.SourceLandingOperationId),
                "SourceLanding requires a fresh Worker/Mutation Worktree without an agent pin, follow-up or merge target.",
                "verification_source_mode");

        // Validate explicit access before a live follow-up can overwrite Workspace.
        if (request.Role == AgentTaskRole.Mutation && request.Workspace == WorkspaceMode.ReadOnly)
            throw new ValidationException(nameof(request.Workspace),
                "Mutation requires writable workspace access; ReadOnly is not supported.");

        var standingAuthority = string.IsNullOrWhiteSpace(request.Authority)
            ? null
            : request.Authority.Trim();
        if (standingAuthority is { Length: > BlockedNote.AuthorityMaxChars })
        {
            throw new ValidationException(
                nameof(request.Authority),
                $"Standing authority must be at most {BlockedNote.AuthorityMaxChars} characters (got {standingAuthority.Length}).");
        }

        if (request.AutoContinue)
        {
            throw new ValidationException(
                nameof(request.AutoContinue),
                "AutoContinue is not available. Omit autoContinue. When the task blocks on a question, use continue or reply.",
                "auto_continue_not_available");
        }

        var parsedCommitOnSettle = CommitOnSettlePolicyResolver.ParseTaskValue(request.CommitOnSettle);
        var requestSetCommitOnSettle = request.CommitOnSettle is not null;

        var launchEnvOverride = AgentLaunchEnv.ValidateOverride(
            request.LaunchEnvOverride, "launchEnvOverride");
        var suppliedInheritedLlmEnv = AgentLaunchEnv.ValidateOverride(
            request.InheritedLlmEnv, "inheritedLlmEnv");
        // A live follow-up and a standing-agent pin continue an existing process — snapshotting
        // the caller's env onto them would record a routing the live process cannot take. A
        // follow-up whose prior agent has retired is deliberately a fresh dispatch, so it keeps
        // normal launch-env semantics.
        var skipInheritedSnapshot = false;

        // Rejected rather than reinterpreted. 0 does NOT mean "never check" and a negative is not a
        // silent default: opting a single task out of checking is not offered until someone needs
        // it, and a caller who typed a nonsense number should hear about it (CARD-0047 §1.5).
        var expectedMinutes = request.ExpectedMinutes ?? Math.Clamp(_settings.DefaultExpectedMinutes, 1, 1440);
        if (expectedMinutes is < 1 or > 1440)
        {
            throw new ValidationException(
                nameof(request.ExpectedMinutes),
                $"Expected duration must be between 1 and 1440 minutes (got {expectedMinutes}). "
                + "It is a hint that schedules the first check-in, not a deadline.");
        }
        // CARD-1610 S4a: a declared ceiling is refused here, before quota, routing, gate or insert.
        CeilingHoldFacts.ValidateCreate(request.CeilingMinutes, request.CeilingReason);

        Agent? subscriptionOwner = null;
        Agent? pinnedStandingAgent = null;
        // CARD-0040: a follow-up continues the earlier task's work, so it continues its card too.
        Guid? followUpCardId = null;
        Guid? followUpOfTaskId = null;
        string? followUpMessage = null;
        string? explicitModeWarning = null;
        string? continuationSha = null;
        var liveFollowUp = false;
        var retainBoundRunner = false;
        string? retainedRunnerId = null;
        CommitOnSettlePolicy? priorCommitOnSettle = null;

        // CARD-0291: a standing agent named by -Agent resolves HERE, before the CARD-0140 pin
        // block, so that path receives a plain AgentId and nothing downstream changes. Refusals
        // over silent reinterpretation throughout: this field exists because work handed to a
        // named child over raw session messages reports to nobody.
        if (!string.IsNullOrWhiteSpace(request.Agent))
        {
            if (!string.IsNullOrWhiteSpace(request.FollowUpOnTask))
            {
                throw new ValidationException(
                    nameof(request.Agent),
                    "Agent and FollowUpOnTask are two different \"run it on that agent\" idioms — "
                    + "a follow-up already pins to the agent that ran the prior task. Use --agent or "
                    + "--on-agent, not both.");
            }

            var resolvedAgent = await ResolveStandingAgentAsync(request.Agent, ct);
            if (request.AgentId is Guid explicitPinId && explicitPinId != resolvedAgent.Id)
            {
                throw new ValidationException(
                    nameof(request.Agent),
                    $"Agent '{request.Agent}' resolves to '{resolvedAgent.Name}' "
                    + $"({resolvedAgent.Id}), but agentId names {explicitPinId}. Drop one of them "
                    + "or make them agree.");
            }

            request = request with { AgentId = resolvedAgent.Id };
        }

        // Follow-up: run on the SAME agent that ran an earlier task, keeping its context. The
        // task inherits that agent's directory (that is where the context lives) and its TIER —
        // the model is already running; a role policy cannot change it mid-session.
        if (!string.IsNullOrWhiteSpace(request.FollowUpOnTask))
        {
            var priorId = await ResolveTaskIdAsync(request.FollowUpOnTask, ct);
            var prior = await _store.RequireTaskUntrackedFirstAsync(priorId, ct);
            followUpOfTaskId = priorId;
            followUpCardId = prior.CardId;
            priorCommitOnSettle = prior.CommitOnSettle;
            var followAgent = prior.AgentId is Guid followAgentId
                ? await _store.FindAgentUntrackedAsync(followAgentId, ct)
                : null;

            if (followAgent is null)
            {
                var completionHeader = await CompletionHeaderAsync(prior.Id, ct);
                var cardIdentifier = prior.CardId is Guid cardId
                    ? await _store.FindCardIdentifierAsync(cardId, ct)
                    : null;
                var inheritedGoal = BuildInheritedFollowUpGoal(prior, completionHeader, cardIdentifier, request.Goal);
                // CARD-0644 D-4. Omitted or explicit Worktree continues the committed tip. A caller
                // StartRef already refused above; this SHA is derived here, not from the request.
                if (prior.Workspace == WorkspaceMode.Worktree
                    && request.Workspace is null or WorkspaceMode.Worktree)
                {
                    RefuseUnsettledDirectSlotContinuation(prior);
                    var tip = await RequireFrozenContinuationTipAsync(prior, caller, ct);
                    var shortId = DelegationReportFormatter.Short(prior.Id);
                    continuationSha = tip;
                    retainBoundRunner = true;
                    retainedRunnerId = prior.RunnerId;
                    followUpMessage = $"continuation of {shortId} at {tip} as Worktree";
                    request = request with
                    {
                        Goal = inheritedGoal,
                        Workspace = WorkspaceMode.Worktree,
                        WorkingDirectory = prior.RepoPath,
                    };
                }
                else
                {
                    if (prior.Workspace == WorkspaceMode.Worktree && request.Workspace is { } otherMode)
                    {
                        explicitModeWarning =
                            $"Explicit {otherMode} does not continue {DelegationReportFormatter.Short(prior.Id)}'s branch "
                            + $"{prior.WorktreeBranch}; the predecessor branch is left untouched.";
                    }

                    followUpMessage = "agent retired - fresh delegate with inherited context";
                    request = request with { Goal = inheritedGoal };
                }
            }
            else
            {
                liveFollowUp = true;
                retainBoundRunner = true;
                retainedRunnerId = string.IsNullOrWhiteSpace(followAgent.RunnerId) ? prior.RunnerId : followAgent.RunnerId;
                skipInheritedSnapshot = true;
                if (launchEnvOverride.Count > 0)
                {
                    throw new ValidationException(
                        "launchEnvOverride",
                        "A follow-up continues an existing process, so a launch-time env override cannot "
                        + "apply. Drop the override, or PATCH the agent's launchEnv for a durable change.");
                }

                subscriptionOwner = followAgent;

                // CARD-0537 D-4: a follow-up onto an agent parked on a Blocked task cannot
                // resolve on its own — it would occupy a project slot until a human replies
                // or cancels. Refuse at create; a wait behind Dispatched/Working still queues.
                var blockedOnAgent = await _store.FindLatestBlockedOnAgentAsync(followAgent.Id, ct);
                if (blockedOnAgent is not null)
                {
                    var priorShort = DelegationReportFormatter.Short(priorId);
                    var blockedShort = DelegationReportFormatter.Short(blockedOnAgent.Id);
                    var sessionLive = blockedOnAgent.AgentSessionId is Guid blockedSessionId
                        && await _store.SessionIsLiveAsync(blockedSessionId, ct);
                    // CARD-1037 still refuses a remote pool continuation when a Blocked
                    // task is pinned to that agent. Reply is named only when some candidate
                    // park of that task would be admitted (CARD-1103). The same one read
                    // classifies the local branch, and confirmed park evidence outranks the
                    // session projection, so a stale Running row cannot recommend a Reply
                    // that answer admission refuses (CARD-1154).
                    var parkReply = await RemotePoolParkReplyAsync(blockedOnAgent, ct);
                    RefuseRemotePoolFollowUp(followAgent, retainedRunnerId, priorId, parkReply, blockedOnAgent.Id);

                    if (parkReply == RemotePoolParkReply.Admitted)
                    {
                        throw new ConflictException(
                            $"Task {priorShort} ran on agent '{followAgent.Name}', which is parked on Blocked task {blockedShort}. The published seat was released. Reply to continue that task (scripts/antiphon delegate reply {blockedShort} \"...\"); do not cancel it to start a follow-up.",
                            "follow_up_agent_blocked");
                    }

                    if (parkReply == RemotePoolParkReply.ReleaseMismatch)
                    {
                        throw new ConflictException(
                            $"Task {priorShort} ran on agent '{followAgent.Name}', which is parked on Blocked task {blockedShort}. Its published park's seat release does not match answer admission, so that parked answer cannot be continued.",
                            "follow_up_agent_blocked");
                    }

                    if (sessionLive)
                    {
                        throw new ConflictException(
                            $"Task {priorShort} ran on agent '{followAgent.Name}', which is parked on Blocked task {blockedShort} waiting for an answer; a follow-up would queue behind it indefinitely. Reply to it (scripts/antiphon delegate reply {blockedShort} \"...\") or cancel it (POST /api/agent-tasks/{blockedShort}/cancel), then re-send.",
                            "follow_up_agent_blocked");
                    }

                    throw new ConflictException(
                        $"Task {priorShort} ran on agent '{followAgent.Name}', which is parked on Blocked task {blockedShort} whose session is no longer live; a reply cannot reach it. Cancel it (POST /api/agent-tasks/{blockedShort}/cancel) and re-send; the follow-up then starts a fresh delegate with the prior task's inherited context.",
                        "follow_up_agent_blocked");
                }

                // The agent is already running, as whatever program it was launched as. A follow-up
                // keeps that context, so the kind is not a choice any more: unset inherits the prior
                // task's, and an explicit mismatch is refused rather than silently reinterpreted.
                if (request.AgentKind is { } wantedKind && wantedKind != prior.AgentKind)
                {
                    throw new ConflictException(
                        $"Task {DelegationReportFormatter.Short(priorId)} ran on {prior.AgentKind}, so a "
                        + $"follow-up on its agent cannot run on {wantedKind} — that agent's context lives "
                        + "in the session that is already running. Delegate normally to change kind.");
                }

                var continuedDirectory = request.WorkingDirectory ?? followAgent.WorkingDirectory;
                // CARD-0644 D-3. The live process is the checkout. Explicit Worktree would cut a
                // second one for an agent that is already running; ReadOnly stays ReadOnly.
                if (request.Workspace == WorkspaceMode.Worktree)
                {
                    throw new ValidationException(
                        nameof(CreateAgentTaskRequest.Workspace),
                        $"Explicit Worktree cannot reuse the live agent '{followAgent.Name}'. "
                        + $"Omit workspace to keep {continuedDirectory}, or drop the follow-up to cut a fresh worktree.",
                        "workspace_existing_agent_conflict");
                }

                // CARD-1037: remote pool continuations cannot reuse the retained process,
                // and their Shared/ReadOnly fallback cannot launch on that runner either.
                RefuseRemotePoolFollowUp(followAgent, retainedRunnerId, priorId);
                RefuseDirectSlotFollowUp(prior);

                request = request with
                {
                    WorkingDirectory = continuedDirectory,
                    Workspace = request.Workspace == WorkspaceMode.ReadOnly
                        ? WorkspaceMode.ReadOnly
                        : WorkspaceMode.Shared,
                    ModelLevel = followAgent.ModelLevel,
                    AgentKind = prior.AgentKind,
                    AgentId = followAgent.Id,
                };
                followUpMessage = "follow-up on the live agent";
            }
        }

        // THE recursion boundary. A worker's token carries no create scope, so a worker cannot start
        // a fan-out even if it decides it wants to — this is what keeps nesting bounded, not MaxDepth.
        if (!caller.MayDelegate)
        {
            await RecordRejectionAsync(caller.Task!, "A worker attempted to delegate.", ct);
            throw new ForbiddenException(
                "Workers cannot delegate. Do the work and report back, or ask the caller to send a "
                + "sub-orchestrator (--orchestrator) for a chunk that needs decomposing.");
        }

        var parent = caller.Task;
        var depth = parent is null ? 0 : parent.Depth + 1;
        if (depth > _settings.MaxDepth)
            throw new ConflictException($"Delegation depth limit reached ({_settings.MaxDepth}).");

        var rootId = parent?.RootTaskId;
        if (rootId is { } root)
        {
            var siblings = await _store.CountOnRootAsync(root, ct);
            if (siblings >= _settings.MaxTasksPerRoot)
                throw new ConflictException($"This run has reached its task limit ({_settings.MaxTasksPerRoot}).");

            var spent = await _store.SumCostOnRootAsync(root, ct);
            if (spent >= _settings.MaxCostUsdPerRoot)
            {
                throw new ConflictException(
                    $"This run has reached its cost ceiling (${spent:0.00} of ${_settings.MaxCostUsdPerRoot:0.00}).");
            }
        }

        DelegationWorkspaceResolver.Resolution resolved;
        try
        {
            // CARD-0398 D2: a capability caller's roots replace AllowedRoots; they are never
            // concatenated with it. First root is Caller.WorkingDirectory (parent-inherit);
            // remaining roots are ExtraAllowedRoots.
            // CARD-0440: other callers also get registered project paths, never a capability caller.
            IReadOnlyList<string> allowedRoots = caller.CapabilityId is not null
                ? caller.ExtraAllowedRoots ?? []
                : _settings.AllowedRoots;
            resolved = await _workspace.ResolveAsync(
                request.WorkingDirectory, refOnlyParent?.GitWorkingDirectory ?? caller.WorkingDirectory, allowedRoots, ct,
                await ProjectRootsForAsync(caller, ct));
        }
        catch (DelegationWorkspaceResolver.RejectedException ex)
        {
            var message = AugmentWorktreeRejection(request, ex.Message);
            if (caller.CapabilityId is not null
                && message.Contains("outside the allowed roots", StringComparison.OrdinalIgnoreCase))
            {
                string full;
                try
                {
                    full = string.IsNullOrWhiteSpace(request.WorkingDirectory)
                        ? ""
                        : Path.GetFullPath(request.WorkingDirectory);
                }
                catch (Exception pathEx) when (pathEx is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    full = request.WorkingDirectory ?? "";
                }

                message =
                    $"Directory '{full}' is outside the roots of capability '{caller.CapabilityName}'.";
            }

            if (parent is not null)
                await RecordRejectionAsync(parent, message, ct);
            throw new ValidationException(nameof(request.WorkingDirectory), message);
        }

        if (request.Workspace == WorkspaceMode.Worktree && resolved.RepoPath is null)
        {
            throw new ValidationException(
                nameof(request.Workspace),
                $"'{resolved.WorkingDirectory}' is not a git repository, so there is nothing to branch. "
                + "Choose --shared or --read-only explicitly instead.");
        }

        // CARD-0644 D-1. Omission is only a default for a FRESH process; a configured routing pin
        // can still turn it into a reuse below, so the non-Git refusal waits until pins are known.
        var workspaceDefaulted = request.Workspace is null;
        var (workspace, warning) = ResolveWorkspace(request, caller, resolved);
        if (explicitModeWarning is not null)
            warning = warning is null ? explicitModeWarning : warning + " " + explicitModeWarning;
        if (request.RepairSourceTaskId is not null && workspace != WorkspaceMode.Worktree)
        {
            throw new ValidationException(nameof(request.RepairSourceTaskId),
                "RepairSource requires a fresh Worker/Code Worktree without an agent pin, follow-up or SourceLanding.",
                "repair_source_mode");
        }

        // CARD-0613 D-2. The request asked for Worktree above; a live follow-up or the workspace
        // resolver could still have turned it into something else. Recheck the RESOLVED answer —
        // a base ref for a checkout that is never cut is a silently ignored selector.
        if (startRef is not null && workspace != WorkspaceMode.Worktree)
        {
            throw new ValidationException(nameof(request.WorktreeBaseRequestedRef),
                "A start ref requires a fresh Worktree (the default) without an agent pin, "
                + "follow-up, RepairSource or SourceLanding.",
                "worktree_start_ref_mode");
        }

        var storedPolicy = InternalDecisionPolicy.Normalize(
            request.InternalDecisionPolicy,
            request.Role,
            workspace,
            InternalDecisionPolicy.GrantorFrom(
                caller.Task?.Id, caller.SessionId, caller.CapabilityId, caller.CapabilityName),
            UtcNow());

        // CARD-0040. Resolved BEFORE the row so an explicit -Card that names nothing is a 422 on
        // creation rather than a task that runs with a binding its caller thinks it has. It is
        // resolved HERE, ahead of tier/kind, because a CARD-0305 routing pin is keyed on the card
        // and must decide the routing before the role policy fills anything in. Its warning is
        // still appended below, in the order it always was.
        var title = BuildTitle(request);
        var binding = await AgentTaskCardBinder.BindAsync(
            _store.CardBinder,
            request.Card,
            new AgentTaskCardBinder.Context(
                request.Role,
                title,
                // A parent's card outranks a follow-up's: a child created by an orchestrator that
                // is itself bound is working the orchestrator's card unless its title says otherwise.
                parent?.CardId ?? followUpCardId,
                caller.SessionId,
                resolved.RepoPath,
                resolved.WorkingDirectory),
            ct);

        var proposedCardState = binding.CardId is Guid proposedCardId
            ? await ReadCardAdmissionStateAsync(proposedCardId, ct)
            : null;

        if (caller.BoardId is Guid capabilityBoard && binding.CardId is Guid boundCardId)
        {
            var cardBoardId = await _store.FindCardBoardIdAsync(boundCardId, ct);
            if (cardBoardId is not Guid actualBoard || actualBoard != capabilityBoard)
            {
                throw new ValidationException(
                    nameof(request.Card),
                    $"Card is on another board than capability '{caller.CapabilityName}' permits.");
            }
        }

        // CARD-0090: an explicit pair is a single candidate the caller chose, and the shipped
        // rule is that an explicit choice is never silently rerouted. One or the other.
        if (request.Complexity is not null)
        {
            if (request.AgentKind is not null || request.ModelLevel is not null)
            {
                throw new ValidationException(
                    nameof(request.Complexity),
                    "complexity cannot be combined with agentKind or modelLevel. An explicit pair "
                    + "is a single candidate the caller chose and is never silently rerouted. Pass "
                    + "--complexity without --kind/--level, or pass the pair without --complexity.");
            }

            if (!string.IsNullOrWhiteSpace(request.Model))
            {
                throw new ValidationException(
                    "model",
                    "complexity cannot be combined with model. An explicit alias is a single candidate "
                    + "the caller chose and is never silently rerouted. Pass --complexity without --model, "
                    + "or pass --model without --complexity.");
            }

            if (request.IgnoreModelDisabled)
            {
                throw new ValidationException(
                    nameof(request.IgnoreModelDisabled),
                    "ignoreModelDisabled cannot be combined with complexity: a chain skips a held "
                    + "candidate, so there is nothing to ignore. Omit the flag, or pass an explicit "
                    + "--kind/--level instead of --complexity.");
            }

            if (_complexityRouting is null)
            {
                throw new ValidationException(
                    nameof(request.Complexity),
                    "complexity chains are not available in this host.");
            }
        }

        // CARD-0305: the standing instruction for THIS card+role (else this role's stage-wide
        // one). It fills what the caller left open and refuses what disagrees with a Required
        // human pin — before the role policy, the quota gate and the CARD-0309 hold, so the alias
        // Require sees is the pinned one. A live follow-up is already running as whatever it was
        // launched as, so its inherited kind/level are the "request" a pin is compared against.
        var pinDecision = RoutingPinService.Decision.None;
        if (_routingPins is not null)
        {
            pinDecision = await _routingPins.ResolveAsync(
                binding.CardId,
                request.Role,
                new RoutingPinService.Ask(
                    request.AgentKind, request.ModelLevel, request.AgentId, request.IgnoreRoutingPin),
                ct);
            if (pinDecision.Warning is { } pinWarning)
                warning = warning is null ? pinWarning : warning + " " + pinWarning;
        }

        // The caller's explicit fields, before the pin overlay. Re-walks (dispatch / resume /
        // wall) pass these into Compose so an original -Kind/-Level never expands back to the
        // full list (CARD-0322 D4/D8).
        var explicitAskKind = request.AgentKind;
        var explicitAskLevel = request.ModelLevel;

        RoutingCandidates.RoutingCandidateList? pinComposed = null;
        if (request.Complexity is null)
        {
            pinComposed = RoutingCandidates.Compose(
                pinDecision,
                chain: null,
                chainLabel: null,
                explicitAskKind,
                explicitAskLevel,
                (k, l) => ResolveRoutingPair(request.Kind, request.Role, k, l));
        }

        if (pinDecision.Applied)
        {
            var skipKindOverlay = request.Complexity is not null
                || pinComposed is { Walked: true };
            AgentKind? overlayKind = request.AgentKind;
            AgentModelLevel? overlayLevel = request.ModelLevel;
            if (!skipKindOverlay)
            {
                if (pinComposed is { Walked: false, Candidates.Count: 1 })
                {
                    // Single survivor after explicit narrowing: overlay that complete pair, not
                    // the pin head (CARD-0322 D1).
                    overlayKind = request.AgentKind ?? pinComposed.Candidates[0].Kind;
                    overlayLevel = request.ModelLevel ?? pinComposed.Candidates[0].Level;
                }
                else
                {
                    overlayKind = pinDecision.AgentKind ?? request.AgentKind;
                    overlayLevel = pinDecision.ModelLevel ?? request.ModelLevel;
                }
            }

            request = request with
            {
                // A walked pin list (or a complexity walk) composes the pin itself; overlaying
                // the head would make a multi-candidate pin look like an explicit request.
                AgentKind = overlayKind,
                ModelLevel = overlayLevel,
                // Only when the caller named none: an explicit -Agent has already been
                // reconciled against the pin above (or refused).
                AgentId = liveFollowUp ? request.AgentId : request.AgentId ?? pinDecision.AgentId,
            };
        }

        // CARD-0140 S1: a bare pin to a STANDING agent settles kind the same way a follow-up
        // does. Unset inherits the agent's Kind (which CARD-0138 keeps equal to its profile);
        // an explicit mismatch is refused rather than silently reinterpreted. Pool delegates
        // are carved out — FollowUpOnTask already covers "same delegate again", and
        // TryReuseWarmAgentAsync plus ResolveAgentAsync own the kind-mismatch relaunch.
        if (!liveFollowUp && request.AgentId is Guid pinId)
        {
            var pinned = await _store.FindAgentUntrackedAsync(pinId, ct);
            subscriptionOwner = pinned;
            if (pinned is { IsPoolDelegate: false })
            {
                skipInheritedSnapshot = true;
                retainBoundRunner = true;
                retainedRunnerId = pinned.RunnerId;
                pinnedStandingAgent = pinned;
                if (request.AgentKind is { } wantedKind && wantedKind != pinned.Kind)
                {
                    throw new ConflictException(
                        $"Agent '{pinned.Name}' is {pinned.Kind}, so a task pinned to it cannot run on "
                        + $"{wantedKind}. Pin it to a {wantedKind} agent, or omit agentKind to inherit "
                        + $"{pinned.Kind}.");
                }

                request = request with { AgentKind = pinned.Kind };
            }
        }

        // CARD-0644 D-3. A configured pin that names an existing agent is known only after the pin
        // overlay. Reuse that checkout instead of provisioning a worktree the process will not use.
        if (workspaceDefaulted && workspace == WorkspaceMode.Worktree && request.AgentId is not null
            && startRef is null && request.RepairSourceTaskId is null
            && request.SourceLandingOperationId is null && string.IsNullOrWhiteSpace(request.RunnerId))
        {
            workspace = WorkspaceMode.Shared;
            storedPolicy = InternalDecisionPolicy.Normalize(
                request.InternalDecisionPolicy,
                request.Role,
                workspace,
                InternalDecisionPolicy.GrantorFrom(
                    caller.Task?.Id, caller.SessionId, caller.CapabilityId, caller.CapabilityName),
                UtcNow());
        }

        string? reusedDirectory = null;
        if (!liveFollowUp && request.AgentId is Guid existingAgentId)
        {
            var existingAgent = pinnedStandingAgent is { Id: var standingId } && standingId == existingAgentId
                ? pinnedStandingAgent
                : await _store.FindAgentUntrackedAsync(existingAgentId, ct);
            if (existingAgent is not null && workspace == WorkspaceMode.Worktree)
            {
                throw new ValidationException(
                    nameof(CreateAgentTaskRequest.Workspace),
                    $"Explicit Worktree cannot reuse existing agent '{existingAgent.Name}'. "
                    + $"Omit workspace to keep {existingAgent.WorkingDirectory}, or drop the pin to cut a fresh worktree.",
                    "workspace_existing_agent_conflict");
            }

            if (existingAgent is not null
                && workspace != WorkspaceMode.Worktree
                && !string.IsNullOrWhiteSpace(existingAgent.WorkingDirectory))
            {
                reusedDirectory = existingAgent.WorkingDirectory;
                var reuseNote =
                    $"Reusing existing agent '{existingAgent.Name}' at {existingAgent.WorkingDirectory} as {workspace}.";
                warning = warning is null ? reuseNote : warning + " " + reuseNote;
            }
        }

        // CARD-0644 D-1. The fresh default is a Worktree; a directory that cannot branch is refused
        // with the explicit alternatives, never silently shared.
        if (workspaceDefaulted && workspace == WorkspaceMode.Worktree && resolved.RepoPath is null)
        {
            var message = $"'{resolved.WorkingDirectory}' is not a git repository, so the default fresh "
                + "Worktree has nothing to branch. Choose --shared (workspace: Shared) or --read-only "
                + "(workspace: ReadOnly) explicitly.";
            if (parent is not null)
                await RecordRejectionAsync(parent, message, ct);
            throw new ValidationException(nameof(request.Workspace), message, "workspace_default_not_git");
        }

        // An explicit alias with neither kind nor level would be stamped onto the default
        // complexity chain and then launched as that chain's ladder slug. Refuse it here,
        // after a pin or standing agent has had its chance to fill the pair.
        if (!string.IsNullOrWhiteSpace(request.Model)
            && request.AgentKind is null
            && request.ModelLevel is null)
        {
            throw new ValidationException(
                "model",
                "model requires agentKind and modelLevel. Pass --kind and --level with --model.",
                "model_requires_kind_and_level");
        }

        // CARD-0097: inspect the post-pin, post-standing-agent request. An empty matrix
        // preserves the legacy path; a read failure must not turn an ordinary create into Blocked.
        var complexityDefaulted = false;
        ComplexityRoutingService.Walk? defaultRoutingWalk = null;
        if (_complexityRouting is not null && request.Complexity is null)
        {
            var defaultTier = _settings.DefaultComplexity!.Value;
            var eligible = MatrixDefaultApplies(request, liveFollowUp);
            if (eligible || explicitAskKind is not null || explicitAskLevel is not null)
            {
                try
                {
                    var loaded = await _complexityRouting.LoadChainAsync(request.Role, defaultTier, ct);
                    if (loaded.ResolvedFrom != "none")
                    {
                        if (eligible)
                        {
                            // Keep the stamp and its walk together: even a failure of the walk's
                            // second chain read leaves the original request and pin decision intact.
                            defaultRoutingWalk = await _complexityRouting.WalkAsync(defaultTier,
                                request.Kind, request.Role, pinDecision, binding.CardId, subscriptionOwner,
                                request.IgnoreSubscriptionQuota, ct);
                            request = request with { Complexity = defaultTier };
                            complexityDefaulted = true;
                        }
                        else
                        {
                            var bypass = $"explicit kind/level: the {request.Role}/{defaultTier} row was not consulted";
                            warning = warning is null ? bypass : warning + " " + bypass;
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var fallback = $"Routing read failed ({ex.GetType().Name}); using today's path.";
                    warning = warning is null ? fallback : warning + " " + fallback;
                }
            }
        }

        var id = reservedTaskId ?? Guid.NewGuid();
        ComplexityRoutingService.Walk? routingWalk = null;
        var routingExhausted = false;
        Guid? routingPinId = null;
        AgentModelLevel level;
        AgentKind agentKind;
        string? requestedModelAlias = null;
        var explicitHoldApplied = false;
        if (request.Complexity is { } complexity)
        {
            routingWalk = defaultRoutingWalk ?? await _complexityRouting!.WalkAsync(
                complexity,
                request.Kind,
                request.Role,
                pinDecision,
                binding.CardId,
                subscriptionOwner,
                request.IgnoreSubscriptionQuota,
                ct);

            if (pinDecision.Applied
                && pinDecision.Pin!.Strength == RoutingPinStrength.Required
                && routingWalk.Source.StartsWith("pin:", StringComparison.Ordinal))
            {
                var bypass =
                    $"complexity chain bypassed by {RoutingPinService.Describe(pinDecision.Pin, pinDecision.CardIdentifier)}.";
                warning = warning is null ? bypass : warning + " " + bypass;
            }

            if (routingWalk.Walked && pinDecision.Applied)
                routingPinId = pinDecision.Pin!.Id;

            if (routingWalk.Chosen is { } chosen)
            {
                agentKind = chosen.Kind;
                level = chosen.Level;
                var skipped = routingWalk.SkippedWarning();
                if (skipped.Length > 0)
                    warning = warning is null ? skipped : warning + " " + skipped;
            }
            else if (pinDecision.Applied
                && pinDecision.Pin!.Strength == RoutingPinStrength.Required
                && !routingWalk.Walked)
            {
                // Required pin, single candidate: today's 409s, never Blocked.
                agentKind = routingWalk.Outcomes.Count > 0
                    ? routingWalk.Outcomes[0].Candidate.Kind
                    : ResolveAgentKind(request.Kind, request.Role, request.AgentKind);
                level = routingWalk.Outcomes.Count > 0
                    ? routingWalk.Outcomes[0].Candidate.Level
                    : ResolveLevel(request.Kind, request.Role, request.ModelLevel);
                // CARD-1271: the single candidate lands here when it failed a walk filter: a hold,
                // the pin's forbid list or quota (refused below), or the kind filter (an
                // Orchestrator on a non-ClaudeCode row, or a non-delegate kind). No hold or reset
                // clears a kind mismatch, so refuse it first.
                if (!ComplexityRoutingService.AdmitsKind(request.Kind, agentKind))
                {
                    var why = request.Kind == AgentTaskKind.Orchestrator && DelegatableKinds.Contains(agentKind)
                        ? $"An orchestrator runs only on {AgentKind.ClaudeCode} (CARD-0084), and the single "
                            + $"candidate under this Required pin is {agentKind}/{level}."
                        : $"{agentKind} is not a delegate kind.";
                    throw new RoutingExhaustedException(
                        routingWalk.ExhaustedSentence(pinDecision) + " " + why
                        + " A human decides: change the row, replace the pin or clear it. "
                        + "Do NOT pick a kind yourself.",
                        routingWalk.ToDto());
                }

                _routingPins?.EnforceForbiddenAliases(pinDecision, agentKind, level);
                if (_quotaGate is not null)
                {
                    await _quotaGate.EnforceAsync(
                        agentKind,
                        SubscriptionUsageKey.For(subscriptionOwner, agentKind),
                        request.IgnoreSubscriptionQuota,
                        $"task '{BuildTitle(request)}'",
                        ct);
                }

                if (_modelAvailability is not null)
                {
                    explicitHoldApplied = true;
                    requestedModelAlias = ExplicitDelegatableAlias(
                        agentKind, request.Model, pinnedStandingAgent?.ModelId);
                    var alias = requestedModelAlias ?? ModelLevelAliases.For(agentKind, level);
                    try
                    {
                        await _modelAvailability.RequireAsync(agentKind, alias, ct);
                    }
                    catch (ModelDisabledException ex)
                    {
                        await RegisterCreateRefusalWaitAsync(
                            caller, agentKind, alias, request, ex, ct);
                        throw ex.WithCoda(
                            $"this work is pinned to {alias} by {RoutingPinService.Describe(pinDecision.Pin, pinDecision.CardIdentifier)} "
                            + $"(\"{pinDecision.Pin.Reason}\") — the available list does not satisfy the pin. "
                            + "Wait for the hold to clear, pass ignoreModelDisabled to queue it anyway, or "
                            + "replace the pin.");
                    }
                }
            }
            else if (request.RefuseIfExhausted)
            {
                throw new RoutingExhaustedException(
                    routingWalk.ExhaustedSentence(pinDecision)
                    + " A human decides: clear a hold, wait for a reset, or POST /api/agent-tasks/{id}/reroute. "
                    + "Do NOT pick a kind yourself.",
                    routingWalk.ToDto());
            }
            else
            {
                routingExhausted = true;
                if (routingWalk.Outcomes.Count > 0)
                {
                    agentKind = routingWalk.Outcomes[0].Candidate.Kind;
                    level = routingWalk.Outcomes[0].Candidate.Level;
                }
                else
                {
                    agentKind = ResolveAgentKind(request.Kind, request.Role, request.AgentKind);
                    level = ResolveLevel(request.Kind, request.Role, request.ModelLevel);
                }
            }
        }
        else if (pinComposed is { Walked: true } && _complexityRouting is not null)
        {
            if (request.IgnoreModelDisabled)
            {
                var moot =
                    $"ignoreModelDisabled had no effect: this pin lists {pinComposed.Candidates.Count} candidates and is walked";
                warning = warning is null ? moot : warning + " " + moot;
            }

            routingWalk = await _complexityRouting.WalkComposedListAsync(
                pinComposed,
                request.Kind,
                request.Role,
                pinDecision,
                subscriptionOwner,
                request.IgnoreSubscriptionQuota,
                ct);
            if (pinDecision.Applied)
                routingPinId = pinDecision.Pin!.Id;

            if (routingWalk.Chosen is { } pinChosen)
            {
                agentKind = pinChosen.Kind;
                level = pinChosen.Level;
                var skipped = routingWalk.SkippedWarning();
                if (skipped.Length > 0)
                    warning = warning is null ? skipped : warning + " " + skipped;
            }
            else if (request.RefuseIfExhausted)
            {
                throw new RoutingExhaustedException(
                    routingWalk.ExhaustedSentence(pinDecision)
                    + " A human decides: clear a hold, wait for a reset, or POST /api/agent-tasks/{id}/reroute. "
                    + "Do NOT pick a kind yourself.",
                    routingWalk.ToDto());
            }
            else
            {
                routingExhausted = true;
                if (routingWalk.Outcomes.Count > 0)
                {
                    agentKind = routingWalk.Outcomes[0].Candidate.Kind;
                    level = routingWalk.Outcomes[0].Candidate.Level;
                }
                else
                {
                    agentKind = ResolveAgentKind(request.Kind, request.Role, request.AgentKind);
                    level = ResolveLevel(request.Kind, request.Role, request.ModelLevel);
                }
            }
        }
        else
        {
            level = ResolveLevel(request.Kind, request.Role, request.ModelLevel);
            agentKind = ResolveAgentKind(request.Kind, request.Role, request.AgentKind);
            // The stage-wide forbid list bites the alias that was ACTUALLY resolved, so it runs after
            // the role policy has filled in whatever the request and the pin both left open.
            _routingPins?.EnforceForbiddenAliases(pinDecision, agentKind, level);
            if (_quotaGate is not null)
            {
                var quotaKey = SubscriptionUsageKey.For(subscriptionOwner, agentKind);
                var quotaOverride = await _quotaGate.EnforceAsync(
                    agentKind,
                    quotaKey,
                    request.IgnoreSubscriptionQuota,
                    $"task '{BuildTitle(request)}'",
                    ct);
                if (quotaOverride is not null)
                {
                    var quotaWarning = SubscriptionQuotaPolicy.FormatOverride(quotaOverride);
                    warning = warning is null ? quotaWarning : warning + " " + quotaWarning;
                }
            }

            if (_modelAvailability is not null)
            {
                explicitHoldApplied = true;
                requestedModelAlias = ExplicitDelegatableAlias(
                    agentKind, request.Model, pinnedStandingAgent?.ModelId);
                var alias = requestedModelAlias ?? ModelLevelAliases.For(agentKind, level);
                if (requestedModelAlias is null
                    && pinnedStandingAgent is { ModelId: { Length: > 0 } modelId }
                    && ModelAlias.Normalize(agentKind, modelId) is { } pinned)
                {
                    alias = pinned;
                }

                if (request.IgnoreModelDisabled)
                {
                    var hold = await _modelAvailability.GetActiveHoldAsync(agentKind, alias, ct);
                    if (hold is not null)
                    {
                        var name = hold.ModelAlias == ModelAlias.KindWide
                            ? hold.Kind.ToString()
                            : hold.ModelAlias;
                        var untilBit = hold.DisabledUntil is { } until
                            ? $"until {until:yyyy-MM-ddTHH:mm:ssZ}"
                            : "(no re-enable time)";
                        var holdWarning =
                            $"{name} is held {untilBit}; queued, will dispatch when the hold clears (ignoreModelDisabled).";
                        warning = warning is null ? holdWarning : warning + " " + holdWarning;
                    }
                }
                else
                {
                    // CARD-0305 handshake: the pin decided the alias, the hold decides whether it may
                    // run. A held alias that a Required pin named is STILL 409 model_disabled with the
                    // available list — never a silent reroute onto something the pin excludes — but the
                    // sentence says the list does not satisfy the pin, so the operator knows waiting,
                    // ignoreModelDisabled, or REPLACING the pin are the three real options.
                    try
                    {
                        await _modelAvailability.RequireAsync(agentKind, alias, ct);
                    }
                    catch (ModelDisabledException ex)
                        when (pinDecision.Applied
                            && pinDecision.Pin!.Strength == RoutingPinStrength.Required)
                    {
                        await RegisterCreateRefusalWaitAsync(
                            caller, agentKind, alias, request, ex, ct);
                        throw ex.WithCoda(
                            $"this work is pinned to {alias} by {RoutingPinService.Describe(pinDecision.Pin, pinDecision.CardIdentifier)} "
                            + $"(\"{pinDecision.Pin.Reason}\") — the available list does not satisfy the pin. "
                            + "Wait for the hold to clear, pass ignoreModelDisabled to queue it anyway, or "
                            + "replace the pin.");
                    }
                    catch (ModelDisabledException ex)
                    {
                        await RegisterCreateRefusalWaitAsync(
                            caller, agentKind, alias, request, ex, ct);
                        throw;
                    }
                }
            }
        }

        requestedModelAlias ??= ExplicitDelegatableAlias(
            agentKind, request.Model, pinnedStandingAgent?.ModelId);
        if (requestedModelAlias is not null
            && !explicitHoldApplied
            && _modelAvailability is not null
            && !request.IgnoreModelDisabled)
        {
            try
            {
                await _modelAvailability.RequireAsync(agentKind, requestedModelAlias, ct);
            }
            catch (ModelDisabledException ex)
            {
                await RegisterCreateRefusalWaitAsync(
                    caller, agentKind, requestedModelAlias, request, ex, ct);
                throw;
            }
        }

        // A task token always carries the parent task's identity, including null. The work may run
        // in another checkout, but its commissioning project — not its filesystem path — decides
        // the eventual API-key scope (CARD-0115 S1).
        var projectId = parent is null
            ? await DeriveCallerProjectAsync(caller, ct)
            : parent.ProjectId;
        if (!requestSetCommitOnSettle && CommitOnSettlePolicyResolver.MentionsDoNotCommit(request.Goal))
        {
            bool? projectValue = null;
            if (projectId is Guid pid)
            {
                projectValue = await _store.FindProjectCommitOnSettleAsync(pid, ct);
            }

            if (CommitOnSettlePolicyResolver.Resolve(null, projectValue, _settings.CommitOnSettle)
                != CommitOnSettleEffective.Off)
            {
                const string advisory =
                    "Goal text mentions not committing, but commit-on-settle is on for this project; pass --no-commit if the tree must stay uncommitted.";
                warning = warning is null ? advisory : warning + " " + advisory;
            }
        }

        if (request.ReviewSubjectTaskId is Guid reviewSubjectId)
            await ValidateReviewSubjectAsync(reviewSubjectId, request, caller, resolved, projectId, binding.CardId, ct);

        AgentTask? repairOwner = null;
        if (request.RepairSourceTaskId is Guid repairOwnerId)
        {
            repairOwner = await ValidateRepairSourceOwnerAsync(
                repairOwnerId, request, caller, resolved, projectId, ct);
        }

        // CARD-0544 D-2/D-3/D-7: every Interim eligibility gate against resolved facts. A refusal
        // creates no task and is never reinterpreted as a (more expensive) Final dispatch.
        VerificationAdmission? verificationAdmission = null;
        if (verificationRound == VerificationRound.Interim)
        {
            if (_interimPolicy is null)
                throw new ConflictException("Interim verification is unavailable in this host; request Final instead.",
                    InterimVerificationPolicy.BackstopUnreadyCode);
            verificationAdmission = await _interimPolicy.AdmitAsync(new InterimVerificationPolicy.AdmissionInput(
                request.Kind, request.Role, workspace, binding.CardId, projectId, resolved.RepoPath,
                request.RepairSourceTaskId, followUpOfTaskId, request.VerificationSubjectTaskId,
                request.VerificationBaselineOutcomeId, request.VerificationSelection), ct);
        }

        var now = UtcNow();
        var (token, tokenHash) = NewToken();

        if (binding.Warning is not null)
            warning = warning is null ? binding.Warning : warning + " " + binding.Warning;

        // CARD-2152: a fourth Review is refused with 409 review_round_limit unless the goal carries
        // its own line operator-decision: review-round-limit. A fault inside the guard (its card
        // query included) is logged without the brief and the create goes on (CARD-1647 D-1).
        if (request.Role == AgentTaskRole.Review)
        {
            string? roundWarning;
            string? overLimit = null;
            try
            {
                roundWarning = await ReviewRoundGuard.EvaluateAsync(_store.ReviewRounds, binding.CardId, binding.Identifier, request.Goal, ct);
                overLimit = roundWarning;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Review round guard failed for card {CardId}; the Review is created unchecked.", binding.CardId);
                roundWarning = $"{ReviewRoundGuard.Code}: the round check failed ({ex.GetType().Name}); the Review was created unchecked.";
            }

            if (overLimit is not null)
            {
                if (!ReviewRoundGuard.HasDecisionToken(request.Goal))
                    throw new ConflictException(overLimit, ReviewRoundGuard.Code);
                roundWarning = overLimit + " Admitted with operator decision token " + ReviewRoundGuard.DecisionToken + ".";
            }

            if (roundWarning is not null)
                warning = warning is null ? roundWarning : warning + " " + roundWarning;
        }

        var inheritedLaunchEnv = skipInheritedSnapshot
            ? AgentLaunchEnv.Empty
            : request.InheritedLlmEnv is not null
                ? FilterSuppliedInheritedLlmEnv(suppliedInheritedLlmEnv)
                : await ComputeInheritedLlmEnvAsync(caller, false, ct);

        if (!skipInheritedSnapshot)
        {
            var projectDefaultEnv = _apiKeyEnvResolver is null
                ? AgentLaunchEnv.Empty
                : await _apiKeyEnvResolver.GetProjectDefaultEnvAsync(projectId, ct);
            var proxyWarning = ValidateLlmProxyPreview(
                projectDefaultEnv,
                inheritedLaunchEnv,
                AgentLaunchEnv.ParseForAgent(pinnedStandingAgent),
                launchEnvOverride,
                agentKind);
            if (proxyWarning is not null)
                warning = warning is null ? proxyWarning : warning + " " + proxyWarning;
        }

        var unknownInheritedNamesWarning = UnknownInheritedNamesWarning(suppliedInheritedLlmEnv);
        if (unknownInheritedNamesWarning is not null)
            warning = warning is null ? unknownInheritedNamesWarning : warning + " " + unknownInheritedNamesWarning;

        if (request.Stage is { } explicitStage && !Enum.IsDefined(explicitStage))
        {
            throw new ValidationException(
                nameof(request.Stage),
                $"'{explicitStage}' is not an orchestration stage. Use Rebase, Verify, Cleanup, Review, FollowUp, or Deploy.");
        }

        // CARD-0604 D-15/D-19. A remote task is admitted only in the exact shape the runner has: the
        // configured runner with delegated tasks on, a Worktree workspace, a Grok or Claude Code
        // kind (CARD-0628) or a Codex Worker (CARD-0660), no agent pin or OnAgent follow-up, and SourceLanding only as a Mutation
        // (Cut B, whose custody the runner itself is asked about below). Everything else is refused
        // HERE rather than queued forever.
        var remoteRunnerId = runnerIntent.RemoteRunnerId;
        if (remoteRunnerId is not null)
        {
            if (_phoneHome?.IsRunnerBound(remoteRunnerId) != true)
                throw new ValidationException(nameof(request.RunnerId), $"Unknown or disabled session runner '{remoteRunnerId}'.");
            if (!_phoneHome.AllowsDelegatedTasks(remoteRunnerId))
                throw new ValidationException(nameof(request.RunnerId), "Delegated tasks are not enabled for this session runner.");
            if (workspace != WorkspaceMode.Worktree)
                throw new ValidationException(nameof(request.RunnerId), "A runner-bound task must use a Worktree workspace.");
            // CARD-0660 D-7/D-10: an explicitly named runner also takes Codex, as an ordinary Worker
            // task. Automatic placement uses the same worker set, filtered by the frozen platform.
            if (!PhoneHomeLaunchPolicy.IsExplicitRunnerTaskKind(agentKind))
                throw new ValidationException(nameof(request.RunnerId), "A runner-bound task must be Grok, Claude Code or Codex.");
            // A kind admitted as a runner Worker only (Codex) answers through its integration.
            var runnerAdmission = _kindIntegrations.For(agentKind).RunnerAdmission;
            if (runnerAdmission.WorkerTasksOnly && request.Kind != AgentTaskKind.Worker)
                throw new ValidationException(nameof(request.RunnerId), $"A runner-bound {agentKind} task must be a Worker.");
            if (runnerAdmission.RefusesSourceLanding && request.SourceLandingOperationId is not null)
                throw new ValidationException(nameof(request.RunnerId), $"A runner-bound {agentKind} task cannot use SourceLanding.");
            if (request.AgentId is not null || !string.IsNullOrWhiteSpace(request.Agent))
                throw new ValidationException(nameof(request.RunnerId), "A runner-bound task cannot run on a pinned or standing agent.");
            if (!string.IsNullOrWhiteSpace(request.FollowUpOnTask))
                throw new ValidationException(nameof(request.RunnerId), "A runner-bound task cannot be a follow-up on an existing process.");
            // CARD-0604 D-19 (Cut B). SourceLanding on a session runner is now supported -- the
            // runner has a real custody backend, a managed verification workspace and its own
            // evidence root. Admission still asks THAT runner whether it can perform custody
            // (RequireSupportAsync below, G-31); what is refused here is only the shape the
            // remote lane cannot express.
            if (request.SourceLandingOperationId is not null && request.Role != AgentTaskRole.Mutation)
                throw new ValidationException(nameof(request.RunnerId),
                    "A runner-bound SourceLanding task must be a Mutation.");
        }

        // CARD-0659 D-2/D-3. The default is decided HERE, once: after routing pins, the complexity
        // walk, the inherited standing-agent kind and workspace resolution, and before the remote
        // provider probe, SourceLanding custody admission and the insert. An explicit runner was
        // validated above and is only recorded; a selected default already satisfies those rules.
        RunnerDefaultSnapshot? defaultsSnapshot = null;
        if (_runnerDefaults is not null)
        {
            defaultsSnapshot = await _runnerDefaults.EnsureInitializedAsync(ct);
            _defaultRunner.ApplySnapshot(defaultsSnapshot);
        }
        var placementShape = new DefaultRunnerShape(
            workspace,
            agentKind,
            request.Kind,
            request.Role,
            ExistingProcess: askedForExistingProcess || liveFollowUp || followUpOfTaskId is not null
                || request.AgentId is not null,
            SourceLanding: request.SourceLandingOperationId is not null);
        var runnerDecision = _defaultRunner.Decide(runnerIntent, placementShape);
        if (runnerIntent.Source == RunnerRequestSource.Unset && runnerDecision?.SelectedRunnerId is { } selectedRunner)
            remoteRunnerId = selectedRunner;
        if (retainBoundRunner && runnerIntent.Source == RunnerRequestSource.Unset)
        {
            remoteRunnerId = string.IsNullOrWhiteSpace(retainedRunnerId) ? null : retainedRunnerId;
            runnerDecision = new DefaultRunnerDecision(
                remoteRunnerId,
                "existing-process",
                "unset",
                _defaultRunner.DefaultRunnerId,
                DefaultRunnerRoutingPolicy.ReasonExistingProcess,
                Warn: false);
        }
        if (runnerDecision?.Warning is { } runnerWarning)
            warning = warning is null ? runnerWarning : warning + " " + runnerWarning;

        var (requirement, requirementSource) = await ResolveRequirementAsync(
            request, binding.CardId, followUpOfTaskId, ct);
        string? observedPlatform = null;
        if (requirement != RequiredPlatform.Any)
        {
            var pinnedHost = askedForExistingProcess || liveFollowUp || followUpOfTaskId is not null
                || request.AgentId is not null;
            if (runnerIntent.Source is RunnerRequestSource.ExplicitRemote or RunnerRequestSource.ExplicitLocal || pinnedHost)
            {
                var target = runnerIntent.Source == RunnerRequestSource.ExplicitLocal ? null : remoteRunnerId;
                var described = await DescribePlacementAsync(target, ct);
                RefuseExplicitPlatform(requirement, target, described);
                observedPlatform = RunnerPlatformWire.Normalize(described?.Platform);
            }
            else
            {
                var selected = await SelectConstrainedAutomaticAsync(
                    requirement, placementShape, agentKind, defaultsSnapshot, ct);
                remoteRunnerId = selected.RunnerId;
                observedPlatform = selected.Platform;
                runnerDecision = selected.Decision;
            }
        }
        else
        {
            observedPlatform = RunnerPlatformWire.Normalize((await DescribePlacementAsync(remoteRunnerId, ct))?.Platform);
        }

        // CARD-0666. Last of the refusals, and before the row exists: a start SHA only origin has is
        // fetched HERE (bounded, journaled), never in the dispatch claim under the repository lease.
        if (startRef is not null && _startRefs is not null && resolved.RepoPath is not null)
            await _startRefs.EnsureAvailableAsync(resolved.RepoPath, startRef, ct);

        // GitHub #235: the person behind the task: the parent task's owner, else the signed-in caller, else the card's owner.
        var ownerLogin = parent?.OwnerLogin ?? caller.OwnerLogin;
        if (ownerLogin is null && binding.CardId is Guid ownerCardId)
            ownerLogin = await _store.CardOwnerLoginAsync(ownerCardId, ct);
        var task = new AgentTask
        {
            Id = id,
            OwnerLogin = ownerLogin,
            RootTaskId = parent?.RootTaskId ?? id,
            ParentTaskId = parent?.Id,
            FollowUpOfTaskId = followUpOfTaskId,
            Stage = request.Stage ?? OrchestrationStages.DefaultFor(request.Role, followUpOfTaskId is not null),
            // Where the report goes. The dispatcher fills the parent's session id at dispatch time
            // for a task created before its parent's session existed.
            ParentSessionId = caller.SessionId,
            Depth = depth,
            Title = title,
            Goal = request.Goal.Trim(),
            ReviewerRunId = reviewerBinding?.RunId,
            ReviewerNodeId = reviewerBinding?.NodeId,
            ReviewerAttempt = reviewerBinding?.Attempt,
            Kind = request.Kind,
            Role = request.Role,
            SourceLandingOperationId = request.SourceLandingOperationId,
            RepairSourceTaskId = request.RepairSourceTaskId,
            ReviewSubjectTaskId = request.ReviewSubjectTaskId,
            VerificationCustodyContractVersion = request.SourceLandingOperationId is null ? null : 1,
            ProjectId = projectId,
            CardId = binding.CardId,
            LaunchEnvOverrideJson = AgentLaunchEnv.Serialize(launchEnvOverride),
            InheritedLaunchEnvJson = AgentLaunchEnv.Serialize(inheritedLaunchEnv),
            AgentKind = agentKind,
            ModelLevel = level,
            Complexity = request.Complexity,
            RoutingPinId = routingPinId,
            ExplicitAgentKind = explicitAskKind,
            ExplicitModelLevel = explicitAskLevel,
            RequestedModelAlias = requestedModelAlias,
            Workspace = workspace,
            DenyDirectEdits = request.DenyDirectEdits,
            MayPushMaster = request.MayPushMaster,
            WorkingDirectory = reusedDirectory ?? resolved.WorkingDirectory,
            RepoPath = resolved.RepoPath,
            Scope = string.IsNullOrWhiteSpace(request.Scope) ? null : request.Scope.Trim(),
            // A worktree task merges into its parent's BRANCH — but only when they share a repo.
            // A worktree parent's children target its task branch (integration once per level);
            // a shared-workspace parent passes its own target down. Cross-repo "merge" is a
            // release-coordination problem and deliberately out of scope.
            MergeTargetRef = request.SourceLandingOperationId is not null ? null
                : request.RepairSourceTaskId is not null ? NormalizedRepairMergeTarget(request.MergeTargetRef, repairOwner)
                : request.MergeTargetRef
                ?? (SharesRepoWith(parent, resolved.RepoPath)
                    ? parent?.WorktreeBranch ?? parent?.MergeTargetRef
                    : null),
            AgentId = request.AgentId,
            Ephemeral = request.AgentId is null,
            Status = AgentTaskStatus.Queued,
            ReplyTo = caller.SessionId is null ? AgentTaskReplyTo.None : AgentTaskReplyTo.Session,
            MaxAttempts = 2,
            CreatedAt = now,
            TokenHash = tokenHash,
            // Stored RESOLVED — the row always carries a number, so nothing downstream has to know
            // whether the caller declared one. NextCheckAt stays null until dispatch.
            ExpectedDurationMinutes = expectedMinutes,
            StandingAuthority = standingAuthority,
            AutoContinueOnWait = false,
            CommitOnSettle = parsedCommitOnSettle ?? priorCommitOnSettle,
            // CARD-0544: a snapshot, never a default computed later. Other roles stay null.
            VerificationProfileVersion = verificationRound is null ? null : InterimVerificationPolicy.ProfileVersion,
            VerificationRound = verificationRound,
            VerificationSubjectTaskId = verificationAdmission?.SubjectTaskId,
            VerificationBaselineOutcomeId = verificationAdmission?.BaselineOutcomeId,
            VerificationAdmissionJson = verificationAdmission?.Serialize(),
            RunnerId = remoteRunnerId,
            RequiredPlatform = requirement,
            RequirementSource = requirementSource,
            ObservedPlatform = observedPlatform,
            RunnerDefaultsRevision = defaultsSnapshot?.Revision,
            RunnerSelectionSource = runnerDecision?.Source switch
            {
                "explicit" or "explicit-local" => RunnerSelectionSource.Explicit,
                "kind-default" => RunnerSelectionSource.KindDefault,
                "default" => RunnerSelectionSource.GlobalDefault,
                "fallback" => RunnerSelectionSource.Fallback,
                "existing-process" => RunnerSelectionSource.ExistingProcess,
                _ => askedForExistingProcess ? RunnerSelectionSource.ExistingProcess : null,
            },
            PlacementReason = runnerDecision?.Reason,
            // CARD-0613 D-1/D-3. A caller StartRef is stored verbatim. CARD-0644 D-4 freezes a
            // retired Worktree tip into the same field; that SHA is derived after the public
            // StartRef conflict check, so a follow-up plus a caller StartRef still refuses.
            WorktreeBaseRequestedRef = continuationSha ?? startRef,
            RequestedWorktreeBaseMode = explicitBaseTask ? RequestedWorktreeBaseMode.Task
                : request.FreshWorktree ? RequestedWorktreeBaseMode.Target : RequestedWorktreeBaseMode.Auto,
            WorkspaceColdReset = request.WorkspaceColdReset,
            OwnWorktree = request.OwnWorktree,
        };

        // Worktree launches get their own instructions. Shared sessions may already be warm and later reused.
        if (task.MayPushMaster == true && (task.Workspace != WorkspaceMode.Worktree
            || task.CommitOnSettle == CommitOnSettlePolicy.Never || task.SourceLandingOperationId is not null
            || task.Role is AgentTaskRole.Review or AgentTaskRole.Mutation || AgentTaskRoles.IsSpecialist(task.Role)
            || task.VerificationRound == VerificationRound.Interim || task.MergeTargetRef is not (null or "master" or "refs/heads/master")))
            throw new ValidationException(nameof(request.MayPushMaster),
                "A master push requires a writable Worktree task targeting master outside Review, Mutation or Interim verification.",
                "master_push_mode");

        if (storedPolicy is not null)
        {
            task.InternalDecisionPolicyJson = InternalDecisionPolicy.Serialize(
                storedPolicy with { GrantedAt = now });
            task.InternalDecisionPolicyHash = InternalDecisionPolicy.Hash(task.InternalDecisionPolicyJson);
        }
        CeilingHoldFacts.BindRequested(task, request.CeilingMinutes, request.CeilingReason);

        var repeatOf = await FindLaunchFailureRepeatAsync(
            task.CardId, task.Goal, task.Kind, task.Role, task.AgentKind, ct);
        if (repeatOf is null && !routingExhausted)
        {
            await RefuseUnauthenticatedGrokAsync(
                agentKind, task.AgentId, request.LaunchEnvOverride, request.InheritedLlmEnv,
                request.AllowUnauthenticatedProvider, remoteRunnerId, ct);
            await RefuseUnauthenticatedRunnerSignInAsync(
                agentKind, request.AllowUnauthenticatedProvider, remoteRunnerId, ct);
        }

        if (repeatOf is not null)
        {
            task.Status = AgentTaskStatus.Blocked;
            task.FailureReason = RepeatBlockReason(repeatOf, task.AgentKind);
        }
        else if (routingExhausted && routingWalk is not null)
        {
            task.Status = AgentTaskStatus.Blocked;
            task.FailureReason = routingWalk.ExhaustedSentence(pinDecision)
                + " A human must choose; do not pick a kind yourself.";
            task.AgentSessionId = null;
        }

        // CARD-0147: refuse at create, not at the dispatcher tick. Specialists and live
        // follow-ups are sequential continuation / no new process — they skip the gate.
        // The lock is held only across count+insert, not the HTTP-ish work above.
        var gateCreate = _openGate is not null
            && !AgentTaskRoles.IsSpecialist(request.Role)
            && !liveFollowUp;
        if (gateCreate && _dispatchConcurrency is not null)
            await _dispatchConcurrency.EnsureInitializedAsync(ct);
        ITransactionScope? gateTx = null;
        DelegationOpenGate.Snapshot? openSnapshot = null;
        // The preview is advisory and dispatch recomputes it. Ordinary Git inspection
        // must not hold the card row or concurrency gate while subprocesses run.
        // CARD-1300: a closed or admission-changed card stops before that preview and
        // before BaseTask git errors. The locked recheck still covers a change during git.
        var prepareBeforeLocks = handoffActionId is null && task.SourceLandingOperationId is null;
        if (prepareBeforeLocks && task.CardId is Guid preparationCardId && IsImplementationAdmission(task.Role))
            RefuseImplementationAdmission(proposedCardState, await ReadCardAdmissionStateAsync(preparationCardId, ct));
        if (prepareBeforeLocks && gateCreate)
            await _openGate!.PreviewCanCreateAsync(projectId, request.Role, request.IgnoreConcurrencyLimit, ct);
        CardWorktreeBaseSelection? basePreview = prepareBeforeLocks
            ? await PrepareWorktreeBaseAsync(task, request, now, ct, fetchUnreadable: true) : null;
        PipelineHandoffAction? handoff = null;
        if (gateCreate || task.SourceLandingOperationId is not null || verificationAdmission is not null
            || task.CardId is not null || handoffActionId is not null)
        {
            gateTx = await _store.BeginIfNoneAsync(ct);
        }

        try
        {
            // Shared order for B-3 writers: card, handoff (when present), then task/evidence locks.
            // This transaction is required even when the optional concurrency gate is absent.
            Card? admissionCard = null;
            if (task.CardId is Guid admissionCardId)
            {
                // Fence card changes while allowing FK inserts to take FOR KEY SHARE.
                await _store.LockCardForNoKeyUpdateAsync(admissionCardId, ct);
                admissionCard = await _store.RequireCardUntrackedAsync(admissionCardId, ct);
            }
            if (handoffActionId is Guid actionId)
            {
                await _store.LockHandoffForUpdateAsync(actionId, ct);
                handoff = await _store.FindHandoffTrackedAsync(actionId, ct)
                    ?? throw new NotFoundException("PipelineHandoffAction", actionId);
                await _store.ReloadAsync(handoff, ct);
                if (handoff.CardId != task.CardId || handoff.ProjectId != task.ProjectId
                    || handoff.NextStage != task.Role
                    || (!caller.IsOperator && (handoff.RecipientSessionId is null || handoff.RecipientSessionId != caller.SessionId)))
                    throw new ConflictException("Handoff scope does not match the requested child.", "handoff_scope_changed");
                if (handoff.RequestDigest is not null && handoff.RequestDigest != handoffDigest)
                    throw new ConflictException("The handoff already binds a different request.", "handoff_request_changed");
                if (handoff.ChildTaskId is Guid childId)
                {
                    var existing = await _store.FindTaskUntrackedSingleOrDefaultAsync(childId, ct)
                        ?? throw new ConflictException("The handoff child is missing.", "handoff_child_missing");
                    if (handoff.RequestDigest is null || existing.CardId != task.CardId
                        || existing.ProjectId != task.ProjectId || existing.Role != task.Role)
                        throw new ConflictException("The handoff child binding is invalid.", "handoff_child_mismatch");
                    if (gateTx is not null) await gateTx.CommitAsync(ct);
                    return new AgentTaskCreatedDto(existing.Id, DelegationReportFormatter.Short(existing.Id),
                        existing.Status, existing.ModelLevel, null, existing.AgentKind,
                        CardId: existing.CardId, CardIdentifier: binding.Identifier,
                        RequiredPlatform: existing.RequiredPlatform,
                        RunnerId: RunnerRequestIntent.DisplayRunnerId(existing.RunnerId))
                    { RequestedCeilingMinutes = existing.RequestedCeilingMinutes };
                }
                var predecessor = await _store.FindTaskUntrackedSingleOrDefaultAsync(handoff.PredecessorTaskId, ct);
                if (predecessor is null || predecessor.Attempt != handoff.Attempt
                    || predecessor.CardId != handoff.CardId || predecessor.ProjectId != handoff.ProjectId
                    || !await _store.HandoffSettlementMatchesAsync(handoff, predecessor, ct))
                    throw new ConflictException("The handoff predecessor changed.", "handoff_predecessor_changed");
                if (await _store.SuccessorFenceReasonAsync(predecessor, ct) is { } successorReason)
                    throw new ConflictException(successorReason, "handoff_successor_held");
                if (admissionCard?.ActiveWorkflowRunId != handoff.WorkflowRunId)
                    throw new ConflictException("The handoff workflow changed.", "handoff_workflow_changed");
                if (handoff.WorkflowRunId is Guid runId)
                {
                    var run = await _store.FindWorkflowRunUntrackedAsync(runId, ct);
                    if (run is null || run.CardId != task.CardId
                        || run.PipelineDefinitionRevisionId != handoff.PipelineDefinitionRevisionId
                        || run.CurrentStageId != handoff.CurrentStageId || run.UpdatedAt != handoff.WorkflowUpdatedAt)
                        throw new ConflictException("The handoff workflow fence changed.", "handoff_workflow_changed");
                }
                else if (handoff.PipelineDefinitionRevisionId is not null || handoff.CurrentStageId is not null
                    || handoff.WorkflowUpdatedAt is not null)
                    throw new ConflictException("The handoff workflow fence is incomplete.", "handoff_workflow_changed");
                if (predecessor.Status != AgentTaskStatus.Succeeded
                    || predecessor.NextStage is not { } next
                    || !PipelineHandoff.TryToStageRole(next, out var nextRole) || nextRole != task.Role)
                    throw new ConflictException("The predecessor has not authorized this stage.", "handoff_stage_held");
                if (admissionCard?.Status == CardStatus.NeedsDecision)
                    throw new ConflictException("The card requires a human decision.", "handoff_decision_held");
                if (admissionCard is not null && await _store.CardHasOpenBlockerAsync(admissionCard.Id, ct))
                    throw new ConflictException("The card has an open dependency.", "handoff_dependency_held");
                if (await FindScopeOverlapsAsync(task, ct, refuseOnError: true) is { Count: > 0 })
                    throw new ConflictException("The handoff overlaps an active writer.", "handoff_overlap_held");
                if (handoff.ConsumedAt is null || handoff.EligibleAt is null)
                    throw new ConflictException("The caller has not recorded eligibility.", "handoff_not_eligible");
                await RequireHandoffHostCapacityAsync(task, ct);
                if (_openGate is null)
                    await new DelegationOpenGate(_store.OpenGate, _store.AdvisoryLocks, Options.Create(_settings))
                        .EnsureCanCreateAsync(projectId, task.Role, false, ct);
                if (_quotaGate is not null)
                    await _quotaGate.EnforceAsync(task.AgentKind, SubscriptionUsageKey.For(subscriptionOwner, task.AgentKind),
                        false, "handoff child", ct);
            }
            if (admissionCard is not null && IsImplementationAdmission(task.Role))
                RefuseImplementationAdmission(proposedCardState, CardAdmissionState.From(admissionCard));
            if (task.SourceLandingOperationId is Guid sourceOperation)
            {
                if (_sourceLanding is null)
                    throw new ConflictException("SourceLanding admission is unavailable.", "verification_custody_unsupported_backend");
                if (task.AgentId is not null)
                    throw new ConflictException("SourceLanding cannot use a pinned process.", "verification_source_mode");
                await _sourceLanding.RequireAuthorizedDirectoryAsync(task.WorkingDirectory, caller.WorkingDirectory,
                    await CallerRootsAsync(caller, ct), ct);
                await _sourceLanding.RequireUniqueOpenAsync(sourceOperation, ct);
                task.SourceLandingSha = (await _sourceLanding.RequireSourceAsync(task, ct)).VerifiedSourceSha;
                await _sourceLanding.RequireSupportAsync(task.RunnerId, ct);
            }
            if (gateCreate)
                openSnapshot = await _openGate!.EnsureCanCreateAsync(
                    projectId, request.Role, request.IgnoreConcurrencyLimit, ct);
            // Recover an already-linked handoff child before consulting Git again.
            if (!prepareBeforeLocks)
                basePreview = await PrepareWorktreeBaseAsync(task, request, now, ct, fetchUnreadable: false);
            // CARD-0544 D-5: the owner latch commits in the same transaction as this task, under
            // the owner row lock the land admission also takes, or neither exists.
            if (verificationAdmission is not null)
                await _interimPolicy!.LatchOwnerLockedAsync(verificationAdmission.SubjectTaskId, ct);

        await AdmitWorkspaceAsync(task, ct, admissionWait);
        if (pickup != null)
        {
            if (gateTx == null || admissionCard == null)
                throw new ConflictException("Review pickup requires a card transaction.");
            await pickup(task, ct);
        }
        _store.AddTask(task);
        _store.AddTaskEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = id,
            Type = AgentTaskEventType.Created,
            ModelLevel = level,
            Detail = (complexityDefaulted
                    ? $"{request.Kind}/{request.Role} at {level} (matrix default {request.Complexity}) in {resolved.WorkingDirectory}"
                    : request.ModelLevel is { } explicitLevel
                    ? $"{request.Kind}/{request.Role} at {explicitLevel} (explicit override) in {resolved.WorkingDirectory}"
                    : $"{request.Kind}/{request.Role} at {level} (role policy) in {resolved.WorkingDirectory}")
                // Only when it is NOT the default: an event line that says "on ClaudeCode" on every
                // task teaches nobody anything, and the one that says "on Grok" is the whole point.
                + (agentKind == AgentKind.ClaudeCode
                    ? string.Empty
                    : $" on {agentKind}{(complexityDefaulted ? string.Empty : request.AgentKind is null ? " (role policy)" : " (explicit)")}")
                + ProjectScopeSuffix(projectId)
                + CardScopeSuffix(binding.Identifier)
                // CARD-0305: which standing instruction produced that kind/tier. Without it the
                // event says "Codex Frontier" and nothing records that a human pinned it there.
                + (pinDecision.EventNote is { } pinNote ? $" [{pinNote}]" : string.Empty)
                + (routingWalk is { } walk ? FormatComplexityCreatedDetail(walk) : string.Empty)
                + (followUpMessage is { } followNote ? $" — {followNote}" : string.Empty)
                // CARD-0659 D-4: requested/default/selected host and why, from the decision made
                // at create — never re-derived from later configuration.
                + (runnerDecision is { } placed ? $" [{placed.AuditSegment}]" : string.Empty),
            At = now,
        });
        if (repeatOf is not null || routingExhausted)
        {
            AddEvent(id, AgentTaskEventType.Blocked, null, task.FailureReason!, now);
            await EnqueueBlockedParentNoteAsync(task, task.FailureReason!, ct);
            warning = warning is null ? task.FailureReason : warning + " " + task.FailureReason;
        }
        if (pinnedStandingAgent is not null)
        {
            var supervision = await _store.FindSupervisionStateUntrackedAsync(pinnedStandingAgent.Id, ct);
            var live = Guid.TryParse(pinnedStandingAgent.PersistentSessionId, out var sessionId)
                && await _store.SessionIsLiveAsync(sessionId, ct);
            if (StandingAgentWait.HeldCreateWarning(pinnedStandingAgent, supervision, live) is { } heldWarning)
                warning = warning is null ? heldWarning : warning + " " + heldWarning;
        }
        if (warning is not null && ((repeatOf is null && !routingExhausted) || warning != task.FailureReason))
            AddEvent(id, AgentTaskEventType.Warning, null, warning, now);
        // D1: an area name the repo's map does not know is ACCEPTED as an opaque label and warned
        // about. A bookkeeping field must never refuse a launch — this one would be refusing it for
        // a typo — and the label still exact-matches another task that wrote the same name, which
        // is strictly better than the string-prefix comparison it replaces.
        if (UnknownAreaWarning(task) is { } areaWarning)
            AddEvent(id, AgentTaskEventType.Warning, null, areaWarning, now);
        if (request.IgnoreConcurrencyLimit && openSnapshot is { WouldRefuse: true })
        {
            AddEvent(
                id,
                AgentTaskEventType.Warning,
                null,
                ConcurrencyLimitException.FormatOverrideWarning(
                    openSnapshot.AbsoluteCount,
                    openSnapshot.AbsoluteLimit,
                    openSnapshot.Role,
                    openSnapshot.RoleCount,
                    openSnapshot.RoleLimit,
                    projectId),
                now);
        }

        await _store.SaveAsync(ct);
        if (handoff is not null)
        {
            handoff.RequestDigest = handoffDigest;
            handoff.ChildTaskId = task.Id;
            handoff.ChildCreatedAt = task.CreatedAt;
            await _store.SaveAsync(ct);
        }
        if (gateTx is not null)
            await gateTx.CommitAsync(ct);
        }
        catch
        {
            if (gateTx is not null)
            {
                // A lost response may surface after the database has committed. Preserve that
                // original failure; the durable action link is the retry authority.
                try { await gateTx.RollbackAsync(ct); }
                catch (InvalidOperationException) { }
            }
            throw;
        }
        finally
        {
            if (gateTx is not null)
                await gateTx.DisposeAsync();
        }

        await _eventBus.PublishToAllAsync("AgentTaskChanged", new { taskId = id, rootId = task.RootTaskId }, ct);
        _logger.LogInformation(
            "Delegated task {ShortId} ({Kind}/{Role}, {Level}, {AgentKind}) created in {Dir} at depth {Depth}",
            DelegationReportFormatter.Short(id), task.Kind, task.Role, level, agentKind,
            task.WorkingDirectory, depth);

        var titleDiagnosisQueued = false;
        if (ShouldQueueTitleDiagnosis(request, title))
            titleDiagnosisQueued = _diagnoseQueue!.TryEnqueue(DiagnoseRequest.ForTitle(id));

        // The raw token is returned ONCE, to be injected into the delegate's environment. It is
        // never persisted and never readable again.
        RawTokens[id] = token;
        return new AgentTaskCreatedDto(
            id, DelegationReportFormatter.Short(id), task.Status, level, warning, agentKind,
            NoReplyRouting: task.ReplyTo == AgentTaskReplyTo.None,
            ScopeOverlaps: await FindScopeOverlapsAsync(task, ct),
            CardId: binding.CardId,
            CardIdentifier: binding.Identifier,
            FollowUpMessage: followUpMessage,
            Complexity: request.Complexity,
            Routing: routingWalk?.ToDto(),
            TitleDiagnosisQueued: titleDiagnosisQueued,
            RequiredPlatform: task.RequiredPlatform,
            RunnerId: RunnerRequestIntent.DisplayRunnerId(task.RunnerId),
            RequirementSource: task.RequirementSource,
            ObservedPlatform: task.ObservedPlatform,
            WorktreeBase: basePreview)
        { RequestedCeilingMinutes = task.RequestedCeilingMinutes };
    }

    // The general edit token also changes for title, description and ownership writes.
    // Fence only coordinates used by binding, placement, verification and card admission.
    private sealed record CardAdmissionState(CardStatus Status, DateTime? ArchivedAt, Guid BoardId,
        string Identifier, Guid? WorkflowRunId, RequiredPlatform Platform,
        CardVerificationPolicy CodePolicy, CardVerificationPolicy ReviewPolicy)
    {
        public static CardAdmissionState From(Card card) => new(card.Status, card.ArchivedAt,
            card.BoardId, card.Identifier, card.ActiveWorkflowRunId, card.RequiredPlatform,
            card.CodeVerificationPolicy, card.ReviewVerificationPolicy);
    }

    private async Task<CardAdmissionState> ReadCardAdmissionStateAsync(Guid cardId, CancellationToken ct)
    {
        var row = await _store.ReadCardAdmissionAsync(cardId, ct);
        return new CardAdmissionState(row.Status, row.ArchivedAt, row.BoardId, row.Identifier,
            row.WorkflowRunId, row.Platform, row.CodePolicy, row.ReviewPolicy);
    }

    // Closed wins over a concurrent fence change. CARD-1303 R4 admits a sweep move among
    // open columns, and an active workflow run change, from the locked row.
    private static void RefuseImplementationAdmission(CardAdmissionState? proposed, CardAdmissionState locked)
    {
        if (locked.Status is CardStatus.Done or CardStatus.Canceled || locked.ArchivedAt is not null)
            throw new ConflictException("Implementation work requires an open card.", "card_implementation_closed");
        if (locked != proposed
            && (proposed is not { } observed || !IsBenignAdmissionTransition(observed, locked)))
            throw new ConflictException("The card changed during admission; request a fresh decision.", "card_admission_changed");
    }

    private static bool IsBenignAdmissionTransition(CardAdmissionState observed, CardAdmissionState locked) =>
        observed.ArchivedAt == locked.ArchivedAt
        && observed.BoardId == locked.BoardId
        && observed.Identifier == locked.Identifier
        && observed.Platform == locked.Platform
        && observed.CodePolicy == locked.CodePolicy
        && observed.ReviewPolicy == locked.ReviewPolicy
        && (observed.Status == locked.Status
            || (IsSweepColumn(observed.Status) && IsSweepColumn(locked.Status)));

    private static bool IsSweepColumn(CardStatus status) =>
        status is CardStatus.Backlog or CardStatus.InProgress or CardStatus.Review;

    private async Task<CardWorktreeBaseSelection?> PrepareWorktreeBaseAsync(AgentTask task,
        CreateAgentTaskRequest request, DateTime now, CancellationToken ct, bool fetchUnreadable)
    {
        var explicitBaseTask = request.WorktreeBaseTask is not null;
        CardWorktreeBaseSelection? basePreview;
        if (explicitBaseTask)
        {
            if (task.CardId is null)
                throw new ValidationException(nameof(request.WorktreeBaseTask),
                    "BaseTask requires a bound card.", "worktree_base_card_required");
            var sourceId = await ResolveTaskIdAsync(request.WorktreeBaseTask!, ct);
            var source = await _store.RequireTaskUntrackedSingleAsync(sourceId, ct);
            // Refuse a foreign card or destination before observing its repository.
            // The caller may know a task ID without having custody of its checkout.
            if (source.CardId != task.CardId || source.Workspace != WorkspaceMode.Worktree
                || source.WorktreeBranch is null || task.RepoPath is null
                || !string.Equals(source.MergeTargetRef ?? "master", task.MergeTargetRef ?? "master", StringComparison.Ordinal))
                throw new ValidationException(nameof(request.WorktreeBaseTask),
                    "BaseTask must name a same-card Worktree source in the same Git repository and with the same landing destination.",
                    "worktree_base_source_invalid");
            var sameCommon = false;
            var sourceRepository = source.RepoPath is { } original && Directory.Exists(original)
                ? original : source.WorktreePath;
            if (_landingGit is not null && sourceRepository is not null && task.RepoPath is not null)
            {
                try
                {
                    sameCommon = PathsEqual(
                        await _landingGit.CommonDirectoryAsync(sourceRepository, ct),
                        await _landingGit.CommonDirectoryAsync(task.RepoPath, ct));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { sameCommon = false; }
            }
            if (!sameCommon)
                throw new ValidationException(nameof(request.WorktreeBaseTask),
                    "BaseTask must name a same-card Worktree source in the same Git repository and with the same landing destination.",
                    "worktree_base_source_invalid");
            task.RequestedWorktreeBaseTaskId = sourceId;
        }

        basePreview = _baseResolver is null ? null
            : await _baseResolver.ResolveAsync(task, ct);
        // CARD-1640: a same-card source this repository cannot read (no local branch, and no tracking
        // tip proven current) is fetched from origin here, before any lock (dispatch never fetches).
        // The fetched tips are trusted and recorded in the preview; one still unreadable refuses
        // rather than start from the target.
        var fetchFailures = new List<string>();
        if (basePreview is { Reason: "source_unreadable", UnreadableBranches: { Count: > 0 } unreadable }
            && fetchUnreadable && _startRefs is not null && task.RepoPath is not null)
        {
            var fetched = new HashSet<string>(StringComparer.Ordinal);
            foreach (var branch in unreadable)
                if (await _startRefs.TryFetchSourceBranchAsync(task.RepoPath, branch, ct) is { } why)
                    fetchFailures.Add($"Fetching {branch}: {why}.");
                else
                    fetched.Add(branch);
            basePreview = await _baseResolver!.ResolveAsync(task, null, ct, fetched);
        }
        if (basePreview?.Decision == CardWorktreeBaseDecision.Ambiguous)
            throw new ConflictException(
                "Same-card worktree histories diverge: "
                + string.Join(" ", basePreview.CandidateWarnings)
                + " Choose --base-task or --fresh-worktree.",
                "worktree_base_ambiguous");
        if (basePreview?.Reason == "source_unreadable")
            throw new ConflictException(
                "Same-card worktree source cannot be read: "
                + string.Join(" ", basePreview.CandidateWarnings.Concat(fetchFailures)),
                "worktree_base_unreadable");
        if (explicitBaseTask && basePreview?.Decision == CardWorktreeBaseDecision.Unknown)
            throw new ValidationException(nameof(request.WorktreeBaseTask),
                $"Requested source cannot be validated: {basePreview.Reason}. {string.Join(" ", basePreview.CandidateWarnings)}",
                "worktree_base_source_invalid");
        task.WorktreeBasePreviewJson = basePreview is null ? null : JsonSerializer.Serialize(new
        {
            observedAt = now,
            decision = basePreview,
        });
        return basePreview;
    }

    private static bool IsImplementationAdmission(AgentTaskRole role) => role is
        AgentTaskRole.Code or AgentTaskRole.Custom or AgentTaskRole.Debug or AgentTaskRole.Docs
        or AgentTaskRole.Merge or AgentTaskRole.Commit or AgentTaskRole.Deploy;

    private async Task RequireHandoffHostCapacityAsync(AgentTask task, CancellationToken ct)
    {
        // Share the persisted budget writer's lock and reserve queued pilot work as well as
        // dispatched work. A receipt or caller override must not create work on a drained host.
        await _store.LockHostBudgetAsync(ct);
        var host = task.RunnerId ?? "local";
        var configured = await _store.FindHostBudgetMaxAsync(host, ct);
        var declared = task.RunnerId is null ? null : _runners?.DeclaredCapacity(task.RunnerId);
        var limit = task.RunnerId is null ? configured ?? _settings.MaxConcurrentTasks
            : configured is null ? declared : declared is null ? configured : Math.Min(configured.Value, declared.Value);
        if (limit is null) return;
        var occupied = await _store.CountHostOccupiedAsync(task.RunnerId, ct);
        if (occupied >= limit)
            throw new ConflictException("The selected host has no capacity for this child.", "handoff_capacity_held");
    }

    internal static string HandoffRequestDigest(CreateAgentTaskRequest request)
    {
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes)) Write(JsonSerializer.SerializeToElement(request), writer);
        return Convert.ToHexString(SHA256.HashData(bytes.ToArray()));

        static void Write(JsonElement element, Utf8JsonWriter writer)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                { writer.WritePropertyName(property.Name); Write(property.Value, writer); }
                writer.WriteEndObject();
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray()) Write(item, writer);
                writer.WriteEndArray();
            }
            else element.WriteTo(writer);
        }
    }

    private async Task<(RequiredPlatform Requirement, RequirementSource Source)> ResolveRequirementAsync(
        CreateAgentTaskRequest request, Guid? cardId, Guid? followUpId, CancellationToken ct)
    {
        if (request.RequiredPlatform is { } explicitValue)
        {
            if (!Enum.IsDefined(explicitValue))
                throw new ValidationException(nameof(request.RequiredPlatform),
                    "requiredPlatform must be Any, Windows or Linux.");
            return (explicitValue, RequirementSource.Request);
        }

        if (followUpId is Guid priorId)
        {
            var prior = await _store.FindTaskRequiredPlatformAsync(priorId, ct);
            if (prior is { } frozen)
                return (frozen, RequirementSource.FollowUp);
        }

        if (cardId is Guid bound)
        {
            var cardPlatform = await _store.FindCardRequiredPlatformAsync(bound, ct);
            if (cardPlatform is { } fromCard)
                return (fromCard, RequirementSource.Card);
        }

        return (RequiredPlatform.Any, RequirementSource.Default);
    }

    private async Task<RunnerDescriptor?> DescribePlacementAsync(string? runnerId, CancellationToken ct)
    {
        if (_runners is null)
            return null;
        return await _runners.DescribeAsync(runnerId, ct);
    }

    private static bool PlatformMatches(RequiredPlatform requirement, RunnerDescriptor? described)
    {
        var want = requirement switch
        {
            RequiredPlatform.Windows => RunnerPlatformWire.Windows,
            RequiredPlatform.Linux => RunnerPlatformWire.Linux,
            _ => null,
        };
        return want is not null
            && string.Equals(RunnerPlatformWire.Normalize(described?.Platform), want, StringComparison.Ordinal);
    }

    private static void RefuseExplicitPlatform(RequiredPlatform requirement, string? runnerId, RunnerDescriptor? described)
    {
        var name = RunnerRequestIntent.DisplayRunnerId(runnerId);
        if (!PlatformMatches(requirement, described))
        {
            var observed = RunnerPlatformWire.Normalize(described?.Platform);
            if (observed is null)
                throw new ConflictException(
                    $"Runner '{name}' has no current platform evidence for a {requirement} task.",
                    RunnerPlatformProblems.Unknown);
            throw new ConflictException(
                $"Runner '{name}' is {observed} and cannot run a {requirement} task.",
                RunnerPlatformProblems.Mismatch);
        }
    }

    private async Task<(string? RunnerId, string? Platform, DefaultRunnerDecision Decision)> SelectConstrainedAutomaticAsync(
        RequiredPlatform requirement,
        DefaultRunnerShape shape,
        AgentKind kind,
        RunnerDefaultSnapshot? snapshot,
        CancellationToken ct)
    {
        string? kindPreference = snapshot is not null && snapshot.KindDefaults.TryGetValue(kind, out var configuredKind)
            ? configuredKind
            : null;
        var globalPreference = snapshot is not null ? snapshot.GlobalRunnerId : _defaultRunner.DefaultRunnerId;
        if (await TryPlatformPreferenceAsync(kindPreference, "kind-default", requirement, shape, ct) is { } kindHit)
            return kindHit;
        if (!string.Equals(globalPreference, kindPreference, StringComparison.Ordinal)
            && await TryPlatformPreferenceAsync(globalPreference, "default", requirement, shape, ct) is { } globalHit)
            return globalHit;

        if (DefaultRunnerRoutingPolicy.ExclusionFor(shape) is not null)
        {
            var desktopOnly = await DescribePlacementAsync(null, ct);
            if (desktopOnly is { DispatchEligible: true }
                && PlatformMatches(requirement, desktopOnly)
                && desktopOnly.Capabilities?.Features?.Contains(RunnerPlatformWire.Feature) == true)
            {
                return (null, RunnerPlatformWire.Normalize(desktopOnly.Platform), new DefaultRunnerDecision(
                    null, "fallback", "unset", _defaultRunner.DefaultRunnerId, "platform_match", Warn: false));
            }

            throw new ConflictException(
                $"No eligible runner can run a {requirement} task.",
                RunnerPlatformProblems.Unavailable);
        }

        return await SelectPlatformCandidateAsync(requirement, ct);
    }

    private async Task<(string? RunnerId, string? Platform, DefaultRunnerDecision)?> TryPlatformPreferenceAsync(
        string? preference,
        string source,
        RequiredPlatform requirement,
        DefaultRunnerShape shape,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(preference))
            return null;
        if (RunnerRequestIntent.IsDesktopAlias(preference))
        {
            var desktop = await DescribePlacementAsync(null, ct);
            if (desktop is not { DispatchEligible: true } || !PlatformMatches(requirement, desktop))
                return null;
            return (null, RunnerPlatformWire.Normalize(desktop.Platform), new DefaultRunnerDecision(
                null, source, "unset", RunnerPlatformWire.DesktopId, "platform_match", Warn: false));
        }

        if (DefaultRunnerRoutingPolicy.ExclusionFor(shape) is not null
            || _phoneHome?.IsRunnerBound(preference) != true
            || !_phoneHome.AllowsDelegatedTasks(preference))
            return null;
        var described = await DescribePlacementAsync(preference, ct);
        if (described is not { DispatchEligible: true }
            || !PlatformMatches(requirement, described)
            || described.Capabilities?.Features?.Contains(RunnerPlatformWire.Feature) != true)
            return null;
        return (preference, RunnerPlatformWire.Normalize(described.Platform), new DefaultRunnerDecision(
            preference, source, "unset", preference, "platform_match", Warn: false));
    }

    private async Task<(string? RunnerId, string? Platform, DefaultRunnerDecision)> SelectPlatformCandidateAsync(
        RequiredPlatform requirement, CancellationToken ct)
    {
        var desktop = await DescribePlacementAsync(null, ct);
        if (desktop is { DispatchEligible: true }
            && PlatformMatches(requirement, desktop)
            && desktop.Capabilities?.Features?.Contains(RunnerPlatformWire.Feature) == true)
        {
            return (null, RunnerPlatformWire.Normalize(desktop?.Platform), new DefaultRunnerDecision(
                null, "fallback", "unset", _defaultRunner.DefaultRunnerId, "platform_match", Warn: false));
        }

        if (_runners is not null)
        {
            foreach (var id in _runners.KnownRunnerIds
                         .Where(id => !RunnerRequestIntent.IsDesktopAlias(id))
                         .OrderBy(id => id, StringComparer.Ordinal))
            {
                if (_phoneHome?.IsRunnerBound(id) != true || !_phoneHome.AllowsDelegatedTasks(id))
                    continue;
                RunnerDescriptor? described;
                try
                {
                    described = await DescribePlacementAsync(id, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    continue;
                }

                if (described is { DispatchEligible: true }
                    && PlatformMatches(requirement, described)
                    && described.Capabilities?.Features?.Contains(RunnerPlatformWire.Feature) == true)
                {
                    return (id, RunnerPlatformWire.Normalize(described.Platform), new DefaultRunnerDecision(
                        id, "fallback", "unset", _defaultRunner.DefaultRunnerId, "platform_match", Warn: false));
                }
            }
        }

        throw new ConflictException(
            $"No eligible runner can run a {requirement} task.",
            RunnerPlatformProblems.Unavailable);
    }

    private Task<string?> CompletionHeaderAsync(Guid taskId, CancellationToken ct) =>
        _store.CompletionHeaderAsync(taskId, ct);

    private static string BuildInheritedFollowUpGoal(
        AgentTask prior,
        string? completionHeader,
        string? cardIdentifier,
        string requestedGoal)
    {
        var result = string.IsNullOrWhiteSpace(prior.Result)
            ? "[No result was recorded.]"
            : prior.Result;
        var header = string.IsNullOrWhiteSpace(completionHeader)
            ? "[No completion header was recorded.]"
            : completionHeader.Trim();
        var card = prior.CardId is not Guid cardId
            ? "[No card binding.]"
            : $"{cardIdentifier ?? "[card no longer exists]"} ({cardId:D})";
        var worktree = prior.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly
            ? $"[ref-only identity: {prior.WorktreePath}]\nBranch: {prior.WorktreeBranch}; runner: {prior.RunnerId}; execution: {prior.RemoteWorktreePath}"
            : prior.WorktreePath is { Length: > 0 } path && Directory.Exists(path)
            ? $"{path}\nBranch: {prior.WorktreeBranch ?? "[No branch recorded.]"}"
            : "[No surviving worktree directory.]";

        return $"""
            --- inherited context from settled task {DelegationReportFormatter.Short(prior.Id)} ---
            Prior goal:
            {prior.Goal.Trim()}

            Prior result:
            {result}

            Prior completion header:
            {header}

            Prior worktree:
            {worktree}

            Prior repository:
            {prior.RepoPath ?? "[No repository recorded.]"}

            Prior card binding:
            {card}
            --- end inherited context ---

            {requestedGoal.Trim()}
            """;
    }

    /// <summary>
    /// Snapshot the caller's Antiphon-visible LLM-routing env for the child (CARD-0260 S1).
    /// Task-token: parent agent <c>LaunchEnvJson</c>, then the parent task's override.
    /// Session-token: the standing agent bound via <c>PersistentSessionId</c>.
    /// Filtered to <c>Delegation:LlmEnvInheritance:Names</c>. Never logs a value.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>> ComputeInheritedLlmEnvAsync(
        Caller caller,
        bool skip,
        CancellationToken ct)
    {
        var inherit = _settings.LlmEnvInheritance;
        if (skip || !inherit.Enabled || inherit.Names.Count == 0)
            return AgentLaunchEnv.Empty;

        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        if (caller.Task is { } parent)
        {
            if (parent.AgentId is Guid agentId)
            {
                var json = await _store.FindAgentLaunchEnvJsonAsync(agentId, ct);
                Overlay(merged, AgentLaunchEnv.Parse(json));
            }

            Overlay(merged, AgentLaunchEnv.Parse(parent.LaunchEnvOverrideJson));
        }
        else if (caller.SessionId is Guid sessionId)
        {
            var persistentSessionId = sessionId.ToString("D");
            var json = await _store.FindPersistentSessionLaunchEnvJsonAsync(persistentSessionId, ct);
            Overlay(merged, AgentLaunchEnv.Parse(json));
        }

        return AgentLaunchEnv.FilterTo(merged, inherit.Names);
    }

    /// <summary>
    /// The process-env snapshot supplied by the delegate command is truer than the server's stored caller
    /// layers, but it remains constrained to the same allowlist. Unknown names are deliberately
    /// ignored: this is routing metadata, not a second arbitrary launch-env surface.
    /// </summary>
    private IReadOnlyDictionary<string, string> FilterSuppliedInheritedLlmEnv(
        IReadOnlyDictionary<string, string> supplied) =>
        !_settings.LlmEnvInheritance.Enabled
            ? AgentLaunchEnv.Empty
            : AgentLaunchEnv.FilterTo(supplied, _settings.LlmEnvInheritance.Names);

    private string? UnknownInheritedNamesWarning(IReadOnlyDictionary<string, string> supplied)
    {
        if (supplied.Count == 0)
            return null;

        var allowed = new HashSet<string>(_settings.LlmEnvInheritance.Names, StringComparer.Ordinal);
        var unknown = supplied.Keys
            .Where(name => !allowed.Contains(name))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        return unknown.Length == 0
            ? null
            : $"Ignored inheritedLlmEnv names outside Delegation:LlmEnvInheritance:Names: {string.Join(", ", unknown)}.";
    }

    /// <summary>
    /// Checks the environment that would reach a newly launched child before profile resolution.
    /// A local proxy without its project marker is never a usable child route; the converse is only
    /// a warning because wrapper-managed credentials are the normal default for many agents.
    /// </summary>
    private string? ValidateLlmProxyPreview(
        IReadOnlyDictionary<string, string> projectDefaultEnv,
        IReadOnlyDictionary<string, string> inheritedEnv,
        IReadOnlyDictionary<string, string> pinnedAgentEnv,
        IReadOnlyDictionary<string, string> launchEnvOverride,
        AgentKind agentKind)
    {
        var settings = _settings.LlmEnvInheritance;
        if (!settings.Enabled)
            return null;

        var preview = new Dictionary<string, string>(StringComparer.Ordinal);
        Overlay(preview, projectDefaultEnv);
        Overlay(preview, inheritedEnv);
        Overlay(preview, pinnedAgentEnv);
        Overlay(preview, launchEnvOverride);

        var hasProjectMarker = preview.TryGetValue(settings.ProjectMarkerName, out var projectMarker)
            && !string.IsNullOrWhiteSpace(projectMarker);
        var localProxyVariable = settings.ProxyUrlNames.FirstOrDefault(name =>
            preview.TryGetValue(name, out var value) && IsLocalProxyUrl(value, settings.ProxyHostMarkers));
        if (settings.RequireProjectAtProxy && localProxyVariable is not null && !hasProjectMarker)
        {
            throw new ValidationException(
                settings.ProjectMarkerName,
                $"'{localProxyVariable}' routes this child to a local key proxy, but '{settings.ProjectMarkerName}' is missing. "
                + $"Pass launchEnvOverride {{ {settings.ProjectMarkerName} = '...' }} or seed the project's default launch environment.",
                "llm_project_required");
        }

        if (!hasProjectMarker)
            return null;

        string[] requiredRouteNames = agentKind switch
        {
            AgentKind.ClaudeCode => ["ANTHROPIC_BASE_URL"],
            AgentKind.Grok => ["GROK_CLI_CHAT_PROXY_BASE_URL", "GROK_BASE_URL"],
            _ => [],
        };
        if (requiredRouteNames.Any(name => preview.ContainsKey(name)))
            return null;

        var missingRoute = agentKind switch
        {
            AgentKind.ClaudeCode => "ANTHROPIC_BASE_URL",
            AgentKind.Grok => "GROK_CLI_CHAT_PROXY_BASE_URL or GROK_BASE_URL",
            _ => "a Codex TUI profile route",
        };
        return $"'{settings.ProjectMarkerName}' is set, but {missingRoute} is absent; child will not route through the key proxy and its turns bill the wrapper credentials.";
    }

    private static bool IsLocalProxyUrl(string value, IReadOnlyList<string> proxyHostMarkers) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && proxyHostMarkers.Any(host => string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase));

    private static void Overlay(
        Dictionary<string, string> target,
        IReadOnlyDictionary<string, string> source)
    {
        foreach (var (key, value) in source)
            target[key] = value;
    }

    /// <summary>
    /// Resolves a root task's project identity from the calling session at creation time. A card
    /// binding wins over the owning standing agent's board, matching the card-launch precedent:
    /// the work's card names its project even if the agent happens to belong elsewhere.
    /// </summary>
    internal async Task<Guid?> DeriveCallerProjectAsync(Caller caller, CancellationToken ct)
    {
        if (caller.ProjectId is Guid capabilityProject)
            return capabilityProject;

        if (caller.Task is not null || caller.SessionId is not Guid sessionId)
            return null;

        var cardProjectId = await _store.FindSessionCardProjectAsync(sessionId, ct);
        if (cardProjectId is not null)
            return cardProjectId;

        var persistentSessionId = sessionId.ToString("D");
        return await _store.FindPersistentAgentProjectAsync(persistentSessionId, ct);
    }

    private static string ProjectScopeSuffix(Guid? projectId) =>
        projectId is { } id ? $" — project scope: {id}" : string.Empty;

    /// <summary>CARD-0040: the Created event says which card this task will move, or says nothing.</summary>
    private static string CardScopeSuffix(string? identifier) =>
        identifier is { Length: > 0 } ? $" — bound to {identifier}" : string.Empty;

    /// <summary>
    /// The workspace an unspecified request gets, and the warning a risky explicit one earns.
    ///
    /// The principle: an orchestrator should always have something of its own — its own worktree,
    /// or its own location. It fans out writers; running it directly in its caller's directory
    /// means its delegates and its caller silently overwrite each other. So unspecified
    /// orchestrators isolate by default, and an explicit choice that shares anyway is honoured
    /// but WARNED — at creation, to the caller, not just in a timeline nobody reads in time.
    /// </summary>
    private async Task ValidateReviewSubjectAsync(
        Guid subjectId,
        CreateAgentTaskRequest request,
        Caller caller,
        DelegationWorkspaceResolver.Resolution resolved,
        Guid? projectId,
        Guid? cardId,
        CancellationToken ct)
    {
        // CARD-2526. Same not-found oracle as a repair source: a task outside the caller's roots does not exist.
        var allowedRoots = await CallerRootsAsync(caller, ct);
        var subject = await _store.FindTaskUntrackedAsync(subjectId, ct);
        if (subject is null
            || !IsPathAllowed(subject.RepoPath ?? subject.WorktreePath ?? subject.WorkingDirectory, caller.WorkingDirectory, allowedRoots))
            throw new ValidationException(nameof(request.ReviewSubjectTaskId), "Review subject was not found.", "review_subject_not_found");

        // D-4 strict: the same project and the same card (both null is equal), a landable Code/Debug Worktree owner.
        if (subject.Role is not (AgentTaskRole.Code or AgentTaskRole.Debug) || subject.Workspace != WorkspaceMode.Worktree
            || string.IsNullOrWhiteSpace(subject.WorktreeBranch) || string.IsNullOrWhiteSpace(subject.RepoPath)
            || subject.RepairSourceTaskId is not null || subject.SourceLandingOperationId is not null
            || subject.ProjectId != projectId || subject.CardId != cardId
            || resolved.RepoPath is null || !await SameCommonDirectoryAsync(resolved.RepoPath, subject.RepoPath, ct))
            throw new ValidationException(nameof(request.ReviewSubjectTaskId),
                "Review subject must be a Code or Debug Worktree landing owner with complete coordinates, not a repair or "
                + "SourceLanding task, in the same project, card and git common directory as the Review.",
                "review_subject_invalid");
    }

    private async Task<AgentTask> ValidateRepairSourceOwnerAsync(
        Guid ownerId,
        CreateAgentTaskRequest request,
        Caller caller,
        DelegationWorkspaceResolver.Resolution resolved,
        Guid? projectId,
        CancellationToken ct)
    {
        var allowedRoots = await CallerRootsAsync(caller, ct);
        var owner = await _store.FindTaskUntrackedAsync(ownerId, ct);
        if (owner is null)
            throw new ValidationException(nameof(request.RepairSourceTaskId), "Repair source was not found.", "repair_source_not_found");

        var ownerPath = owner.RepoPath ?? owner.WorktreePath ?? owner.WorkingDirectory;
        if (!IsPathAllowed(ownerPath, caller.WorkingDirectory, allowedRoots))
            throw new ValidationException(nameof(request.RepairSourceTaskId), "Repair source was not found.", "repair_source_not_found");

        if (owner.Role != AgentTaskRole.Code || owner.Workspace != WorkspaceMode.Worktree
            || string.IsNullOrWhiteSpace(owner.WorktreeBranch) || string.IsNullOrWhiteSpace(owner.RepoPath)
            || (projectId is not null && owner.ProjectId is not null && owner.ProjectId != projectId))
        {
            throw new ValidationException(nameof(request.RepairSourceTaskId),
                "Repair source must be a Code Worktree owner in the same project with complete source coordinates.",
                "repair_source_owner_invalid");
        }

        if (resolved.RepoPath is not null && owner.RepoPath is not null
            && !await SameCommonDirectoryAsync(resolved.RepoPath, owner.RepoPath, ct))
        {
            throw new ValidationException(nameof(request.RepairSourceTaskId),
                "Repair source is not in the same git common directory.",
                "repair_source_owner_invalid");
        }

        if (await OwnerHasConfirmedPublicationAsync(owner.Id, ct))
        {
            throw new ValidationException(nameof(request.RepairSourceTaskId),
                "Repair source has already been published; land through the original owner.",
                "repair_source_published");
        }

        if (request.MergeTargetRef is { } explicitTarget)
        {
            var ownerRef = TaskCompletionProgressService.FullRef(owner.WorktreeBranch);
            var asked = TaskCompletionProgressService.FullRef(explicitTarget);
            if (!string.Equals(ownerRef, asked, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(owner.WorktreeBranch, explicitTarget, StringComparison.OrdinalIgnoreCase))
            {
                throw new ValidationException(nameof(request.MergeTargetRef),
                    "RepairSource merge target must be the owner's branch.",
                    "repair_source_merge_target_mismatch");
            }
        }

        return owner;
    }

    /// <summary>
    /// CARD-0613 D-1. A supplied start ref is refused, never truncated or normalized: a selector
    /// the caller asked for and silently did not get is worse than none. The 300-character ceiling
    /// is the stored column's; the rest mirrors the worktree manager's defensive input handling,
    /// where a leading <c>-</c> would reach Git as an option rather than a revision.
    /// </summary>
    private static void RequireValidStartRef(string value)
    {
        const string code = "worktree_start_ref_invalid";
        void Refuse(string why) =>
            throw new ValidationException(nameof(CreateAgentTaskRequest.WorktreeBaseRequestedRef), why, code);

        if (value.Length == 0 || string.IsNullOrWhiteSpace(value))
            Refuse("A start ref must name a commit-ish; blank is not a selector. Omit it instead.");
        if (value.Length > 300)
            Refuse($"A start ref must not exceed 300 characters (got {value.Length}).");
        if (value != value.Trim())
            Refuse("A start ref must not carry leading or trailing whitespace.");
        if (value.Any(char.IsControl))
            Refuse("A start ref must not contain control characters.");
        if (value.StartsWith('-'))
            Refuse("A start ref must not start with '-'; that reaches git as an option, not a revision.");
    }

    private static string? NormalizedRepairMergeTarget(string? requested, AgentTask? owner)
    {
        if (requested is null || owner is null) return null;
        return owner.WorktreeBranch;
    }

    private async Task<bool> SameCommonDirectoryAsync(string left, string right, CancellationToken ct)
    {
        if (_landingGit is null)
            return PathsEqual(left, right);
        try
        {
            var a = await _landingGit.CommonDirectoryAsync(left, ct);
            var b = await _landingGit.CommonDirectoryAsync(right, ct);
            return PathsEqual(a, b);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return PathsEqual(left, right);
        }
    }

    private async Task<bool> OwnerHasConfirmedPublicationAsync(Guid ownerId, CancellationToken ct)
    {
        var landings = await _store.ListLandingsAsync(ownerId, ct);
        var state = new AgentTaskLandingState();
        return landings.Any(state.HasPublication);
    }

    /// <summary>
    /// CARD-0440. Registered, unarchived project paths for a caller without a Delegation Capability;
    /// null for a capability caller, whose ExtraAllowedRoots replace every other root.
    /// </summary>
    private async Task<IReadOnlyList<string>?> ProjectRootsForAsync(Caller caller, CancellationToken ct) =>
        caller.CapabilityId is not null ? null
            : _projectRoots is null ? [] : await _projectRoots.ListAsync(ct);

    /// <summary>
    /// CARD-0440. The roots a later check must honour so a dispatch the resolver admitted through a
    /// project path is not refused half-way: capability roots alone, or AllowedRoots plus usable project paths.
    /// </summary>
    private async Task<IReadOnlyList<string>> CallerRootsAsync(Caller caller, CancellationToken ct) =>
        caller.CapabilityId is not null
            ? caller.ExtraAllowedRoots ?? []
            : [.. _settings.AllowedRoots,
               .. DelegationWorkspaceResolver.UsableProjectRoots(await ProjectRootsForAsync(caller, ct))];

    private static bool IsPathAllowed(string? path, string callerDirectory, IReadOnlyList<string> allowedRoots)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { return false; }

        if (DelegationWorkspaceResolver.IsWithinRoot(full, callerDirectory))
            return true;
        foreach (var root in allowedRoots)
        {
            if (DelegationWorkspaceResolver.IsWithinRoot(full, root))
                return true;
        }
        return false;
    }

    internal (WorkspaceMode Workspace, string? Warning) ResolveWorkspace(
        CreateAgentTaskRequest request,
        Caller caller,
        DelegationWorkspaceResolver.Resolution resolved)
    {
        var sharesCallersDirectory = PathsEqual(resolved.WorkingDirectory, caller.WorkingDirectory);

        if (request.Workspace is { } explicitMode)
        {
            var warned = request.Kind == AgentTaskKind.Orchestrator
                && explicitMode == WorkspaceMode.Shared
                && sharesCallersDirectory
                    ? "This orchestrator runs directly in its caller's directory. Its delegates and "
                      + "its caller can overwrite each other's files; prefer the default worktree, "
                      + "or give it its own --dir."
                    : null;
            return (explicitMode, warned);
        }

        return (EffectiveRequestedWorkspace(request), null);
    }

    /// <summary>
    /// CARD-0644 D-1/D-3/D-5. What an omitted workspace means: a fresh Worker or Orchestrator gets
    /// its own Worktree whatever its role or -Dir (a different location is not isolation); an
    /// explicit existing-agent selection (-Agent / agentId) reuses that agent's checkout. A live
    /// follow-up has already stamped Shared or ReadOnly by the time ResolveWorkspace runs. A
    /// retired follow-up does not: a Worktree predecessor is rewritten to an explicit continuation
    /// above, and any other retired predecessor takes this fresh Worktree default.
    /// </summary>
    internal static WorkspaceMode EffectiveRequestedWorkspace(CreateAgentTaskRequest request) =>
        request.Workspace
        ?? (request.AgentId is not null || !string.IsNullOrWhiteSpace(request.Agent)
                ? WorkspaceMode.Shared
                : WorkspaceMode.Worktree);

    /// <summary>
    /// CARD-0644 D-4. The predecessor's recorded local branch, as a full commit, or a refusal.
    /// Never substitutes master, the old base SHA, a remote ref, or the canonical HEAD.
    /// </summary>
    private async Task<string> RequireFrozenContinuationTipAsync(
        AgentTask prior, Caller caller, CancellationToken ct)
    {
        var shortId = DelegationReportFormatter.Short(prior.Id);
        var namedRef = string.IsNullOrWhiteSpace(prior.WorktreeBranch)
            ? "(no branch)"
            : prior.WorktreeBranch.Trim();
        string? why = null;
        if (_worktrees is null)
            why = "git tip lookup is unavailable";
        else if (string.IsNullOrWhiteSpace(prior.WorktreeBranch) || string.IsNullOrWhiteSpace(prior.RepoPath))
            why = "the predecessor was never dispatched";
        else if (!IsPathAllowed(prior.RepoPath, caller.WorkingDirectory, await CallerRootsAsync(caller, ct)))
            why = "the predecessor repository is outside this caller's authority";
        else
        {
            var callerProject = await DeriveCallerProjectAsync(caller, ct);
            if (callerProject is Guid project && prior.ProjectId is Guid priorProject && project != priorProject)
                why = "the predecessor is in another project";
            else
            {
                var tip = await _worktrees.ResolveKeptBranchTipAsync(prior.RepoPath, prior.WorktreeBranch, ct);
                if (tip is not null)
                    return tip;
                why = "the local branch does not name a commit";
            }
        }

        var message =
            $"Task {shortId} ran in a Worktree on {namedRef}, but its tip cannot be proven ({why}). "
            + "No other ref was substituted for that missing local tip. "
            + $"Pass --worktree --start-ref {namedRef} to start a fresh task at a commit you choose.";
        if (caller.Task is not null)
            await RecordRejectionAsync(caller.Task, message, ct);
        throw new ValidationException(
            nameof(CreateAgentTaskRequest.FollowUpOnTask), message, "follow_up_source_unavailable");
    }

    private static bool PathsEqual(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return false;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(
            DelegationWorkspaceResolver.NormalizeSeparators(Path.GetFullPath(a)),
            DelegationWorkspaceResolver.NormalizeSeparators(Path.GetFullPath(b)),
            comparison);
    }

    /// <summary>
    /// Raw tokens held only until the dispatcher injects them into the delegate's environment.
    /// Static because the creating scope and the dispatching scope are different DI scopes.
    /// </summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string> RawTokens = new();

    /// <param name="includeChecks">
    /// Show specialist rows (Check, Distill, Diagnose) — machinery the standing seats create, not
    /// anybody's delegated work. Off by default, and the default is SERVER-side on purpose: a busy
    /// fleet would otherwise bury the board under them. The query-string name is kept from
    /// CARD-0047; it now hides every specialist role.
    /// </param>
    public Task<AgentTaskListEnvelopeDto> ListAsync(
        Guid? rootId, AgentTaskStatus? status, bool includeChecks, CancellationToken ct) =>
        ListAsync(rootId, status is { } singleStatus ? [singleStatus] : null, includeChecks, since: null, scope: null, ct);

    /// <summary>
    /// Lists delegated work. A history window only trims settled rows: queued, dispatched,
    /// working, and blocked tasks always remain visible, even when their run began long ago.
    /// </summary>
    public Task<AgentTaskListEnvelopeDto> ListAsync(
        Guid? rootId,
        IReadOnlyCollection<AgentTaskStatus>? statuses,
        bool includeChecks,
        DateTime? since,
        CancellationToken ct) =>
        ListAsync(rootId, statuses, includeChecks, since, scope: null, ct);

    public Task<AgentTaskListEnvelopeDto> ListAsync(
        Guid? rootId,
        IReadOnlyCollection<AgentTaskStatus>? statuses,
        bool includeChecks,
        DateTime? since,
        AgentTaskScopeRequest? scope,
        CancellationToken ct) =>
        ListAsync(rootId, statuses, includeChecks, since, scope, landPending: false, ct);

    public async Task<AgentTaskListEnvelopeDto> ListAsync(
        Guid? rootId,
        IReadOnlyCollection<AgentTaskStatus>? statuses,
        bool includeChecks,
        DateTime? since,
        AgentTaskScopeRequest? scope,
        bool landPending,
        CancellationToken ct)
    {
        var candidates = await LoadListCandidatesAsync(rootId, statuses, includeChecks, since, landPending, ct);
        var labels = await LoadScopeLabelsAsync(candidates, scope, ct);
        var (items, excluded) = AgentTaskScope.Partition(candidates, labels, scope);
        var models = await LoadEffectiveModelIdsAsync(items, ct);
        var rollup = AgentTaskCostWalk.Rollup(candidates);
        return new AgentTaskListEnvelopeDto(
            AgentTaskScope.Echo(scope, labels),
            items.Select(t => ToSummary(t, rollup, labels, RecordedEffectiveModel(t, models))).ToList(),
            excluded);
    }

    /// <summary>Fleet counters for the board header. Specialist machinery stays hidden.</summary>
    public Task<AgentTaskListSummaryDto> GetListSummaryAsync(CancellationToken ct) =>
        GetListSummaryAsync(null, ct);

    public async Task<AgentTaskListSummaryDto> GetListSummaryAsync(
        AgentTaskScopeRequest? scope, CancellationToken ct)
    {
        if (scope is null)
        {
            var byStatus = await _store.CountNonSpecialistByStatusAsync(ct);
            var runs = await _store.CountNonSpecialistRunsAsync(ct);
            var totalCostUsd = await _store.SumNonSpecialistCostAsync(ct);
            var counts = byStatus.ToDictionary(group => group.Status.ToString(), group => group.Count);
            return new AgentTaskListSummaryDto(
                Active: byStatus.Where(group => group.Status is AgentTaskStatus.Dispatched or AgentTaskStatus.Working)
                    .Sum(group => group.Count),
                Blocked: byStatus.Where(group => group.Status == AgentTaskStatus.Blocked).Sum(group => group.Count),
                Runs: runs,
                TotalCostUsd: totalCostUsd,
                ByStatus: counts);
        }

        var candidates = (await _store.ListNonSpecialistScopeRowsAsync(ct))
            .Select(t => new AgentTask
            {
                Id = t.Id,
                RootTaskId = t.RootTaskId,
                Status = t.Status,
                CostUsd = t.CostUsd,
                CardId = t.CardId,
                ProjectId = t.ProjectId,
            })
            .ToList();
        var labels = await LoadScopeLabelsAsync(candidates, scope, ct);
        var (items, _) = AgentTaskScope.Partition(candidates, labels, scope);

        var scopedByStatus = items
            .GroupBy(t => t.Status)
            .Select(group => new { Status = group.Key, Count = group.Count() })
            .ToList();
        var scopedCounts = scopedByStatus.ToDictionary(group => group.Status.ToString(), group => group.Count);
        return new AgentTaskListSummaryDto(
            Active: scopedByStatus.Where(group => group.Status is AgentTaskStatus.Dispatched or AgentTaskStatus.Working)
                .Sum(group => group.Count),
            Blocked: scopedByStatus.Where(group => group.Status == AgentTaskStatus.Blocked).Sum(group => group.Count),
            Runs: items.Select(t => t.RootTaskId).Distinct().Count(),
            TotalCostUsd: items.Sum(t => t.CostUsd),
            ByStatus: scopedCounts);
    }

    private async Task<List<AgentTask>> LoadListCandidatesAsync(
        Guid? rootId,
        IReadOnlyCollection<AgentTaskStatus>? statuses,
        bool includeChecks,
        DateTime? since,
        bool landPending,
        CancellationToken ct)
    {
        // AgentTask has no mutable UpdatedAt column. A settled row's CompletedAt is its final
        // state transition, and every not-yet-settled state is retained irrespective of age.
        return await _store.LoadListCandidatesAsync(rootId, statuses, includeChecks, since, landPending, ct);
    }

    public async Task<AgentTaskWatchStatusDto> GetWatchStatusAsync(string idOrShortId, Caller? caller, CancellationToken ct)
    {
        TaskLookupScope lookup = caller switch
        {
            null => TaskLookupScope.All,
            { Task.Id: var parentTaskId } => TaskLookupScope.ChildOfTask(parentTaskId),
            { SessionId: Guid parentSessionId } => TaskLookupScope.ChildOfSession(parentSessionId),
            { CapabilityId: not null } => TaskLookupScope.All,
            _ => throw new ForbiddenException("Watching with a delegation token requires a parent task or session."),
        };

        var id = await _store.ResolveTaskIdAsync(idOrShortId, lookup, ct);
        var task = await _store.FindTaskInScopeAsync(id, lookup, ct)
            ?? throw new NotFoundException(nameof(AgentTask), id);
        var report = await ReadWatchSettlementAsync(task, ct);
        var summary = await SummaryOfAsync(task, ct);
        return new AgentTaskWatchStatusDto(summary with { ReportEvidence = report?.ReportEvidence ?? AgentTaskReportEvidence.Legacy },
            report?.NextStage, report?.NextHandoff, report?.Attempt,
            TaskProgressJson.ToDto(TaskProgressJson.TryReadEvidence(task.CompletionProgressEvidenceJson)));
    }

    private async Task<ReportSettlementEvidence?> ReadWatchSettlementAsync(AgentTask task, CancellationToken ct)
    {
        var eventType = task.Status switch
        {
            AgentTaskStatus.Succeeded => AgentTaskEventType.Completed,
            AgentTaskStatus.Blocked => AgentTaskEventType.Blocked,
            AgentTaskStatus.Failed => AgentTaskEventType.Failed,
            _ => (AgentTaskEventType?)null,
        };
        if (eventType is null || task.CompletedAt is null) return null;

        var report = TaskProgressJson.TryReadReportSettlement(task.CompletionProgressEvidenceJson);
        if (report is not null)
            return report.Attempt == task.Attempt
                && await _store.HasSettlementEventAsync(task.Id, eventType.Value, task.CompletedAt.Value, report.EventId, ct)
                ? report : null;

        // Older first attempts may already have a durable caller snapshot for this exact
        // settlement. Older retries have no attempt stamp, so the retained row cannot vouch for them.
        if (task.Attempt != 1) return null;
        var legacy = await _store.ListLegacyCompletionSnapshotsAsync(
            task.Id, eventType.Value, task.CompletedAt.Value, ct);
        if (legacy.Count != 1 || TaskCompletionNotification.TryReadSnapshot(legacy[0]) is not { } snapshot
            || snapshot.Status != task.Status || snapshot.RawResult != task.Result)
            return null;
        return new(task.Attempt, snapshot.SourceEventId,
            PipelineHandoff.TryParseKind(snapshot.NextStage, out var next) ? next : null, snapshot.Handoff, task.ReportEvidence);
    }

    public async Task<AgentTaskDetailDto> GetAsync(Guid id, CancellationToken ct, Guid? pollingSessionId = null)
    {
        var task = await _store.FindTaskUntrackedAsync(id, ct)
            ?? throw new NotFoundException(nameof(AgentTask), id);

        var report = !string.IsNullOrEmpty(task.Result) ? task.Result : task.FailureReason;
        if ((IsSettled(task.Status) || (task.Status == AgentTaskStatus.Blocked && !string.IsNullOrEmpty(task.Result)))
            && !string.IsNullOrEmpty(report)
            && pollingSessionId is not null
            && pollingSessionId == task.ParentSessionId)
        {
            var now = _timeProvider.GetUtcNow().UtcDateTime;
            await _store.StampPolledReportAsync(id, task, pollingSessionId.Value, report, now, ct);

            // CARD-0330 D7: a parent poll after an Applied note was sent is the implicit
            // "the summary was not enough" signal.
            var noteSent = await _store.CompletionNoteWasSentAsync(id, now, ct);
            if (noteSent)
                await _store.MarkDistillationFullReadAsync(id, now, ct);
        }

        // Subtree cost needs the whole run, not just this row.
        var family = await _store.ListByRootAsync(task.RootTaskId, ct);
        var events = await _store.ListEventDtosAsync(id, ct);
        var internalQuestions = await _store.ListQuestionHistoryAsync(id, ct);

        var confirmedPark = task.Status == AgentTaskStatus.Blocked
            && await HasConfirmedPublishedParkAsync(task, ct);
        var blocked = await BlockedContextBuilder.BuildAsync(
            task, family, events, _checkProbe, ct, confirmedPark);
        var landing = task.ActiveLandingId is Guid landingId
            ? await _store.FindActiveLandingAsync(landingId, task.Id, ct)
            : null;

        var landRequest = task.CurrentLandRequestId is Guid requestId
            ? await _store.FindLandRequestAsync(requestId, ct) : null;
        var cleanupAttempt = landing is null || landRequest is null ? null
            : await _store.FindCleanupAttemptAsync(landing.Id, landRequest.Id, ct);
        var currentCleanupRequestId = landRequest?.Id;
        var cleanupCapture = landing is null ? null
            : await _store.FindCleanupCaptureAsync(landing.Id, currentCleanupRequestId, ct);
        var landingDto = landing is null ? null : LandingEvidenceDto.From(landing) with {
            CleanupAttemptId = cleanupAttempt?.Id,
            CleanupCapture = cleanupCapture is null ? null : new WorktreeCleanupPresentation().Reference(cleanupCapture, cleanupCapture.RequestId != landRequest?.Id) };
        var landNotes = landRequest is null ? [] : await _store.ListLandNotesAsync(task.Id, ct);
        var legacyLand = await _store.FindLegacyLandEventAsync(task.Id, ct);
        var legacyNote = legacyLand is null ? null : await _store.FindLegacyLandNoteAsync(legacyLand.Id, ct);
        var executions = task.SourceLandingOperationId is null
            ? Array.Empty<VerificationExecutionDetailDto>()
            : (await _store.ListVerificationExecutionsAsync(task.Id, ct))
            .Select(ToExecutionDetail)
            .ToArray();
        Guid? sealId = null;
        if (task.VerificationCleanupSealJson is not null)
        {
            try { sealId = JsonSerializer.Deserialize<VerificationCleanupSeal>(task.VerificationCleanupSealJson)?.Id; }
            catch (JsonException) { }
        }
        AgentTaskSessionDto? sessionDetail = null;
        FailedTaskSessionFactsDto? failedSession = null;
        if (task.AgentSessionId is Guid sessionId)
        {
            var session = await _store.FindSessionUntrackedAsync(sessionId, ct);
            if (session is not null)
            {
                var working = session.Status == SessionStatus.Running
                    && await _store.IsSessionWorkingAsync(sessionId, ct);
                var lastTranscriptAt = await _store.LatestTranscriptAtAsync(sessionId, ct);
                sessionDetail = new AgentTaskSessionDto(sessionId, session.Status, working,
                    session.LastSeenAt, session.EndedAt, lastTranscriptAt);
                if (!working && session.Status == SessionStatus.Running
                    && task.Status == AgentTaskStatus.Dispatched && task.DispatchedAt is DateTime dispatch)
                {
                    var ready = session.InteractiveLaunchCompletedAt ?? session.LaunchResumedAt ?? dispatch;
                    var minutes = (int)(UtcNow() - (ready > dispatch ? ready : dispatch)).TotalMinutes;
                    DateTime? since = SessionGeneration.Equal(session.StartedAt, dispatch) ? null : dispatch;
                    if (minutes >= 1 && !await _store.HasDispatchPromptAsync(sessionId, since, ct))
                    {
                        var rows = await _store.DispatchMessagesAsync(sessionId, since, ct);
                        sessionDetail = sessionDetail with
                        {
                            BriefWaitingMinutes = minutes,
                            BriefAttempted = rows.Count > 1 || rows.Any(m => !DispatchBriefEvidence.Pristine(m)),
                        };
                    }
                }
                if (task.Status == AgentTaskStatus.Failed
                    && session.Status is SessionStatus.Created or SessionStatus.Starting
                        or SessionStatus.Running or SessionStatus.Stopping)
                {
                    var owners = await FailedTaskSessionOwnership.CurrentOwnersAsync(
                        _store.FailedOwnership,
                        new Dictionary<Guid, (SessionStatus Status, DateTime StartedAt)>
                        {
                            [session.Id] = (session.Status, session.StartedAt),
                        },
                        ct);
                    if (owners.TryGetValue(session.Id, out var owner) && owner.Id == task.Id)
                    {
                        failedSession = FailedTaskSessionFacts.Describe(
                            task, session, working, _seats?.Current, _timeProvider.GetUtcNow().UtcDateTime,
                            (await _store.LatestFailureDelegateStateAsync(task.Id, task.Attempt, ct))?.ToString());
                    }
                }
            }
        }
        return new AgentTaskDetailDto(
            await ToSummaryAsync(task, family, await LoadScopeLabelsAsync([task], scope: null, ct), ct), task.Goal, task.Result,
            task.ResultFilePath, task.DeliverablePath, task.DeliverableRef,
            task.FailureReason, task.MergeTargetRef, events, task.FailureCode, blocked,
            task.StandingAuthority, task.AutoContinueOnWait, task.NextStage, task.NextHandoff,
            task.DistilledResult, landingDto,
            landRequest is null ? null : LandRequestStatusDto.From(landRequest, _timeProvider.GetUtcNow().UtcDateTime,
                landNotes.Select(LandNotificationStatusDto.From).ToList(), _landWaits?.Find(landRequest.Id), landing),
            legacyLand is null ? null : new LegacyLandReceiptDto(legacyLand.Id, legacyLand.At,
                legacyNote?.ConfirmedAt is not null ? "Confirmed" : task.ReplyTo == AgentTaskReplyTo.None ? "NotRequired" : "LegacyUnverified",
                legacyNote?.QueueMessageId, legacyNote?.ConfirmedAt, legacyNote?.ConfirmingPromptSequence),
            await LoadReviewEvidenceAsync(task, ct),
            task.SourceLandingOperationId, task.SourceLandingSha, task.VerificationCleanupResidue,
            sealId, task.VerificationExecutionRevision, task.VerificationDirectoryRemoved,
            task.VerificationRegistrationRemoved, task.VerificationBranchRemoved, executions,
            task.InternalDecisionPolicyJson, task.InternalDecisionPolicyHash,
            task.RepairSourceTaskId, TaskProgressJson.ToDto(TaskProgressJson.TryReadEvidence(task.CompletionProgressEvidenceJson)),
            task.WorktreeBaseRequestedRef, task.WorktreeBaseRef, task.WorktreeBaseSource, task.WorktreeBaseTaskId,
            task.WorktreeBaseSha, Session: sessionDetail, CommitOnSettle: task.CommitOnSettle,
            CommitBaselineSha: task.CommitBaselineSha,
            Verification: ToVerificationProfile(task),
            RequestedWorktreeBaseMode: task.RequestedWorktreeBaseMode,
            RequestedWorktreeBaseTaskId: task.RequestedWorktreeBaseTaskId,
            WorktreeBaseBranch: task.WorktreeBaseBranch,
            WorktreeBasePreviewJson: task.WorktreeBasePreviewJson,
            InternalDecisionQuestions: internalQuestions,
            ParkSync: await _store.FindParkSyncAsync(task, ct),
            SyncDebt: await _store.FindSyncDebtAsync(task, ct),
            FailedSession: failedSession,
            CeilingHold: await CeilingHoldFacts.DescribeAsync(_store.CeilingHolds, task, UtcNow(), _settings, ct),
            SupervisionNotices: (await _store.ListSupervisionNoticesAsync(task.Id, ct))
                .Select(n => new TaskSupervisionNoticeDto(n.Id, n.Purpose.ToString(), n.State.ToString(), n.ReasonCode,
                    n.Attempt, n.RecipientSessionId, n.QueueMessageId, n.ToldAt, n.ConfirmingPromptSequence, n.ReportDigest,
                    n.ReportFromSequence is { } from ? $"/api/sessions/{n.SessionId:D}/transcript?since={from - 1}" : null)).ToList())
        {
            MayPushMaster = task.MayPushMaster == true,
            CorrectionWaiting = events.Any(e => e.Type == AgentTaskEventType.Refined)
                ? await AgentTaskReplyService.CorrectionWaitingAsync(_replyStore, task, UtcNow(), ct)
                : null,
            CeilingBudget = CeilingHoldFacts.Budget(task),
            WorkspaceSlot = task.RemoteWorkspaceSlotId is { } slotId
                ? new(slotId, task.RemoteWorkspaceSlotGeneration, task.RemoteWorkspaceSlotReleasedAt, task.ConcurrencyToken)
                : null,
        };
    }

    /// <summary>CARD-0544. Null unless the task carries a versioned profile; legacy is never shown as Full.</summary>
    internal static VerificationProfileDto? ToVerificationProfile(AgentTask task)
    {
        if (task.VerificationProfileVersion is not int version || task.VerificationRound is not { } round)
            return null;
        var admission = VerificationAdmission.TryRead(task.VerificationAdmissionJson);
        var hold = task.Status == AgentTaskStatus.Blocked && task.FailureReason is { } reason
            && reason.StartsWith("verification_", StringComparison.Ordinal) ? reason : null;
        return new VerificationProfileDto(version, round, task.VerificationSubjectTaskId, task.VerificationBaselineOutcomeId,
            admission?.BaselineReviewedSha, admission?.Selection, round == VerificationRound.Interim,
            task.RequiresFinalVerificationReview, hold, admission?.Readiness.MonitorRecordedAt);
    }

    private static VerificationExecutionDetailDto ToExecutionDetail(VerificationExecution execution)
    {
        Guid? store = null;
        try
        {
            store = JsonSerializer.Deserialize<VerificationExecutionBinding>(execution.BindingJson)?.RunnerStoreId;
        }
        catch (JsonException) { }
        return new(execution.Id, execution.SessionId, execution.AcceptedStartedAt, execution.RunnerCallIntentAt,
            execution.CustodyReason, execution.ReceiptDigest, execution.ReceiptImportedAt, store,
            execution.ReceiptBytes is { Length: > 0 });
    }

    private async Task<ReviewEvidenceDto?> LoadReviewEvidenceAsync(AgentTask task, CancellationToken ct)
    {
        var facts = await LandCompletionFacts.LoadReviewAsync(_store.LandCompletion, task, ct);
        if (facts is null) return null;
        var row = await _store.RequireStageOutcomeAsync(facts.Id, ct);
        return new ReviewEvidenceDto(row.Id, facts.SubjectTaskId, facts.ReviewedSourceSha,
            row.ReviewedSourceRef, row.ReviewedRepositoryPath, row.Outcome, row.ReviewedSourceClean);
    }

    /// <summary>
    /// Record the first operator read; repeat opens deliberately preserve that timestamp.
    /// ReadAt is acknowledgement metadata, so the settlement revision a seat release
    /// recorded stays valid for Reply admission (CARD-1144).
    /// </summary>
    public async Task<AgentTaskSummaryDto> MarkReadAsync(Guid id, CancellationToken ct)
    {
        var task = await _store.FindTaskTrackedAsync(id, ct)
            ?? throw new NotFoundException(nameof(AgentTask), id);

        if (task.ReadAt is null)
        {
            task.ReadAt = UtcNow();
            await _store.SaveAsync(ct);
        }

        var family = await _store.ListByRootAsync(task.RootTaskId, ct);
        return await ToSummaryAsync(task, family, await LoadScopeLabelsAsync([task], scope: null, ct), ct);
    }

    internal sealed class AlreadyFinishedException(Guid id)
        : ConflictException($"Task {DelegationReportFormatter.Short(id)} has already finished.");

    public async Task<AgentTaskSummaryDto> CancelAsync(Guid id, CancellationToken ct, string? reason = null,
        bool interactive = true)
    {
        AgentTask observed;
        await using (var claim = await _store.BeginAsync(ct))
        {
            // Dispatch may already own the row. Either keep it through the sessionless cancel,
            // or release it before taking the newly launched session's settle and queue gates.
            observed = await _store.LockForCancellationAsync(id, interactive, ct)
                ?? throw new NotFoundException(nameof(AgentTask), id);
            if (observed.AgentSessionId is null)
            {
                var queued = await CancelCurrentAsync(observed, reason, left: null, ct);
                await claim.CommitAsync(ct);
                return await AfterCancelCommitAsync(queued, ct);
            }
            await claim.CommitAsync(ct);
        }

        var attempt = observed.Attempt;
        var status = observed.Status;
        var recipient = observed.AgentSessionId.Value;
        using var hold = _replies is not null ? await _replies.HoldForCancelAsync(recipient, ct) : null;
        var gate = _messageQueue?.GetLock(recipient);
        if (gate is not null) await gate.WaitAsync(ct);
        AgentTask canceled;
        try
        {
            // The gates can outwait a settlement. Never stop its replacement or
            // keep a database transaction open across the runner call.
            var before = await _store.FindTaskUntrackedAsync(id, ct)
                ?? throw new NotFoundException(nameof(AgentTask), id);
            RequireCurrent(before);
            var left = await StopDelegateAsync(before, ct);

            // Once the stop returns, a disconnected client cannot withdraw the end.
            // A failed transaction still propagates to the caller for a repeat Cancel.
            ct = CancellationToken.None;
            await using var edit = await _store.BeginAsync(ct);
            var current = await _store.LockForCancellationAsync(id, interactive, ct)
                ?? throw new NotFoundException(nameof(AgentTask), id);
            RequireCurrent(current);
            canceled = await CancelCurrentAsync(current, reason, left, ct);
            await edit.CommitAsync(ct);
        }
        finally { gate?.Release(); }
        return await AfterCancelCommitAsync(canceled, ct);

        void RequireCurrent(AgentTask task)
        {
            if (IsSettled(task.Status)) throw new AlreadyFinishedException(id);
            if (task.Attempt != attempt || task.AgentSessionId != recipient || task.Status != status)
                throw new ConflictException("The task attempt or status changed before cancellation. Retry cancellation.");
        }
    }

    internal async Task RetireSupersededReviewTaskAsync(Guid id, CancellationToken ct)
    {
        var observed = await _store.FindOpenSupersededReviewerAsync(id, false, null, 0, ct);
        if (observed is null)
            return;

        using var hold = observed.AgentSessionId is Guid recipient && _replies is not null
            ? await _replies.HoldForCancelAsync(recipient, ct) : null;
        var gate = observed.AgentSessionId is Guid sessionId ? _messageQueue?.GetLock(sessionId) : null;
        if (observed.AgentSessionId is not null && gate is null)
            return;

        if (gate is not null)
            await gate.WaitAsync(ct);
        AgentTask canceled;
        try
        {
            var task = await _store.FindOpenSupersededReviewerAsync(
                id, true, observed.AgentSessionId, observed.Attempt, ct);
            if (task is null || task.Status != observed.Status || !await ReleaseSupersededReviewSessionAsync(task, ct))
                return;

            // A reviewer claimed in the meantime needs generation-conditional release on the next pass.
            await using var edit = await _store.UnitOfWork.BeginAsync(ct);
            if (observed.Status == AgentTaskStatus.Queued && !await _store.TryLockQueuedRevisionAsync(id, observed.ConcurrencyToken, ct))
                return;
            var current = await _store.LockForCancellationAsync(id, interactive: false, ct);
            if (current is null || current.Status != task.Status || current.Attempt != task.Attempt
                || current.AgentSessionId != task.AgentSessionId || current.ReviewerNodeId != task.ReviewerNodeId)
                return;
            canceled = await CancelCurrentAsync(current,
                "A newer review iteration superseded this reviewer.", left: null, ct);
            await edit.CommitAsync(ct);
        }
        finally
        {
            gate?.Release();
        }
        await AfterCancelCommitAsync(canceled, ct);
    }

    private async Task<bool> ReleaseSupersededReviewSessionAsync(AgentTask task, CancellationToken ct)
    {
        if (task.AgentSessionId is not Guid sessionId)
            return true;

        var session = await _store.FindSessionUntrackedSingleOrDefaultAsync(sessionId, ct);
        if (session?.Status == SessionStatus.Stopped)
            return true;
        if (session is not { Status: SessionStatus.Running } || !SessionGeneration.Equal(session.StartedAt, task.DispatchedAt))
            return false;

        if (await _store.SessionHasOtherOpenTaskAsync(sessionId, task.Id, ct)
            || await _store.IsSessionWorkingAsync(sessionId, ct))
            return false;

        // The session still belongs to this dispatch generation. A refusal never becomes a session-id stop.
        return await _sessions.KillGenerationAsync(sessionId, session.StartedAt, SessionTerminationSource.SystemRequest, ct);
    }

    internal async Task<AgentTask> CancelCurrentAsync(AgentTask task, string? reason, string? left, CancellationToken ct)
    {
        if (IsSettled(task.Status))
            throw new AlreadyFinishedException(task.Id);

        if (_capacityRecovery is not null)
            await _capacityRecovery.SupersedeTaskWaitsOnAsync(_store.CapacityRecovery, task.Id, "task-canceled", ct);
        await RemoveEphemeralAgentAsync(task, task.AgentId, ct);

        var now = UtcNow();
        task.Status = AgentTaskStatus.Canceled;
        task.CompletedAt = now;
        task.ConcurrencyToken = Guid.NewGuid();
        // A card close names itself in the reason. No reason keeps today's bare event and leaves
        // FailureReason alone, so the endpoint and every existing caller stay unchanged.
        var trimmed = string.IsNullOrWhiteSpace(reason) ? null : Clamp(reason.Trim(), 4000);
        if (trimmed is not null)
            task.FailureReason = trimmed;
        var text = CancellationText(trimmed);
        var canceled = AddEvent(task.Id, AgentTaskEventType.Canceled, null,
            left is null ? text : $"{Clamp(text, 4000 - left.Length - 1)}\n{left}", now);
        if (task.AgentSessionId is Guid recipient && _replyStore is not null)
            await AgentTaskReplyService.CancelTaskInputsAsync(_replyStore, task, recipient, now, ct);
        await MergeHelperOutcome.RecordUnresolvedAsync(_store.MergeHelper, task, now, ct);
        if (TaskCompletionNotification.Applies(task))
        {
            var note = DelegationReportFormatter.BuildCompletionNote(task, _settings, text,
                land: await LandCompletionFacts.LoadAsync(_store.LandCompletion, task, ct),
                verification: TaskCompletionNotification.HeaderBit(task, null));
            _store.AddNotification(TaskCompletionNotification.Create(task, canceled, text, note, _settings,
                _timeProvider.GetUtcNow(), AgentTaskReplyService.HasStoppedMirror(task)));
        }
        await _store.SaveAsync(ct);
        return task;
    }

    private static string CancellationText(string? reason) => reason is null ? "Canceled." : "Canceled: " + reason;

    // Seat and workspace release probe the queue gate themselves. Only the Canceled
    // commit belongs inside that gate; Continue must reload the terminal row afterward.
    internal async Task<AgentTaskSummaryDto> AfterCancelCommitAsync(AgentTask task, CancellationToken ct)
    {
        // CARD-1488/1497: no lease waiter, closing-line nudge or parent wait note outlives the
        // cancel. After the commit and the queue gate, best-effort, before the seat goes back.
        await TerminalTaskResidue.RetireAsync(task, _store.TerminalResidue, _messageQueue, _leaseWaiters, _logger, CancellationToken.None);
        var completion = _store.LocalCompletion(task.Id, task.CompletedAt);
        if (AgentTaskReplyService.HasStoppedMirror(task))
        {
            // The cancel is durable. A disconnected caller cannot withdraw the warning or the release.
            ct = CancellationToken.None;
            var warning = await AgentTaskReplyService.InspectStoppedMirrorAsync(task, _runners, _timeProvider);
            if (warning is not null)
                AddEvent(task.Id, AgentTaskEventType.Warning, null, warning, UtcNow());
            if (completion is not null)
                TaskCompletionNotification.FinishInspection(completion, warning, UtcNow());
            if (warning is not null || completion is not null) await _store.SaveAsync(ct);
        }
        if (completion is not null && _replies is not null)
            await _replies.DeliverCompletionObligationAsync(completion, ct);
        if (task.SourceLandingOperationId is not null) _completionNotes?.Recovery.Check(task.Id);
        if (_seatReleaseScopes is not null)
        {
            await using var releaseScope = _seatReleaseScopes.CreateAsyncScope();
            var terminalSeats = releaseScope.ServiceProvider.GetService<TerminalRunnerSeatReleaseService>();
            if (terminalSeats is not null) await terminalSeats.TryHandleTaskAsync(task.Id, ct);
        }
        // CARD-0664 D-2/D-3: best-effort, after the Canceled commit.
        if (_workspaceUse is not null)
            await _workspaceUse.ReleaseTaskConsumersAsync(task.Id, CancellationToken.None);
        await _eventBus.PublishToAllAsync("AgentTaskChanged", new { taskId = task.Id, rootId = task.RootTaskId }, ct);

        return await SummaryOfAsync(task, ct);
    }

    /// <summary>
    /// Run a task again, at the same tier. For a task that stalled, failed, or came back with an
    /// answer the caller rejected — the goal is unchanged, so what changes is the attempt.
    /// </summary>
    public async Task<AgentTaskSummaryDto> RetryAsync(Guid id, CancellationToken ct,
        bool abandonCommitRecovery = false, WorkspaceAdmissionWaitPolicy admissionWait = WorkspaceAdmissionWaitPolicy.Background,
        bool acceptUnverifiedRunner = false)
    {
        var task = await _store.FindTaskTrackedAsync(id, ct)
            ?? throw new NotFoundException(nameof(AgentTask), id);

        if (task.Status == AgentTaskStatus.Queued)
        {
            throw new ConflictException(
                $"Task {DelegationReportFormatter.Short(id)} has not run yet — it is already queued.");
        }

        // The canceled worker still holds the pool delegate's name until it releases the launch.
        if (task is { Status: AgentTaskStatus.Canceled, Ephemeral: true, RunnerId: null, AgentSessionId: Guid previous }
            && _launchOwnership?.Owns(previous) == true)
            throw new ConflictException("The previous session is still ending. Please try again in a moment.");

        if (task.ReleasedSeatAnswerId is not null && task.ReleasedSeatAnswerTargetAttempt == task.Attempt + 1
            && task.AgentSessionId is Guid answerSession && _messageQueue is not null)
        {
            var gate = _messageQueue.GetLock(answerSession);
            await gate.WaitAsync(ct);
            try
            {
                await _store.ReloadAsync(task, ct);
                await RefuseUnauthenticatedGrokAsync(task.AgentKind, task.AgentId,
                    AgentLaunchEnv.Parse(task.LaunchEnvOverrideJson), AgentLaunchEnv.Parse(task.InheritedLaunchEnvJson),
                    false, task.RunnerId, ct);
                await RefuseUnauthenticatedRunnerSignInAsync(task.AgentKind, false, task.RunnerId, ct);
                await ContinueReleasedSeatAnswerAsync(task, ct, admissionWait);
                return await SummaryOfAsync(task, ct);
            }
            finally { gate.Release(); }
        }

        // CARD-1490: the requeue below stops a live session before the tick sees the hold, and an
        // explicit task then parks behind it. A held dispatch alias is the same 409 model_disabled
        // create and escalation return, before anything changes. A list-governed task keeps
        // today's path: the tick re-walks it to an unheld candidate.
        // CARD-1496: a list-governed task on a standing agent launches on the agent's model
        // wherever the re-walk sends it, so a held agent model refuses the same way.
        if (_modelAvailability is not null)
        {
            if (!ComplexityRoutingService.IsListGoverned(task))
                await _modelAvailability.RequireAsync(
                    task.AgentKind, await DispatchModelAlias.AfterRequeueAsync(_store.ModelAlias, task, task.ModelLevel, ct), ct);
            else if (await DispatchModelAlias.StandingAgentModelAsync(_store.ModelAlias, task, task.AgentKind, ct) is { } agentModel)
                await _modelAvailability.RequireAsync(task.AgentKind, agentModel, ct);
        }

        var repeatOf = await FindLaunchFailureRepeatAsync(
            task.CardId, task.Goal, task.Kind, task.Role, task.AgentKind, ct);
        var body = $"\"abandonCommitRecovery\":{(abandonCommitRecovery ? "true" : "false")}";
        if (repeatOf is not null)
        {
            await RequireRepeatEndedAsync(task, repeatOf, body, acceptUnverifiedRunner, ct);
            await BlockRepeatAsync(task, repeatOf, ct);
            return await SummaryOfAsync(task, ct);
        }

        var confirmStop = await RequireOldSessionGoneAsync(task, "retry", body, acceptUnverifiedRunner, ct);
        var accepted = acceptUnverifiedRunner ? await AcceptWalledSessionAsync(task, body, ct) : null;

        await RefuseUnauthenticatedGrokAsync(
            task.AgentKind, task.AgentId,
            AgentLaunchEnv.Parse(task.LaunchEnvOverrideJson),
            AgentLaunchEnv.Parse(task.InheritedLaunchEnvJson),
            allowUnauthenticated: false, task.RunnerId, ct);
        await RefuseUnauthenticatedRunnerSignInAsync(
            task.AgentKind, allowUnauthenticated: false, task.RunnerId, ct);
        await RequeueAsync(
            task, AgentTaskEventType.Retried, task.ModelLevel,
            $"Retried at {ModelLevelAliases.For(task.AgentKind, task.ModelLevel)}."
                + (accepted is null ? "" : $" The operator accepted that session {accepted:D} may still run."),
            ct, abandonCommitRecovery, admissionWait, confirmStop, acceptedSession: accepted);
        return await SummaryOfAsync(task, ct);
    }

    /// <summary>
    /// Explicit human pick of (kind, level) that ends chain governance (CARD-0090).
    /// Blocked-for-routing or Queued only. Require applies: a held alias is 409
    /// <c>model_disabled</c>.
    /// </summary>
    public async Task<AgentTaskSummaryDto> RerouteAsync(
        Guid id, AgentKind agentKind, AgentModelLevel modelLevel, CancellationToken ct,
        WorkspaceAdmissionWaitPolicy admissionWait = WorkspaceAdmissionWaitPolicy.Background)
    {
        var task = await _store.FindTaskTrackedAsync(id, ct)
            ?? throw new NotFoundException(nameof(AgentTask), id);

        if (task.Status is AgentTaskStatus.Working or AgentTaskStatus.Dispatched)
        {
            throw new ConflictException(
                $"Task {DelegationReportFormatter.Short(id)} is {task.Status}; reroute is for "
                + "Blocked-for-routing or Queued tasks only.");
        }

        if (task.Status is not (AgentTaskStatus.Queued or AgentTaskStatus.Blocked))
        {
            throw new ConflictException(
                $"Task {DelegationReportFormatter.Short(id)} is {task.Status} and cannot be rerouted.");
        }

        if (task.Status == AgentTaskStatus.Blocked
            && (task.FailureReason is null
                || !task.FailureReason.StartsWith(ComplexityRoutingService.RoutingExhaustedPrefix, StringComparison.Ordinal)))
        {
            throw new ConflictException(
                $"Task {DelegationReportFormatter.Short(id)} is blocked on a question, not routing. "
                + "Use reply, not reroute.");
        }

        if (!DelegatableKinds.Contains(agentKind))
        {
            throw new ValidationException(
                nameof(agentKind),
                $"{agentKind} is not a delegate kind. Reroute to "
                + $"{string.Join(" or ", DelegatableKinds)}.");
        }

        if (task.Kind == AgentTaskKind.Orchestrator && agentKind != AgentKind.ClaudeCode)
        {
            throw new ValidationException(
                nameof(agentKind),
                "An orchestrator cannot be rerouted off ClaudeCode.");
        }

        // CARD-0659 D-5: the host was fixed at create. A runner-bound task may move between the
        // kinds its runner admits, never onto one it cannot run, and never to the desktop.
        if (!DefaultRunnerRoutingPolicy.IsHostKindCompatible(task.RunnerId, agentKind))
        {
            throw new ConflictException(
                $"Task {DelegationReportFormatter.Short(id)} runs on runner '{task.RunnerId}', which cannot run "
                + $"{agentKind}. Reroute to Grok, ClaudeCode or Codex.",
                DefaultRunnerRoutingPolicy.ReasonRunnerKindUnsupported);
        }

        var alias = ModelLevelAliases.For(agentKind, modelLevel);
        if (_modelAvailability is not null)
            await _modelAvailability.RequireAsync(agentKind, alias, ct);

        await using var edit = task.Status == AgentTaskStatus.Queued ? await _store.UnitOfWork.BeginAsync(ct) : null;
        if (edit is not null) await RequireQueuedRevisionAsync(task, "reroute", ct);
        task.AgentKind = agentKind;
        task.ModelLevel = modelLevel;
        task.Complexity = null;
        task.RoutingPinId = null;
        task.ExplicitAgentKind = null;
        task.ExplicitModelLevel = null;
        task.RequestedModelAlias = null; // a kind/level move launches the new ladder slug
        var detail = $"rerouted to {alias} (explicit; chain governance ended)";

        if (edit is not null)
        {
            var now = UtcNow();
            task.ConcurrencyToken = Guid.NewGuid();
            AddEvent(task.Id, AgentTaskEventType.Rerouted, modelLevel, detail, now);
            await _store.SaveAsync(ct);
            await edit.CommitAsync(ct);
            await _eventBus.PublishToAllAsync(
                "AgentTaskChanged", new { taskId = id, rootId = task.RootTaskId }, ct);
            return await SummaryOfAsync(task, ct);
        }

        task.FailureReason = null;
        await RequeueAsync(task, AgentTaskEventType.Rerouted, modelLevel, detail, ct, admissionWait: admissionWait);
        return await SummaryOfAsync(task, ct);
    }

    private async Task RequireQueuedRevisionAsync(AgentTask task, string action, CancellationToken ct)
    {
        if (!await _store.TryLockQueuedRevisionAsync(task.Id, task.ConcurrencyToken, ct))
            throw new ConflictException(
                $"The task is being prepared or has changed. The {action} request was not applied. Retry after checking the task.",
                "task_being_prepared");
    }

    /// <summary>
    /// CARD-1496: Block reason when a wall reroute would requeue a chain task onto a standing
    /// agent whose model is held. Not <see cref="ComplexityRoutingService.RoutingExhaustedPrefix"/>:
    /// the routing-blocked resume would requeue it onto the same held agent model.
    /// </summary>
    public const string HeldStandingAgentModelPrefix = "held standing agent model: ";

    /// <summary>What <see cref="RerouteOnWallAsync"/> did with a usage-wall on a chain task.</summary>
    public enum WallRerouteKind
    {
        /// <summary>Leave CARD-0022 Fail/defer in place (Required pin, session-limit with no alternative, non-chain).</summary>
        NotApplicable = 0,
        /// <summary>Requeued onto the next surviving candidate; session stopped, ephemeral agent dropped.</summary>
        Rerouted = 1,
        /// <summary>No surviving candidate (or loop guard); Blocked for a human, not Failed.</summary>
        Blocked = 2,
    }

    public readonly record struct WallRerouteDecision(
        WallRerouteKind Kind,
        string? NewAlias = null,
        int Attempt = 0);

    /// <summary>
    /// CARD-0090 S5: a Working/Dispatched chain task just hit a usage wall whose hold is already
    /// written. Re-walk and either requeue onto the next candidate (killing the session through
    /// <see cref="StopDelegateAsync"/>) or Block for a human. A Required pin and a session-limit
    /// with nowhere else to go stay on CARD-0022's path.
    /// </summary>
    public async Task<WallRerouteDecision> RerouteOnWallAsync(
        AgentTask task,
        string walledAlias,
        string errorText,
        bool sessionLimitHasScheduledResume,
        CancellationToken ct)
    {
        if (!ComplexityRoutingService.IsListGoverned(task) || _complexityRouting is null)
            return new WallRerouteDecision(WallRerouteKind.NotApplicable);

        var walk = await WalkTaskChainAsync(task, ct);
        if (walk is null || PinForbidsReroute(walk))
            return new WallRerouteDecision(WallRerouteKind.NotApplicable);

        var reroutedCount = await _store.CountReroutedEventsAsync(task.Id, ct);
        // Each candidate at most once per wall cascade. Zero-length lists skip this so a
        // session-limit with an empty chain still keeps CARD-0022's same-session resume.
        if (ComplexityRoutingService.CascadeTriedEveryCandidate(reroutedCount, walk.Outcomes.Count))
            return await BlockOnWallAsync(task, walk, ct, cascadeExhausted: true, reroutedCount);

        if (walk.Chosen is { } chosen
            && (chosen.Kind != task.AgentKind || chosen.Level != task.ModelLevel))
        {
            // CARD-0659 D-5: a runner-bound task never requeues onto a kind its runner cannot run.
            // It is Blocked instead (the walled process still released by BlockOnWallAsync), with
            // the runner, original kind and pins intact for a human reroute.
            if (!DefaultRunnerRoutingPolicy.IsHostKindCompatible(task.RunnerId, chosen.Kind))
            {
                return await BlockOnWallAsync(task, walk, ct, cascadeExhausted: false, reroutedCount,
                    DefaultRunnerRoutingPolicy.RunnerKindBlockedReason(task.RunnerId!, chosen.Kind, chosen.Alias));
            }

            // CARD-1496: the walk skips held candidates by tier alias, but a standing agent
            // launches its own model on any candidate. A held agent model is Blocked for a human
            // instead of requeued onto the hold.
            if (_modelAvailability is not null
                && await DispatchModelAlias.StandingAgentModelAsync(_store.ModelAlias, task, chosen.Kind, ct) is { } agentModel
                && await _modelAvailability.GetActiveHoldAsync(chosen.Kind, agentModel, ct) is { } hold)
            {
                return await BlockOnWallAsync(task, walk, ct, cascadeExhausted: false, reroutedCount,
                    HeldStandingAgentModelReason(walledAlias, chosen, agentModel, hold));
            }

            return await RequeueOnWallAsync(task, walk, chosen, walledAlias, errorText, ct);
        }

        if (walk.Chosen is null && !sessionLimitHasScheduledResume)
            return await BlockOnWallAsync(task, walk, ct, cascadeExhausted: false, reroutedCount);

        return new WallRerouteDecision(WallRerouteKind.NotApplicable);
    }

    /// <summary>
    /// Move a task up the ladder and run it again. The tier bump is applied IN PLACE (one chip per
    /// task, <see cref="AgentTask.EscalatedFrom"/> set, the ladder readable in the events) rather
    /// than forking a second row — and the next attempt carries a handoff block built from what the
    /// last one found, because escalation that restarts cold just pays more for the same dead end.
    /// </summary>
    public async Task<AgentTaskSummaryDto> EscalateAsync(
        Guid id, AgentModelLevel? to, CancellationToken ct, string? reason = null,
        WorkspaceAdmissionWaitPolicy admissionWait = WorkspaceAdmissionWaitPolicy.Background,
        bool acceptUnverifiedRunner = false)
    {
        var task = await _store.FindTaskTrackedAsync(id, ct)
            ?? throw new NotFoundException(nameof(AgentTask), id);

        var from = task.ModelLevel;
        var target = ResolveEscalationTarget(task, to);
        if (target is null)
        {
            throw new ConflictException(
                $"Task {DelegationReportFormatter.Short(id)} is already at the top of the ladder "
                + $"({ModelLevelAliases.For(task.AgentKind, from)}).");
        }

        // CARD-1490: an escalation is an explicit pick of the next tier. A held target is the same
        // 409 model_disabled create returns, BEFORE the session is killed or the row changes —
        // requeueing onto the hold would stop working delegates and park the task behind it. The
        // alias is the one the tick will launch (a pinned agent's ModelId, a specialist's alias).
        if (_modelAvailability is not null)
            await _modelAvailability.RequireAsync(
                task.AgentKind, await DispatchModelAlias.AfterRequeueAsync(_store.ModelAlias, task, target.Value, ct), ct);

        var confirmStop = await RequireOldSessionGoneAsync(task, "escalate",
            $"\"modelLevel\":{(to is null ? "null" : $"\"{to}\"")}", acceptUnverifiedRunner, ct);

        await using var edit = task.Status == AgentTaskStatus.Queued ? await _store.UnitOfWork.BeginAsync(ct) : null;
        if (edit is not null) await RequireQueuedRevisionAsync(task, "escalate", ct);
        task.EscalatedFrom = from;
        task.ModelLevel = target.Value;
        var detail = $"Escalated {ModelLevelAliases.For(task.AgentKind, from)} "
            + $"-> {ModelLevelAliases.For(task.AgentKind, target.Value)}."
            + SameModelEscalationNote(task, from, target.Value)
            + ClaudeEffortOverrideNote(task, target.Value)
            + (reason is null ? string.Empty : $" {reason}");

        // A task that has not started yet only needs the new tier — there is nothing to requeue.
        if (edit is not null)
        {
            var now = UtcNow();
            task.ConcurrencyToken = Guid.NewGuid();
            AddEvent(task.Id, AgentTaskEventType.Escalated, target.Value, detail, now);
            await _store.SaveAsync(ct);
            await edit.CommitAsync(ct);
            await _eventBus.PublishToAllAsync("AgentTaskChanged", new { taskId = id, rootId = task.RootTaskId }, ct);
            return await SummaryOfAsync(task, ct);
        }

        await RequeueAsync(task, AgentTaskEventType.Escalated, target.Value, detail, ct, admissionWait: admissionWait, confirmStop: confirmStop);
        return await SummaryOfAsync(task, ct);
    }

    /// <summary>
    /// What an escalation buys when both rungs map to the SAME model. Grok's ladder has no rungs
    /// left at all (CARD-0169 collapse; 2026-09-21 every level maps to grok-4.7), so
    /// EVERY escalation on Grok moves no model at all. That is still worth doing (a fresh context
    /// is most of what escalation buys in practice: the stalled session is killed and the next
    /// attempt starts from the handoff block rather than the dead end), but the event must SAY so.
    /// Silence here would read as a promise of a larger model that xAI does not currently offer,
    /// and the operator would spend the escalation expecting something the ladder cannot deliver.
    ///
    /// <para>CARD-0289: once effort is tier-wired, a same-model escalation on Grok also buys a
    /// deeper reasoning effort. The event names that when the kind's tier-wired efforts actually
    /// differ; when they are equal the wording is byte-identical to the pre-CARD-0289 note. Claude
    /// never takes this arm (four distinct aliases). Codex Medium→High shares the 6.1 Sol alias
    /// and gains deeper effort; Low→Medium and High→Frontier change models.</para>
    ///
    /// <para>The test is the ALIAS COMPARISON, not the kind (CARD-0084 S4): now that
    /// <see cref="ModelLevelAliases.For"/> answers per kind, "both rungs are the same model" is
    /// exactly what a short ladder looks like, whoever owns it — so a future kind that collapses
    /// two rungs gets the note with no edit here. Claude's four aliases are all distinct and
    /// <see cref="ResolveEscalationTarget"/> never returns the current rung, so a Claude escalation
    /// can never take this arm and its event text is byte-identical to before.</para>
    /// </summary>
    private string SameModelEscalationNote(AgentTask task, AgentModelLevel from, AgentModelLevel to)
    {
        var alias = ModelLevelAliases.For(task.AgentKind, to);
        if (!string.Equals(ModelLevelAliases.For(task.AgentKind, from), alias, StringComparison.Ordinal))
            return string.Empty;

        var fromEffort = LaunchEffort(task, from);
        var toEffort = LaunchEffort(task, to);
        if (fromEffort is not null
            && toEffort is not null
            && !string.Equals(fromEffort, toEffort, StringComparison.Ordinal))
        {
            return $" On {task.AgentKind} the {from} and {to} tiers both map to {alias}, so this is a"
                + $" FRESH CONTEXT at the same model at deeper reasoning effort ({fromEffort} → {toEffort}).";
        }

        return $" On {task.AgentKind} the {from} and {to} tiers both map to {alias}, so this is a"
            + " FRESH CONTEXT at the same model, not a larger one.";
    }

    /// <summary>
    /// The effort string a task actually puts on its launch argv at <paramref name="level"/>, or null
    /// when the kind has no tier-wired effort (OpenCode/Raw). Kept as a switch over the three
    /// independent mappings so a future provider can diverge without a shared abstraction
    /// (CARD-0289). For Claude the task's role matters too: a <c>Delegation:ClaudeEffortByRole</c>
    /// entry wins over the tier (task 8333e231), and this string must say what the launch does.
    /// </summary>
    private string? LaunchEffort(AgentTask task, AgentModelLevel level) =>
        // A kind whose integration sets the effort (Codex) answers first; neutral kinds return null.
        _kindIntegrations.For(task.AgentKind).LaunchEffort(level) ?? task.AgentKind switch
    {
        AgentKind.Grok => GrokLaunchArgs.ReasoningEffort(level),
        AgentKind.ClaudeCode => ClaudeLaunchArgs.Effort(level, task.Role, _settings.ClaudeEffortByRole),
        _ => null,
    };

    /// <summary>
    /// Task 8333e231: when a Claude task's role override makes the target rung launch at an effort
    /// other than the tier's own, the escalation event says so — otherwise an operator reading
    /// "opus -> fable" would expect the tier table. Empty when there is no override, when the
    /// override equals the target tier's effort, and for every other kind, so the pre-change text
    /// is byte-identical.
    /// </summary>
    private string ClaudeEffortOverrideNote(AgentTask task, AgentModelLevel to)
    {
        if (task.AgentKind != AgentKind.ClaudeCode
            || !ClaudeLaunchArgs.RoleOverrideDiffersFromTier(to, task.Role, _settings.ClaudeEffortByRole))
        {
            return string.Empty;
        }

        return $" {ModelLevelAliases.For(task.AgentKind, to)} launches at"
            + $" {ClaudeLaunchArgs.Effort(to, task.Role, _settings.ClaudeEffortByRole)} by role override"
            + $" (Delegation:ClaudeEffortByRole:{task.Role}), not the tier-wired {ClaudeLaunchArgs.Effort(to)}.";
    }

    /// <summary>
    /// One rung up, unless the role policy names a specific target — the ladder is config, so a
    /// configured <c>EscalateTo</c> wins over counting rungs. Null means there is nowhere to go.
    /// </summary>
    private AgentModelLevel? ResolveEscalationTarget(AgentTask task, AgentModelLevel? requested)
    {
        // Frontier = 0, so "higher tier" is a LOWER enum value.
        if (requested is { } explicitTarget)
            return (int)explicitTarget < (int)task.ModelLevel ? explicitTarget : null;

        if (_settings.RolePolicy.TryGetValue(task.Role.ToString(), out var policy)
            && policy.EscalateTo is { } configured
            && (int)configured < (int)task.ModelLevel)
        {
            return configured;
        }

        return task.ModelLevel == AgentModelLevel.Frontier ? null : task.ModelLevel - 1;
    }

    private async Task<WallRerouteDecision> RequeueOnWallAsync(
        AgentTask task,
        ComplexityRoutingService.Walk walk,
        RoutingCandidates.Candidate chosen,
        string walledAlias,
        string errorText,
        CancellationToken ct)
    {
        var sessionId = task.AgentSessionId;
        var nextAttempt = task.Attempt + 1;
        var index = ChosenIndex(walk);
        var checkout = task.WorktreePath ?? task.WorkingDirectory;
        var snippet = Clamp(errorText, 160);
        var detail =
            $"{walledAlias} hit a usage wall ({snippet}); rerouted to {chosen.Alias} "
            + $"({ComplexityRoutingService.ListEventLabel(walk)} {index}/{walk.Outcomes.Count}). "
            + $"The prior attempt left NO report — check {checkout} for uncommitted work before redoing anything.";

        if (sessionId is Guid sid)
        {
            // AgentId is left null: RequeueAsync drops the ephemeral agent and AgentIncidents
            // cascade-delete with it. SessionId is enough to find the row.
            var already = await _store.HasUsageWallIncidentAsync(sid, ct);
            if (!already)
            {
                _store.AddIncident(new AgentIncident
                {
                    Id = Guid.NewGuid(),
                    SessionId = sid,
                    Kind = AgentIncidentKind.ApiErrorTurnDied,
                    Severity = AlertSeverity.Warning,
                    Message =
                        $"{task.AgentKind} {walledAlias}: session {sid} hit a usage wall; "
                        + $"rerouted to {chosen.Alias} as task attempt {nextAttempt}. {snippet}",
                    FailureReason = ApiErrorRecoveryReasons.WallModelPaused,
                    CreatedAt = UtcNow(),
                });
            }
        }

        task.AgentKind = chosen.Kind;
        task.ModelLevel = chosen.Level;
        task.RequestedModelAlias = null; // a kind/level move launches the new ladder slug
        task.FailureReason = detail;
        await RequeueAsync(task, AgentTaskEventType.Rerouted, chosen.Level, detail, ct, atWall: true);
        _logger.LogInformation(
            "Task {ShortId} rerouted on wall: {From} → {To} as attempt {Attempt}",
            DelegationReportFormatter.Short(task.Id), walledAlias, chosen.Alias, task.Attempt);
        return new WallRerouteDecision(WallRerouteKind.Rerouted, chosen.Alias, task.Attempt);
    }

    private static string HeldStandingAgentModelReason(
        string walledAlias, RoutingCandidates.Candidate chosen, string agentModel, ModelAvailabilityHold hold) =>
        HeldStandingAgentModelPrefix
        + $"{walledAlias} hit a usage wall and the chain chose {chosen.Kind} {chosen.Alias}, but this task's "
        + $"standing agent launches {agentModel}, which is held "
        + (hold.DisabledUntil is { } until ? $"until {until:yyyy-MM-ddTHH:mm:ss}Z" : "with no end time")
        + ". Not rerouted. A human must decide: retry after the hold lapses, or cancel and re-dispatch "
        + "without the standing agent.";

    private async Task<WallRerouteDecision> BlockOnWallAsync(
        AgentTask task,
        ComplexityRoutingService.Walk walk,
        CancellationToken ct,
        bool cascadeExhausted,
        int reroutedCount,
        string? reasonOverride = null)
    {
        await StopDelegateAsync(task, ct);
        if (task.Ephemeral)
        {
            await RemoveEphemeralAgentAsync(task, task.AgentId, ct);
            task.AgentId = null;
        }

        var now = UtcNow();
        RoutingPinService.Decision? pin = null;
        if (_routingPins is not null)
        {
            pin = await _routingPins.ResolveAsync(
                task.CardId,
                task.Role,
                new RoutingPinService.Ask(null, null, task.AgentId, IgnoreRoutingPin: false),
                ct);
        }

        var reason = reasonOverride ?? (cascadeExhausted
            ? ComplexityRoutingService.CascadeExhaustedSentence(
                ComplexityRoutingService.ListEventLabel(walk), reroutedCount, walk.Outcomes.Count)
            : walk.ExhaustedSentence(pin) + " A human must choose; do not pick a kind yourself.");
        task.Status = AgentTaskStatus.Blocked;
        task.FailureReason = reason;
        var walledSession = await FindOwnSessionAsync(task, ct);
        task.AgentSessionId = null;
        task.ConcurrencyToken = Guid.NewGuid();
        AddEvent(task.Id, AgentTaskEventType.Blocked, null, reason, now, walledSession);
        await EnqueueBlockedParentNoteAsync(task, reason, ct);
        await _store.SaveAsync(ct);
        await _eventBus.PublishToAllAsync(
            "AgentTaskChanged", new { taskId = task.Id, rootId = task.RootTaskId }, ct);
        _logger.LogInformation(
            "Task {ShortId} blocked: routing exhausted at wall",
            DelegationReportFormatter.Short(task.Id));
        return new WallRerouteDecision(WallRerouteKind.Blocked);
    }

    private async Task<ComplexityRoutingService.Walk?> WalkTaskChainAsync(AgentTask task, CancellationToken ct)
    {
        if (_complexityRouting is null || !ComplexityRoutingService.IsListGoverned(task))
            return null;

        var pin = RoutingPinService.Decision.None;
        if (_routingPins is not null)
        {
            pin = await _routingPins.ResolveAsync(
                task.CardId,
                task.Role,
                new RoutingPinService.Ask(null, null, task.AgentId, IgnoreRoutingPin: false),
                ct);
        }

        Agent? owner = null;
        if (task.AgentId is Guid agentId)
            owner = await _store.FindAgentUntrackedAsync(agentId, ct);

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

    private static bool PinForbidsReroute(ComplexityRoutingService.Walk walk) =>
        !walk.Walked && walk.Source.StartsWith("pin:", StringComparison.Ordinal);

    private static int ChosenIndex(ComplexityRoutingService.Walk walk)
    {
        for (var i = 0; i < walk.Outcomes.Count; i++)
        {
            if (walk.Outcomes[i].Outcome == "chosen")
                return i + 1;
        }

        return walk.Outcomes.Count;
    }

    /// <summary>
    /// Called with the old session's queue gate held. Acceptance is durable even when later
    /// admission refuses; no provider is started here. The nullable fields came from S3a.
    /// </summary>
    internal async Task<bool> TryAcceptReleasedSeatAnswerAsync(
        AgentTask task, string message, AnswerOrigin origin, int? round, CancellationToken ct)
    {
        var answer = message.Trim().ReplaceLineEndings("\n");
        if (task.Status != AgentTaskStatus.Blocked && task.ReleasedSeatAnswerId is not null
            && task.ReleasedSeatAnswerTargetAttempt == task.Attempt)
        {
            if (task.ReleasedSeatAnswer != answer)
                throw new ConflictException("This question already has an accepted answer.", "answer_already_accepted");
            return true;
        }
        if (task.Status != AgentTaskStatus.Blocked) return false;
        var release = await _store.FindAttemptReleaseAsync(task, ct);
        // A reply while the seat is reserved keeps this answer off the old session. Only a park
        // already linked to that release, with its publication receipt, is that case.
        var releasePendingPark = false;
        if (release is { State: RunnerSeatReleaseState.Reserved })
        {
            releasePendingPark = await _store.HasReleasePendingParkAsync(task, release.Id, ct);
        }
        if (!releasePendingPark
            && release?.State is not (RunnerSeatReleaseState.Confirmed or RunnerSeatReleaseState.Unresolved))
        {
            if (task.ReleasedSeatAnswerId is not null && task.ReleasedSeatAnswerTargetAttempt == task.Attempt + 1)
                throw new ConflictException("The accepted answer is awaiting its exact release receipt.", "runner_seat_release_pending");
            // The seat of a confirmed published park was released; the live fallback would
            // queue this answer to that stopped session. Refuse instead of guessing (CARD-1144).
            if (await HasConfirmedPublishedParkAsync(task, ct))
                throw new ConflictException(
                    "This task's published park has a confirmed seat release whose identity no longer matches the task, so the answer cannot continue it.",
                    "park_release_identity_mismatch");
            return false;
        }

        if (release is null) return false;

        // Authentication refusal is not acceptance. Availability/quota/workspace refusal below
        // does retain the authorized input for an explicit retry.
        await RefuseUnauthenticatedGrokAsync(task.AgentKind, task.AgentId,
            AgentLaunchEnv.Parse(task.LaunchEnvOverrideJson), AgentLaunchEnv.Parse(task.InheritedLaunchEnvJson),
            allowUnauthenticated: false, task.RunnerId, ct);
        await RefuseUnauthenticatedRunnerSignInAsync(task.AgentKind, false, task.RunnerId, ct);
        var revision = task.ConcurrencyToken;
        var attempt = task.Attempt;
        await using (var tx = await _store.BeginAsync(ct))
        {
            await LockReleasedAnswerAsync(task.Id, release.Id, release.SessionId, task.AgentId, ct);
            await _store.ReloadAsync(task, ct);
            if (task.ConcurrencyToken != revision || task.Attempt != attempt || task.Status != AgentTaskStatus.Blocked)
                throw new ConflictException("The task changed before answer acceptance.", "answer_revision_changed");
            var lockedRelease = await _store.FindAttemptReleaseAsync(task, ct);
            if (lockedRelease?.Id != release.Id)
                throw new ConflictException("The seat identity changed before answer acceptance.", "answer_revision_changed");
            var rounds = await _store.ListQuestionRoundsAsync(task.Id, ct);
            var currentRound = Math.Max(1, rounds.Count);
            if (round is int requested && requested != currentRound)
                throw new ConflictException($"The task has moved on to question round {currentRound}.", "answer_round_changed");
            var roundId = rounds.LastOrDefault()?.Id ?? Guid.Empty;
            if (task.ReleasedSeatAnswerId is not null && task.ReleasedSeatAnswerTargetAttempt == attempt + 1)
            {
                if (task.ReleasedSeatAnswer != answer || task.ReleasedSeatAnswerRoundId != roundId
                    || task.ReleasedSeatAnswerReleaseId != release.Id || task.ReleasedSeatAnswerTargetAttempt != attempt + 1)
                    throw new ConflictException("This question already has an accepted answer.", "answer_already_accepted");
            }
            else
            {
                var id = Guid.NewGuid();
                task.ReleasedSeatAnswer = answer;
                task.ReleasedSeatAnswerId = id;
                task.ReleasedSeatAnswerRoundId = roundId;
                task.ReleasedSeatAnswerReleaseId = release.Id;
                task.ReleasedSeatAnswerTargetAttempt = attempt + 1;
                task.ReleasedSeatAnswerAcceptedAt = UtcNow();
                _store.AddTaskEvent(new AgentTaskEvent { Id = id, AgentTaskId = task.Id,
                    AgentSessionId = release.SessionId, Type = AgentTaskEventType.Replied, At = UtcNow(),
                    // Detail is a bounded timeline label, while InputBody and the task's text
                    // retain the entire authorized answer (including Unicode and its tail).
                    Detail = BlockedQuestion.RepliedEventDetail(origin, currentRound,
                        $"Answer {id:D} accepted; awaiting confirmed seat release and continuation admission."),
                    InputBody = $"{DelegationReportFormatter.TaskMarker(task.Id)}\n\n{answer}" });
                await _store.SaveAsync(ct);
            }
            var resumeAt = UtcNow();
            var resumeAnswerId = task.ReleasedSeatAnswerId;
            await _store.MarkParksResumePendingAsync(task, release, resumeAt, resumeAnswerId, ct);
            await tx.CommitAsync(ct);
        }
        await _eventBus.PublishToAllAsync("AgentTaskChanged", new { taskId = task.Id, rootId = task.RootTaskId }, ct);
        // The answer is already durable. Continue under the background admission policy.
        await ContinueReleasedSeatAnswerAsync(task, ct);
        return true;
    }

    private Task LockReleasedAnswerAsync(
        Guid taskId, Guid releaseId, Guid sessionId, Guid? agentId, CancellationToken ct) =>
        _store.LockReleasedAnswerAsync(taskId, releaseId, sessionId, agentId, ct);

    internal enum RemotePoolParkReply { None, Admitted, ReleaseMismatch }

    /// <summary>
    /// CARD-2140 S3b-1 (a), review f3e137cb N-1. A live agent whose earlier task ran in a desktop workspace slot has that
    /// slot as its working directory, and the runner gives the slot to another task once it is released. A follow-up
    /// would run there with no lease of its own, so it is refused, as a remote pool continuation is.
    /// </summary>
    private static void RefuseDirectSlotFollowUp(AgentTask prior)
    {
        if (!WindowsSlotCheckout.IsDirectSlot(prior) && !WindowsSlotCheckout.IsDirectPending(prior))
            return;
        var message =
            $"Task {DelegationReportFormatter.Short(prior.Id)} ran in a desktop workspace slot, which the runner reuses "
            + "once the task is released. A follow-up cannot reuse that agent or its directory. Publish the intended source, "
            + "then create a fresh task with --worktree --start-ref <published-sha> without --on-agent.";
        throw new ValidationException(
            nameof(CreateAgentTaskRequest.FollowUpOnTask), message, "follow_up_direct_slot_unsupported", message);
    }

    /// <summary>
    /// CARD-2140 S3b-1 (b). A desktop slot task's pushed work reaches its canonical branch when the release pass moves that
    /// branch to the origin tip, just before the slot's release is recorded. Until then the branch names the minted base,
    /// so a continuation would start from the wrong commit.
    /// </summary>
    private static void RefuseUnsettledDirectSlotContinuation(AgentTask prior)
    {
        if (!WindowsSlotCheckout.DirectBranchUnsettled(prior))
            return;
        var message =
            $"Task {DelegationReportFormatter.Short(prior.Id)} ran in a desktop workspace slot whose release is not recorded "
            + "yet; its pushed work reaches the canonical branch when it is. Retry once the slot is released, or pass "
            + $"--worktree --start-ref {prior.WorktreeBranch ?? "<published-sha>"}.";
        throw new ValidationException(
            nameof(CreateAgentTaskRequest.FollowUpOnTask), message, "follow_up_source_pending", message);
    }

    private static void RefuseRemotePoolFollowUp(
        Agent followAgent, string? retainedRunnerId, Guid priorId,
        RemotePoolParkReply parkReply = RemotePoolParkReply.None, Guid? blockedTaskId = null)
    {
        var poolRunnerId = RunnerRequestIntent.CanonicalRunnerId(retainedRunnerId);
        if (!followAgent.IsPoolDelegate || poolRunnerId is null)
            return;
        var message =
            $"Task {DelegationReportFormatter.Short(priorId)} ran on a remote pool delegate "
            + $"on runner '{poolRunnerId}'. Remote pool continuations cannot reuse that process. "
            + "Publish the intended source, then create a fresh task with "
            + "--worktree --start-ref <published-sha> without --on-agent.";
        if (parkReply == RemotePoolParkReply.Admitted && blockedTaskId is Guid blockedId)
        {
            var blockedShort = DelegationReportFormatter.Short(blockedId);
            message +=
                $" Blocked task {blockedShort} has a confirmed published park for its current attempt; "
                + $"reply to it (scripts/antiphon delegate reply {blockedShort} \"...\") to continue that task instead "
                + "of creating a fresh one.";
        }
        else if (parkReply == RemotePoolParkReply.ReleaseMismatch && blockedTaskId is Guid staleId)
        {
            var blockedShort = DelegationReportFormatter.Short(staleId);
            message +=
                $" Blocked task {blockedShort} has a published park for its current attempt, but its seat release does not match answer admission, so that parked answer cannot be continued. Create a fresh task as above.";
        }

        throw new ValidationException(
            nameof(CreateAgentTaskRequest.FollowUpOnTask), message,
            "follow_up_remote_pool_unsupported", message);
    }

    /// <summary>
    /// One read per blocked follow-up create, serving both the remote-pool 422 and the
    /// local 409 guidance (CARD-1154). Candidates are the task's current-attempt published
    /// parks in Parked or ResumePending with a linked release. Admitted is the confirmed-receipt
    /// and release-identity query answer continuation uses (<see cref="RunnerSeatReleaseQueries"/>),
    /// correlated to a candidate's linked release (CARD-1146). Across all candidates, any
    /// admitted candidate returns Admitted, the Reply advice; otherwise a candidate whose linked
    /// release is Confirmed with a non-null ConfirmedAt but fails admission returns
    /// ReleaseMismatch, the mismatch text that names neither Reply nor cancel; otherwise None,
    /// the ordinary live/dead advice or the plain remote-pool 422.
    /// </summary>
    internal async Task<RemotePoolParkReply> RemotePoolParkReplyAsync(AgentTask task, CancellationToken ct)
    {
        var facts = await _store.ListParkReplyFactsAsync(task, ct);
        if (facts.Any(f => f.Admitted)) return RemotePoolParkReply.Admitted;
        if (facts.Any(f => f.Confirmed)) return RemotePoolParkReply.ReleaseMismatch;
        return RemotePoolParkReply.None;
    }

    /// <summary>
    /// A published park whose seat release is already confirmed for this attempt.
    /// Receipts and the release ledger are the evidence; park state alone is not.
    /// A Resumed park belongs to the previous attempt and does not match.
    /// </summary>
    private Task<bool> HasConfirmedPublishedParkAsync(AgentTask task, CancellationToken ct) =>
        _store.HasConfirmedPublishedParkAsync(task, ct);

    private async Task<bool> ParkContinuationReceiptMissingAsync(AgentTask task, CancellationToken ct)
    {
        var parks = await _store.ListAttemptParkReceiptsAsync(task, ct);
        if (parks.Count == 0) return false;
        return !parks.Any(p => p.RunnerSeatReleaseId == task.ReleasedSeatAnswerReleaseId
            && p.PublicationReceiptId != null
            && p.State is AgentTaskParkState.ResumePending or AgentTaskParkState.Parked or AgentTaskParkState.Resumed);
    }

    private async Task ContinueReleasedSeatAnswerAsync(AgentTask task, CancellationToken ct,
        WorkspaceAdmissionWaitPolicy admissionWait = WorkspaceAdmissionWaitPolicy.Background)
    {
        var release = await _store.FindConfirmedAttemptReleaseAsync(task, ct);
        if (release is null) return;
        if (await ParkContinuationReceiptMissingAsync(task, ct))
            throw new ConflictException(
                "The parked continuation has no exact publication receipt.",
                "park_resume_refused:park_receipt_missing");
        var answerId = task.ReleasedSeatAnswerId;
        var revision = task.ConcurrencyToken;
        var attempt = task.Attempt;
        if (answerId is null || task.ReleasedSeatAnswerTargetAttempt != attempt + 1) return;
        if (_modelAvailability is not null)
            await _modelAvailability.RequireAsync(task.AgentKind, ModelLevelAliases.For(task.AgentKind, task.ModelLevel), ct);
        if (_quotaGate is not null)
        {
            var owner = await _store.FindAgentUntrackedSingleOrDefaultAsync(task.AgentId, ct);
            await _quotaGate.EnforceAsync(task.AgentKind, SubscriptionUsageKey.For(owner, task.AgentKind),
                false, "released-seat answer", ct);
        }
        await AdmitWorkspaceAsync(task, ct, admissionWait);
        await using (var tx = await _store.BeginAsync(ct))
        {
            await LockReleasedAnswerAsync(task.Id, release.Id, release.SessionId, task.AgentId, ct);
            await _store.ReloadAsync(task, ct);
            // ConcurrencyToken is an application revision, not an EF concurrency token.
            // Compare it and the accepted answer while holding the actual task row lock.
            if (!MatchesReleasedAnswerRevision(task, revision, attempt, answerId.Value, release.Id))
                throw new ConflictException("The accepted answer changed before requeue.", "answer_revision_changed");
            release = await _store.FindConfirmedAttemptReleaseAsync(task, ct);
            if (release is null)
                throw new ConflictException("The seat release receipt no longer matches.", "runner_seat_release_pending");
            await RequeueCoreAsync(task, AgentTaskEventType.Retried, task.ModelLevel,
                "Seat was released; answer queued for a new attempt.", ct,
                acceptedAnswerId: answerId, workspaceAdmitted: true);
            await tx.CommitAsync(ct);
        }
        await _eventBus.PublishToAllAsync("AgentTaskChanged", new { taskId = task.Id, rootId = task.RootTaskId }, ct);
    }

    internal static bool MatchesReleasedAnswerRevision(AgentTask task, Guid revision, int attempt, Guid answerId, Guid releaseId) =>
        task.ConcurrencyToken == revision && task.Attempt == attempt
        && task.ReleasedSeatAnswerId == answerId && task.ReleasedSeatAnswerReleaseId == releaseId
        && task.ReleasedSeatAnswerTargetAttempt == attempt + 1;

    /// <summary>
    /// CARD-2798: a dead row is no proof that its remote process ended, and the kill in the requeue is best-effort. So a
    /// new attempt waits for that proof, by the rule of CARD-2787, before anything changes. A process that was released
    /// with its seat is proved gone. An accepted risk owes the old process its stop, which that kill records.
    /// The result is for <see cref="StopOldSessionAsync"/>: not null when the end is known only after the stop.
    /// </summary>
    private async Task<EarlierSessionCall?> RequireOldSessionGoneAsync(
        AgentTask task, string verb, string body, bool acceptUnverifiedRunner, CancellationToken ct)
    {
        if (_earlierSessions is null || task.AgentSessionId is not Guid sessionId
            || await _store.FindConfirmedAttemptReleaseAsync(task, ct) is not null
            || await FindOtherUseAsync(task, sessionId, ct) is not null)
            return null;
        var call = new EarlierSessionCall($"POST /api/agent-tasks/{task.Id:D}/{verb}", body, acceptUnverifiedRunner);
        return await _earlierSessions.RequireSessionGoneAsync(sessionId, call, ct) ? call : null;
    }

    /// <summary>
    /// CARD-2806: a usage wall has taken the session from the task, so <see cref="RequireOldSessionGoneAsync"/> asks
    /// nobody. The acceptance is then for the session that the next dispatch would wait for, by the same rule: it never
    /// covers a process that the runner reports alive.
    /// </summary>
    private async Task<Guid?> AcceptWalledSessionAsync(AgentTask task, string body, CancellationToken ct)
    {
        if (task.AgentSessionId is not null
            || (await _store.ListUnendedWalledSessionsAsync([task.Id], ct)).FirstOrDefault() is not { } walled)
            return null;
        if (_earlierSessions is not null)
            await _earlierSessions.RequireStoppedAsync(
                walled.SessionId, new EarlierSessionCall($"POST /api/agent-tasks/{task.Id:D}/retry", body, Accept: true), ct);
        return walled.SessionId;
    }

    /// <summary>
    /// CARD-2798: the block of a repeat takes the session from the task, so nobody would ask about its process again.
    /// It starts nothing, so it stops nothing either: a person or another task can use that session by now.
    /// Without a proven end the retry is therefore refused and changes nothing.
    /// </summary>
    private async Task RequireRepeatEndedAsync(
        AgentTask task, AgentTask prior, string body, bool acceptUnverifiedRunner, CancellationToken ct)
    {
        if (task.AgentSessionId is not Guid sessionId)
            return;
        var accepted = false;
        try
        {
            await RequireOldSessionGoneAsync(task, "retry", body, acceptUnverifiedRunner: false, ct);
        }
        catch (HttpException ex) when (acceptUnverifiedRunner
            && ex.Code is "standing_resume_runner_unavailable" or EarlierSessionGuard.UnverifiedCode)
        {
            accepted = true;
        }
        var session = await _store.FindSessionUntrackedSingleOrDefaultAsync(sessionId, ct);
        if (session is null || !accepted && session.Status is SessionStatus.Stopped or SessionStatus.Failed)
            return;
        throw new ConflictException(
            $"{RepeatBlockReason(prior, task.AgentKind)} Session {sessionId:D} of this task is {session.Status}, "
            + (accepted ? "but its process may still run. It" : "and it") + " was not stopped, and the task is unchanged. "
            + "To go on, create a task with a changed goal or another agent kind.",
            "launch_failure_repeat");
    }

    private async Task StopOldSessionAsync(AgentTask task, EarlierSessionCall? confirm, CancellationToken ct)
    {
        if (TerminalRunnerSeatReleaseService.IsConfirmed(await _store.FindAttemptReleaseAsync(task, ct)))
            return;
        await StopDelegateAsync(task, ct);
        if (confirm is { } call)
            await _earlierSessions!.RequireStoppedAsync(task.AgentSessionId!.Value, call, ct);
    }

    /// <summary>
    /// Put a task back on the queue for another attempt. Shared by retry and escalation because the
    /// mechanics are identical — only the reason differs.
    /// </summary>
    private async Task RequeueAsync(
        AgentTask task, AgentTaskEventType type, AgentModelLevel level, string detail, CancellationToken ct,
        bool abandonCommitRecovery = false, WorkspaceAdmissionWaitPolicy admissionWait = WorkspaceAdmissionWaitPolicy.Background,
        EarlierSessionCall? confirmStop = null, bool atWall = false, Guid? acceptedSession = null)
    {
        var sourceSession = task.ReleasedSeatAnswerId is not null
            ? await _store.FindSeatReleaseSessionAsync(task.ReleasedSeatAnswerReleaseId, ct)
            : null;
        var gate = (sourceSession ?? task.AgentSessionId) is Guid sessionId ? _messageQueue?.GetLock(sessionId) : null;
        if (gate is not null) await gate.WaitAsync(ct);
        try
        {
            var current = await _store.RequireTaskUntrackedSingleAsync(task.Id, ct);
            if (current.ConcurrencyToken != task.ConcurrencyToken || current.Attempt != task.Attempt)
                throw new ConflictException("The task changed before requeue.");
            var release = await _store.FindAttemptReleaseAsync(current, ct);
            if (release?.State == RunnerSeatReleaseState.Unresolved)
                throw new ConflictException("The seat release is awaiting reconciliation.", "runner_seat_release_pending");
            await RequeueCoreAsync(task, type, level, detail, ct, abandonCommitRecovery, admissionWait: admissionWait, confirmStop: confirmStop,
                atWall: atWall, acceptedSession: acceptedSession);
        }
        finally { gate?.Release(); }
    }

    private async Task RequeueCoreAsync(
        AgentTask task, AgentTaskEventType type, AgentModelLevel level, string detail, CancellationToken ct,
        bool abandonCommitRecovery = false, Guid? acceptedAnswerId = null, bool workspaceAdmitted = false,
        WorkspaceAdmissionWaitPolicy admissionWait = WorkspaceAdmissionWaitPolicy.Background,
        EarlierSessionCall? confirmStop = null, bool atWall = false, Guid? acceptedSession = null)
    {
        // CARD-0547 D-4: every requeue nulls the session and dispatch time the settlement digest is
        // built from, so an unresolved commit-recovery obligation could never be recovered after it.
        // Refuse before stopping anything unless the caller discards the obligation explicitly.
        var pending = await CommitRecoveryObligations.LoadUnresolvedAsync(_store.CommitRecovery, task.Id, ct);
        if (pending.Count > 0 && !abandonCommitRecovery)
        {
            var oldest = pending[0];
            var hold = TimeSpan.FromMinutes(_settings.CommitRecoveryHoldMinutes);
            throw new ConflictException(
                $"Task {DelegationReportFormatter.Short(task.Id)} has an unresolved commit-recovery obligation; "
                + "retry with abandonCommitRecovery=true to discard it, or wait for settlement to recover the commit.",
                "commit_recovery_pending",
                new Dictionary<string, object?>
                {
                    ["obligationEventId"] = oldest.EventId,
                    ["settlement"] = oldest.Settlement,
                    ["startedAt"] = oldest.StartedAt,
                    ["holdExpiresAt"] = hold > TimeSpan.Zero ? oldest.StartedAt + hold : null,
                });
        }

        if (!workspaceAdmitted) await AdmitWorkspaceAsync(task, ct, admissionWait);
        // CARD-2140 S3b-1 (d): a released direct slot is gone; the new attempt leases a new one from its pushed branch.
        if (WindowsSlotCheckout.IsDirectSlot(task) && task.RemoteWorkspaceSlotReleasedAt is not null)
            WindowsSlotCheckout.RearmPending(task);
        await StopOldSessionAsync(task, confirmStop, ct);
        if (_capacityRecovery is not null)
            await _capacityRecovery.SupersedeTaskWaitsOnAsync(
                _store.CapacityRecovery, task.Id, $"requeued:{type}:attempt-{task.Attempt + 1}", ct);

        // An exact parked continuation keeps the agent that published the checkout. A retry
        // and a historical release with no park row still retire an ephemeral delegate.
        AgentTaskPark? continuation = null;
        if (acceptedAnswerId is not null)
        {
            var answerReleaseId = task.ReleasedSeatAnswerReleaseId;
            continuation = await _store.FindContinuationParkAsync(task, answerReleaseId, ct);
        }

        var now = UtcNow();
        task.Attempt++;
        CeilingHoldFacts.Reset(task);
        if (acceptedAnswerId is null)
        {
            task.ReleasedSeatAnswer = null;
            task.ReleasedSeatAnswerId = null;
            task.ReleasedSeatAnswerRoundId = null;
            task.ReleasedSeatAnswerReleaseId = null;
            task.ReleasedSeatAnswerTargetAttempt = null;
            task.ReleasedSeatAnswerAcceptedAt = null;
        }
        // A human asking for another go outranks the automatic attempt cap.
        if (task.Attempt > task.MaxAttempts)
            task.MaxAttempts = task.Attempt;
        task.Status = AgentTaskStatus.Queued;
        var walledSession = atWall ? await FindOwnSessionAsync(task, ct) : acceptedSession;
        // --model is a LAUNCH argument, so a new tier needs a new process. An ephemeral delegate is
        // discarded — row included, or every retry leaks a dead agent; a pinned agent is the
        // caller's explicit choice and stays. CARD-0537 R2 treats a null AgentSessionId as never-ran,
        // so retire before clearing the session (same order as BlockOnWallAsync).
        if (task.Ephemeral && continuation is null)
        {
            await RemoveEphemeralAgentAsync(task, task.AgentId, ct);
            task.AgentId = null;
        }
        task.AgentSessionId = null;
        task.DispatchedAt = null;
        task.CompletedAt = null;
        // This field describes the current settlement only. A retry is a fresh attempt on the
        // same row, so it must not inherit the previous attempt's recovery provenance.
        task.RecoveredAt = null;
        // CARD-0348: attempt-scoped. Sequences are per session — a stale watermark from the
        // old session would refuse the new session's first hundred rows.
        task.RepliedAt = null;
        task.RepliedAtSequence = null;
        // CARD-0349: the closing-line nudge is likewise session-scoped. Its boundary sequence
        // and queued-message delivery belong to the old session, so retaining any part of the
        // tuple could skip the new attempt's nudge or settle/block it as though it had been asked.
        task.ReportNudgedAt = null;
        task.ReportNudgedSequence = null;
        task.ReportNudgeMessageId = null;
        task.ConcurrencyToken = Guid.NewGuid();
        // A new attempt gets a new check schedule: the old NextCheckAt was measured from a dispatch
        // that no longer exists, and the previous attempt's checks are not this one's budget.
        task.NextCheckAt = null;
        task.CheckCount = 0;
        // CARD-0407: the grant snapshot is attempt-immutable; the audit baseline is attempt-scoped
        // and is recaptured at the next dispatch. Same-task retry/escalation keep the policy.
        task.InternalDecisionAuditBaselineJson = null;

        // Result and FailureReason are deliberately KEPT: they are the handoff the next attempt gets
        // (DelegationReportFormatter.BuildBrief), and the drawer still shows what the last try said.
        var (token, hash) = NewToken();
        task.TokenHash = hash;
        RawTokens[task.Id] = token;

        if (continuation is not null)
        {
            var resumedAttempt = task.Attempt;
            var resumeAnswerId = acceptedAnswerId;
            await _store.MarkParkResumedAsync(continuation, resumedAttempt, resumeAnswerId, now, ct);
        }

        AddEvent(task.Id, type, level, detail, now, walledSession);
        foreach (var obligation in pending)
            _store.AddTaskEvent(CommitRecoveryObligations.Abandon(obligation, $"requeue:{type}", detail, now));
        await _store.SaveAsync(ct);
        if (!_store.InTransaction)
            await _eventBus.PublishToAllAsync(
                "AgentTaskChanged", new { taskId = task.Id, rootId = task.RootTaskId }, ct);
        _logger.LogInformation(
            "Task {ShortId} requeued as attempt {Attempt} at {Alias}: {Detail}",
            DelegationReportFormatter.Short(task.Id), task.Attempt,
            ModelLevelAliases.For(task.AgentKind, task.ModelLevel), detail);
    }

    /// <summary>
    /// Delete a pool delegate's Agent row (dependents cascade) when this task owned it.
    /// Keyed off the AGENT's IsPoolDelegate, not the task's Ephemeral flag: a follow-up task pins
    /// a pool agent (so it is not "ephemeral"), but cancelling it must still retire that agent when
    /// it ran on it and nothing else open still pins it (CARD-0537) — while a user's standing agent
    /// must never be deleted by any task action. The task's snapshotted
    /// <see cref="AgentTask.AgentName"/> keeps the board naming who ran the work.
    /// </summary>
    internal async Task RemoveEphemeralAgentAsync(AgentTask task, Guid? agentId, CancellationToken ct)
    {
        if (agentId is not Guid id)
            return;

        var agent = await _store.FindAgentTrackedAsync(id, ct);
        if (agent is null || !PoolDelegateRelease.CanRelease(agent))
            return;

        if (await _store.HasPoolReservationAsync(id, ct)) return;

        if (task.AgentSessionId is null)
        {
            _logger.LogInformation(
                "Task {ShortId} never ran on pool delegate '{Name}'; leaving it as it is",
                DelegationReportFormatter.Short(task.Id), agent.Name);
            return;
        }

        var other = await _store.FindOtherOpenTaskAsync(id, task.Id, ct);
        if (other is not null)
        {
            _logger.LogInformation(
                "Task {ShortId} is not the sole owner of pool delegate '{Name}'; {OtherShort} is still {Status}; leaving it as it is",
                DelegationReportFormatter.Short(task.Id), agent.Name,
                DelegationReportFormatter.Short(other.Id), other.Status);
            return;
        }

        // CARD-0691 D-3: the row is the session's only owner. Several callers fail the task WITHOUT a
        // kill (the overdue-deadline and dead-session sweeps say so in their reasons), and a kill can
        // throw; deleting the row then left a live session nothing would ever stop. Keep it Idle for
        // the janitor, which kills at its TTL and removes the row once the session is terminal.
        var agentSession = Guid.TryParse(agent.PersistentSessionId, out var persistent) ? persistent : (Guid?)null;
        if (!await PoolDelegateRelease.IsSessionTerminalAsync(_store.PoolRelease, task.AgentSessionId, _runtime, ct)
            || (agentSession != task.AgentSessionId
                && !await PoolDelegateRelease.IsSessionTerminalAsync(_store.PoolRelease, agentSession, _runtime, ct)))
        {
            PoolDelegateRelease.MarkIdleForJanitor(agent, UtcNow());
            _logger.LogInformation(
                "Task {ShortId} released pool delegate '{Name}' whose session is still live; left for the janitor",
                DelegationReportFormatter.Short(task.Id), agent.Name);
            return;
        }

        _store.RemoveAgent(agent);
    }

    /// <summary>
    /// A task id as the caller knows it: the full guid, or the 8-char short id every report and
    /// board chip shows. The completion note says "[task 7f3a2b91 done]" — telling the caller to
    /// then produce a full guid it has never seen would make -Reply and -OnAgent unusable.
    /// </summary>
    public Task<Guid> ResolveTaskIdAsync(string idOrShortId, CancellationToken ct) =>
        _store.ResolveTaskIdAsync(idOrShortId, TaskLookupScope.All, ct);

    /// <summary>
    /// CARD-0291: resolve a caller-typed standing-agent reference — a guid, an exact slug, or a
    /// case-insensitive exact name, tried in that order. Neither Name nor Slug carries a unique
    /// index, so an ambiguous reference is refused naming the candidates and
    /// their guids rather than silently picking one. Pool delegates are refused as a class: the
    /// dispatcher-spawned ephemeral population is all <see cref="Agent.IsPoolDelegate"/>, and
    /// "same delegate again" is <see cref="CreateAgentTaskRequest.FollowUpOnTask"/>'s job.
    /// </summary>
    private Task<Agent> ResolveStandingAgentAsync(string reference, CancellationToken ct) =>
        _store.ResolveStandingAgentAsync(reference, nameof(CreateAgentTaskRequest.Agent), ct);

    internal static bool MatrixDefaultApplies(CreateAgentTaskRequest request, bool liveFollowUp) =>
        request.Complexity is null && request.AgentKind is null && request.ModelLevel is null
        && request.AgentId is null && !request.IgnoreModelDisabled
        && string.IsNullOrWhiteSpace(request.Model)
        && request.Kind == AgentTaskKind.Worker && !AgentTaskRoles.IsSpecialist(request.Role)
        && !liveFollowUp;

    private sealed record PinRead(RoutingPinService.Decision? Decision, string? FailureType);
    private sealed record ChildRouting(AgentKind Kind, AgentModelLevel Level,
        TaskComplexity? Complexity = null, Guid? RoutingPinId = null,
        string? BlockedReason = null, string? Warning = null);

    private async Task<ChildRouting> ResolveServerChildRoutingAsync(
        AgentTaskRole role, Guid? cardId, Func<PinRead, Task<ChildRouting>> legacy, CancellationToken ct)
    {
        PinRead pin;
        try
        {
            pin = new(await _routingPins!.ResolveAsync(cardId, role,
                new RoutingPinService.Ask(null, null, null, false), ct), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return await legacy(new(null, ex.GetType().Name));
        }
        if (_complexityRouting is null)
            return await legacy(pin);

        var tier = _settings.DefaultComplexity!.Value;
        string resolvedFrom;
        try
        {
            resolvedFrom = (await _complexityRouting.LoadChainAsync(role, tier, ct)).ResolvedFrom;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (await legacy(pin)) with
            {
                Warning = $"Routing read failed ({ex.GetType().Name}); using today's path.",
            };
        }
        if (resolvedFrom == "none")
            return await legacy(pin);

        var decision = pin.Decision!;
        // Preserve each producer's own legacy selection, including Merge's program default.
        // Passing this read into legacy is essential: a second read could lose a Required pin.
        if (decision.Applied && decision.Pin!.Strength == RoutingPinStrength.Required
            && (decision.PinCandidates.Count > 0 || decision.AgentKind is not null || decision.ModelLevel is not null))
            return await legacy(pin);

        ComplexityRoutingService.Walk walk;
        try
        {
            walk = await _complexityRouting.WalkAsync(tier, AgentTaskKind.Worker, role,
                decision, cardId, null, false, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var composed = RoutingCandidates.Compose(decision, null, null, null, null,
                (k, l) => ResolveRoutingPair(AgentTaskKind.Worker, role, k, l));
            var fallback = composed.Candidates.Count > 0 ? composed.Candidates[0]
                : ResolveRoutingPair(AgentTaskKind.Worker, role, null, null);
            return new ChildRouting(fallback.Kind, fallback.Level,
                RoutingPinId: composed.Walked && decision.Applied ? decision.Pin!.Id : null,
                Warning: $"Routing walk failed ({ex.GetType().Name}); using the pin or role policy.");
        }

        var pinId = walk.Walked && decision.Applied ? decision.Pin!.Id : (Guid?)null;
        if (walk.Chosen is { } chosen)
        {
            var skipped = walk.SkippedWarning();
            return new ChildRouting(chosen.Kind, chosen.Level, tier, pinId,
                Warning: skipped.Length > 0 ? skipped : null);
        }

        var head = walk.Outcomes.Count > 0 ? walk.Outcomes[0].Candidate
            : ResolveRoutingPair(AgentTaskKind.Worker, role, null, null);
        return new ChildRouting(head.Kind, head.Level, tier, pinId,
            BlockedReason: walk.ExhaustedSentence(decision) + " A human must choose; do not pick a kind yourself.");
    }

    /// <summary>
    /// Spawn the Merge-role delegate that resolves a Worktree task's rebase conflict. SYSTEM
    /// spawned — the server decides this, so it bypasses the caller checks — but the run's task
    /// cap still applies: a run at its limit gets the Blocked task and no fixer, stated in events.
    /// It is a CHILD of the conflicted task (the tree records that this work needed a merge hand)
    /// and reports to the same parent session.
    /// CARD-0644 D-9: without a land goal (the reply-path merge-back) Workspace is explicit Shared and the
    /// child works directly in the conflicted worktree.
    /// CARD-2448 D-2/D-3: with a land goal the child is a fresh Worktree on the owner's stored runner,
    /// started at <paramref name="startRef"/>, and its goal is the one the land service picked.
    /// </summary>
    /// <remarks>See <see cref="IsLandResolverChild"/>: such a child never takes the merge-back path.</remarks>
    internal async Task<AgentTask?> CreateMergeTaskAsync(
        AgentTask conflicted, IReadOnlyList<string> conflictFiles, CancellationToken ct,
        string? landingTarget = null, string? landingRemoteBeforeSha = null,
        LandResolverGoal? landGoal = null, string? startRef = null,
        string? reviewedSha = null, string? targetSha = null)
    {
        if (conflicted.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
            return null;
        var siblings = await _store.CountOnRootAsync(conflicted.RootTaskId, ct);
        if (siblings >= _settings.MaxTasksPerRoot || conflicted.Depth + 1 > _settings.MaxDepth)
        {
            _logger.LogWarning(
                "Task {ShortId}: merge conflict but the run is at its task/depth cap — leaving Blocked",
                DelegationReportFormatter.Short(conflicted.Id));
            return null;
        }

        if (conflicted.WorktreePath is not { } worktree || conflicted.WorktreeBranch is not { } branch)
        {
            return null;
        }
        var target = conflicted.MergeTargetRef ?? landingTarget;
        if (target is null)
            return null;

        var id = Guid.NewGuid();
        var now = UtcNow();
        var (token, tokenHash) = NewToken();
        var files = string.Join("\n", conflictFiles.Select(f => $"- {f}"));
        var landChild = landGoal is not null && landingTarget is not null;
        // CARD-2472: a land child always records the start ref its goal names (IsLandResolverChild requires one).
        // Without a land-read SHA, a merge starts at the target and a rebase at the owner branch.
        var landStart = !landChild ? null
            : startRef ?? (landGoal == LandResolverGoal.MergeReviewedTip ? target : branch);

        Task<ChildRouting> Legacy(PinRead _) => Task.FromResult(new ChildRouting(
            AgentKind.ClaudeCode, ResolveLevel(AgentTaskKind.Worker, AgentTaskRole.Merge, null)));
        var routing = _routingPins is null
            ? await Legacy(new(null, null))
            : await ResolveServerChildRoutingAsync(AgentTaskRole.Merge, conflicted.CardId, Legacy, ct);

        var task = new AgentTask
        {
            Id = id,
            RootTaskId = conflicted.RootTaskId,
            ParentTaskId = conflicted.Id,
            ParentSessionId = conflicted.ParentSessionId,
            Depth = conflicted.Depth + 1,
            Title = $"Resolve merge conflict: {Clamp(conflicted.Title, 250)}",
            Goal = landChild ? LandResolverGoalText(landGoal!.Value, conflicted, branch, target, files,
                    landingRemoteBeforeSha, landStart!, reviewedSha, targetSha)
                : landingTarget is not null ? $"""
                Task {DelegationReportFormatter.Short(conflicted.Id)} needs its branch {branch} rebased onto
                {target}. The server's land operation stopped at conflicts in:
                {files}

                You are in the owner's worktree. Rebase {branch} onto {target}, resolve each conflict
                as the owner intended, and continue until clean. Push ONLY {branch} with
                git push --force-with-lease=refs/heads/{branch}:{landingRemoteBeforeSha} origin HEAD:refs/heads/{branch}
                Report the full pushed SHA and every resolution. Do not push or fast-forward {target};
                the server will land the newly reviewed branch after an explicit request.
                """ : $"""
                Task {DelegationReportFormatter.Short(conflicted.Id)} finished its work on branch
                {branch}, but rebasing onto {target} hit conflicts in:
                {files}

                You are in its worktree. Complete the merge:
                1. git rebase {target} — resolve each conflict the way the TASK intended; its work
                   is the newer change. Read the conflicted task's goal in your context if unsure.
                2. git rebase --continue until clean.
                3. Fast-forward the target: git fetch . {branch}:{target} — if git refuses because
                   {target} is checked out elsewhere, run git merge --ff-only {branch} in that
                   checkout instead.
                4. git push origin {target}; then remove this worktree and delete {branch}.
                Report which files conflicted and how you resolved each. Do NOT redo or review the
                task's work — only integrate and finish landing it.
                """,
            Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Merge,
            ProjectId = conflicted.ProjectId,
            // CARD-0040: integrating a task's work is still that task's card's work.
            CardId = conflicted.CardId,
            ModelLevel = routing.Level,
            AgentKind = routing.Kind,
            Complexity = routing.Complexity,
            RoutingPinId = routing.RoutingPinId,
            // CARD-2448 D-2: a land child is a fresh Worktree on the owner runner (null stays local),
            // started at the goal start SHA; the merge-back child keeps the checkout holding the conflict.
            // The column is NOT NULL, so a land child names the repository it is cut from, as a
            // Worktree continuation does, and never the owner checkout.
            Workspace = landChild ? WorkspaceMode.Worktree : WorkspaceMode.Shared,
            WorkingDirectory = landChild ? conflicted.RepoPath ?? worktree : worktree,
            RunnerId = landChild ? conflicted.RunnerId : null,
            RequestedWorktreeBaseMode = landChild ? RequestedWorktreeBaseMode.Target : RequestedWorktreeBaseMode.Auto,
            WorktreeBaseRequestedRef = landStart,
            RepoPath = conflicted.RepoPath,
            MergeTargetRef = target,
            Ephemeral = true,
            Status = routing.BlockedReason is null ? AgentTaskStatus.Queued : AgentTaskStatus.Blocked,
            FailureReason = routing.BlockedReason,
            ReplyTo = conflicted.ReplyTo,
            MaxAttempts = 2,
            CreatedAt = now,
            TokenHash = tokenHash,
            ExpectedDurationMinutes = Math.Clamp(_settings.DefaultExpectedMinutes, 1, 1440),
            // CARD-0294 S1: a conflict resolver has no approval wait to skip.
            StandingAuthority = conflicted.StandingAuthority,
            AutoContinueOnWait = false,
            CommitOnSettle = CommitOnSettlePolicy.Never,
        };

        await AdmitWorkspaceAsync(task, ct);
        _store.AddTask(task);
        _store.AddTaskEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = id,
            Type = AgentTaskEventType.Created,
            ModelLevel = task.ModelLevel,
            Detail = $"Spawned by the server to resolve {conflictFiles.Count} conflicted file(s) from "
                + $"task {DelegationReportFormatter.Short(conflicted.Id)}."
                + ProjectScopeSuffix(task.ProjectId),
            At = now,
        });
        if (routing.Warning is { } routingWarning)
            AddEvent(id, AgentTaskEventType.Warning, null, routingWarning, now);
        if (routing.BlockedReason is { } blockedReason)
        {
            AddEvent(id, AgentTaskEventType.Blocked, null, blockedReason, now);
            await EnqueueBlockedParentNoteAsync(task, blockedReason, ct);
        }
        RawTokens[id] = token;
        return task;
    }

    /// <summary>
    /// CARD-2448 Review r1 D-1: the row shape <see cref="CreateMergeTaskAsync"/> writes for a land child, a Merge-role
    /// Worktree child started at a requested target base. Its MergeTargetRef names the land target, yet its branch is
    /// the resolver's unreviewed work (a rebased successor, or a merge commit already pushed to the target), so
    /// settlement never merges it back into the local target: no-change cleanup only, otherwise the branch is kept.
    /// Only the containment gate and a later reviewed land publish anything. The reply-path merge-back child is Shared
    /// and never matches. CARD-2472: the spawn always records a start ref, so a hand-made Merge Worktree child with a
    /// Target base and no start ref is not a land child.
    /// </summary>
    internal static bool IsLandResolverChild(AgentTask task) =>
        task.Role == AgentTaskRole.Merge && task.Workspace == WorkspaceMode.Worktree && task.ParentTaskId is not null
        && task.RequestedWorktreeBaseMode == RequestedWorktreeBaseMode.Target && task.WorktreeBaseRequestedRef is not null;

    /// <summary>CARD-2472: the index regeneration and the one warm build, each under its own build-slot lease.</summary>
    private const string LandResolverRegenerateIndex =
        "scripts/antiphon build-slot --label land-resolver-index -- scripts/antiphon regenerate-derived-impact-index";
    private const string LandResolverWarmBuild = "scripts/antiphon build-slot --label land-resolver-build -- dotnet build";

    /// <summary>
    /// CARD-2448 D-3: the land child goal. Neither text says the child is in the owner's checkout.
    /// CARD-2472: both regenerate the derived impact index last, build once, then push; a conflict that is not
    /// mechanical aborts, pushes nothing and ends Blocked with each such file named.
    /// </summary>
    private static string LandResolverGoalText(LandResolverGoal goal, AgentTask conflicted, string branch, string target,
        string files, string? landingRemoteBeforeSha, string startRef, string? reviewedSha, string? targetSha)
    {
        var owner = DelegationReportFormatter.Short(conflicted.Id);
        var targetAt = targetSha is null ? target : $"{target} {targetSha}";
        var abort = goal == LandResolverGoal.MergeReviewedTip ? "git merge --abort" : "git rebase --abort";
        var stop = $"""
            Mechanical conflicts are generated files, import/using order and adjacent independent hunks; resolve only
            those. If any conflict is not mechanical, run {abort}, push nothing and end Blocked, naming each such file
            and why it is not mechanical. Never guess a resolution. A failed warm build also pushes nothing and ends
            Blocked with the error.
            """;
        return goal == LandResolverGoal.MergeReviewedTip ? $"""
            Task {owner} needs its reviewed commit on {branch} merged into {targetAt}. The server's rebase
            stopped at conflicts in:
            {files}

            This is the Merge role (docs/release-gates.md, Merging the rc line into master). You are on a new
            branch started at the {target} tip {startRef}. Do not rebase, cherry-pick or amend.
            1. git merge {reviewedSha} -- resolve each conflict as the owner intended and git add it. The reviewed
               commit {reviewedSha} must stay the merge commit's second parent, unchanged (a fast-forward when it
               already contains {target}).
            2. Last, regenerate the derived impact index: {LandResolverRegenerateIndex}
               If tests/derived-impact-index.json changed, git add it into the merge commit before git commit, or,
               when the merge is already committed, commit it as one follow-up commit on this branch.
            3. One warm build of the projects the resolved files belong to: {LandResolverWarmBuild} <project>
            4. git push origin HEAD:refs/heads/{target} -- a plain fast-forward push of {target}, never forced.
               If it is refused because {target} moved, start a new branch at the new tip and repeat from step 1.
            {stop}
            Report the full pushed SHA and every resolution. The server supersedes the land request only when
            {target} contains {reviewedSha}.
            """ : $"""
            Task {owner} needs its reviewed commit rebased onto {targetAt}. The server's land operation stopped
            at conflicts in:
            {files}

            You are on a new branch started at the reviewed commit {startRef}.
            1. Rebase it onto {targetAt}, resolve each conflict as the owner intended, and continue until clean.
            2. Last, regenerate the derived impact index: {LandResolverRegenerateIndex}
               If tests/derived-impact-index.json changed, commit it on this branch.
            3. One warm build of the projects the resolved files belong to: {LandResolverWarmBuild} <project>
            4. Push ONLY the owner branch {branch} with
               git push --force-with-lease=refs/heads/{branch}:{landingRemoteBeforeSha} origin HEAD:refs/heads/{branch}
            {stop}
            Report the full pushed SHA and every resolution. Do not push or fast-forward {target}. The rebased
            branch is a new SHA: the server lands it only after a new Review and an explicit land request.
            """;
    }

    /// <summary>
    /// CARD-0527 D-7. Spawn a Commit-role child to judge and commit the settled task's leftover
    /// dirty paths through the gated endpoint. Same shape as <see cref="CreateMergeTaskAsync"/>.
    /// CARD-0644 D-9: Workspace is explicit Shared, and the directory is the settled checkout.
    /// </summary>
    internal async Task<AgentTask?> CreateCommitTaskAsync(
        AgentTask settled, string reason, IReadOnlyList<string> dirtyPaths, string? headSha,
        string? stderr, CancellationToken ct)
    {
        var siblings = await _store.CountOnRootAsync(settled.RootTaskId, ct);
        if (siblings >= _settings.MaxTasksPerRoot || settled.Depth + 1 > _settings.MaxDepth)
        {
            _logger.LogWarning(
                "Task {ShortId}: commit child not spawned — run at task/depth cap",
                DelegationReportFormatter.Short(settled.Id));
            return null;
        }

        var id = Guid.NewGuid();
        var now = UtcNow();
        var (token, tokenHash) = NewToken();
        var listed = dirtyPaths.Take(60).ToArray();
        var more = dirtyPaths.Count - listed.Length;
        var pathBlock = string.Join("\n", listed.Select(p => $"- {p}"))
            + (more > 0 ? $"\n+{more} more" : "");
        var firstLine = (settled.Result ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? settled.Title;
        var stderrBit = string.IsNullOrWhiteSpace(stderr) ? "" : $"\nGated commit stderr:\n{stderr.Trim()}\n";

        Task<ChildRouting> Legacy(PinRead pin)
        {
            var kind = ResolveAgentKind(AgentTaskKind.Worker, AgentTaskRole.Commit, null);
            var level = ResolveLevel(AgentTaskKind.Worker, AgentTaskRole.Commit, null);
            Guid? pinId = null;
            string? warning = pin.FailureType is { } failure
                ? $"Routing pin service failed ({failure}); using role policy." : null;
            if (pin.Decision is { } decision)
            {
                try
                {
                    var composed = RoutingCandidates.Compose(decision, null, null, null, null,
                        (k, l) => ResolveRoutingPair(AgentTaskKind.Worker, AgentTaskRole.Commit, k, l));
                    if (composed.Candidates.Count > 0)
                        (kind, level) = composed.Candidates[0].Pair;
                    if (composed.Walked && decision.Applied)
                        pinId = decision.Pin!.Id;
                    _routingPins!.EnforceForbiddenAliases(decision, kind, level);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    warning = $"Routing pin service failed ({ex.GetType().Name}); using role policy.";
                }
            }
            return Task.FromResult(new ChildRouting(kind, level, RoutingPinId: pinId, Warning: warning));
        }
        var routing = _routingPins is null
            ? new ChildRouting(ResolveAgentKind(AgentTaskKind.Worker, AgentTaskRole.Commit, null),
                ResolveLevel(AgentTaskKind.Worker, AgentTaskRole.Commit, null),
                Warning: "Routing pin service is not available; using role policy.")
            : await ResolveServerChildRoutingAsync(AgentTaskRole.Commit, settled.CardId, Legacy, ct);

        var task = new AgentTask
        {
            Id = id,
            RootTaskId = settled.RootTaskId,
            ParentTaskId = settled.Id,
            ParentSessionId = settled.ParentSessionId,
            Depth = settled.Depth + 1,
            Title = $"Commit: {Clamp(settled.Title, 240)}",
            Goal = $"""
                Task {DelegationReportFormatter.Short(settled.Id)} ({settled.Title}) left dirty paths.
                Report first line: {firstLine}
                Reason: {reason}
                Dirty paths:
                {pathBlock}
                {stderrBit}
                Commit only paths that are task {DelegationReportFormatter.Short(settled.Id)}'s work, judged from the report and git diff.
                Use scripts/antiphon task-commit --paths ... --message-file ... which refuses ignored paths and ignore-rule edits.
                Never git add -f, never edit .gitignore or info/exclude, never push, never touch other dirty paths.
                A refusal is reported, not worked around. Report the sha and paths, or the refusal verbatim.
                """.ReplaceLineEndings("\n"),
            Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Commit,
            ProjectId = settled.ProjectId,
            CardId = settled.CardId,
            AgentKind = routing.Kind,
            ModelLevel = routing.Level,
            RoutingPinId = routing.RoutingPinId,
            Complexity = routing.Complexity,
            Workspace = WorkspaceMode.Shared,
            WorkingDirectory = settled.WorkingDirectory,
            RepoPath = settled.RepoPath,
            Ephemeral = true,
            Status = routing.BlockedReason is null ? AgentTaskStatus.Queued : AgentTaskStatus.Blocked,
            FailureReason = routing.BlockedReason,
            ReplyTo = settled.ReplyTo,
            MaxAttempts = 2,
            CreatedAt = now,
            TokenHash = tokenHash,
            ExpectedDurationMinutes = Math.Clamp(_settings.DefaultExpectedMinutes, 1, 1440),
            StandingAuthority = settled.StandingAuthority,
            AutoContinueOnWait = false,
            CommitOnSettle = CommitOnSettlePolicy.Never,
            CommitBaselineSha = headSha,
            CommitUpstreamBaselineJson = JsonSerializer.Serialize(
                _workspaceGit is not null && settled.RepoPath is not null
                    ? await _workspaceGit.InspectUpstreamAsync(settled.RepoPath, ct)
                    : new UpstreamSnapshot(false, null, null)),
        };

        await AdmitWorkspaceAsync(task, ct);
        _store.AddTask(task);
        _store.AddTaskEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = id,
            Type = AgentTaskEventType.Created,
            ModelLevel = task.ModelLevel,
            Detail = $"Spawned by the server to commit {dirtyPaths.Count} dirty path(s) left by task "
                + $"{DelegationReportFormatter.Short(settled.Id)} ({reason}).",
            At = now,
        });
        if (routing.Warning is not null)
        {
            _store.AddTaskEvent(new AgentTaskEvent
            {
                Id = Guid.NewGuid(),
                AgentTaskId = id,
                Type = AgentTaskEventType.Warning,
                Detail = routing.Warning,
                At = now,
            });
        }

        if (routing.BlockedReason is { } blockedReason)
        {
            AddEvent(id, AgentTaskEventType.Blocked, null, blockedReason, now);
            await EnqueueBlockedParentNoteAsync(task, blockedReason, ct);
        }
        RawTokens[id] = token;
        return task;
    }

    /// <summary>
    /// End the delegate's session if it has one. Best-effort: a session the runner has already lost
    /// must not stop the caller from cancelling or requeueing the task.
    /// </summary>
    /// <returns>What to tell a person when the session was left alone because others use it, else null.</returns>
    private async Task<string?> StopDelegateAsync(AgentTask task, CancellationToken ct)
    {
        if (task.AgentSessionId is not Guid sessionId)
            return null;
        if (await FindOtherUseAsync(task, sessionId, ct) is { } use)
            return $"Session {sessionId:D} was not stopped, because {use}. To stop it, send POST /api/sessions/{sessionId:D}/kill.";

        try
        {
            await _sessions.KillAsync(sessionId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex, "Could not stop session {SessionId} for task {ShortId}",
                sessionId, DelegationReportFormatter.Short(task.Id));
        }
        return null;
    }

    /// <summary>
    /// Why a live session goes on without this task, by <see cref="TaskSessionOwnership"/>, or null when it does not. An
    /// unknown user counts as none here: these callers end the task's own attempt, whose process must not go on alone.
    /// </summary>
    private async Task<string?> FindOtherUseAsync(AgentTask task, Guid sessionId, CancellationToken ct) =>
        await _store.FindSessionUntrackedSingleOrDefaultAsync(sessionId, ct) is { } session
            && await TaskSessionOwnership.AskAsync(_store, task, session, ct) is { User: TaskSessionUser.Others } answer
                ? answer.Why : null;

    /// <summary>What <see cref="StopDelegateAsync"/> stops. A session that others use has no end to wait for.</summary>
    private async Task<Guid?> FindOwnSessionAsync(AgentTask task, CancellationToken ct) =>
        task.AgentSessionId is Guid sessionId && await FindOtherUseAsync(task, sessionId, ct) is null ? sessionId : null;

    /// <summary>
    /// Resolve the tier. The role policy is the mechanism; an explicit override wins but is recorded.
    /// A sub-orchestrator never runs below <see cref="DelegationSettings.MinOrchestratorLevel"/> —
    /// decomposition is the expensive kind of thinking, and a cheap one produces a bad tree.
    /// </summary>
    public AgentModelLevel ResolveLevel(AgentTaskKind kind, AgentTaskRole role, AgentModelLevel? explicitLevel)
    {
        var configured = _settings.RolePolicy.TryGetValue(role.ToString(), out var policy);
        var level = explicitLevel ?? (configured ? policy!.Level : _settings.DefaultLevel);

        // CARD-1234: refused before the orchestrator floor can mask it
        // (RolePolicyInvalidValuesCreateTests.an_orchestrator_refuses_an_undefined_policy_level_instead_of_clamping_it_to_the_floor).
        if (explicitLevel is null && !Enum.IsDefined(level))
        {
            var key = configured ? $"Delegation:RolePolicy:{role}:Level" : "Delegation:DefaultLevel";
            var error = $"{key} is {level}, which is not a model level. The {role} task was not created; "
                + "fix the configuration and restart the server.";
            throw new ValidationException("RolePolicy", error, RolePolicyLevelInvalidCode,
                $"{RolePolicyLevelInvalidCode}: {error}");
        }

        // Frontier = 0 and Low = 3, so "at least" is a numeric MINIMUM on the enum value.
        if (kind == AgentTaskKind.Orchestrator && (int)level > (int)_settings.MinOrchestratorLevel)
            level = _settings.MinOrchestratorLevel;

        return level;
    }

    /// <summary>
    /// Kinds a delegated task may run on TODAY (CARD-0084 S2). Deliberately an allowlist and not a
    /// capability query: what a delegate needs of its program — a model argument, permission bypass,
    /// structured activity to compute working/idle from, and a channel for the instruction bundle —
    /// is exactly the contract CARD-0083 is designing. This one method is what CARD-0083 replaces;
    /// until then a kind is on the list because it has been measured, not because it exists.
    /// </summary>
    public static readonly IReadOnlyList<AgentKind> DelegatableKinds =
        DelegationAgentKinds.DelegatableKinds;

    /// <summary>422 code: the role policy or <c>DefaultLevel</c> names an undefined model level (CARD-1234).</summary>
    public const string RolePolicyLevelInvalidCode = "role_policy_level_invalid";

    /// <summary>422 code: the role policy names a kind outside <see cref="DelegatableKinds"/> (CARD-1234).</summary>
    public const string RolePolicyKindUnsupportedCode = "role_policy_kind_unsupported";

    /// <summary>
    /// Resolve WHICH AGENT PROGRAM runs the task: an explicit request wins, else the role policy's
    /// <c>Kind</c> (unset everywhere as shipped), else ClaudeCode. The mirror of
    /// <see cref="ResolveLevel"/>, and the same shape of decision.
    ///
    /// <para>Two refusals, both loud. A kind outside <see cref="DelegatableKinds"/> is rejected with
    /// its reason — nothing has been exercised on OpenCode/Raw as a DELEGATE, and quietly
    /// substituting Claude for what the caller asked for is worse than failing. And an orchestrator
    /// is ClaudeCode only: its contract (the PreToolUse deny hook, delegate command usage, the check
    /// interpreter) has only ever run on Claude, so Grok and Codex are WORKER kinds. Unlike the tier
    /// floor, which silently clamps, an EXPLICIT orchestrator kind is rejected rather than
    /// reinterpreted — a caller who typed it deserves to know it did not happen.</para>
    /// </summary>
    public AgentKind ResolveAgentKind(AgentTaskKind kind, AgentTaskRole role, AgentKind? explicitKind)
    {
        var fromPolicy = _settings.RolePolicy.TryGetValue(role.ToString(), out var policy) ? policy.Kind : null;
        var resolved = explicitKind ?? fromPolicy ?? AgentKind.ClaudeCode;
        var explicitlyAsked = explicitKind is not null;

        if (!DelegatableKinds.Contains(resolved))
        {
            var source = explicitlyAsked
                ? "is not a delegate kind"
                : $"is configured as the '{role}' role's kind, but is not a delegate kind";
            var error = $"{resolved} {source}. Delegated work runs on "
                + $"{string.Join(" or ", DelegatableKinds)} (CARD-0084, CARD-0099); the others have never been "
                + "exercised as delegates and CARD-0083 replaces this allowlist with a capability "
                + "contract that can answer for them.";
            if (explicitlyAsked)
                throw new ValidationException(nameof(CreateAgentTaskRequest.AgentKind), error);

            // CARD-1234 (RolePolicyInvalidValuesCreateTests policy-kind rows).
            throw new ValidationException(nameof(CreateAgentTaskRequest.AgentKind), error,
                RolePolicyKindUnsupportedCode, $"{RolePolicyKindUnsupportedCode}: {error}");
        }

        if (kind == AgentTaskKind.Orchestrator && resolved != AgentKind.ClaudeCode)
        {
            if (explicitlyAsked)
            {
                throw new ValidationException(
                    nameof(CreateAgentTaskRequest.AgentKind),
                    $"An orchestrator cannot run on {resolved}. Its contract — the PreToolUse deny "
                    + "hook, the delegate command, the check interpreter — has only ever been exercised on "
                    + $"{AgentKind.ClaudeCode}, so {resolved} is a WORKER kind for now (CARD-0084). "
                    + "Delegate the workers on it and keep the orchestrator on Claude.");
            }

            // Policy-derived: promoting a role in config must not silently make orchestrators
            // unrunnable, so it clamps the way the tier floor does.
            resolved = AgentKind.ClaudeCode;
        }

        return resolved;
    }

    /// <summary>Project a loaded task to its DTO. <paramref name="family"/> is the whole run — it
    /// carries the subtree cost rollup, which a single row cannot answer.</summary>
    public async Task<AgentTaskSummaryDto> GetSummaryAsync(
        AgentTask task, IReadOnlyList<AgentTask> family, CancellationToken ct = default) =>
        await ToSummaryAsync(task, family, await LoadScopeLabelsAsync([task], scope: null, ct), ct);

    /// <summary>The DTO for one task, re-reading its run for the cost rollup.</summary>
    private async Task<AgentTaskSummaryDto> SummaryOfAsync(AgentTask task, CancellationToken ct)
    {
        var family = await _store.ListByRootAsync(task.RootTaskId, ct);
        return await ToSummaryAsync(task, family, await LoadScopeLabelsAsync([task], scope: null, ct), ct);
    }

    internal static bool IsSettled(AgentTaskStatus status) =>
        status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled;

    private static bool SharesRepoWith(AgentTask? parent, string? repoPath) =>
        parent is not null
        && repoPath is not null
        // The parent's WORKTREE counts as its repo: a child created inside it resolves the
        // worktree path as its toplevel, and worktrees share refs with the main checkout — so
        // targeting the parent's branch from there works exactly as it does from the repo.
        && ((parent.RepoPath is not null && DelegationWorkspaceResolver.IsWithinRoot(repoPath, parent.RepoPath))
            || (parent.WorktreePath is not null && DelegationWorkspaceResolver.IsWithinRoot(repoPath, parent.WorktreePath)));

    /// <summary>
    /// CARD-0515. Two batch lookups for the page: card ids joined to boards and projects, then
    /// stored project ids. Empty id sets skip their query (0..2), never a per-row round-trip.
    /// Paths are not consulted.
    /// </summary>
    private async Task<AgentTaskScopeLabels> LoadScopeLabelsAsync(
        IReadOnlyCollection<AgentTask> tasks,
        AgentTaskScopeRequest? scope,
        CancellationToken ct)
    {
        var cardIds = tasks.Where(t => t.CardId is not null).Select(t => t.CardId!.Value).Distinct().ToList();
        var projectIds = tasks.Where(t => t.ProjectId is not null).Select(t => t.ProjectId!.Value).ToList();
        if (scope?.ProjectId is Guid requestedProject)
            projectIds.Add(requestedProject);
        projectIds = projectIds.Distinct().ToList();

        var cardIdentifiers = new Dictionary<Guid, string>();
        var cardBindings = new Dictionary<Guid, AgentTaskCardScopeBinding>();
        var boards = new Dictionary<Guid, AgentTaskBoardScopeBinding>();

        if (cardIds.Count > 0)
        {
            var cardRows = await _store.ListCardScopeRowsAsync(cardIds, ct);
            foreach (var row in cardRows)
            {
                cardIdentifiers[row.Id] = row.Identifier;
                var binding = new AgentTaskCardScopeBinding(
                    row.BoardId, row.BoardName, row.ProjectId, row.ProjectName);
                cardBindings[row.Id] = binding;
                boards[row.BoardId] = new AgentTaskBoardScopeBinding(
                    row.BoardId, row.BoardName, row.ProjectId, row.ProjectName);
            }
        }

        if (scope?.BoardId is Guid requestedBoard && !boards.ContainsKey(requestedBoard))
        {
            var extra = await _store.FindBoardScopeRowAsync(requestedBoard, ct);
            if (extra is not null)
            {
                boards[extra.Id] = new AgentTaskBoardScopeBinding(
                    extra.Id, extra.Name, extra.ProjectId, extra.ProjectName);
                if (!projectIds.Contains(extra.ProjectId))
                    projectIds.Add(extra.ProjectId);
            }
        }

        var projects = new Dictionary<Guid, string>();
        if (projectIds.Count > 0)
        {
            var projectRows = await _store.ListProjectNamesAsync(projectIds, ct);
            foreach (var row in projectRows)
                projects[row.Id] = row.Name;
        }

        return new AgentTaskScopeLabels
        {
            CardIdentifiers = cardIdentifiers,
            CardBindings = cardBindings,
            Projects = projects,
            Boards = boards,
        };
    }

    /// <summary>
    /// CARD-1009. One read for every session the projected rows name. A missing row or a null
    /// column stays null so the chip falls back to the current tier alias.
    /// </summary>
    private async Task<Dictionary<Guid, string?>> LoadEffectiveModelIdsAsync(
        IEnumerable<AgentTask> tasks, CancellationToken ct)
    {
        var ids = new List<Guid>();
        foreach (var task in tasks)
        {
            if (task.AgentSessionId is Guid sessionId && !ids.Contains(sessionId))
                ids.Add(sessionId);
        }

        if (ids.Count == 0)
            return new Dictionary<Guid, string?>();

        var rows = await _store.ListEffectiveModelsAsync(ids, ct);
        var models = new Dictionary<Guid, string?>(rows.Count);
        foreach (var row in rows)
            models[row.Id] = row.EffectiveModelId;
        return models;
    }

    private static string? RecordedEffectiveModel(AgentTask task, IReadOnlyDictionary<Guid, string?> models) =>
        task.AgentSessionId is Guid sessionId && models.TryGetValue(sessionId, out var model) ? model : null;

    private async Task<AgentTaskSummaryDto> ToSummaryAsync(
        AgentTask task,
        IReadOnlyList<AgentTask> family,
        AgentTaskScopeLabels labels,
        CancellationToken ct)
    {
        var models = await LoadEffectiveModelIdsAsync([task], ct);
        return ToSummary(task, AgentTaskCostWalk.Rollup(family), labels, RecordedEffectiveModel(task, models));
    }

    internal static AgentTaskSummaryDto ToSummary(
        AgentTask task,
        IReadOnlyDictionary<Guid, AgentTaskSubtreeFigures> rollup,
        AgentTaskScopeLabels labels,
        string? effectiveModelId = null)
    {
        // ListAsync rolls the whole candidate family up once. A missing id is the task's own cost.
        // The caller's row wins when it is a different instance from the family copy, the same
        // adjustment Calculate applies.
        if (!rollup.TryGetValue(task.Id, out var figures))
            figures = new AgentTaskSubtreeFigures(task.CostUsd, 0, task.CostUsd);
        var subtreeCost = figures.SubtreeCostUsd + (task.CostUsd - figures.StoredCostUsd);
        var childCount = figures.ChildCount;

        var resolved = AgentTaskScope.Resolve(task, labels);
        return new AgentTaskSummaryDto(
            task.Id, task.RootTaskId, task.ParentTaskId, task.Depth, task.Title, task.Kind, task.Role,
            task.AgentKind,
            task.ModelLevel, task.EscalatedFrom, task.Status, task.Workspace, task.WorkingDirectory,
            task.RepoPath, task.WorktreePath, task.WorktreeBranch, task.Scope, task.ObservedScope,
            task.AgentId,
            // Snapshotted at dispatch — survives the ephemeral agent row's deletion on settle.
            task.AgentName,
            task.AgentSessionId, task.Attempt,
            task.CreatedAt, task.DispatchedAt, task.CompletedAt, task.ReadAt,
            task.DeliverablePath, task.DeliverableRef, task.RecoveredAt,
            task.TokensIn, task.CacheReadTokens, task.CacheCreationTokens, task.TokensOut,
            task.CostUsd, task.CostPricingVersion, subtreeCost, childCount,
            task.ExpectedDurationMinutes, task.NextCheckAt, task.CheckCount,
            task.LandRequestedAt, task.LandStartedAt, task.LandAttempt,
            task.CardId,
            task.CardId is Guid cardId && labels.CardIdentifiers.TryGetValue(cardId, out var identifier)
                    ? identifier
                    : null,
            task.ReportEvidence,
            task.Complexity,
            task.RepliedAt,
            resolved.ProjectId,
            resolved.ProjectName,
            resolved.BoardId,
            resolved.BoardName,
            resolved.Source,
            task.RequiredPlatform,
            RunnerRequestIntent.DisplayRunnerId(task.RunnerId),
            task.RequirementSource,
            task.ObservedPlatform,
            task.RunnerDefaultsRevision,
            task.RunnerSelectionSource,
            EffectiveModelId: effectiveModelId,
            RequestedModelAlias: task.RequestedModelAlias)
        {
            OwnerLogin = task.OwnerLogin,
            UndeliveredRefinements = task.Status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Blocked
                ? TaskProgressJson.UndeliveredRefinements(task.CompletionProgressEvidenceJson, task.Attempt)?.Count : null,
        };
    }

    private static string FormatComplexityCreatedDetail(ComplexityRoutingService.Walk walk)
    {
        var index = 0;
        for (var i = 0; i < walk.Outcomes.Count; i++)
        {
            if (walk.Outcomes[i].Outcome == "chosen")
            {
                index = i + 1;
                break;
            }
        }

        var skipped = walk.SkippedWarning();
        var pinSource = walk.Source.StartsWith("pin:", StringComparison.Ordinal)
            || walk.Source.StartsWith("pin+chain:", StringComparison.Ordinal);
        if (pinSource)
        {
            if (walk.Chosen is { } pinChosen)
            {
                return $" candidate {index}/{walk.Outcomes.Count} {pinChosen.Alias}"
                    + (skipped.Length > 0 ? $"; {skipped}" : string.Empty);
            }

            return " exhausted";
        }

        // chain= names the cell that answered: Plan/Hard, Hard (any-role), or config.
        var chain = walk.ChainRole is null
            && string.Equals(walk.ChainSource, "config", StringComparison.Ordinal)
            ? "config"
            : walk.CellLabel;

        if (walk.Chosen is { } chosen)
        {
            return $" complexity={walk.Complexity} chain={chain} candidate {index}/{walk.Outcomes.Count} {chosen.Alias}"
                + (skipped.Length > 0 ? $"; {skipped}" : string.Empty);
        }

        return $" complexity={walk.Complexity} exhausted";
    }

    private RoutingCandidates.Candidate ResolveRoutingPair(
        AgentTaskKind kind, AgentTaskRole role, AgentKind? agentKind, AgentModelLevel? modelLevel)
    {
        if (_complexityRouting is not null)
            return _complexityRouting.ResolveAgainstRolePolicy(kind, role, agentKind, modelLevel);

        var resolvedKind = ResolveAgentKind(kind, role, agentKind);
        var resolvedLevel = ResolveLevel(kind, role, modelLevel);
        return new RoutingCandidates.Candidate(
            resolvedKind,
            resolvedLevel,
            ModelLevelAliases.For(resolvedKind, resolvedLevel),
            RoutingCandidates.OriginRolePolicy);
    }

    /// <summary>Internal so the attention projection rolls up subtree spend the SAME way the board
    /// does — two answers to "what has this run cost" would eventually differ.</summary>
    internal static bool IsDescendantOf(AgentTask candidate, Guid ancestorId, IReadOnlyList<AgentTask> family) =>
        IsDescendantOf(candidate, ancestorId, AgentTaskCostWalk.IndexById(family), family.Count);

    internal static bool IsDescendantOf(
        AgentTask candidate,
        Guid ancestorId,
        IReadOnlyDictionary<Guid, AgentTask> byId,
        int familyCount)
    {
        var seen = 0;
        var current = candidate;
        while (current.ParentTaskId is { } parentId)
        {
            if (parentId == ancestorId)
                return true;
            // A cycle can't happen through the API, but a hand-edited row shouldn't hang the server.
            if (++seen > familyCount)
                return false;
            if (!byId.TryGetValue(parentId, out var next))
                return false;
            current = next;
        }

        return false;
    }

    private async Task RegisterCreateRefusalWaitAsync(
        Caller caller,
        AgentKind requestedKind,
        string alias,
        CreateAgentTaskRequest request,
        ModelDisabledException ex,
        CancellationToken ct)
    {
        if (_capacityRecovery is null || caller.CapabilityId is not null || caller.SessionId is not { } sessionId)
            return;

        var session = await _store.FindSessionUntrackedAsync(sessionId, ct);
        if (session is null)
            return;

        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(
                $"{requestedKind}:{alias}:{request.Role}:{request.Goal}")));
        var callerKind = caller.Task?.AgentKind ?? session.AgentKind;
        await _capacityRecovery.EnsureWaitOnAsync(_store.CapacityRecovery, new CapacityWaitRegistration
        {
            ConsumerKey = $"refusal:{sessionId:N}:{digest}",
            ConsumerKind = CapacityWaitConsumerKind.CreateRefusal,
            ExecutionKind = callerKind,
            RequestedKind = requestedKind,
            RequestedAlias = alias,
            SessionId = sessionId,
            HoldId = ex.Hold.Id,
            HoldRevision = ex.Hold.Revision,
            RefusalDigest = digest,
            BlockedAt = UtcNow(),
        }, ct);
        await _store.SaveAsync(ct);
    }

    /// <summary>
    /// Canonical explicit alias, or null when the caller omitted one. Unknown text, <c>*</c>,
    /// and a slug the resolved kind does not delegate are 422. A standing model that normalizes
    /// to a different alias is 422.
    /// </summary>
    private static string? ExplicitDelegatableAlias(AgentKind kind, string? raw, string? standingModelId)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var normalized = ModelAlias.Normalize(kind, raw);
        var known = ModelAlias.DelegatableAliases
            .Where(entry => entry.Kind == kind)
            .Select(entry => entry.Alias)
            .ToArray();
        if (normalized is null
            || normalized == ModelAlias.KindWide
            || Array.IndexOf(known, normalized) < 0)
        {
            throw new ValidationException(
                "model",
                $"'{raw.Trim()}' is not a delegatable alias for {kind}. Known: {string.Join(", ", known)}.",
                "model_alias_unknown");
        }

        if (!string.IsNullOrWhiteSpace(standingModelId)
            && ModelAlias.Normalize(kind, standingModelId) is { } standing
            && !string.Equals(standing, normalized, StringComparison.Ordinal))
        {
            throw new ValidationException(
                "model",
                $"explicit alias '{normalized}' conflicts with standing model '{standing}'.",
                "model_alias_conflict");
        }

        return normalized;
    }

    private static string BuildTitle(CreateAgentTaskRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.Title))
            return Clamp(request.Title.Trim(), 300);

        return FallbackTitle(request.Goal);
    }

    /// <summary>
    /// The Goal-first-line fallback stored when create is given no Title (CARD-0352 S3).
    /// Diagnose compares the live title to this to know whether something else already renamed it.
    /// </summary>
    internal static string FallbackTitle(string goal)
    {
        var firstLine = goal.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.Trim() ?? "Delegated task";
        return Clamp(firstLine, 300);
    }

    private bool ShouldQueueTitleDiagnosis(CreateAgentTaskRequest request, string storedTitle) =>
        _diagnoseQueue is not null
        && _settings.DiagnoseEnabled
        && _settings.DiagnoseTitleEnabled
        && string.IsNullOrWhiteSpace(request.Title)
        && !AgentTaskRoles.IsSpecialist(request.Role)
        && storedTitle.Length > _settings.DiagnoseTitleMinFallbackChars;

    private static string Clamp(string value, int max) =>
        value.Length <= max ? value : value[..(max - 1)] + "…";

    /// <summary>
    /// CARD-0256. A Worktree task's <c>-Dir</c> is the source repository; Antiphon creates the
    /// worktree at dispatch. The 422 still enforces <c>AllowedRoots</c> — this only names the
    /// valid shape so a caller who pointed <c>-Dir</c> at the worktree path itself can recover.
    /// </summary>
    internal const string WorktreeSourceRepositoryGuidance =
        " A Worktree task takes the source repository as --dir (or inherits it), and Antiphon "
        + "creates a new worktree at dispatch. Use --dir <repo> --worktree rather than pointing "
        + "--dir at the worktree path itself.";

    private static string AugmentWorktreeRejection(CreateAgentTaskRequest request, string message)
    {
        if (request.Workspace == WorkspaceMode.Worktree
            && !string.IsNullOrWhiteSpace(request.WorkingDirectory))
            return message + WorktreeSourceRepositoryGuidance;
        return message;
    }

    /// <summary>
    /// CARD-0324: 409 <c>provider_sign_in_required</c> for a registry-Grok create/retry
    /// whose store is Absent/Empty. Standing-profile Grok and API-key launches skip.
    /// </summary>
    private async Task RefuseUnauthenticatedGrokAsync(
        AgentKind agentKind,
        Guid? agentId,
        IReadOnlyDictionary<string, string>? launchEnvOverride,
        IReadOnlyDictionary<string, string>? inheritedEnv,
        bool allowUnauthenticated,
        string? runnerId,
        CancellationToken ct)
    {
        var settings = _registrySettings;
        if (allowUnauthenticated
            || agentKind != AgentKind.Grok
            || settings is not { GrokCredentialProbeEnabled: true })
            return;

        // CARD-0647. A runner-bound task authenticates against the runner's GROK_HOME, never
        // the desktop store. An answer that cannot tell admits; only LoggedIn false refuses.
        if (!string.IsNullOrWhiteSpace(runnerId))
        {
            if (_runners is null)
            {
                _logger.LogWarning(
                    "Grok credential probe skipped for runner {RunnerId}: no session-runner directory",
                    runnerId);
                return;
            }

            RunnerProviderAuthDto? answer;
            try
            {
                answer = await _runners.Resolve(runnerId).GetProviderAuthAsync("grok", ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Grok credential probe unavailable for runner {RunnerId}", runnerId);
                return;
            }

            if (answer?.LoggedIn == false)
                throw new ProviderSignInRequiredException(_phoneHome?.ChildGrokHomeFor(runnerId) ?? "/state/grok", runnerId);
            return;
        }

        if (agentId is Guid pinnedId)
        {
            var pinned = await _store.FindAgentPoolProfileAsync(pinnedId, ct);
            if (pinned is { } profile && !profile.IsPoolDelegate && profile.TuiProfileId is not null)
                return;
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (settings.Definitions.TryGetValue("grok", out var def))
        {
            foreach (var (key, value) in def.Env)
                env[key] = value;
        }

        if (inheritedEnv is not null)
        {
            foreach (var (key, value) in inheritedEnv)
                env[key] = value;
        }

        if (launchEnvOverride is not null)
        {
            foreach (var (key, value) in launchEnvOverride)
                env[key] = value;
        }

        var grokHome = GrokCredentialStore.ResolveGrokHome(env);
        var finding = GrokCredentialStore.Inspect(grokHome, env);
        if (GrokCredentialStore.IsLaunchBlocking(finding))
            throw new ProviderSignInRequiredException(grokHome);
    }

    /// <summary>
    /// CARD-0660 D-9: the bound on the create/retry question to a runner, the same five seconds the
    /// dispatcher allows before its claim. A runner that does not answer in time is "unknown".
    /// </summary>
    private static readonly TimeSpan RunnerSignInProbeBudget = TimeSpan.FromSeconds(5);

    /// <summary>
    /// CARD-0660 D-9: 409 <c>provider_sign_in_required</c> for a runner-bound create/retry of a kind
    /// with a runner sign-in preflight (<see cref="IAgentKindIntegration.RunnerAuthProvider"/>; Codex)
    /// whose runner reports no login. Only the selected runner is asked, only a definite
    /// provider-attributed "no" refuses, and a desktop task is never probed: no desktop store
    /// stands in for the runner's. Unknown, unavailable and timed-out answers admit (the
    /// runner launch backstop remains); the caller's own cancellation propagates. Placement is
    /// already decided when this runs, so <paramref name="runnerId"/> is the runner the task is
    /// stored with, and that runner's own entry says whether to ask and which home to name (CARD-0744).
    /// </summary>
    private async Task RefuseUnauthenticatedRunnerSignInAsync(
        AgentKind agentKind,
        bool allowUnauthenticated,
        string? runnerId,
        CancellationToken ct)
    {
        var integration = _kindIntegrations.For(agentKind);
        if (allowUnauthenticated
            || integration.RunnerAuthProvider is not { } provider
            || string.IsNullOrWhiteSpace(runnerId)
            || _phoneHome?.RunnerEntryFor(runnerId) is not { } entry
            || !integration.RunnerAuthProbeEnabled(entry))
            return;

        if (_runners is null)
        {
            _logger.LogWarning(
                "{AgentKind} credential probe skipped for runner {RunnerId}: no session-runner directory",
                agentKind, runnerId);
            return;
        }

        RunnerProviderAuthDto? answer;
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            budget.CancelAfter(RunnerSignInProbeBudget);
            try
            {
                answer = await _runners.Resolve(runnerId).GetProviderAuthAsync(provider, budget.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "{AgentKind} credential probe unavailable for runner {RunnerId}", agentKind, runnerId);
                return;
            }
        }

        if (answer is { LoggedIn: false }
            && string.Equals(answer.Provider, provider, StringComparison.OrdinalIgnoreCase)
            && integration.RunnerSignInRequired(entry, runnerId) is { } refusal)
            throw refusal;
    }

    private async Task<AgentTask?> FindLaunchFailureRepeatAsync(
        Guid? cardId,
        string goal,
        AgentTaskKind kind,
        AgentTaskRole role,
        AgentKind agentKind,
        CancellationToken ct)
    {
        var trimmed = goal.Trim();
        var matches = await _store.ListLaunchFailureMatchesAsync(trimmed, kind, role, agentKind, ct);
        return matches.FirstOrDefault(t => t.CardId == cardId);
    }

    private static string RepeatBlockReason(AgentTask prior, AgentKind kind) =>
        $"Repeat of task {DelegationReportFormatter.Short(prior.Id)} "
        + $"({prior.FailureCode}) is blocked; no {kind} process or "
        + "worktree was started.";

    private async Task BlockRepeatAsync(AgentTask task, AgentTask prior, CancellationToken ct)
    {
        var now = UtcNow();
        var reason = RepeatBlockReason(prior, task.AgentKind);
        task.Status = AgentTaskStatus.Blocked;
        task.FailureReason = reason;
        task.AgentSessionId = null;
        task.ConcurrencyToken = Guid.NewGuid();
        AddEvent(task.Id, AgentTaskEventType.Blocked, null, reason, now);
        await EnqueueBlockedParentNoteAsync(task, reason, ct);
        await _store.SaveAsync(ct);
        await _eventBus.PublishToAllAsync(
            "AgentTaskChanged", new { taskId = task.Id, rootId = task.RootTaskId }, ct);
        _logger.LogWarning(
            "Task {ShortId} blocked as a launch-failure repeat of {PriorShortId} ({FailureCode})",
            DelegationReportFormatter.Short(task.Id), DelegationReportFormatter.Short(prior.Id),
            prior.FailureCode);
    }

    internal async Task EnqueueBlockedParentNoteAsync(AgentTask task, string reason, CancellationToken ct)
    {
        if (task.ParentSessionId is not Guid parentSession)
            return;
        if (!await _store.SessionExistsAsync(parentSession, ct))
            return;

        var note = DelegationReportFormatter.BuildCompletionNote(task, _settings, reason,
            land: await LandCompletionFacts.LoadAsync(_store.LandCompletion, task, ct));
        var nextSequence = await _store.NextQueuedSequenceAsync(parentSession, ct);
        _store.AddQueuedMessage(new SessionQueuedMessage
        {
            Id = Guid.NewGuid(),
            AgentSessionId = parentSession,
            Body = note.Body,
            Status = QueuedMessageStatus.Pending,
            Sequence = nextSequence,
            Origin = QueuedMessageOrigin.Delegation,
            SourceTaskId = task.Id,
            ContentDigest = DelegationNoteDigest.Compute(reason),
            NoteHeader = note.Header,
            CreatedAt = UtcNow(),
        });
    }

    private async Task RecordRejectionAsync(AgentTask task, string detail, CancellationToken ct)
    {
        AddEvent(task.Id, AgentTaskEventType.Rejected, null, detail, UtcNow());
        await _store.SaveAsync(ct);
        _logger.LogWarning("Delegation rejected for task {ShortId}: {Detail}",
            DelegationReportFormatter.Short(task.Id), detail);
    }

    /// <summary>
    /// The area names this task declared that its repo's <c>antiphon.areas.json</c> does not know,
    /// as one sentence naming the known list — or null when everything resolved (CARD-0063 D1).
    /// </summary>
    private string? UnknownAreaWarning(AgentTask task)
    {
        if (_areas is null || string.IsNullOrWhiteSpace(task.Scope))
            return null;

        var map = _areas.Load(task.RepoPath);
        var unknown = ScopeResolver.Resolve(task.Scope, map).UnknownAreaNames;
        if (unknown.Count == 0)
            return null;

        var known = map.Count == 0
            ? "this repo declares no areas (no antiphon.areas.json)"
            : "known areas: " + string.Join(", ", map.Names);
        return $"Scope names no area this repo knows: {string.Join(", ", unknown)} "
            + $"— kept as a label, matched exactly against other tasks using it ({known}).";
    }

    /// <summary>
    /// Running tasks in this task's repo whose areas it touches, and what each one will cost it
    /// (CARD-0063 S3). Answered at CREATE time because that is the one moment the caller can still
    /// change its mind: the dispatcher's own verdict is 5 seconds and one queue away, and by then
    /// nobody is reading.
    ///
    /// <para>Mirrors the tick's arms exactly — the pair-weighted policy, D3's undeclared shared
    /// writers, ReadOnly and specialists outside the lease — so the answer here and the event the task
    /// earns cannot disagree. Never throws: an overlap listing that broke a create would be a
    /// bookkeeping field refusing a launch.</para>
    /// </summary>
    private async Task<IReadOnlyList<ScopeOverlapDto>?> FindScopeOverlapsAsync(
        AgentTask task, CancellationToken ct, bool refuseOnError = false)
    {
        if (task.Workspace == WorkspaceMode.ReadOnly || AgentTaskRoles.IsSpecialist(task.Role))
            return null;

        try
        {
            var key = ScopeResolver.KeyFor(task.RepoPath, task.WorkingDirectory);
            var map = _areas?.Load(task.RepoPath) ?? AreaMap.Empty;
            var scope = ScopeResolver.Resolve(task.Scope, map);

            var running = await _store.ListRunningWritersAsync(task.Id, ct);

            var overlaps = new List<ScopeOverlapDto>();
            foreach (var other in running)
            {
                if (!string.Equals(
                        DelegationWorkspaceResolver.NormalizeSeparators(
                            ScopeResolver.KeyFor(other.RepoPath, other.WorkingDirectory)),
                        DelegationWorkspaceResolver.NormalizeSeparators(key),
                        StringComparison.OrdinalIgnoreCase))
                    continue;

                var intersection = ScopeResolver.Intersect(
                    ScopeResolver.Resolve(other.Scope, map), scope);
                ScopeOverlapPolicy policy;
                string? areas;
                if (intersection.Any)
                {
                    policy = ScopeResolver.PolicyFor(task.Workspace, other.Workspace, intersection.AllAllow);
                    areas = intersection.Describe();
                }
                else if (_settings.SerialiseSharedWriters
                    && task.Workspace == WorkspaceMode.Shared
                    && other.Workspace == WorkspaceMode.Shared)
                {
                    policy = ScopeOverlapPolicy.Serialise;
                    areas = null;
                }
                else
                {
                    continue;
                }

                if (policy == ScopeOverlapPolicy.Allow)
                    continue;

                overlaps.Add(new ScopeOverlapDto(
                    other.Id,
                    DelegationReportFormatter.Short(other.Id),
                    other.Title,
                    other.Workspace,
                    other.WorktreeBranch,
                    policy == ScopeOverlapPolicy.Serialise ? "serialise" : "warn",
                    areas));
            }

            return overlaps.Count == 0 ? null : overlaps;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !refuseOnError)
        {
            _logger.LogWarning(ex, "Could not compute scope overlaps for task {ShortId}.",
                DelegationReportFormatter.Short(task.Id));
            return null;
        }
    }

    /// <summary>The declared areas of the repo a directory belongs to, for the areas endpoint.</summary>
    public async Task<AreaMapDto> ListAreasAsync(string? directory, Caller caller, CancellationToken ct)
    {
        var target = string.IsNullOrWhiteSpace(directory) ? caller.WorkingDirectory : directory.Trim();
        if (string.IsNullOrWhiteSpace(target))
            return new AreaMapDto(string.Empty, null, []);

        ct.ThrowIfCancellationRequested();
        var repoPath = Directory.Exists(target)
            ? await _workspace.GetRepoToplevelAsync(target, ct) ?? target
            : target;
        var map = _areas?.Load(repoPath) ?? AreaMap.Empty;
        return new AreaMapDto(
            repoPath,
            map.SourcePath,
            map.Areas
                .Select(a => new AreaDto(
                    a.Name, a.Paths, a.Weight == AreaWeight.Allow ? "allow" : "serialise"))
                .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToList());
    }

    /// <param name="walledSession">CARD-2806: the session a usage wall ended. The next dispatch waits for its end, until
    /// a Retried event names it too: then the operator accepted that it may still run.</param>
    private AgentTaskEvent AddEvent(Guid taskId, AgentTaskEventType type, AgentModelLevel? level, string detail, DateTime at,
        Guid? walledSession = null)
    {
        var taskEvent = new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = taskId,
            AgentSessionId = walledSession,
            Type = type,
            ModelLevel = level,
            Detail = Clamp(detail, 4000),
            At = at,
        };
        _store.AddTaskEvent(taskEvent);
        return taskEvent;
    }

    internal static (string Token, string Hash) NewToken()
    {
        var raw = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        return (raw, HashToken(raw));
    }

    /// <summary>The stored form of a task token (<see cref="AgentTaskTokens.Hash"/>).</summary>
    internal static string HashToken(string token) => AgentTaskTokens.Hash(token);

    private async Task AdmitWorkspaceAsync(AgentTask task, CancellationToken ct,
        WorkspaceAdmissionWaitPolicy admissionWait = WorkspaceAdmissionWaitPolicy.Background)
    {
        if (_workspaceUse is null) return;
        var path = task.WorktreePath ?? task.WorkingDirectory;
        if (string.IsNullOrWhiteSpace(path)) return;
        await _workspaceUse.RequireConsumerAsync(new WorkspaceReservationCommand(
            WorkspaceReservationKey.ForTask(task.WorktreePath, task.WorkingDirectory, task.WorktreeBranch, task.RepoPath),
            WorkspaceReservationKind.Launch, task.Id), ct, admissionWait);
        await _workspaceUse.InvalidateReleaseAsync(task.Id, ct);
    }

    private DateTime UtcNow() => _timeProvider.GetUtcNow().UtcDateTime;
}
