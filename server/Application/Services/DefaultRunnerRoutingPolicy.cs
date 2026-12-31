using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>The resolved create shape the default is decided on (after pins, walks and workspace).</summary>
public sealed record DefaultRunnerShape(
    WorkspaceMode Workspace,
    AgentKind Kind,
    AgentTaskKind TaskKind,
    AgentTaskRole Role,
    bool ExistingProcess,
    bool SourceLanding);

/// <summary>
/// One create-time placement decision. <see cref="AuditSegment"/> is the bounded, deterministic
/// Created-event text; <see cref="Warn"/> is set only when an otherwise eligible automatic request
/// fell back because the configured runner could not take it.
/// </summary>
public sealed record DefaultRunnerDecision(
    string? SelectedRunnerId,
    string Source,
    string Requested,
    string? DefaultRunnerId,
    string Reason,
    bool Warn)
{
    public string AuditSegment =>
        $"runner source={Source} requested={Requested} default={DefaultRunnerId ?? "unset"} "
        + $"selected={SelectedRunnerId ?? PhoneHomeProtocol.LocalRunnerId} reason={Reason}";

    public string? Warning => Warn
        ? $"Default runner '{DefaultRunnerId}' was not used ({Reason}); this task runs on the desktop. "
          + "Pass --runner to require a runner, or --runner local to choose the desktop explicitly."
        : null;
}

/// <summary>
/// CARD-0659 D-2/D-3. Chooses the execution host for a fresh delegated task whose create request
/// named none. It is a create-time decision only: it reads configuration and the runner
/// directory's synchronous dispatch-eligibility answer (lease + recovery), never inventory,
/// provider login, capacity or a health probe, and it never changes model, tier, pins or workspace.
/// </summary>
public sealed class DefaultRunnerRoutingPolicy
{
    public const string ReasonEligible = "eligible";
    public const string ReasonRequested = "requested";
    public const string ReasonLocalRequested = "local_requested";
    public const string ReasonExistingProcess = "existing_process";
    public const string ReasonWorkspaceNotWorktree = "workspace_not_worktree";
    public const string ReasonKindNotSupported = "kind_not_supported";
    public const string ReasonSourceLandingNotSupported = "source_landing_not_supported";
    public const string ReasonNotEnabled = "default_runner_not_enabled";
    public const string ReasonTasksDisabled = "runner_tasks_disabled";
    public const string ReasonDirectoryUnavailable = "runner_directory_unavailable";
    public const string ReasonNotDispatchEligible = "runner_not_dispatch_eligible";
    public const string ReasonRunnerDraining = "runner_draining";
    public const string ReasonRunnerRetired = "runner_retired";
    public const string ReasonRunnerKindUnsupported = "runner_kind_unsupported";

    /// <summary>
    /// CARD-0659 D-5. The one host/kind rule every post-create kind change shares: a task bound to
    /// a runner may only run a kind that runner admits, whatever the model walk prefers.
    /// The host itself never changes after create.
    /// </summary>
    public static bool IsHostKindCompatible(string? runnerId, AgentKind kind) =>
        RunnerRequestIntent.CanonicalRunnerId(runnerId) is null
            ? true
            : PhoneHomeLaunchPolicy.IsWorkerAdmittedKind(kind);

    /// <summary>
    /// The pre-claim fence on a task's persisted kind: unsupported remote kinds are Blocked
    /// before any claim, preparation, launch or input.
    /// </summary>
    public static bool IsHostKindAdmitted(string? runnerId, AgentKind kind) =>
        RunnerRequestIntent.CanonicalRunnerId(runnerId) is null
            ? true
            : PhoneHomeLaunchPolicy.IsExplicitRunnerTaskKind(kind);

    /// <summary>
    /// The stable Blocked reason for an automatic choice of a kind the task's runner cannot run.
    /// It carries the routing-exhausted prefix so the existing reroute API (and nothing else) moves
    /// it on, and it names the candidate that was refused, not the kind the task keeps.
    /// </summary>
    public static string RunnerKindBlockedReason(string? runnerId, AgentKind candidateKind, string candidateAlias) =>
        ComplexityRoutingService.RoutingExhaustedPrefix
        + $"{ReasonRunnerKindUnsupported} - the walk chose {candidateKind} {candidateAlias}, which runner '{runnerId}' "
        + "cannot run (Grok, Claude Code or Codex only). The task keeps its runner, kind and pins. "
        + "A human must choose; reroute to a runner-compatible kind.";

