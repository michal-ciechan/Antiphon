using System.Diagnostics.CodeAnalysis;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// In-process <see cref="IHerdrLane"/>: delegates to the Herdr services and policies without
/// changing their behaviour. Scoped, because the supervision hold, launch-option resolution and
/// the placement row lock share the caller's database context and transaction. The
/// pending-alert clock and status corroboration are singletons injected here: a scoped service
/// may depend on a singleton, and the clock must outlive the per-sweep reconciliation scope.
/// CARD-1729 Phase 9: the launch-option project reads and the placement row lock go through
/// <see cref="IHerdrLaneStore"/>, on the caller's context.
/// </summary>
public sealed class HerdrLane : IHerdrLane
{
    private readonly IHerdrLaneStore? _store;
    private readonly HerdrSupervisionStateService? _supervision;
    private readonly HerdrPendingAlertState? _pendingAlerts;
    // The sweep itself stays in the server (Application services); the lane reaches it by port.
    private readonly IHerdrStatusCorroboration? _corroboration;
    // Attach only: the adopted pane's workspace key is resolved only when DI supplies this
    // resolver. Production composition does not register it, so production attaches send "none"
    // (since CARD-0213). Whether to change that is an owner decision; keep it optional.
    private readonly HerdrLaunchContextResolver? _attachContext;
    // A kind's own transcript format on attach (Codex; docs/agent-kinds.md "Codex boundary").
    private readonly IAgentKindIntegrations _kindIntegrations = AgentKindIntegrations.Default;

    public HerdrLane(
        IHerdrLaneStore store,
        HerdrSupervisionStateService supervision,
        HerdrPendingAlertState pendingAlerts,
        IHerdrStatusCorroboration? corroboration = null,
        HerdrLaunchContextResolver? attachContext = null,
        IAgentKindIntegrations? kindIntegrations = null)
    {
        _store = store;
        _supervision = supervision;
        _pendingAlerts = pendingAlerts;
        _corroboration = corroboration;
        _attachContext = attachContext;
        _kindIntegrations = kindIntegrations ?? AgentKindIntegrations.Default;
    }

    private HerdrLane(IHerdrLaneStore store, HerdrPendingAlertState pendingAlerts) : this(pendingAlerts)
    {
        _store = store;
    }

    internal HerdrLane(HerdrPendingAlertState pendingAlerts)
    {
        _pendingAlerts = pendingAlerts;
    }

    private HerdrLane() { }

    /// <summary>
    /// Pairing, headline, evidence, launch-option shaping, attach/inspect and the delivery
    /// unreachable classification only, for callers outside a request scope (the singleton
    /// delivery queue) and for hand-built harnesses. Members that need the database, the supervision state,
    /// the pending-alert clock or the corroboration sweep throw.
    /// </summary>
    public static IHerdrLane PolicyOnly { get; } = new HerdrLane();

    /// <summary>
    /// A full lane over the caller's own context, for services built without DI: the lane store, the
    /// supervision-state store, unit of work and row locks all over that one context.
    /// <paramref name="attachContext"/> is the optional attach workspace-key resolver.
    /// </summary>
    public static IHerdrLane Create(
        IHerdrLaneStore store, IHerdrSupervisionStateStore supervisionStore, IUnitOfWork work, IRowLocks rowLocks,
        IOptions<SupervisionSettings> settings, TimeProvider clock,
        ILaunchOwnership launchQueue, IEventBus? eventBus = null,
        HerdrLaunchContextResolver? attachContext = null) =>
        new HerdrLane(
            store, new HerdrSupervisionStateService(
                supervisionStore, work, rowLocks,
                settings, clock, launchQueue, eventBus),
            new HerdrPendingAlertState(), attachContext: attachContext);

    /// <summary>
    /// A lane over the caller's own context (through <paramref name="store"/>) without the supervision hold, for
    /// services built without DI. <paramref name="pendingAlerts"/> defaults to a fresh clock owned by this lane;
    /// pass a shared one when several hand-built sweeps must see the same pending episode.
    /// </summary>
    public static IHerdrLane ForContext(IHerdrLaneStore store, HerdrPendingAlertState? pendingAlerts = null) =>
        new HerdrLane(store, pendingAlerts ?? new HerdrPendingAlertState());

    public bool SupportsKind(AgentKind kind) => HerdrAgentKindMap.TryMap(kind, out _);

    public bool TryMapKind(AgentKind kind, [NotNullWhen(true)] out string? herdrKind)
    {
        var mapped = HerdrAgentKindMap.TryMap(kind, out var value);
        herdrKind = mapped ? value : null;
        return mapped;
    }

    public void ValidateSessionBackendPairing(SessionBackend backend, AgentKind kind)
    {
        if (backend != SessionBackend.Herdr)
            return;

        if (!SupportsKind(kind))
        {
            throw new ConflictException(
                $"Herdr sessions are not available for {kind} agents (supported: ClaudeCode, Grok, Codex).",
                "herdr_refused");
        }
    }

