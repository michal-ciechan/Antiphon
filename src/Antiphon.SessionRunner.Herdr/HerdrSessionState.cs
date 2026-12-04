using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// Herdr extraction slice 16: the Herdr state of one runner session, behind
/// <see cref="IHerdrRunnerSessionState"/>. Before this slice these were <c>RunnerSession</c> fields
/// (<c>_pendingSidecar</c>, <c>_retiredHerdrSidecar</c>, <c>_herdrPlacement</c>, <c>_onHerdrPaneSetChanged</c>)
/// and the arguments the session passed to <see cref="HerdrPaneChild"/>. One immutable object per write
/// point: a launch or an attach (placement, callback, child inputs), an adoption (the same plus the sidecar
/// being adopted, which clears the pending sidecar when the session publishes it), a pending row (pending
/// sidecar and placement) and an exited row (retired sidecar). The session's generic child slot keeps the
/// pane child as an <see cref="ISessionChild"/>; the Herdr-typed reads of it are here.
/// <para>
/// The operations below (surface refresh, the liveness bar and verified stamp, the orphan close and the
/// pending kill) moved verbatim from <c>RunnerSession</c>. Each step that used to read or write session
/// state under the session's lock now calls the session's callback for that section
/// (<see cref="IHerdrRunnerSession.FoldPaneSequence"/>, <see cref="IHerdrRunnerSession.StampHerdrVerified"/>,
/// <see cref="IHerdrRunnerSession.CompletePendingAsExited"/>), which takes the same lock for the same
/// statements. The pane lease is taken here, in the same place, on the same coordinator.
/// </para>
/// </summary>
internal sealed class HerdrSessionState : IHerdrRunnerSessionState
{
    private readonly HerdrClient? _client;
    private readonly Func<IReadOnlyList<HerdrPaneAllocator.LivePane>>? _liveAntiphonPanes;
    private readonly Func<string, Guid?, PaneBinding?>? _findBound;
    private readonly string? _requiredWorkspacePath;
    private readonly Action? _onPaneSetChanged;
    private readonly HerdrPaneSidecar? _adoptSidecar;

    private HerdrSessionState(
        HerdrClient? client = null,
        Func<IReadOnlyList<HerdrPaneAllocator.LivePane>>? liveAntiphonPanes = null,
        Action? onPaneSetChanged = null,
        HerdrPlacementCoordinator? placement = null,
        Func<string, Guid?, PaneBinding?>? findBound = null,
        string? requiredWorkspacePath = null,
        HerdrPaneSidecar? adoptSidecar = null,
        HerdrPaneSidecar? pendingSidecar = null,
        HerdrPaneSidecar? retiredSidecar = null)
    {
        _client = client;
        _liveAntiphonPanes = liveAntiphonPanes;
        _onPaneSetChanged = onPaneSetChanged;
        Placement = placement;
        _findBound = findBound;
        _requiredWorkspacePath = requiredWorkspacePath;
        _adoptSidecar = adoptSidecar;
        PendingSidecar = pendingSidecar;
        RetiredSidecar = retiredSidecar;
    }

    /// <summary>R2: the state of a launch into a new pane.</summary>
    internal static HerdrSessionState ForLaunch(HerdrClient client,
        Func<IReadOnlyList<HerdrPaneAllocator.LivePane>> liveAntiphonPanes, Action onPaneSetChanged,
        HerdrPlacementCoordinator placement, Func<string, Guid?, PaneBinding?> findBound) =>
        new(client, liveAntiphonPanes, onPaneSetChanged, placement, findBound);

    /// <summary>R3: the state of an attach to an operator pane in <paramref name="checkout"/>.</summary>
    internal static HerdrSessionState ForAttach(HerdrClient client,
        Func<IReadOnlyList<HerdrPaneAllocator.LivePane>> liveAntiphonPanes, Action onPaneSetChanged,
        HerdrPlacementCoordinator placement, Func<string, Guid?, PaneBinding?> findBound, string? checkout) =>
        new(client, liveAntiphonPanes, onPaneSetChanged, placement, findBound, requiredWorkspacePath: checkout);