    private string? _defaultRunnerId;
    private RunnerDefaultSnapshot? _snapshot;
    private readonly PhoneHomeLaunchPolicy? _phoneHome;
    private readonly ISessionRunnerDirectory? _runners;

    public DefaultRunnerRoutingPolicy(
        DelegationSettings settings,
        PhoneHomeLaunchPolicy? phoneHome,
        ISessionRunnerDirectory? runners)
    {
        _defaultRunnerId = NormalizeDefault(settings.DefaultRunnerId);
        _phoneHome = phoneHome;
        _runners = runners;
    }

    /// <summary>The configured default, or null when unset/blank/<c>local</c> (automatic placement off).</summary>
    public string? DefaultRunnerId => _defaultRunnerId;

    /// <summary>CARD-0710. Replace the legacy key with one committed runtime snapshot for this create.</summary>
    public void ApplySnapshot(RunnerDefaultSnapshot snapshot)
    {
        _snapshot = snapshot;
        _defaultRunnerId = snapshot.GlobalRunnerId is null || snapshot.GlobalRunnerId == RunnerPlatformWire.DesktopId
            ? null
            : snapshot.GlobalRunnerId;
    }

    public static string? NormalizeDefault(string? configured) =>
        string.IsNullOrWhiteSpace(configured) || RunnerRequestIntent.IsLocalToken(configured)
            ? null
            : configured.Trim();

    /// <summary>
    /// The decision for <paramref name="intent"/>, or null for an unset request with no default
    /// configured: that request is wholly unchanged and records nothing new.
    /// </summary>
    public DefaultRunnerDecision? Decide(RunnerRequestIntent intent, DefaultRunnerShape shape)
    {
        switch (intent.Source)
        {
            case RunnerRequestSource.ExplicitLocal:
                return new DefaultRunnerDecision(null, "explicit-local", intent.RequestedToken ?? PhoneHomeProtocol.LocalRunnerId,
                    _defaultRunnerId, ReasonLocalRequested, Warn: false);
            case RunnerRequestSource.ExplicitRemote:
                return new DefaultRunnerDecision(intent.RemoteRunnerId, "explicit", intent.RemoteRunnerId!,
                    _defaultRunnerId, ReasonRequested, Warn: false);
        }

        return AutomaticPreferences(shape).FirstOrDefault();
    }

    /// <summary>
    /// Resolve defaults in order, including drain redirects. A platform constraint can skip
    /// the first choice and continue to the next without going back to the configured ids.
    /// </summary>
    internal IEnumerable<DefaultRunnerDecision> AutomaticPreferences(DefaultRunnerShape shape)
    {
        if (_snapshot is not null
            && _snapshot.KindDefaults.TryGetValue(shape.Kind, out var kindRunner)
            && TryKindDefault(kindRunner, shape) is { } kindDecision)
        {
            yield return kindDecision;
            if (kindRunner == _snapshot.GlobalRunnerId)
                yield break;
        }

        // A global desktop preference is stored as the catalogue id, then mapped to a null
        // runner on the task. That null must still audit as GlobalDefault, not as "no decision".
        if (_snapshot?.GlobalRunnerId is { } globalDesktop && RunnerRequestIntent.IsDesktopAlias(globalDesktop))
            yield return new DefaultRunnerDecision(null, "default", "unset", RunnerPlatformWire.DesktopId, ReasonEligible, Warn: false);
        else if (_defaultRunnerId is { } configured)
        {
            if (ExclusionFor(shape) is { } excluded)
                yield return Local(configured, excluded, warn: false);
            else if (PlaceAutomatic(configured, "default") is { } global)
                yield return global;
        }
    }

