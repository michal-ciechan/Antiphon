using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Decides which set of delivery ceilings is in force, from the pseudoconsole ACTUALLY serving the
/// ptys we type into (CARD-0037 step 3).
///
/// <para><b>Why this is not just a constant.</b> CARD-0030 measured the paste path: with the shipped
/// <c>conpty.dll</c> + <c>OpenConsole.exe</c> in front of the pty, real Claude took 86 400 bytes in
/// one write with zero loss, while the inbox conhost in the same run kept 25%. So the ceilings can
/// be raised — but only where that binary is. A machine without the redistributable falls back to
/// the inbox conhost (<see cref="PtyBackendPolicy"/>), and there every old ceiling is still
/// load-bearing. Raising them unconditionally would re-open the original bug on exactly the machines
/// least able to notice.</para>
///
/// <para><b>Two independent facts have to agree.</b> The flag is process-wide and inherited
/// (<see cref="PtyBackendPolicy"/>), but the session runner is a SEPARATE PROCESS with its own
/// config, and its pty-hosts inherit ITS environment, not ours. A server told <c>modern</c> in front
/// of a runner that was not would type 43 KB briefs into a pty that clips at 1 KB — the original
/// failure, restored, with the ceilings' own log lines claiming otherwise. So the modern ceilings
/// are used only when this process resolves modern AND the runner does not contradict it
/// (<c>GET /capabilities</c>). Anything else is the inbox set.</para>
///
/// <para><b>Unknown is not modern.</b> A client that cannot answer (the in-proc adapters, every test
/// fake) leaves the local decision standing — it is evidence of nothing, and the local flag is still
/// the operator's stated intent for this process's own ptys. A client that answers <c>InboxConhost</c>
/// is evidence, and it downgrades, loudly.</para>
/// </summary>
public sealed class PtyDeliveryProfile
{
    /// <summary>How long a runner verdict is trusted before it is re-probed.</summary>
    private static readonly TimeSpan ProbeTtl = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Bound on one probe. The runner client's own timeout is the request timeout (100 s by
    /// default), and this probe runs on the startup path — a wedged runner must cost a few seconds
    /// and a fallback to the local decision, not a server that will not come up.
    /// </summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    private readonly IOptions<DelegationSettings> _settingsOptions;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PtyDeliveryProfile> _logger;
    private readonly TimeProvider _time;
    private readonly PtyBackendDecision _local;
    private readonly bool _localForwardsMarkers;
    private readonly object _gate = new();

    /// <summary>
    /// The cached probe verdict: which backend carries the body, whether its ptys forward the paste markers, and why. Only
    /// the verdict is cached; the numbers are built from the live <see cref="DelegationSettings"/> at every read, so an
    /// operator override of a ceiling key applies at once on every backend (CARD-2495 slice 2, Review 3924a055 D-1).
    /// </summary>
    private Verdict _verdict;
    private DateTimeOffset _probedAt = DateTimeOffset.MinValue;
    private Task? _probe;
    private string? _lastLogged;

    public PtyDeliveryProfile(
        IServiceScopeFactory scopeFactory,
        ILogger<PtyDeliveryProfile> logger,
        IOptions<DelegationSettings>? settings = null,
        TimeProvider? timeProvider = null,
        string? backendOverride = null,
        int? windowsBuild = null)
        : this(scopeFactory, logger, settings, timeProvider, PtyBackendPolicy.Resolve(backendOverride), windowsBuild)
    {
    }

    /// <summary>
    /// A profile whose local decision is GIVEN rather than resolved on this host: for a test host whose attached fake
    /// stands in for a pseudoconsole this machine cannot load (the modern pair off Windows). Only the verdict is given;
    /// the numbers are still built from the live <paramref name="settings"/> at every read, and a runner probe still
    /// corroborates or downgrades it exactly as for a resolved decision. Not reachable from DI, which takes public
    /// constructors only.
    /// </summary>
    internal PtyDeliveryProfile(
        IServiceScopeFactory scopeFactory,
        ILogger<PtyDeliveryProfile> logger,
        IOptions<DelegationSettings>? settings,
        TimeProvider? timeProvider,
        PtyBackendDecision local,
        int? windowsBuild = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _settingsOptions = settings ?? Microsoft.Extensions.Options.Options.Create(new DelegationSettings());
        _time = timeProvider ?? TimeProvider.System;
        _local = local;
        _localForwardsMarkers = windowsBuild is { } build
            ? PtyBackendPolicy.ForwardsPasteMarkers(_local.Backend, build)
            : PtyBackendPolicy.ForwardsPasteMarkers(_local.Backend);
        _verdict = new Verdict(_local.Backend, _localForwardsMarkers, _local.Reason);
        var ceilings = CeilingsFor(_verdict);

        // Said once, at startup, because a "modern" request that fell back is invisible from
        // everywhere else and silently re-arms the 1 KB clipping the old ceilings exist for.
        if (_local.RequiresWarning)
            _logger.LogWarning("PTY delivery ceilings: {Ceilings}", ceilings);
        else
            _logger.LogInformation("PTY delivery ceilings: {Ceilings}", ceilings);
    }