    public Task<AgentSupervisionState> ObserveSupervisionAsync(
        Guid agentId, bool reset, bool observeRunning, CancellationToken cancellationToken) =>
        Supervision.ObserveAsync(agentId, reset, observeRunning, cancellationToken);

    public string HeldMessage(string agentName, AgentSupervisionState state) =>
        Supervision.HeldMessage(agentName, state);

    public string HeldHeadline(string agentName, AgentSupervisionState state, int failureLimit) =>
        HerdrSupervisionStateService.Headline(agentName, state, failureLimit);

    public void RecordExitEvidence(AgentSession session, AgentExitReason exitReason) =>
        HerdrSupervisionFailureEvidence.Record(session, HerdrSupervisionFailureEvidence.FromExitReason(exitReason));

    public void RecordLaunchFailureEvidence(AgentSession session, Exception failure) =>
        HerdrSupervisionFailureEvidence.Record(session, HerdrSupervisionFailureEvidence.FromLaunchFailure(failure));

    public bool IsNativeSessionMissing(Exception failure) =>
        failure is ConflictException { Code: HerdrProblemTypes.GrokNativeSessionMissing or HerdrProblemTypes.ClaudeNativeSessionMissing };

    public Task<HerdrLaunchOptions> ResolveLaunchOptionsAsync(
        AgentSession session, Agent? agent, CancellationToken cancellationToken) =>
        new HerdrLaunchContextResolver(Store)
            .ResolveAsync(session, agent, HerdrLaunchContextResolver.PaneTitleFor(agent, session), cancellationToken);

    public async Task<HerdrLaunchOptions> ResolveRunnerLaunchOptionsAsync(
        AgentSession session, Agent? agent, HerdrLaunchOptions? queued, CancellationToken cancellationToken)
    {
        var herdr = await ResolveLaunchOptionsAsync(session, agent, cancellationToken);
        // Session-row kind, the same value the tailer format is derived from: the two cannot
        // disagree. Null AgentKind on the wire still means Claude (old-server compat).
        if (TryMapKind(session.AgentKind, out var herdrKind))
            herdr = herdr with { AgentKind = herdrKind };
        // CARD-0211: slug is the herdr-addressable identity, independent of PaneTitle.
        // Null when the session has no owning agent (D3): the runner then does not rename.
        herdr = herdr with
        {
            AgentSlug = string.IsNullOrWhiteSpace(agent?.Slug) ? null : agent.Slug,
        };
        // CARD-0224 / CARD-0384: preserve queued ReusePaneOfSessionId and TabLabel via `with`
        // rather than rebuilding a partial options record that can drop new fields.
        if (queued is not null)
        {
            herdr = herdr with
            {
                ReusePaneOfSessionId = queued.ReusePaneOfSessionId,
                TabLabel = queued.TabLabel,
            };
        }
        return herdr;
    }

    public HerdrLaunchOptions ReusePaneOf(HerdrLaunchOptions? options, Guid previousSessionId) =>
        options is { } existing
            ? existing with { ReusePaneOfSessionId = previousSessionId }
            : new HerdrLaunchOptions(
                WorkspaceKey: "none",
                WorkspaceLabel: "Antiphon",
                WorkspaceCwd: null,
                PaneTitle: "agent",
                ReusePaneOfSessionId: previousSessionId);

    public Task<Agent?> LoadForPlacementEditAsync(Guid agentId, CancellationToken cancellationToken) =>
        Store.LoadForPlacementEditAsync(agentId, cancellationToken);

    public async Task PreflightNamedPlacementAsync(
        ISessionRunnerClient runner, HerdrLaunchOptions? options, Guid sessionId, bool waitForOldProcess,
        CancellationToken cancellationToken)
    {
        if (options is null || string.IsNullOrWhiteSpace(options.TabLabel))
            return;

        var caps = await runner.ReadLaunchCapabilitiesAsync(cancellationToken);
        if (caps?.Features is not { } features
            || !features.Contains(RunnerCapabilityFeatures.HerdrNamedTabPlacement, StringComparer.OrdinalIgnoreCase))
        {
            throw new ConflictException(
                $"The session runner does not advertise {RunnerCapabilityFeatures.HerdrNamedTabPlacement}. Rebuild and restart it: scripts/antiphon restart-session-runner.",
                HerdrProblemTypes.Refused);
        }

        for (var retries = waitForOldProcess ? OccupiedPaneRetries : 0; ; retries--)
        {
            try
            {
                await runner.CheckHerdrPlacementAsync(new HerdrPlacementCheckRequest(sessionId, options), cancellationToken);
                return;
            }
            catch (ConflictException ex) when (ex.Code == HerdrProblemTypes.PaneOccupied)
            {
                if (retries == 0)
                    throw new PaneOccupiedException(ex.Message, ex.Code);
                await Task.Delay(OccupiedPaneRetryDelay, cancellationToken);
            }
        }
    }

