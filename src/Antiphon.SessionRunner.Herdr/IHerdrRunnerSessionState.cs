using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// Herdr extraction slice 16: a runner session's Herdr state (its pane sidecars, placement coordinator,
/// pane-set-change callback and the inputs that build its pane child), owned by the Herdr backend. The
/// only implementation is <see cref="HerdrSessionState"/>; <c>RunnerSession</c> holds one opaquely through
/// this port and never names a Herdr type. The object is immutable: the session swaps the reference in the
/// same statement, and under the same lock (or none), where it used to write the separate Herdr fields, so
/// every read stays where it was. The static members are the Herdr-typed operations the session's own
/// code needs on its child slot (<see cref="ISessionChild"/>), the pane lease, and the pending kill.
/// </summary>
internal interface IHerdrRunnerSessionState
{
    /// <summary>
    /// The facts of the sidecar this state was built from (the pending sidecar, the retired sidecar of an
    /// exited row, or the sidecar being adopted); null for a launch or an attach.
    /// </summary>
    PaneSidecarFacts? Seat { get; }

    /// <summary>The pane id of the pending sidecar, else null.</summary>
    string? PendingPaneId { get; }

    /// <summary>Invokes the pane-set-change callback, when the state has one.</summary>
    void NotifyPaneSetChanged();

    /// <summary>Builds the session's pane child with the session's own settings, logger, liveness probe and stop intents.</summary>
    ISessionChild CreateChild(SessionRunnerSettings settings, ILogger logger, IProcessLivenessProbe processLiveness,
        ProcessStopIntentStore? stopIntents);

    /// <summary>CARD-0213: binds <paramref name="child"/> to the operator pane in <paramref name="request"/>.</summary>
    Task<AttachedPane> AttachAsync(ISessionChild child, HerdrAttachRequest request, CancellationToken ct);

    /// <summary>Re-binds <paramref name="child"/> to the pane of the sidecar being adopted, without launching.</summary>
    Task AttachExistingAsync(ISessionChild child, CancellationToken ct);

    /// <summary>The origin a launch records: the child's sidecar origin, else launched.</summary>
    static string LaunchedOrigin(ISessionChild? child) =>
        (child as HerdrPaneChild)?.Sidecar?.Origin ?? HerdrPaneOrigins.Launched;

    /// <summary>The pane id of a live pane child, else of the retired sidecar.</summary>
    static string? PaneIdOf(ISessionChild? child, IHerdrRunnerSessionState? state) =>
        (child as HerdrPaneChild)?.PaneId ?? (state as HerdrSessionState)?.RetiredSidecar?.PaneId;

    /// <summary>Hands new stop intents to a pane child.</summary>
    static void PropagateStopIntents(ISessionChild? child, ProcessStopIntentStore? value)
    {
        if (child is HerdrPaneChild pane) pane.StopIntents = value;
    }

    /// <summary>CARD-0224: retires a pane child's label snapshot to last-pane.</summary>
    static void RetireLabelSnapshot(ISessionChild? child, string reason)
    {
        if (child is HerdrPaneChild pane) pane.RetireLabelSnapshot(reason);
    }

    /// <summary>True when <paramref name="state"/> carries a placement coordinator (so pane leases apply).</summary>
    static bool HasPlacement(IHerdrRunnerSessionState? state) => (state as HerdrSessionState)?.Placement is not null;

    /// <summary>The pane lease on <paramref name="paneId"/>; the caller checked <see cref="HasPlacement"/>.</summary>
    static IDisposable LockPane(IHerdrRunnerSessionState state, string paneId) =>
        ((HerdrSessionState)state).Placement!.LockPane(paneId);

    /// <summary>The pane lease on <paramref name="paneId"/>; the caller checked <see cref="HasPlacement"/>.</summary>
    static Task<IAsyncDisposable> LockPaneAsync(IHerdrRunnerSessionState state, string paneId, CancellationToken ct) =>
        ((HerdrSessionState)state).Placement!.LockPaneAsync(paneId, ct);

    /// <summary>CARD-0186 S3: operator kill of a pending session (the caller holds the pane lease).</summary>
    static void KillPending(IHerdrRunnerSession session) => HerdrSessionState.KillPending(session);

    /// <summary>
    /// The backend of a session is unreachable (503 herdr_unreachable, on which the server defers an input).
    /// Without a <paramref name="message"/> it is Herdr, and the session is pending adoption.
    /// </summary>
    static Exception PendingUnavailable(string? message = null) =>
        new HerdrBackendUnavailableException(message ?? "Herdr is unreachable; session is pending adoption.");

    /// <summary>CARD-1365: a snapshot's pane.read exceeded its bound (the unreachable class).</summary>
    static Exception PaneReadTimedOut(Guid sessionId, TimeSpan paneReadTimeout) =>
        new HerdrBackendUnavailableException(
            $"Herdr pane.read for session {sessionId:D} exceeded {paneReadTimeout.TotalMilliseconds:N0} ms.");
}

/// <summary>The sidecar facts a runner session reads when it is built from, or adopts, a pane sidecar.</summary>
internal sealed record PaneSidecarFacts(
    Guid SessionId,
    string? Cwd,
    int? ChildPid,
    DateTime LaunchedAtUtc,
    string? Origin,
    DateTime? AcceptedStartedAt,
    GrokRulesReceipt? GrokRulesReceipt);

/// <summary>CARD-0213: what an attach returns to the session (start, sidecar cwd, Grok updates path).</summary>
internal sealed record AttachedPane(ChildStarted Started, string? Cwd, string? GrokUpdatesPath);