    /// <summary>R4: the state of an adoption of <paramref name="sidecar"/> (no live-pane census, no pending sidecar).</summary>
    internal static HerdrSessionState ForAdopt(HerdrPaneSidecar sidecar, HerdrClient client, Action onPaneSetChanged,
        HerdrPlacementCoordinator placement, Func<string, Guid?, PaneBinding?> findBound) =>
        new(client, liveAntiphonPanes: () => Array.Empty<HerdrPaneAllocator.LivePane>(), onPaneSetChanged, placement,
            findBound, adoptSidecar: sidecar);

    /// <summary>CARD-0186: the state of a row registered Pending from <paramref name="sidecar"/>.</summary>
    internal static HerdrSessionState Pending(HerdrPaneSidecar sidecar, HerdrPlacementCoordinator? placement = null) =>
        new(placement: placement, pendingSidecar: sidecar);

    /// <summary>CARD-0186: the state of a row registered Exited from <paramref name="sidecar"/>.</summary>
    internal static HerdrSessionState Retired(HerdrPaneSidecar sidecar) => new(retiredSidecar: sidecar);

    /// <summary>The per-runtime pane lease and named-tab claim coordinator, when the session has one.</summary>
    internal HerdrPlacementCoordinator? Placement { get; }

    /// <summary>CARD-0186 S3: the sidecar a Pending row waits on (herdr might come back).</summary>
    internal HerdrPaneSidecar? PendingSidecar { get; }

    /// <summary>CARD-0162: the sidecar of a row registered Exited at adoption.</summary>
    internal HerdrPaneSidecar? RetiredSidecar { get; }

    public PaneSidecarFacts? Seat => (_adoptSidecar ?? PendingSidecar ?? RetiredSidecar) is { } sidecar
        ? new PaneSidecarFacts(sidecar.SessionId, sidecar.Cwd, sidecar.ChildPid, sidecar.LaunchedAtUtc, sidecar.Origin,
            sidecar.AcceptedStartedAt, sidecar.GrokRulesReceipt)
        : null;

    public string? PendingPaneId => PendingSidecar?.PaneId;

    public void NotifyPaneSetChanged() => _onPaneSetChanged?.Invoke();

    public ISessionChild CreateChild(SessionRunnerSettings settings, ILogger logger, IProcessLivenessProbe processLiveness,
        ProcessStopIntentStore? stopIntents) =>
        new HerdrPaneChild(
            _client ?? throw new InvalidOperationException("This Herdr session state builds no pane child."),
            settings, logger, _liveAntiphonPanes!, processLiveness,
            Placement,
            _findBound) { RequiredWorkspacePath = _requiredWorkspacePath, StopIntents = stopIntents };

    public async Task<AttachedPane> AttachAsync(ISessionChild child, HerdrAttachRequest request, CancellationToken ct)
    {
        var attached = await ((HerdrPaneChild)child).AttachAsync(request, ct);
        return new AttachedPane(attached.Started, attached.Sidecar.Cwd, attached.GrokUpdatesPath);
    }

    public Task AttachExistingAsync(ISessionChild child, CancellationToken ct) =>
        ((HerdrPaneChild)child).AttachExistingAsync(
            _adoptSidecar ?? throw new InvalidOperationException("This Herdr session state adopts no sidecar."), ct);

    // ---- Reads behind IHerdrRunnerSession (the backend's view) ---------------------------------

    internal static HerdrPaneChild? LabelChildOf(IHerdrRunnerSession session) => session.PaneChild as HerdrPaneChild;

    internal static HerdrPaneSidecar? LocatorOf(IHerdrRunnerSession session) =>
        (session.PaneChild as HerdrPaneChild)?.Sidecar ?? (session.HerdrState as HerdrSessionState)?.RetiredSidecar;

    internal static HerdrPaneSidecar? PendingSidecarOf(IHerdrRunnerSession session) =>
        (session.HerdrState as HerdrSessionState)?.PendingSidecar;