    /// <summary>
    /// The first shape rule that keeps an automatic request on the desktop, in a fixed order so the
    /// recorded reason is deterministic. Null means the shape can run on a runner.
    /// </summary>
    public static string? ExclusionFor(DefaultRunnerShape shape)
    {
        if (shape.ExistingProcess)
            return ReasonExistingProcess;
        if (shape.Workspace != WorkspaceMode.Worktree)
            return ReasonWorkspaceNotWorktree;
        // CARD-0710 D-10: a Codex worker is placed like Grok and Claude Code. Named agents stay
        // on IsAdmittedKind. Orchestrators other than Claude Code, specialists and Codex
        // SourceLanding are still excluded below.
        if (!PhoneHomeLaunchPolicy.IsWorkerAdmittedKind(shape.Kind))
            return ReasonKindNotSupported;
        // Codex workers may be placed, but runner-side SourceLanding custody is still refused.
        // Static: the integration's runner admission comes from the Default registry.
        if (shape.SourceLanding && AgentKindIntegrations.Default.For(shape.Kind).RunnerAdmission.RefusesSourceLanding)
            return ReasonKindNotSupported;
        // A delegated sub-orchestrator on the runner is supported for Claude Code only.
        if (shape.TaskKind == AgentTaskKind.Orchestrator && shape.Kind != AgentKind.ClaudeCode)
            return ReasonKindNotSupported;
        if (AgentTaskRoles.IsSpecialist(shape.Role))
            return ReasonKindNotSupported;
        // CARD-0604 Cut B: a SourceLanding Mutation has a runner shape (runner-side custody), so the
        // valid fresh Worker/Mutation/Worktree shape takes the default like any other task, and
        // custody admission then asks the SELECTED runner and refuses rather than falling back.
        // Create already refuses every other SourceLanding shape; this only keeps the policy honest.
        if (shape.SourceLanding && (shape.Role != AgentTaskRole.Mutation || shape.TaskKind != AgentTaskKind.Worker))
            return ReasonSourceLandingNotSupported;
        return null;
    }

    private DefaultRunnerDecision? TryKindDefault(string kindRunner, DefaultRunnerShape shape)
    {
        if (kindRunner == RunnerPlatformWire.DesktopId)
            return new DefaultRunnerDecision(null, "kind-default", "unset", RunnerPlatformWire.DesktopId,
                ReasonLocalRequested, Warn: false);
        if (ExclusionFor(shape) is not null)
            return null;
        return PlaceAutomatic(kindRunner, "kind-default");
    }

    /// <summary>
    /// CARD-0727 D-8. A draining runner with an eligible redirect is that redirect. A global default
    /// with no eligible redirect falls back to the desktop; a kind default falls through.
    /// </summary>
    private DefaultRunnerDecision? PlaceAutomatic(string configured, string source)
    {
        var global = source == "default";
        if (_phoneHome?.IsRunnerBound(configured) != true)
            return global ? Local(configured, ReasonNotEnabled, warn: true) : null;
        if (!_phoneHome.AllowsDelegatedTasks(configured))
            return global ? Local(configured, ReasonTasksDisabled, warn: true) : null;
        if (_runners is null)
            return global ? Local(configured, ReasonDirectoryUnavailable, warn: true) : null;

        try
        {
            _runners.ResolveForNewWork(configured);
        }
        catch (HttpException ex) when (ex.Code is PhoneHomeProblemTypes.RunnerDraining or PhoneHomeProblemTypes.RunnerRetired)
        {
            var redirect = _runners.DrainState(configured)?.RedirectTo;
            if (redirect is not null && RedirectEligible(redirect))
                return new DefaultRunnerDecision(
                    redirect, source, "unset", configured, "drain_redirect:" + configured, Warn: false);
            var reason = ex.Code == PhoneHomeProblemTypes.RunnerRetired
                ? ReasonRunnerRetired
                : ReasonRunnerDraining;
            return global ? Local(configured, reason, warn: true) : null;
        }
        // Only the directory's own typed "not ready" refusal is a fallback. Cancellation and any
        // other fault propagate: they are not permission to run the work on the desktop.
        catch (HttpException ex) when (ex.Code == PhoneHomeProblemTypes.Unavailable
                                       && ex is ServiceUnavailableException or ConflictException)
        {
            return global ? Local(configured, ReasonNotDispatchEligible, warn: true) : null;
        }

        return new DefaultRunnerDecision(configured, source, "unset", configured, ReasonEligible, Warn: false);
    }

    // A live connection can still serve existing sessions while closed to new tasks.
    internal bool AllowsNewTasks(string runnerId) =>
        _phoneHome?.IsRunnerBound(runnerId) == true && _phoneHome.AllowsDelegatedTasks(runnerId)
        && _runners is not null && _runners.DrainState(runnerId) is not ({ Draining: true } or { RetiredAt: not null });

    private bool RedirectEligible(string runnerId)
    {
        if (_runners is null || !AllowsNewTasks(runnerId))
            return false;
        try
        {
            _runners.Resolve(runnerId);
            return true;
        }
        catch (HttpException ex) when (ex.Code == PhoneHomeProblemTypes.Unavailable
                                       && ex is ServiceUnavailableException or ConflictException)
        {
            return false;
        }
    }

    private static DefaultRunnerDecision Local(string configured, string reason, bool warn) =>
        new(null, "default", "unset", configured, reason, warn);
}
