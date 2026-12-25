using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// Herdr extraction slice 8: what the runner's Herdr backend and hosted services need from one runner
/// session, declared here so this assembly never references the runner. <c>RunnerSession</c> is the only
/// implementation.
/// <para>
/// Slice 16: the session's Herdr state (sidecars, placement coordinator, pane-set callback and the pane
/// child's inputs) is a backend-owned <see cref="IHerdrRunnerSessionState"/> the session holds opaquely
/// (<see cref="HerdrState"/>); its pane child sits in the session's generic child slot
/// (<see cref="PaneChild"/>). The Herdr-typed members the backend calls are default members here, so
/// <c>RunnerSession</c> implements only the neutral ones: the reads, and one callback per section of
/// its own state that the Herdr code reads or writes under the session's lock. Those callbacks run the
/// statements that used to sit inline, under the same lock, in the same order; the pane lease is
/// still taken by the Herdr code before the callback, as it was before the move.
/// </para>
/// </summary>
internal interface IHerdrRunnerSession : IAsyncDisposable
{
    /// <summary>True once the session has exited.</summary>
    bool HasExited { get; }

    /// <summary>The accepted generation the session is bound to.</summary>
    DateTime? AcceptedStartedAt { get; }

    /// <summary>The session's DTO.</summary>
    RunnerSessionDto ToDto();

    /// <summary>Binds the accepted generation before registration.</summary>
    void BindAcceptedGeneration(DateTime? value);

    /// <summary>Undoes a failed launch's partial state.</summary>
    void TearDownFailedLaunch();

    /// <summary>Waits (bounded) for an exited session's host to be gone.</summary>
    Task EnsureExitedHostGoneAsync(TimeSpan bound, CancellationToken ct);

    // The session's own dependencies, as the moved Herdr code used them.

    /// <summary>The session id.</summary>
    Guid SessionId { get; }

    /// <summary>The session's settings.</summary>
    SessionRunnerSettings Settings { get; }

    /// <summary>The session's logger.</summary>
    ILogger Logger { get; }

    /// <summary>The session's OS liveness probe.</summary>
    IProcessLivenessProbe ProcessLiveness { get; }

    /// <summary>The runtime's best-effort owned-process stop with the session's stop intents and logger.</summary>
    bool KillPidBestEffort(int pid, Guid sessionId, DateTime generation, ProcessStopTarget target,
        DateTime? expectedStart, LinuxProcessIdentity? linuxIdentity);

    // The session's Herdr state.

    /// <summary>Slice 16: the session's backend-owned Herdr state (read without the lock, as the fields were).</summary>
    IHerdrRunnerSessionState? HerdrState { get; }

    /// <summary>Slice 16: the session's non-pty-host child slot (a pane child, or a test child).</summary>
    ISessionChild? PaneChild { get; }

    /// <summary>The live pane child, for label following.</summary>
    HerdrPaneChild? LabelChild => HerdrSessionState.LabelChildOf(this);

    /// <summary>The pane sidecar of the live child, else the retired one.</summary>
    HerdrPaneSidecar? HerdrLocator => HerdrSessionState.LocatorOf(this);

    /// <summary>The pane id of the live child, else of the retired sidecar.</summary>
    string? HerdrPaneId { get; }

    /// <summary>CARD-0213: launched or attached, once known.</summary>
    string? HerdrOrigin { get; }

    /// <summary>CARD-0186: registered Pending (Herdr unreachable or workspace conflict).</summary>
    bool IsPendingHerdr { get; }

    /// <summary>The sidecar a Pending session waits on.</summary>
    HerdrPaneSidecar? PendingSidecar => HerdrSessionState.PendingSidecarOf(this);

    // Callbacks: one per locked section of session state.

    /// <summary>R2: the session's launch into a pane child built by <paramref name="state"/> (its locks unchanged).</summary>
    Task StartPaneAsync(RunnerLaunchRequest request, IHerdrRunnerSessionState state, CancellationToken ct);

