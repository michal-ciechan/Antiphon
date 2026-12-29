using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.SessionRunner;

/// <summary>
/// Herdr boundary in the session runner (owner decision 2026-12-01; docs/herdr-sessions.md "Herdr
/// boundary"): non-Herdr runner code reaches the Herdr pane backend only through this interface. The
/// sealed implementation is <see cref="HerdrRunnerBackend{TSession}"/>, one per session runtime; since slice 8
/// both live in the Antiphon.SessionRunner.Herdr assembly and reach the runtime through
/// <see cref="IHerdrRunnerHost{TSession}"/>.
/// The R-groups name the operations (the runner map in docs/herdr-sessions.md). Static members are the
/// stateless parts every caller needs without a runtime: problem mapping and artifact paths.
/// <c>HerdrRunnerBoundaryGuardTests</c> keeps the rest of the runner from naming the Herdr types.
/// </summary>
internal interface IHerdrRunnerBackend
{
    /// <summary>Builds the backend for <paramref name="runtime"/>. A null client is a runner with no Herdr.</summary>
    static IHerdrRunnerBackend Create<TSession>(IHerdrRunnerHost<TSession> runtime, HerdrClient? client,
        SessionRunnerSettings settings, ILogger logger, IProcessLivenessProbe processLiveness, TimeProvider clock)
        where TSession : class, IHerdrRunnerSession =>
        new HerdrRunnerBackend<TSession>(runtime, client, settings, logger, processLiveness, clock);

    // R1: enabled and capabilities.

    /// <summary>True when this runner process has a Herdr client.</summary>
    bool IsAvailable { get; }
    RunnerHerdrObservationDto? Observation { get; }

    /// <summary>Throws the Herdr unavailable exception (503 herdr_unreachable) when <see cref="IsAvailable"/> is false.</summary>
    void EnsureAvailable();

    /// <summary>CARD-1365 D-2: the bound on one pane.read served by a snapshot.</summary>
    TimeSpan PaneReadTimeout { get; }

    /// <summary>The per-runtime pane lease and named-tab claim coordinator.</summary>
    HerdrPlacementCoordinator Placement { get; }

    /// <summary>CARD-0160: whether /capabilities advertises the Herdr backend (SessionRunner:Herdr:Enabled).</summary>
    static bool AdvertisedEnabled(IServiceProvider services) =>
        services.GetRequiredService<IOptions<HerdrSettings>>().Value.Enabled;

    // R2: launch a pane.

    /// <summary>Launches the registered <paramref name="session"/> into a Herdr pane (sidecar, child, pane-set change).</summary>
    Task LaunchAsync(IHerdrRunnerSession session, RunnerLaunchRequest request, CancellationToken ct);

    // R3: attach, inspect, placement check.

    /// <summary>CARD-0213: read-only pane snapshot.</summary>
    Task<HerdrPaneInspectDto> InspectPaneAsync(string paneId, CancellationToken ct);

    /// <summary>CARD-0213: registers and binds a session to an operator pane; the caller holds the launch gate.</summary>
    Task<RunnerSessionDto> AttachAsync(HerdrAttachRequest request, string? checkout, CancellationToken ct);

    /// <summary>CARD-0384: read-only named-tab placement classification.</summary>
    Task<HerdrPlacementCheckResult> CheckPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct);

    /// <summary>Runtime claims on <paramref name="paneId"/> for explicit pane disposal.</summary>
    IReadOnlyList<HerdrPaneDisposalClaim> InspectDisposalClaims(string paneId);

    // R4: adopt after restart.

    /// <summary>Records each retained sidecar's owner in the workspace census (unreadable ones mark it unknown).</summary>
    void RecordWorkspaceCensus(IRunnerWorkspaceOwnership gate, IProcessLivenessProbe probe);

    /// <summary>The startup adoption arm: last-pane retention, then the adoption bar for each sidecar.</summary>
    Task AdoptAtStartupAsync(IProcessLivenessProbe probe, CancellationToken ct);

    /// <summary>CARD-0186 S3: re-runs the bar for each Pending session; adds the ones that exited to <paramref name="marked"/>.</summary>
    Task RetryPendingAsync(List<Guid> marked, IProcessLivenessProbe probe, CancellationToken ct);

    // R5: pane alive and the verified stamp; R7: labels.

    /// <summary>CARD-0161/0186/0462: the verified read behind GET /sessions/{id}.</summary>
    Task<RunnerSessionDto> ReadVerifiedAsync(IHerdrRunnerSession session, CancellationToken ct);

    /// <summary>CARD-0462: one label observation for a live session this runtime still owns.</summary>
    Task ObserveLabelsAsync(IHerdrRunnerSession session, CancellationToken ct);

    /// <summary>CARD-0462: one label observation for every live Herdr pane.</summary>
    Task SweepLabelsAsync(CancellationToken ct);

    // R6: the durable sidecar of a released or forgotten session.

    /// <summary>True when a sidecar for <paramref name="sessionId"/> is on disk (a not-yet-adopted durable seat).</summary>
    bool HasDurableSidecar(Guid sessionId);

    /// <summary>Best-effort delete of the sidecar for <paramref name="sessionId"/>.</summary>
    void ForgetSidecar(Guid sessionId);

    // R9: unavailable -> 503 and launch refusals -> problem details.

    /// <summary>The Herdr launch/attach/inspect refusal.</summary>
    static bool IsLaunchRefusal(Exception ex) => ex is HerdrLaunchException;

    /// <summary>Herdr is unreachable (503 herdr_unreachable).</summary>
    static bool IsUnavailable(Exception ex) => ex is HerdrBackendUnavailableException;

    static bool IsResultUnknown(Exception ex) => ex is HerdrResultUnknownException;

    /// <summary>Problem details for an exception <see cref="IsLaunchRefusal"/> accepted.</summary>
    static IResult MapLaunchRefusal(Exception ex) => HerdrProblemMapper.MapLaunch((HerdrLaunchException)ex);

    /// <summary>Problem details for an exception <see cref="IsUnavailable"/> accepted.</summary>
    static IResult MapUnavailable(Exception ex) => HerdrProblemMapper.MapUnavailable((HerdrBackendUnavailableException)ex);

    /// <summary>A launch refusal with <paramref name="code"/> (a <see cref="HerdrProblemTypes"/> value).</summary>
    static Exception LaunchRefused(string message, string code) => new HerdrLaunchException(message, code);

    // R10: absence evidence artifact paths.

    /// <summary>The pane sidecar path for <paramref name="sessionId"/>.</summary>
    static string SidecarPathFor(string sessionLogPath, Guid sessionId) => HerdrPaneSidecar.PathFor(sessionLogPath, sessionId);

    /// <summary>The last-pane record path for <paramref name="sessionId"/>.</summary>
    static string LastPanePathFor(string sessionLogPath, Guid sessionId) => HerdrLastPane.PathFor(sessionLogPath, sessionId);

    // R2/R9: the native resume guard the pty-host Grok launch shares with the Herdr pane child.

    /// <summary>CARD-0383 / GitHub #74: <see cref="NativeResumeGuard.Require"/>; refuses with <see cref="LaunchRefused"/>.</summary>
    static void RequireNativeResume(Guid sessionId, RunnerLaunchRequest request, string expectedKind, ILogger logger) =>
        NativeResumeGuard.Require(sessionId, request, expectedKind, logger);
}