    /// <summary>This process's own resolution of the backend flag, before the runner is consulted.</summary>
    public PtyBackendDecision Local => _local;

    /// <summary>
    /// The ceilings in force. Cheap and non-blocking: builds them from the current verdict and the live settings, and
    /// kicks off a background re-probe when the verdict is stale, so a delivery never waits on the runner's HTTP.
    /// </summary>
    public PtyDeliveryCeilings Ceilings
    {
        get
        {
            EnsureFresh();
            return CeilingsFor(CurrentVerdict());
        }
    }

    /// <summary>Probe now and return the resulting ceilings — for startup and for tests.</summary>
    public async Task<PtyDeliveryCeilings> RefreshAsync(CancellationToken ct)
    {
        await ProbeAsync(ct);
        return CeilingsFor(CurrentVerdict());
    }

    private void EnsureFresh()
    {
        // Only a paste-path verdict needs corroboration: without the markers locally the ceilings
        // are already the conservative ones and the runner cannot raise them.
        if (!_localForwardsMarkers)
            return;

        lock (_gate)
        {
            if (_probe is { IsCompleted: false })
                return;
            if (_time.GetUtcNow() - _probedAt < ProbeTtl)
                return;
            _probedAt = _time.GetUtcNow();
            _probe = Task.Run(() => ProbeAsync(CancellationToken.None));
        }
    }

    private async Task ProbeAsync(CancellationToken ct)
    {
        // Nothing to corroborate: the conservative set is already in force and no runner answer can
        // raise it — the server types into its own in-proc ptys too, and the ceilings are one set
        // for the deployment. Also keeps every test host and every runner-less server off the wire.
        if (!_localForwardsMarkers)
            return;

        PtyBackend backend;
        var forwards = _localForwardsMarkers;
        string reason;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ProbeTimeout);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var client = scope.ServiceProvider.GetService<ISessionRunnerClient>();
            var capabilities = client is null ? null : await client.GetCapabilitiesAsync(deadline.Token);

            if (capabilities is null)
            {
                // No evidence either way — keep this process's own decision.
                backend = _local.Backend;
                reason = _local.Reason + "; runner did not report its backend";
            }
            else if (IsBackend(capabilities.PtyBackend, PtyBackend.ModernConPty)
                || capabilities.PtyForwardsPasteMarkers == true)
            {
                // A runner on the inbox conhost of a marker-forwarding build carries the same paste.
                backend = _local.Backend;
                reason = _local.Reason + "; runner agrees";
            }
            else
            {
                backend = PtyBackend.InboxConhost;
                forwards = false;
                reason =
                    $"this process resolved {_local.Backend} but the session runner is serving ptys with "
                    + $"{capabilities.PtyBackend} ({capabilities.PtyBackendReason}) — the ceilings follow the "
                    + "pty that actually carries the body, so the conservative set stays in force";
            }
        }
        // Our own deadline expiring is "no answer", which is no evidence — the caller cancelling is
        // the only cancellation that means stop.
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            backend = _local.Backend;
            reason = _local.Reason + "; runner backend probe failed: " + ex.Message;
            _logger.LogDebug(ex, "PTY backend probe against the session runner failed");
        }

        var verdict = new Verdict(backend, forwards, reason);
        lock (_gate)
        {
            _verdict = verdict;
            _probedAt = _time.GetUtcNow();
        }
        var resolved = CeilingsFor(verdict);

        // Log a CHANGE of verdict, not every probe: a five-minute heartbeat saying the same thing
        // is how a warning that matters gets ignored.
        if (_lastLogged == reason)
            return;
        _lastLogged = reason;
        if (backend != _local.Backend || forwards != _localForwardsMarkers)
            _logger.LogWarning("PTY delivery ceilings downgraded: {Ceilings}", resolved);
        else
            _logger.LogInformation("PTY delivery ceilings confirmed: {Ceilings}", resolved);
    }

    private Verdict CurrentVerdict()
    {
        lock (_gate) return _verdict;
    }

    /// <summary>The ceilings for a verdict, from the settings in force now (never a copy taken at startup or at a probe).</summary>
    private PtyDeliveryCeilings CeilingsFor(Verdict verdict)
    {
        var settings = _settingsOptions.Value;
        return verdict.Backend == PtyBackend.InboxConhost && verdict.ForwardsMarkers
            ? settings.InboxForwardingMarkersCeilings(verdict.Reason)
            : settings.CeilingsFor(verdict.Backend, verdict.Reason);
    }

    /// <summary>A probe verdict: the backend that carries the body, whether it forwards the paste markers, and why.</summary>
    private readonly record struct Verdict(PtyBackend Backend, bool ForwardsMarkers, string Reason);

    private static bool IsBackend(string reported, PtyBackend expected) =>
        string.Equals(reported, expected.ToString(), StringComparison.OrdinalIgnoreCase);
}
