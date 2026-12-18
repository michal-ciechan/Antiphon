using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// The runner's Herdr backend behind <see cref="IHerdrRunnerBackend"/> (Herdr extraction slice 7). It
/// holds the Herdr client, the placement coordinator and the named-tab resolver, and the Herdr branches
/// that used to sit inline in the session runtime: launch, attach, inspect and placement check, startup
/// adoption and the pending retry, the verified read and label following, and sidecar bookkeeping. The
/// session registry, launch gates, workspace admission and absence evidence stay in the runtime; since
/// slice 8 this class lives in the Herdr assembly and reaches them through
/// <see cref="IHerdrRunnerHost{TSession}"/>, in the same order and under the same locks as before.
/// <typeparamref name="TSession"/> is the runtime's session class, so the registry is the runtime's own
/// dictionary. The Herdr state of each session (its sidecars, placement claim and pane child inputs) is a
/// <see cref="HerdrSessionState"/> the session holds opaquely (slice 16; <see cref="IHerdrRunnerSession"/>).
/// </summary>
internal sealed class HerdrRunnerBackend<TSession> : IHerdrRunnerBackend
    where TSession : class, IHerdrRunnerSession
{
    private readonly IHerdrRunnerHost<TSession> _runtime;
    private readonly HerdrClient? _herdrClient;
    private readonly SessionRunnerSettings _settings;
    private readonly ILogger _logger;
    private readonly IProcessLivenessProbe _processLiveness;
    private readonly TimeProvider _labelClock;
    private readonly HerdrPlacementCoordinator _placement = new();
    private readonly HerdrNamedTabResolver _namedTabs = new(HerdrNamedTabResolver.HostLabelComparer);

    internal HerdrRunnerBackend(IHerdrRunnerHost<TSession> runtime, HerdrClient? herdrClient, SessionRunnerSettings settings,
        ILogger logger, IProcessLivenessProbe processLiveness, TimeProvider labelClock)
    {
        _runtime = runtime;
        _herdrClient = herdrClient;
        _settings = settings;
        _logger = logger;
        _processLiveness = processLiveness;
        _labelClock = labelClock;
        // CARD-1365 D-2: bound on one herdr pane.read served by a snapshot, resolved once from
        // SessionRunner:Herdr:PaneReadTimeoutMs (floor 250 ms) on the injected clock.
        PaneReadTimeout = TimeSpan.FromMilliseconds(
            Math.Max(250, _herdrClient?.Settings.PaneReadTimeoutMs ?? new HerdrSettings().PaneReadTimeoutMs));
    }

    // ---- R1 ------------------------------------------------------------------------------------

    public bool IsAvailable => _herdrClient is not null;

    public RunnerHerdrObservationDto? Observation
    {
        get
        {
            if (_herdrClient?.Settings.Enabled != true) return null;
            var (profile, at) = _herdrClient.LastValidation;
            if (profile is null) return null;

            var info = profile.Info;
            // Keep diagnostics to a short version token, even for an unverified peer.
            if (info.Version.Length > 64 || !char.IsAsciiLetterOrDigit(info.Version[0])
                || info.Version.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '+')))
                return null;

            var flags = profile.Capabilities;
            return new(info.Version, info.Protocol, at, new(info.Unverified, profile.ReplaysClosedPanes,
                profile.UnsupportedMethods(), flags is null ? null : new(flags.LiveHandoff,
                    flags.DetachedServerDaemon, flags.SurfaceInterest, flags.HealthCheck,
                    flags.SshAgentRegistration, flags.EndpointProtocolGeneration)));
        }
    }

    public TimeSpan PaneReadTimeout { get; }

    public HerdrPlacementCoordinator Placement => _placement;

    public void EnsureAvailable()
    {
        if (_herdrClient is null)
        {
            throw new HerdrBackendUnavailableException(
                "Herdr backend is not available in this runner process (HerdrClient was not registered).");
        }
    }

    // ---- R2 ------------------------------------------------------------------------------------

    public async Task LaunchAsync(IHerdrRunnerSession session, RunnerLaunchRequest request, CancellationToken ct)
    {
        // CARD-1813 A-5: a herdr pane inherits the herdr server's XDG_CACHE_HOME.
        // The per-session cache is pty-host only. See docs/herdr-sessions.md.
        if (request.InstalledGrokRulesReceipt is { } receipt)
            new HerdrPaneSidecar
            {
                SessionId = request.SessionId, GrokRulesReceipt = receipt, LaunchPending = true,
                WorkspaceKey = request.Herdr!.WorkspaceKey, WorkspaceId = "", TabId = "", PaneId = "",
                UpdatedAtUtc = DateTime.UtcNow,
                AcceptedStartedAt = request.AcceptedStartedAt,
            }.SaveAtomic(HerdrPaneSidecar.PathFor(_settings.SessionLogPath, request.SessionId));
        await _runtime.CreationEffectAsync(request.SessionId, "start");
        await session.StartHerdrAsync(
            request,
            _herdrClient!,
            () => CollectLiveAntiphonPanes(request.Herdr!.WorkspaceKey),
            () => _runtime.NotifyPaneSetChanged(),
            _placement,
            LookupBinding,
            ct);
        _runtime.NotifyPaneSetChanged();
    }

    // ---- R3 ------------------------------------------------------------------------------------

    /// <summary>CARD-0213: read-only pane snapshot. Nothing is written, typed, or renamed.</summary>
    public async Task<HerdrPaneInspectDto> InspectPaneAsync(string paneId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paneId);
        EnsureAvailable();
        await _herdrClient!.ConnectAndValidateAsync(ct);

        var child = new HerdrPaneChild(
            _herdrClient, _settings, _logger, () => Array.Empty<HerdrPaneAllocator.LivePane>(), _processLiveness);
        var dto = await child.InspectAsync(paneId, ct);
        var bound = FindBoundPane(paneId, exceptSessionId: null);
        return dto with { BoundToSessionId = bound?.SessionId, BoundOrigin = bound?.Origin };
    }

    public async Task<RunnerSessionDto> AttachAsync(HerdrAttachRequest request, string? checkout, CancellationToken ct)
    {
        if (request.SessionId == Guid.Empty)
            throw new ArgumentException("SessionId must not be empty.", nameof(request));
        ArgumentException.ThrowIfNullOrWhiteSpace(request.PaneId);
        EnsureAvailable();
        if (!HerdrAgentKinds.IsSupported(request.ExpectedKind))
        {
            throw new ArgumentException(
                $"Unsupported herdr agent kind '{request.ExpectedKind}'. Supported: {string.Join(", ", HerdrAgentKinds.Supported)}.",
                nameof(request));
        }

        await _herdrClient!.ConnectAndValidateAsync(ct);

        var bound = FindBoundPane(request.PaneId, exceptSessionId: request.SessionId);
        if (bound is { } holder)
        {
            throw new HerdrLaunchException(
                $"pane {request.PaneId} is bound to session {holder.SessionId:D} ({holder.Origin})",
                HerdrProblemTypes.PaneBound);
        }

        // CARD-1153: the marker follows herdr reachability (an unreachable herdr still writes nothing)
        // and precedes the runtime registration and the pane binding.
        _runtime.RecordCreationAttemptUnderGate(request.SessionId, request.AcceptedStartedAt);
        await _runtime.CreationEffectAsync(request.SessionId, "attach");
        var sessions = _runtime.SessionTable;
        var session = _runtime.NewRunnerSession(request.SessionId);
        session.BindAcceptedGeneration(request.AcceptedStartedAt);
        if (!sessions.TryAdd(request.SessionId, session))
        {
            if (sessions.TryGetValue(request.SessionId, out var existing)
                && existing.HasExited)
            {
                try { await existing.EnsureExitedHostGoneAsync(TimeSpan.FromSeconds(5), ct); }
                catch { await session.DisposeAsync(); throw; }
                if (!sessions.TryUpdate(request.SessionId, session, existing))
                {
                    await session.DisposeAsync();
                    throw new InvalidOperationException($"Session '{request.SessionId}' changed during attach.");
                }
                await existing.DisposeAsync();
            }
            else
            {
                await session.DisposeAsync();
                throw new InvalidOperationException($"Session '{request.SessionId}' is already running.");
            }
        }

        try
        {
            await session.AttachHerdrAsync(
                request,
                _herdrClient,
                () => CollectLiveAntiphonPanes(request.WorkspaceKey),
                () => _runtime.NotifyPaneSetChanged(),
                _placement,
                LookupBinding,
                checkout, ct);
            _runtime.NotifyPaneSetChanged();
            return session.ToDto();
        }
        catch
        {
            sessions.TryRemove(request.SessionId, out _);
            session.TearDownFailedLaunch();
            await session.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// CARD-0384: read-only named-tab placement classification. Never creates furniture,
    /// refreshes tokens, writes files, or leaves a claim.
    /// </summary>
    public async Task<HerdrPlacementCheckResult> CheckPlacementAsync(
        HerdrPlacementCheckRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Herdr);
        EnsureAvailable();
        await _herdrClient!.ConnectAndValidateAsync(ct);

        var listed = await _herdrClient.WorkspaceListAsync(ct);
        var workspaceId = HerdrPaneChild.FindExistingWorkspaceId(listed, request.Herdr);
        if (workspaceId is null || string.IsNullOrWhiteSpace(request.Herdr.TabLabel))
            return new HerdrPlacementCheckResult(HerdrNamedTabResolver.ActionCreate);

        var tabs = await _herdrClient.TabListAsync(workspaceId, ct);
        var matches = _namedTabs.MatchTabs(tabs, workspaceId, request.Herdr.TabLabel);
        if (matches.Count == 0)
            return new HerdrPlacementCheckResult(HerdrNamedTabResolver.ActionCreate, workspaceId);

        var panes = await _herdrClient.PaneListAsync(workspaceId, ct);
        var pick = _namedTabs.PickUniqueSinglePaneTab(tabs, panes, workspaceId, request.Herdr.TabLabel);
        if (pick is null)
            return new HerdrPlacementCheckResult(HerdrNamedTabResolver.ActionCreate, workspaceId);

        var pane = await _herdrClient.PaneGetAsync(pick.Pane.PaneId, ct);
        var proc = await _herdrClient.PaneProcessInfoAsync(pick.Pane.PaneId, ct);
        var expectedKind = string.IsNullOrEmpty(request.Herdr.AgentKind)
            ? HerdrAgentKinds.Claude
            : request.Herdr.AgentKind;
        var shellName = proc.ShellPid is int shell ? _processLiveness.TryGetProcessName(shell) : null;
        var occupant = _namedTabs.Classify(pane, proc, expectedKind, request.SessionId, shellName);
        if (occupant.Kind == NamedOccupantKind.Occupied
            || FindBoundPane(pick.Pane.PaneId, request.SessionId) is { Live: true })
        {
            throw new HerdrLaunchException(
                occupant.OccupiedDetail
                ?? $"pane {pick.Pane.PaneId} is occupied; not stolen",
                HerdrProblemTypes.PaneOccupied);
        }

        if (occupant.Kind == NamedOccupantKind.Adopt)
        {
            return new HerdrPlacementCheckResult(
                HerdrNamedTabResolver.ActionAdopt, workspaceId, pick.Tab.TabId, pick.Pane.PaneId);
        }

        return new HerdrPlacementCheckResult(
            HerdrNamedTabResolver.ActionRelaunch, workspaceId, pick.Tab.TabId, pick.Pane.PaneId);
    }

    // Runtime claims; the disposal locator store reads/captures files separately under the lease.
    // Include all matching claims, even the requested session and exited runtime history.
    public IReadOnlyList<HerdrPaneDisposalClaim> InspectDisposalClaims(string paneId)
    {
        var claims = new List<HerdrPaneDisposalClaim>();
        claims.AddRange(_placement.InspectPaneClaims(paneId)
            .Select(id => new HerdrPaneDisposalClaim(id, "placement", HerdrPaneOrigins.Launched, true)));
        foreach (var (id, session) in _runtime.SessionTable)
        {
            if (session.HerdrPaneId == paneId)
            {
                var retained = session.HerdrLocator;
                claims.Add(new(id, "runner", session.HerdrOrigin, !session.HasExited,
                    retained?.AgentKind, retained?.ChildPid, retained?.ChildStartedAtUtc));
            }
            if (session.PendingSidecar is { } pending && pending.PaneId == paneId)
                claims.Add(new(id, "pending-adoption", pending.Origin, true));
        }
        return claims;
    }

    private readonly record struct BoundPane(Guid SessionId, string Origin, bool Live);

    private PaneBinding? LookupBinding(string paneId, Guid? exceptSessionId) =>
        FindBoundPane(paneId, exceptSessionId) is { } bound
            ? new PaneBinding(bound.SessionId, bound.Origin, bound.Live)
            : null;

    /// <summary>
    /// A live session, on-disk sidecar, pending named claim, or another id's last-pane pointing at
    /// <paramref name="paneId"/>. Same-id last-pane is allowed (the operator is reclaiming their own pane).
    /// </summary>
    private BoundPane? FindBoundPane(string paneId, Guid? exceptSessionId)
    {
        if (_placement.FindPaneClaim(paneId, exceptSessionId) is { } claim)
            return new BoundPane(claim.SessionId, HerdrPaneOrigins.Launched, Live: true);

        var sessions = _runtime.SessionTable;
        foreach (var (id, session) in sessions)
        {
            if (exceptSessionId is Guid skip && id == skip)
                continue;
            if (session.HasExited)
                continue;
            if (string.Equals(session.HerdrPaneId, paneId, StringComparison.Ordinal))
                return new BoundPane(id, session.HerdrOrigin ?? HerdrPaneOrigins.Launched, Live: true);
            if (session.PendingSidecar is { } pending
                && string.Equals(pending.PaneId, paneId, StringComparison.Ordinal))
            {
                return new BoundPane(id, pending.Origin ?? HerdrPaneOrigins.Launched, Live: true);
            }
        }

        foreach (var sidecar in HerdrPaneSidecar.LoadAll(_settings.SessionLogPath))
        {
            if (exceptSessionId is Guid skip && sidecar.SessionId == skip)
                continue;
            if (!string.Equals(sidecar.PaneId, paneId, StringComparison.Ordinal))
                continue;
            if (sessions.TryGetValue(sidecar.SessionId, out var live) && live.HasExited)
                continue;
            return new BoundPane(sidecar.SessionId, sidecar.Origin ?? HerdrPaneOrigins.Launched, Live: true);
        }

        foreach (var last in HerdrLastPane.LoadAll(_settings.SessionLogPath))
        {
            if (exceptSessionId is Guid skip && last.SessionId == skip)
                continue;
            if (!string.Equals(last.PaneId, paneId, StringComparison.Ordinal))
                continue;
            return new BoundPane(last.SessionId, last.Origin, Live: false);
        }

        return null;
    }

    /// <summary>Live Antiphon herdr panes for the allocator (sidecar + still in this runner).</summary>
    private IReadOnlyList<HerdrPaneAllocator.LivePane> CollectLiveAntiphonPanes(string workspaceKey)
    {
        var sessions = _runtime.SessionTable;
        var reservedTabs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sidecar in HerdrPaneSidecar.LoadAll(_settings.SessionLogPath))
        {
            if (!string.Equals(sidecar.WorkspaceKey, workspaceKey, StringComparison.Ordinal))
                continue;
            if (string.IsNullOrWhiteSpace(sidecar.TabLabel))
                continue;
            if (string.Equals(sidecar.Origin, HerdrPaneOrigins.Attached, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!sessions.TryGetValue(sidecar.SessionId, out var live) || live.HasExited)
                continue;
            reservedTabs.Add(sidecar.TabId);
        }

        var result = new List<HerdrPaneAllocator.LivePane>();
        foreach (var sidecar in HerdrPaneSidecar.LoadAll(_settings.SessionLogPath))
        {
            if (!string.Equals(sidecar.WorkspaceKey, workspaceKey, StringComparison.Ordinal))
                continue;
            if (string.Equals(sidecar.Origin, HerdrPaneOrigins.Attached, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!sessions.TryGetValue(sidecar.SessionId, out var session) || session.HasExited)
                continue;
            if (reservedTabs.Contains(sidecar.TabId) || _placement.IsNamedTabReserved(sidecar.TabId))
                continue;
            // TabNumber unknown from sidecar alone — use 0 and let allocator order by TabId as tiebreak.
            // Callers that have tab.get can refine; for gap refill within one tab, number equality is fine.
            result.Add(new HerdrPaneAllocator.LivePane(
                sidecar.SessionId, sidecar.TabId, sidecar.PaneId, TabNumber: 0));
        }

        return result;
    }

    // ---- R4 ------------------------------------------------------------------------------------

    public void RecordWorkspaceCensus(IRunnerWorkspaceOwnership gate, IProcessLivenessProbe probe)
    {
        var herdrRoot = HerdrPaneSidecar.DirectoryFor(_settings.SessionLogPath);
        if (Directory.Exists(herdrRoot))
            foreach (var file in Directory.EnumerateFiles(herdrRoot, "*.json"))
            {
                var retained = HerdrPaneSidecar.TryLoad(file);
                if (retained is null || retained.SessionId == Guid.Empty || retained.SchemaVersion != 1)
                    gate.MarkCensusUnknown();
                else gate.RecordOwner(retained.Cwd, retained.SessionId,
                    () => retained.ChildPid is not int pid || probe.IsAlive(pid,
                        retained.ChildStartedAtUtc ?? retained.LaunchedAtUtc), HerdrOwnerGeneration(retained));
            }
    }

    public async Task AdoptAtStartupAsync(IProcessLivenessProbe probe, CancellationToken ct)
    {
        if (_herdrClient is not null)
        {
            var retentionDays = Math.Max(0, _herdrClient.Settings.LastPaneRetentionDays);
            if (retentionDays > 0)
                HerdrLastPane.DeleteOlderThan(_settings.SessionLogPath, TimeSpan.FromDays(retentionDays));
            await AdoptHerdrSessionsAsync(probe, ct);
        }
    }

    private static string HerdrOwnerGeneration(HerdrPaneSidecar sidecar) =>
        $"{sidecar.ChildPid}:{(sidecar.ChildStartedAtUtc ?? sidecar.LaunchedAtUtc).Ticks}";

    /// <summary>
    /// CARD-0160 §6A + CARD-0186 S2 OS-pid axis: adopt or mark-exited each
    /// <see cref="HerdrPaneSidecar"/>. Evidence order: socket, pane.get, ChildPid listed,
    /// then OS liveness before any PresumedDead/PaneClosed verdict. P7: Claude dies with
    /// herdr, so R2 (pane restored, pid not listed, OS-dead) is the live restart shape;
    /// R3/R5 orphan (OS-alive) is defensive. R6 (unreachable + OS-alive) is Pending.
    /// </summary>
    private async Task AdoptHerdrSessionsAsync(IProcessLivenessProbe probe, CancellationToken ct)
    {
        var sessions = _runtime.SessionTable;
        foreach (var candidate in HerdrPaneSidecar.LoadAll(_settings.SessionLogPath))
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(candidate.PaneId))
            {
                // CARD-2465: no pane to attach to, and the pane lock refuses a blank id; skip this one
                // sidecar so the rest of the sweep still adopts.
                _logger.LogWarning("Herdr adoption skipped sidecar {SidecarPath} for session {SessionId}: it has no pane id",
                    HerdrPaneSidecar.PathFor(_settings.SessionLogPath, candidate.SessionId), candidate.SessionId);
                continue;
            }
            using var attempt = _runtime.Startup.Begin("herdr-adoption", candidate.SessionId);
            await using var paneLease = await _placement.LockPaneAsync(candidate.PaneId, ct);
            var sidecar = HerdrPaneSidecar.TryLoad(HerdrPaneSidecar.PathFor(_settings.SessionLogPath, candidate.SessionId));
            if (sidecar is null || sidecar.PaneId != candidate.PaneId) continue;
            if (_runtime.WorkspaceUseGate is not null)
            {
                if (sidecar.Cwd != candidate.Cwd || HerdrOwnerGeneration(sidecar) != HerdrOwnerGeneration(candidate))
                    _runtime.WorkspaceUseGate.RecordOwner(sidecar.Cwd, sidecar.SessionId,
                        () => sidecar.ChildPid is not int pid || probe.IsAlive(pid,
                            sidecar.ChildStartedAtUtc ?? sidecar.LaunchedAtUtc), HerdrOwnerGeneration(sidecar));
                if (_runtime.WorkspaceUseGate.IsRetiring(sidecar.Cwd))
                {
                    sessions.TryAdd(sidecar.SessionId, _runtime.NewPendingHerdrSession(
                        HerdrSessionState.Pending(sidecar, _placement),
                        "workspace_ownership_conflict"));
                    continue;
                }
            }
            if (sessions.TryGetValue(sidecar.SessionId, out var existingHerdr))
            {
                if (sidecar.AcceptedStartedAt is { } sidecarGeneration
                    && !SessionGeneration.Equal(existingHerdr.AcceptedStartedAt, sidecarGeneration))
                {
                    _ = _runtime.NewAdoptedHerdrExitedSession(
                        HerdrSessionState.Retired(sidecar), HerdrExitReasons.RestartPresumedDead);
                }

                continue;
            }
            _runtime.RecordAdoptedAttempt(sidecar.SessionId, sidecar.AcceptedStartedAt);
            await _runtime.CreationEffectAsync(sidecar.SessionId, "adoption");
            var verdict = await EvaluateHerdrBarAsync(sidecar, probe, ct);
            switch (verdict)
            {
                case HerdrBarVerdict.Adopt:
                    var session = _runtime.NewRunnerSession(sidecar.SessionId);
                    session.BindAcceptedGeneration(sidecar.AcceptedStartedAt);
                    var adopted = await RecordLegacyLinuxIdentityAsync(sidecar, probe, ct);
                    await session.AdoptHerdrAsync(adopted, _herdrClient!, () => _runtime.NotifyPaneSetChanged(), _placement, LookupBinding, ct);
                    sessions.TryAdd(sidecar.SessionId, session);
                    _runtime.NotifyPaneSetChanged();
                    _logger.LogInformation(
                        "Adopted herdr pane {PaneId} for session {SessionId} (child pid {Pid})",
                        sidecar.PaneId, sidecar.SessionId, sidecar.ChildPid);
                    break;
                case HerdrBarVerdict.RestartPresumedDead:
                    RegisterHerdrExited(sidecar, HerdrExitReasons.RestartPresumedDead);
                    break;
                case HerdrBarVerdict.ChildGone:
                    RegisterHerdrExited(sidecar, HerdrExitReasons.ChildGone);
                    break;
                case HerdrBarVerdict.Unreachable:
                    var pending = _runtime.NewPendingHerdrSession(
                        HerdrSessionState.Pending(sidecar, _placement), HerdrPendingReasons.Unreachable);
                    sessions.TryAdd(sidecar.SessionId, pending);
                    _logger.LogWarning(
                        "Herdr unreachable while adopting session {SessionId}; registered Pending ({Reason}); sidecar retained",
                        sidecar.SessionId, HerdrPendingReasons.Unreachable);
                    break;
            }
            attempt.Complete(1, verdict.ToString());
        }
    }

    private enum HerdrBarVerdict { Adopt, RestartPresumedDead, ChildGone, Unreachable }

    /// <summary>
    /// CARD-0186 §5 bar. Socket, pane.get, ChildPid listed, then OS before any death verdict.
    /// Orphan kills (R3/R5) run as a side effect of RestartPresumedDead.
    /// </summary>
    private async Task<HerdrBarVerdict> EvaluateHerdrBarAsync(
        HerdrPaneSidecar sidecar, IProcessLivenessProbe probe, CancellationToken ct)
    {
        try
        {
            await _herdrClient!.ConnectAndValidateAsync(ct);
            try
            {
                _ = await _herdrClient.PaneGetAsync(sidecar.PaneId, ct);
            }
            catch (HerdrApiException)
            {
                // R4/R5: unknown pane. OS-alive → orphan kill (R5); then RestartPresumedDead.
                var killed = TryKillOrphanedChild(sidecar, probe);
                return OperatingSystem.IsLinux() && !killed && IsOsAlive(sidecar, probe)
                    && !string.Equals(sidecar.Origin, HerdrPaneOrigins.Attached, StringComparison.OrdinalIgnoreCase)
                    ? HerdrBarVerdict.Unreachable : HerdrBarVerdict.RestartPresumedDead;
            }

            var proc = await _herdrClient.PaneProcessInfoAsync(sidecar.PaneId, ct);
            var childPresent = sidecar.ChildPid is int child
                && proc.ForegroundProcesses?.Any(p => p.Pid == child) == true;
            if (!childPresent)
            {
                // R2/R3: restored-but-empty (P7) or orphan. OS-alive → kill by pid (R3).
                var killed = TryKillOrphanedChild(sidecar, probe);
                return OperatingSystem.IsLinux() && !killed && IsOsAlive(sidecar, probe)
                    && !string.Equals(sidecar.Origin, HerdrPaneOrigins.Attached, StringComparison.OrdinalIgnoreCase)
                    ? HerdrBarVerdict.Unreachable : HerdrBarVerdict.RestartPresumedDead;
            }

            // R1: pid present — also require pane.read to answer.
            _ = await _herdrClient.PaneReadAsync(sidecar.PaneId, "visible", stripAnsi: true, lines: 1, ct);
            return HerdrBarVerdict.Adopt;
        }
        catch (HerdrBackendUnavailableException)
        {
            // R7: unreachable + OS-dead → ChildGone (needs no socket). R6: OS-alive → Pending.
            return IsOsAlive(sidecar, probe) ? HerdrBarVerdict.Unreachable : HerdrBarVerdict.ChildGone;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Herdr adoption bar failed for session {SessionId}; treating as RestartPresumedDead",
                sidecar.SessionId);
            var killed = TryKillOrphanedChild(sidecar, probe);
            return OperatingSystem.IsLinux() && !killed && IsOsAlive(sidecar, probe)
                && !string.Equals(sidecar.Origin, HerdrPaneOrigins.Attached, StringComparison.OrdinalIgnoreCase)
                ? HerdrBarVerdict.Unreachable : HerdrBarVerdict.RestartPresumedDead;
        }
    }

    /// <summary>
    /// CARD-0186 S3: the herdr pending arm of the vanish sweep. For each pending session, re-run
    /// the §5 bar (R1 adopt in place + SessionAdopted; R2–R5 / R7 publish SessionExited).
    /// </summary>
    public async Task RetryPendingAsync(List<Guid> marked, IProcessLivenessProbe probe, CancellationToken ct)
    {
        if (_herdrClient is null)
            return;

        foreach (var (sessionId, session) in _runtime.SessionTable)
        {
            if (!session.IsPendingHerdr)
                continue;

            var before = session.ToDto().Status;
            await RetryPendingHerdrAsync(session, probe, ct);
            if (session.HasExited && before != "Exited")
                marked.Add(sessionId);
        }
    }

    private async Task RetryPendingHerdrAsync(
        TSession session, IProcessLivenessProbe probe, CancellationToken ct)
    {
        var sidecar = session.PendingSidecar;
        if (sidecar is null || _herdrClient is null)
            return;

        await using var workspace = _runtime.WorkspaceUseGate is null ? null :
            await _runtime.WorkspaceUseGate.AcquireRetainedUseAsync(sidecar.Cwd, sidecar.SessionId, HerdrOwnerGeneration(sidecar),
                () => sidecar.ChildPid is not int pid || probe.IsAlive(pid,
                    sidecar.ChildStartedAtUtc ?? sidecar.LaunchedAtUtc), ct);
        if (_runtime.WorkspaceUseGate?.IsRetiring(sidecar.Cwd) == true) return;

        await using var paneLease = await _placement.LockPaneAsync(sidecar.PaneId, ct);
        if (!session.IsPendingHerdr || session.PendingSidecar != sidecar) return;

        var verdict = await EvaluateHerdrBarAsync(sidecar, probe, ct);
        switch (verdict)
        {
            case HerdrBarVerdict.Adopt:
                var adopted = await RecordLegacyLinuxIdentityAsync(sidecar, probe, ct);
                await session.AdoptHerdrAsync(adopted, _herdrClient, () => _runtime.NotifyPaneSetChanged(), _placement, LookupBinding,
                    ct, _runtime.BeforePendingHerdrPublicationAsync);
                _runtime.NotifyPaneSetChanged();
                _logger.LogInformation(
                    "Pending herdr session {SessionId} adopted after herdr returned (pane {PaneId})",
                    sidecar.SessionId, sidecar.PaneId);
                break;
            case HerdrBarVerdict.RestartPresumedDead:
                session.CompletePendingAsExited(HerdrExitReasons.RestartPresumedDead);
                HerdrPaneSidecar.Retire(_settings.SessionLogPath, sidecar.SessionId, HerdrExitReasons.RestartPresumedDead);
                _logger.LogWarning(
                    "Pending herdr session {SessionId} exited ({Reason}) once herdr answered",
                    sidecar.SessionId, HerdrExitReasons.RestartPresumedDead);
                break;
            case HerdrBarVerdict.ChildGone:
                session.CompletePendingAsExited(HerdrExitReasons.ChildGone);
                HerdrPaneSidecar.Retire(_settings.SessionLogPath, sidecar.SessionId, HerdrExitReasons.ChildGone);
                _logger.LogWarning(
                    "Pending herdr session {SessionId} exited ({Reason}); child is OS-dead",
                    sidecar.SessionId, HerdrExitReasons.ChildGone);
                break;
            case HerdrBarVerdict.Unreachable:
                break;
        }
    }

    /// <summary>
    /// CARD-0186 R3/R5: kill our named child by pid only on positive identity (pid + start time).
    /// P7 never hit this live (Claude dies with herdr); the arm is defensive.
    /// </summary>
    private bool TryKillOrphanedChild(HerdrPaneSidecar sidecar, IProcessLivenessProbe probe)
    {
        if (sidecar.ChildPid is not int pid)
            return false;
        if (!probe.IsAlive(pid, sidecar.LaunchedAtUtc))
            return false;
        if (string.Equals(sidecar.Origin, HerdrPaneOrigins.Attached, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "HerdrOrphanNotOurs: pane {PaneId} session {SessionId} pid {Pid} was OS-alive but the sidecar is attached-origin; dropping sidecar, not killing",
                sidecar.PaneId, sidecar.SessionId, pid);
            return false;
        }

        var killed = _runtime.KillPidBestEffort(pid, sidecar.SessionId, sidecar.AcceptedStartedAt ?? DateTime.MinValue,
            ProcessStopTarget.Child, sidecar.ChildStartedAtUtc, sidecar.ChildLinuxIdentity);
        _logger.LogWarning(killed
            ? "HerdrOrphanedChildKilled: pane {PaneId} session {SessionId} pid {Pid}; kill issued and exit observed"
            : "HerdrOrphanedChildStopUnconfirmed: pane {PaneId} session {SessionId} pid {Pid}; stop refused, failed or exit unobserved",
            sidecar.PaneId, sidecar.SessionId, pid);
        return killed;
    }

    /// <summary>
    /// CARD-1621: a sidecar written before CARD-1619 has no Linux identity, so every later stop of
    /// its child is refused. R1 adoption has just found the pid in our pane. Record the identity
    /// only when the pane still lists the pid between two equal kernel identity reads, so the
    /// recorded generation is the one herdr listed. Anything less leaves the sidecar unchanged.
    /// </summary>
    private async Task<HerdrPaneSidecar> RecordLegacyLinuxIdentityAsync(
        HerdrPaneSidecar sidecar, IProcessLivenessProbe probe, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux() || sidecar.ChildLinuxIdentity is not null || sidecar.ChildPid is not int pid
            || string.Equals(sidecar.Origin, HerdrPaneOrigins.Attached, StringComparison.OrdinalIgnoreCase))
            return sidecar;
        LinuxProcessIdentity? before;
        try
        {
            before = LinuxProcessIdentity.TryRead(pid);
            if (before is null || !probe.IsAlive(pid, sidecar.ChildStartedAtUtc ?? sidecar.LaunchedAtUtc))
                return sidecar;
            var proc = await _herdrClient!.PaneProcessInfoAsync(sidecar.PaneId, ct);
            if (proc.ForegroundProcesses?.Any(p => p.Pid == pid) != true
                || LinuxProcessIdentity.TryRead(pid) != before)
                return sidecar;
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            // A failed check changes nothing and never fails adoption (CARD-1621 D-1): any herdr or
            // probe fault leaves the sidecar unproven. Only the caller's own cancellation propagates.
            _logger.LogWarning(
                "Herdr sidecar identity check for session {SessionId} failed ({ExceptionType}); sidecar left unchanged",
                sidecar.SessionId, ex.GetType().Name);
            return sidecar;
        }

        var upgraded = sidecar with { ChildLinuxIdentity = before };
        try
        {
            upgraded.SaveAtomic(HerdrPaneSidecar.PathFor(_settings.SessionLogPath, sidecar.SessionId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GrokRulesTransportException)
        {
            // The in-memory owner still carries the proof; the next adoption retries the write.
            _logger.LogWarning(ex, "Herdr sidecar identity upgrade for session {SessionId} was not persisted", sidecar.SessionId);
            return upgraded;
        }
        _logger.LogInformation(
            "Recorded Linux start identity for legacy herdr sidecar {SessionId} (pid {Pid}) at adoption",
            sidecar.SessionId, pid);
        return upgraded;
    }

    private static bool IsOsAlive(HerdrPaneSidecar sidecar, IProcessLivenessProbe probe) =>
        sidecar.ChildPid is int pid && probe.IsAlive(pid, sidecar.LaunchedAtUtc);

    private void RegisterHerdrExited(HerdrPaneSidecar sidecar, string reason)
    {
        var exited = _runtime.NewAdoptedHerdrExitedSession(HerdrSessionState.Retired(sidecar), reason);
        _runtime.SessionTable.TryAdd(sidecar.SessionId, exited);
        HerdrPaneSidecar.Retire(_settings.SessionLogPath, sidecar.SessionId, reason);
        _logger.LogWarning(
            "Herdr pane {PaneId} for session {SessionId} registered as Exited ({Reason})",
            sidecar.PaneId, sidecar.SessionId, reason);
    }

    // ---- R5 / R7 -------------------------------------------------------------------------------

    /// <summary>
    /// CARD-0161: for herdr sessions, refresh LastSequence + AgentStatus via one pane.get before
    /// answering. CARD-0186 S3: stamps <see cref="RunnerSessionDto.HerdrVerifiedAtUtc"/> after a
    /// passing liveness verify. List() stays cheap (no herdr calls) and reports the last stamp.
    /// </summary>
    public async Task<RunnerSessionDto> ReadVerifiedAsync(IHerdrRunnerSession session, CancellationToken ct)
    {
        if (session.LabelChild?.LabelObservationInFlight == true) return session.ToDto();
        if (_herdrClient is not null)
            await session.TryStampHerdrVerifiedAsync(_herdrClient, ct);
        await session.RefreshHerdrSurfaceAsync(ct);
        await ObserveLabelsAsync(session, ct);
        var observation = session.LabelChild is { } child
            ? await child.ReadLabelObservationAsync(_labelClock, () => OwnsLabelSession(session), ct) : null;
        return session.ToDto() with { LabelObservation = observation };
    }

    private bool OwnsLabelSession(IHerdrRunnerSession session) =>
        _runtime.SessionTable.TryGetValue(session.ToDto().SessionId, out var current) && ReferenceEquals(current, session)
        && session.ToDto().Status == "Running";

    public Task ObserveLabelsAsync(IHerdrRunnerSession session, CancellationToken ct) =>
        session.LabelChild is { } child && OwnsLabelSession(session)
            ? child.FollowLabelsAsync(_labelClock, () => OwnsLabelSession(session), ct) : Task.CompletedTask;

    public async Task SweepLabelsAsync(CancellationToken ct)
    {
        foreach (var pane in _runtime.LiveHerdrPanes())
        {
            ct.ThrowIfCancellationRequested();
            await ObserveLabelsAsync(pane.Session, ct);
        }
    }

    // ---- R6 ------------------------------------------------------------------------------------

    public bool HasDurableSidecar(Guid sessionId) =>
        File.Exists(HerdrPaneSidecar.PathFor(_settings.SessionLogPath, sessionId));

    public void ForgetSidecar(Guid sessionId) =>
        _runtime.DeleteFileBestEffort(HerdrPaneSidecar.PathFor(_settings.SessionLogPath, sessionId));
}