    /// <summary>R3: the session's attach of a pane child built by <paramref name="state"/> (its locks unchanged).</summary>
    Task AttachPaneAsync(HerdrAttachRequest request, IHerdrRunnerSessionState state, CancellationToken ct);

    /// <summary>R4: the session's adoption of the sidecar in <paramref name="state"/>; publishes it under the session lock.</summary>
    Task AdoptPaneAsync(IHerdrRunnerSessionState state, CancellationToken ct, Func<Task>? beforePublication);

    /// <summary>R5: under the session lock, folds a pane revision and content counter into LastSequence.</summary>
    void FoldPaneSequence(long revision, long contentSequence);

    /// <summary>R5: under the session lock, stamps the verified time (now).</summary>
    void StampHerdrVerified();

    // The backend's Herdr operations on the session.

    /// <summary>R2: launches the registered session into a Herdr pane.</summary>
    Task StartHerdrAsync(
        RunnerLaunchRequest request,
        HerdrClient herdrClient,
        Func<IReadOnlyList<HerdrPaneAllocator.LivePane>> liveAntiphonPanes,
        Action onPaneSetChanged,
        HerdrPlacementCoordinator placement,
        Func<string, Guid?, PaneBinding?> findBound,
        CancellationToken ct) =>
        StartPaneAsync(request,
            HerdrSessionState.ForLaunch(herdrClient, liveAntiphonPanes, onPaneSetChanged, placement, findBound), ct);

    /// <summary>R3: binds the session to an operator pane.</summary>
    Task AttachHerdrAsync(
        HerdrAttachRequest request,
        HerdrClient herdrClient,
        Func<IReadOnlyList<HerdrPaneAllocator.LivePane>> liveAntiphonPanes,
        Action onPaneSetChanged,
        HerdrPlacementCoordinator placement,
        Func<string, Guid?, PaneBinding?> findBound,
        string? checkout,
        CancellationToken ct) =>
        AttachPaneAsync(request,
            HerdrSessionState.ForAttach(herdrClient, liveAntiphonPanes, onPaneSetChanged, placement, findBound, checkout), ct);

    /// <summary>R4: adopts the pane in <paramref name="sidecar"/> after a restart or a pending retry.</summary>
    Task AdoptHerdrAsync(
        HerdrPaneSidecar sidecar,
        HerdrClient client,
        Action onPaneSetChanged,
        HerdrPlacementCoordinator placement,
        Func<string, Guid?, PaneBinding?> findBound,
        CancellationToken ct,
        Func<Task>? beforePublication = null) =>
        AdoptPaneAsync(HerdrSessionState.ForAdopt(sidecar, client, onPaneSetChanged, placement, findBound), ct,
            beforePublication);

    /// <summary>CARD-0186 S3: completes a Pending session as Exited.</summary>
    bool CompletePendingAsExited(string reason, int? exitCode = null);

    /// <summary>R5: CARD-0186 S3 verified stamp.</summary>
    Task<bool> TryStampHerdrVerifiedAsync(HerdrClient client, CancellationToken ct) =>
        HerdrSessionState.TryStampVerifiedAsync(this, client, ct);

    /// <summary>R5: CARD-0161 surface refresh (one pane.get).</summary>
    Task RefreshHerdrSurfaceAsync(CancellationToken ct) => HerdrSessionState.RefreshSurfaceAsync(this, ct);

    /// <summary>R5: CARD-0162 liveness verification after a pump event.</summary>
    Task<bool> VerifyHerdrLivenessAsync(HerdrClient client, CancellationToken ct) =>
        HerdrSessionState.VerifyLivenessAsync(this, client, ct);

    /// <summary>CARD-0162: applies a Herdr agent status observation.</summary>
    void ApplyHerdrAgentStatus(string status, DateTime observedAtUtc, bool publishEvent = true);
}