    private static HerdrPlacementCoordinator? PlacementOf(IHerdrRunnerSession session) =>
        (session.HerdrState as HerdrSessionState)?.Placement;

    // ---- R5: surface refresh, liveness bar, verified stamp (moved from RunnerSession) -----------

    /// <summary>
    /// CARD-0161 / CARD-0164: fold pane.get revision AND the runner content-delta counter into
    /// LastSequence; capture AgentStatus. Herdr's own revision is sticky on 0.8.2 — the
    /// content counter is the real advance signal.
    /// </summary>
    internal static async Task RefreshSurfaceAsync(IHerdrRunnerSession session, CancellationToken ct)
    {
        if (session.PaneChild is not HerdrPaneChild herdr)
            return;

        try
        {
            var (revision, contentSequence, status) = await herdr.RefreshStatusAsync(ct);
            session.FoldPaneSequence(revision, contentSequence);

            if (status is not null)
                session.ApplyHerdrAgentStatus(status, DateTime.UtcNow, publishEvent: false);
        }
        catch (Exception ex) when (ex is HerdrApiException or HerdrBackendUnavailableException)
        {
            session.Logger.LogDebug(ex, "Herdr pane.get refresh failed for session {SessionId}", session.SessionId);
        }
    }

    /// <summary>
    /// CARD-0162 / CARD-0186 S2: §6A evidence bar as a runtime check. Events are triggers only.
    /// OS-pid axis is consulted before any PaneClosed verdict so a herdr restart that left our
    /// child alive is the orphan case (kill by pid, RestartPresumedDead), not a clean close.
    /// Unreachable → no verdict (true). R13: healthy pane + replayed pane_closed → bar passes.
    /// </summary>
    internal static async Task<bool> VerifyLivenessAsync(IHerdrRunnerSession session, HerdrClient client, CancellationToken ct)
    {
        if (session.PaneChild is not HerdrPaneChild herdr || herdr.PaneId is null || herdr.Sidecar is null)
            return true;

        var sidecar = herdr.Sidecar;
        var placement = PlacementOf(session);
        await using var paneLease = placement is null ? null : await placement.LockPaneAsync(sidecar.PaneId, ct);
        try
        {
            try
            {
                _ = await client.PaneGetAsync(sidecar.PaneId, ct);
            }
            catch (HerdrApiException)
            {
                CloseAfterBarFailed(session, herdr, sidecar);
                return false;
            }

            if (sidecar.ChildPid is int childPid)
            {
                var proc = await client.PaneProcessInfoAsync(sidecar.PaneId, ct);
                var childPresent = proc.ForegroundProcesses?.Any(p => p.Pid == childPid) == true;
                if (!childPresent)
                {
                    CloseAfterBarFailed(session, herdr, sidecar);
                    return false;
                }
            }

            // ChildPid null: pane existence alone (weaker bar, stated honestly).
            return true;
        }
        catch (HerdrBackendUnavailableException)
        {
            // Unreachable is never evidence of death.
            return true;
        }
    }

