using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// Herdr extraction slice 8: what the runner's Herdr backend and hosted services need from one runner
/// session, declared here so this assembly never references the runner. <c>RunnerSession</c> is the only
/// implementation; these are its existing members, unchanged, so every read and write still happens
/// inside the session under its own gate and the placement lease. The session's Herdr state (pane child,
/// sidecars, placement claim) stays on the session: moving it behind an opaque state object is a later
/// slice (docs/herdr-sessions.md).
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

    // The session's Herdr state.

    /// <summary>The live pane child, for label following.</summary>
    HerdrPaneChild? LabelChild { get; }

    /// <summary>The pane sidecar of the live child, else the retired one.</summary>
    HerdrPaneSidecar? HerdrLocator { get; }

    /// <summary>The pane id of the live child, else of the retired sidecar.</summary>
    string? HerdrPaneId { get; }

    /// <summary>CARD-0213: launched or attached, once known.</summary>
    string? HerdrOrigin { get; }

    /// <summary>CARD-0186: registered Pending (Herdr unreachable or workspace conflict).</summary>
    bool IsPendingHerdr { get; }

    /// <summary>The sidecar a Pending session waits on.</summary>
    HerdrPaneSidecar? PendingSidecar { get; }

    /// <summary>R2: launches the registered session into a Herdr pane.</summary>
    Task StartHerdrAsync(
        RunnerLaunchRequest request,
        HerdrClient herdrClient,
        Func<IReadOnlyList<HerdrPaneAllocator.LivePane>> liveAntiphonPanes,
        Action onPaneSetChanged,
        HerdrPlacementCoordinator placement,
        Func<string, Guid?, PaneBinding?> findBound,
        CancellationToken ct);

    /// <summary>R3: binds the session to an operator pane.</summary>
    Task AttachHerdrAsync(
        HerdrAttachRequest request,
        HerdrClient herdrClient,
        Func<IReadOnlyList<HerdrPaneAllocator.LivePane>> liveAntiphonPanes,
        Action onPaneSetChanged,
        HerdrPlacementCoordinator placement,
        Func<string, Guid?, PaneBinding?> findBound,
        string? checkout,
        CancellationToken ct);

    /// <summary>R4: adopts the pane in <paramref name="sidecar"/> after a restart or a pending retry.</summary>
    Task AdoptHerdrAsync(
        HerdrPaneSidecar sidecar,
        HerdrClient client,
        Action onPaneSetChanged,
        HerdrPlacementCoordinator placement,
        Func<string, Guid?, PaneBinding?> findBound,
        CancellationToken ct,
        Func<Task>? beforePublication = null);

    /// <summary>CARD-0186 S3: completes a Pending session as Exited.</summary>
    bool CompletePendingAsExited(string reason, int? exitCode = null);

    /// <summary>R5: CARD-0186 S3 verified stamp.</summary>
    Task<bool> TryStampHerdrVerifiedAsync(HerdrClient client, CancellationToken ct);

    /// <summary>R5: CARD-0161 surface refresh (one pane.get).</summary>
    Task RefreshHerdrSurfaceAsync(CancellationToken ct);

    /// <summary>R5: CARD-0162 liveness verification after a pump event.</summary>
    Task<bool> VerifyHerdrLivenessAsync(HerdrClient client, CancellationToken ct);

    /// <summary>CARD-0162: applies a Herdr agent status observation.</summary>
    void ApplyHerdrAgentStatus(string status, DateTime observedAtUtc, bool publishEvent = true);
}