    // Together as long as a stopped process gets to end (AgentSessions:KillGraceMs).
    private const int OccupiedPaneRetries = 10;
    private static readonly TimeSpan OccupiedPaneRetryDelay = TimeSpan.FromMilliseconds(500);

    public void RetainPendingAlerts(IReadOnlySet<Guid> stillPending) => PendingAlerts.RetainOnly(stillPending);

    public bool TryRaisePendingAlert(Guid sessionId, DateTime nowUtc, TimeSpan alertAfter, TimeSpan dedupWindow) =>
        PendingAlerts.TryRaise(sessionId, nowUtc, alertAfter, dedupWindow);

    public Task<int> CorroborateStatusAsync(CancellationToken cancellationToken) =>
        (_corroboration ?? throw new InvalidOperationException(
            "This Herdr lane has no status corroboration; resolve IHerdrLane from the service provider."))
        .SweepAsync(cancellationToken);

    public async Task<AdoptablePane> InspectPaneAsync(
        ISessionRunnerClient runner, AgentKind kind, string paneId, CancellationToken cancellationToken)
    {
        if (await runner.GetSessionBackendCapabilityMismatchAsync(cancellationToken) is { } herdrMismatch)
            throw new ConflictException(herdrMismatch, HerdrProblemTypes.Refused);

        var caps = await runner.ReadLaunchCapabilitiesAsync(cancellationToken);
        if (caps?.Features is not { } features
            || !features.Contains(RunnerCapabilityFeatures.HerdrAttach, StringComparer.OrdinalIgnoreCase))
        {
            throw new ConflictException(
                "The session runner does not advertise herdr-attach. Rebuild and restart it: scripts/antiphon restart-session-runner.",
                HerdrProblemTypes.Refused);
        }

        var inspect = await runner.InspectHerdrPaneAsync(paneId, cancellationToken);
        if (!TryMapKind(kind, out var expectedKind)
            || !string.Equals(inspect.Agent, expectedKind, StringComparison.Ordinal))
        {
            throw new ConflictException(
                $"pane {paneId} is '{inspect.Agent ?? "none"}' where '{expectedKind}' was expected",
                HerdrProblemTypes.KindMismatch);
        }

        if (inspect.BoundToSessionId is Guid bound)
        {
            throw new ConflictException(
                $"pane {paneId} is bound to session {bound:D} ({inspect.BoundOrigin ?? "unknown"})",
                HerdrProblemTypes.PaneBound);
        }

        if (inspect.Foreground.Count != 1)
        {
            throw new ConflictException(
                $"pane {paneId} foreground is not a single {expectedKind} process",
                HerdrProblemTypes.PaneForeign);
        }

        var occupant = inspect.Foreground[0];
        return new AdoptablePane(
            paneId, expectedKind, occupant.Pid, occupant.Cwd, occupant.StartTimeUtc, inspect.NativeSessionId);
    }

    public async Task<string> ResolveAttachWorkspaceKeyAsync(
        AgentSession session, Agent agent, CancellationToken cancellationToken)
    {
        if (_attachContext is null)
            return "none";
        var opts = await _attachContext.ResolveAsync(session, agent, agent.Name, cancellationToken);
        return opts.WorkspaceKey;
    }

    public Task AttachPaneAsync(
        ISessionRunnerClient runner, AgentSession session, AdoptablePane pane, string workspaceKey,
        CancellationToken cancellationToken)
    {
        // A kind whose integration names its transcript format (Codex) supplies it.
        var kind = session.AgentKind;
        var transcriptFormat = _kindIntegrations.For(kind).TranscriptFormat ?? kind switch
        {
            AgentKind.Grok => TranscriptFormats.Grok,
            _ => TranscriptFormats.Claude,
        };
        return runner.AttachHerdrAsync(
            new HerdrAttachRequest(
                session.Id,
                pane.PaneId,
                pane.ExpectedKind,
                transcriptFormat,
                pane.Pid,
                workspaceKey,
                pane.NativeSessionId,
                AcceptedStartedAt: SessionGeneration.Normalize(session.StartedAt)),
            cancellationToken);
    }

    public bool IsUnreachable(Exception failure) =>
        failure is ServiceUnavailableException { Code: HerdrProblemTypes.Unreachable };

    public bool IsPendingUnreachable(string? pending) =>
        string.Equals(pending, HerdrPendingReasons.Unreachable, StringComparison.Ordinal);

    private HerdrSupervisionStateService Supervision => _supervision
        ?? throw new InvalidOperationException(
            "This Herdr lane has no supervision state; resolve IHerdrLane from the request scope.");

    private IHerdrLaneStore Store => _store
        ?? throw new InvalidOperationException(
            "This Herdr lane has no database context; resolve IHerdrLane from the request scope or use HerdrLane.ForContext.");

    private HerdrPendingAlertState PendingAlerts => _pendingAlerts
        ?? throw new InvalidOperationException(
            "This Herdr lane has no pending-alert clock; resolve IHerdrLane from the service provider.");
}