    private static void CloseAfterBarFailed(IHerdrRunnerSession session, HerdrPaneChild herdr, HerdrPaneSidecar sidecar)
    {
        var logger = session.Logger;
        if (string.Equals(sidecar.Origin, HerdrPaneOrigins.Attached, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning(
                "HerdrOrphanNotOurs: pane {PaneId} session {SessionId} pid {Pid} was OS-alive but the sidecar is attached-origin; dropping sidecar, not killing",
                sidecar.PaneId, sidecar.SessionId, sidecar.ChildPid);
            herdr.RaiseVerifiedClosed(HerdrExitReasons.RestartPresumedDead);
            return;
        }

        var processLiveness = session.ProcessLiveness;
        if (sidecar.ChildPid is int pid && processLiveness.IsAlive(pid, sidecar.LaunchedAtUtc))
        {
            var killed = session.KillPidBestEffort(pid, sidecar.SessionId, sidecar.AcceptedStartedAt ?? DateTime.MinValue,
                ProcessStopTarget.Child, sidecar.ChildStartedAtUtc, sidecar.ChildLinuxIdentity);
            logger.LogWarning(killed
                ? "HerdrOrphanedChildKilled: pane {PaneId} session {SessionId} pid {Pid}; kill issued and exit observed"
                : "HerdrOrphanedChildStopUnconfirmed: pane {PaneId} session {SessionId} pid {Pid}; stop refused, failed or exit unobserved",
                sidecar.PaneId, sidecar.SessionId, pid);
            if (OperatingSystem.IsLinux() && !killed && processLiveness.IsAlive(pid, sidecar.LaunchedAtUtc)) return;
            herdr.RaiseVerifiedClosed(HerdrExitReasons.RestartPresumedDead);
            return;
        }

        herdr.RaiseVerifiedClosed(HerdrExitReasons.PaneClosed);
    }

    /// <summary>
    /// CARD-0186 S3: stamp <see cref="RunnerSessionDto.HerdrVerifiedAtUtc"/> only on a
    /// positive bar pass. Unreachable / pending / not-herdr never stamp — "I could not ask"
    /// is not evidence of liveness.
    /// </summary>
    internal static async Task<bool> TryStampVerifiedAsync(IHerdrRunnerSession session, HerdrClient client, CancellationToken ct)
    {
        if (session.IsPendingHerdr)
            return false;
        if (session.PaneChild is not HerdrPaneChild herdr || herdr.PaneId is null || herdr.Sidecar is null)
            return false;

        var placement = PlacementOf(session);
        await using var paneLease = placement is null ? null : await placement.LockPaneAsync(herdr.PaneId, ct);

        var sidecar = herdr.Sidecar;
        try
        {
            try
            {
                _ = await client.PaneGetAsync(sidecar.PaneId, ct);
            }
            catch (HerdrApiException)
            {
                CloseAfterBarFailed(session, herdr, sidecar);
                return false;
            }

            if (sidecar.ChildPid is int childPid)
            {
                var proc = await client.PaneProcessInfoAsync(sidecar.PaneId, ct);
                var childPresent = proc.ForegroundProcesses?.Any(p => p.Pid == childPid) == true;
                if (!childPresent)
                {
                    CloseAfterBarFailed(session, herdr, sidecar);
                    return false;
                }
            }

            session.StampHerdrVerified();
            return true;
        }
        catch (HerdrBackendUnavailableException)
        {
            return false;
        }
    }

    // ---- R6: the pending kill (moved from RunnerSession.KillPendingHerdr) -----------------------

    /// <summary>
    /// CARD-0186 S3: operator kill of a pending session. Delete the sidecar, kill the child
    /// by pid if OS-alive (positive identity), Exited(PaneLeftOpen) — the pane, if it still
    /// exists when herdr comes back, is not ours to close blind.
    /// </summary>
    internal static void KillPending(IHerdrRunnerSession session)
    {
        var sidecar = PendingSidecarOf(session);
        var attached = string.Equals(sidecar?.Origin, HerdrPaneOrigins.Attached, StringComparison.OrdinalIgnoreCase);
        var processLiveness = session.ProcessLiveness;
        if (!attached
            && sidecar?.ChildPid is int pid
            && processLiveness.IsAlive(pid, sidecar.LaunchedAtUtc))
        {
            var killed = session.KillPidBestEffort(pid, sidecar.SessionId, sidecar.AcceptedStartedAt ?? DateTime.MinValue,
                ProcessStopTarget.Child, sidecar.ChildStartedAtUtc, sidecar.ChildLinuxIdentity);
            if (OperatingSystem.IsLinux() && !killed && processLiveness.IsAlive(pid, sidecar.LaunchedAtUtc))
            {
                session.Logger.LogWarning("Pending session {SessionId} stop remains unobserved; retaining owner and sidecar", session.SessionId);
                return;
            }
        }

        HerdrPaneSidecar.TryDelete(session.Settings.SessionLogPath, session.SessionId);
        session.CompletePendingAsExited(
            attached ? HerdrExitReasons.Detached : HerdrExitReasons.PaneLeftOpen,
            attached ? 0 : null);
    }
}
