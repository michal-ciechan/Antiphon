using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0082 S3 / CARD-0083 S5: once-a-minute idle+full scan that enqueues a verified
/// <c>/compact</c> through the existing session queue. Eligibility is every Running session
/// whose <c>ContextWindowUsage</c> contract is Supported or Degraded (claimed or not) — both
/// mean a usage signal exists. Unknown and Unsupported stay out of the query. Per-agent
/// overrides apply only when an Agent's PersistentSessionId claims the session.
///
/// Singleton: the in-memory per-session attempt stamp has to survive the hosted service's
/// per-tick scope, or two ticks a few seconds apart would double-fire inside the delivery window.
/// A server restart losing the stamp can at worst re-attempt a compact whose preconditions still
/// hold — wasteful once, not harmful. The durable cooldown is transcript rows.
///
/// <para>This sweep is idle-time maintenance by design (CARD-0153). A working session is out of
/// scope even at &gt;100% fullness: compacting a mid-turn session types into a working composer
/// (the CARD-0041 auto-boundary rule exists because ending a turn mid-turn is wrong). A wedged
/// working session is <c>TaskProgressStalled</c>'s business. Below
/// <see cref="ContextCompactionSettings.HardContextPercent"/> the <c>IdleMinutes</c> and
/// <c>working=false</c> gates do not move.</para>
///
/// <para>Over-ceiling backstop (2026-12-14): an always-busy session (the orchestrator) never
/// passes the idle gate, so at or above <c>HardContextPercent</c> the idle and working gates are
/// skipped and the cooldown shortens to <c>HardCooldownMinutes</c>. That does not type into a
/// working composer: the body is queued <c>WhenIdle</c> like every other enqueue here, so it is
/// delivered when the current turn ends.</para>
///
/// <para>CARD-1729 Phase 9: each step resolves <see cref="IContextCompactionStore"/> (and, for an owner's incident,
/// <see cref="IUnitOfWork"/>) from the same scope it opened for the context before.</para>
/// </summary>
public sealed class ContextCompactionService
{
    /// <summary>
    /// The trigger body. Instructions do two jobs: a better summary, and a body long enough that
    /// CARD-0055's confirmation is a real text match (raw typed record AND the wrapper), never
    /// the weak arm. A bare 8-char <c>/compact</c> would fall through.
    /// </summary>
    public const string CompactTriggerBody =
        "/compact Focus the summary on: current task state, key decisions and their reasons, "
        + "file paths touched, and anything you committed or still owe.";

    public const string CompactCommandName = "/compact";

    /// <summary>
    /// Covers the seconds-wide window between enqueue and the <c>/compact</c> landing as a
    /// transcript row (which is what the durable cooldown reads). Longer than one sweep period,
    /// shorter than the 24 h transcript cooldown.
    /// </summary>
    internal static readonly TimeSpan AttemptStampTtl = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<Guid, DateTime> _attempts = new();
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly SessionMessageQueueService _queue;
    private readonly AgentSessionRuntime _runtime;
    private readonly ContextCompactionSettings _settings;
    private readonly ContextWindowSettings _window;
    private readonly TimeProvider _time;
    private readonly ILogger<ContextCompactionService> _logger;

    public ContextCompactionService(
        IServiceScopeFactory scopeFactory,
        SessionMessageQueueService queue,
        AgentSessionRuntime runtime,
        IOptions<ContextCompactionSettings> settings,
        IOptions<ContextWindowSettings> window,
        TimeProvider time,
        ILogger<ContextCompactionService> logger)
    {
        _scopeFactory = scopeFactory;
        _queue = queue;
        _runtime = runtime;
        _settings = settings.Value;
        _window = window.Value;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Kinds whose <c>ContextWindowUsage</c> contract is Supported or Degraded. Closed list so
    /// the sweep query can <c>IN</c>-filter at the database; Unknown and Unsupported never leave
    /// the store.
    /// </summary>
    internal static readonly AgentKind[] ContextWindowEligibleKinds =
        Enum.GetValues<AgentKind>().Where(IsContextWindowEligible).ToArray();

    /// <summary>
    /// True when the kind's context-window contract says a usage signal exists (Supported or
    /// Degraded). Unknown (survey debt) and Unsupported (settled no) stay out.
    /// </summary>
    internal static bool IsContextWindowEligible(AgentKind kind)
    {
        if (!Enum.IsDefined(kind))
            return false;
        var state = ProviderContractCatalog.For(kind).ContextWindowUsage.State;
        return state is AgentTuiCapabilityState.Supported or AgentTuiCapabilityState.Degraded;
    }

    /// <summary>
    /// Scan running sessions whose context-window contract is Supported or Degraded; enqueue at
    /// most one compact per eligible session. Returns how many sessions this pass actually
    /// enqueued for. Other sessions may ride along on a shared database — callers must not
    /// assert on this number as a global count.
    /// </summary>
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        List<(Guid Id, string? EffectiveModelId, AgentKind Kind)> sessions = [];
        Dictionary<Guid, Agent> owners = [];
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IContextCompactionStore>();
            // Running sessions whose context-window contract is Supported or Degraded: an IN over
            // ContextWindowEligibleKinds, so Unknown and Unsupported kinds never leave the database.
            var rows = await store.ListRunningSessionsAsync(ContextWindowEligibleKinds, ct);
            sessions = rows.Select(s => (s.Id, s.EffectiveModelId, s.AgentKind)).ToList();
            if (sessions.Count == 0)
                return 0;

            var idTexts = sessions.Select(s => s.Item1.ToString("D")).ToList();
            var claimed = await store.ListClaimingAgentsAsync(idTexts, ct);
            owners = new Dictionary<Guid, Agent>();
            foreach (var agent in claimed)
            {
                if (Guid.TryParse(agent.PersistentSessionId, out var sid) && !owners.ContainsKey(sid))
                    owners[sid] = agent;
            }
        }

        var now = UtcNow();
        var fired = 0;
        foreach (var (sessionId, effectiveModelId, kind) in sessions)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                owners.TryGetValue(sessionId, out var owner);
                if (await ProcessSessionAsync(sessionId, effectiveModelId, kind, owner, now, ct))
                    fired++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Auto-compact sweep failed for session {SessionId}", sessionId);
            }
        }

        return fired;
    }

    private async Task<bool> ProcessSessionAsync(
        Guid sessionId,
        string? effectiveModelId,
        AgentKind kind,
        Agent? owner,
        DateTime now,
        CancellationToken ct)
    {
        var resolved = ContextCompaction.Resolve(_settings, owner);

        if (owner is not null && StandingSpecialistSeatPolicy.IsCheck(owner))
            return false;

        await ObserveTimedOutCompactsAsync(sessionId, owner, now, ct);

        if (!resolved.Enabled)
            return false;
        if (RecentlyAttempted(sessionId, now))
            return false;
        if (!_runtime.ListLiveSessions().Contains(sessionId))
            return false;

        if (!await IsEligibleFromStoreAsync(sessionId, effectiveModelId, kind, resolved, now, pullFirst: false, ct))
            return false;

        // Pull before acting: no destructive-ish action on "the transcript doesn't show activity"
        // without a pull. Recompute idle-for, fullness, and working from stored rows after.
        await _runtime.CatchUpTranscriptAsync(sessionId, ct);

        if (!await IsEligibleFromStoreAsync(sessionId, effectiveModelId, kind, resolved, UtcNow(), pullFirst: true, ct))
            return false;

        Stamp(sessionId, UtcNow());
        await _queue.EnqueueAsync(
            sessionId, CompactTriggerBody, MessageSendMode.WhenIdle, ct,
            origin: QueuedMessageOrigin.Supervision);

        _logger.LogInformation(
            "Auto-compact enqueued for session {SessionId} (owner={Owner}, idleMinutes={IdleMinutes}, contextPercent={ContextPercent}, hardContextPercent={HardContextPercent})",
            sessionId, owner?.Name ?? "<unclaimed>", resolved.IdleMinutes, resolved.ContextPercent, _settings.HardContextPercent);
        return true;
    }

    /// <summary>
    /// Cheap stored-row eligibility. <paramref name="pullFirst"/> is documentation — the caller
    /// decides whether CatchUp already ran; this always reads what is in the DB now.
    /// </summary>
    private async Task<bool> IsEligibleFromStoreAsync(
        Guid sessionId,
        string? effectiveModelId,
        AgentKind kind,
        ResolvedContextCompaction resolved,
        DateTime now,
        bool pullFirst,
        CancellationToken ct)
    {
        _ = pullFirst;
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IContextCompactionStore>();

        var stillRunning = await store.IsRunningAsync(sessionId, ct);
        if (!stillRunning)
            return false;

        if (await HasOpenSupervisionCompactAsync(store, sessionId, now, ct))
            return false;

        // A working session is ineligible below the hard threshold. With the backstop disabled,
        // read that before the facts so a live session does not pay for the facts read.
        var hardPercent = _settings.HardContextPercent;
        var working = await store.IsWorkingAsync(sessionId, WorkingReadCaller(), ct);
        if (working && hardPercent <= 0)
            return false;

        // Facts are maintained as rows are stored. A session that has never been ingested through
        // the server falls back to three narrow reads. This sweep does not write the snapshot.
        var facts = await store.ReadFactsAsync(sessionId, ct) ?? SessionCompactionTracker.FromReads(
            sessionId,
            await store.ReadNewestActivityAsync(sessionId, ct),
            await store.ReadCompactSignalsAsync(sessionId, ct),
            await store.ReadUsageInputsAsync(sessionId, ct));

        // No activity: unknown on both idle and fullness. Bind-failed sessions skip.
        if (facts.NewestActivityAt is not DateTime newest)
            return false;

        var idle = now - newest >= TimeSpan.FromMinutes(resolved.IdleMinutes);
        if (!idle && hardPercent <= 0)
            return false;

        var usage = SessionContextUsage.Compute(
            SessionCompactionTracker.ToContextRows(facts), effectiveModelId, _window, _logger,
            ProviderContractCatalog.For(kind).ContextWindowUsage);
        if (usage.Fullness is not double fullness)
            return false;
        if (fullness * 100.0 < resolved.ContextPercent)
            return false;

        // Over the hard threshold: no idle or working gate, and the short cooldown floor.
        // Under it: exactly the idle-time rules (not working, idle for IdleMinutes, 24 h cooldown).
        var overHard = hardPercent > 0 && fullness * 100.0 >= hardPercent;
        if (!overHard && (working || !idle))
            return false;

        var cooldown = overHard
            ? TimeSpan.FromMinutes(_settings.HardCooldownMinutes)
            : TimeSpan.FromHours(_settings.CooldownHours);
        var cooldownFrom = now - cooldown;
        if (facts.CooldownSignalAt is DateTime signal && signal >= cooldownFrom)
            return false;

        // Detection (fullness, incidents, attention) stays kind-open. Only the typing
        // intervention is gated: a Grok /compact writes no user chunk, so CARD-0055
        // delivery verification would read NoTranscriptRecord and walk the kill path
        // on a healthy always-on session (CARD-0157). Unknown behaves as Unsupported.
        if (ProviderContractCatalog.For(kind).RefocusCompact.State
            != AgentTuiCapabilityState.Supported)
        {
            return false;
        }

        return true;
    }

    private async Task ObserveTimedOutCompactsAsync(
        Guid sessionId, Agent? owner, DateTime now, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IContextCompactionStore>();
        var cutoff = now - TimeSpan.FromMinutes(_settings.BoundaryTimeoutMinutes);

        var timedOut = await store.ListTimedOutSupervisionMessagesAsync(sessionId, cutoff, ct);
        if (timedOut.Count == 0)
            return;

        var alreadyRaised = await HasAutoCompactFailedSinceAsync(store, sessionId, timedOut[0].SentAt!.Value, ct);
        if (alreadyRaised)
            return;

        var floor = timedOut.Min(m => m.LastDeliveryBaselineSequence ?? 0);
        var boundaryLanded = await store.HasManualCompactBoundaryAfterAsync(sessionId, floor, ct);
        if (boundaryLanded)
            return;

        var message =
            $"Idle auto-compact on session {sessionId:D} was submitted at {timedOut[0].SentAt:u} "
            + $"but no (manual) CompactBoundary appeared within {_settings.BoundaryTimeoutMinutes} minutes.";
        await RaiseAutoCompactFailedAsync(scope, sessionId, owner, message, "BoundaryTimeout", ct);
    }

    private async Task<bool> HasOpenSupervisionCompactAsync(
        IContextCompactionStore store, Guid sessionId, DateTime now, CancellationToken ct)
    {
        // A Pending row is in flight (or waiting for the idle path). A Sent row still inside
        // the boundary-timeout window may yet land a CompactBoundary. Older Sent rows have
        // either succeeded (cooldown from the boundary) or timed out (incident already raised).
        var sentCutoff = now - TimeSpan.FromMinutes(_settings.BoundaryTimeoutMinutes);
        return await store.HasOpenSupervisionMessageAsync(sessionId, sentCutoff, ct);
    }

    private static Task<bool> HasAutoCompactFailedSinceAsync(
        IContextCompactionStore store, Guid sessionId, DateTime sinceUtc, CancellationToken ct) =>
        store.HasAutoCompactFailedSinceAsync(sessionId, AutoCompactFailedDedupKey(sessionId), sinceUtc, ct);

    private async Task RaiseAutoCompactFailedAsync(
        IServiceScope scope,
        Guid sessionId,
        Agent? owner,
        string message,
        string failureReason,
        CancellationToken ct)
    {
        if (owner is not null)
        {
            var supervisor = scope.ServiceProvider.GetRequiredService<AgentSupervisorService>();
            await supervisor.RecordIncidentAsync(
                owner.Id,
                sessionId,
                AgentIncidentKind.AutoCompactFailed,
                AlertSeverity.Warning,
                message,
                failureReason: failureReason,
                ct: ct);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveAsync(ct);
            return;
        }

        // Unclaimed: no Agent row to hang an incident on (AgentIncident.AgentId is required).
        // Raise a standalone Warning alert with the session id so it is still visible in the
        // alerts feed, and log — the same "notify nobody, do not swallow" shape as an unowned
        // ChannelReplyLost (which also has no caller).
        _logger.LogWarning(
            "AUTO-COMPACT FAILED on unclaimed session {SessionId}: {Message} ({Reason})",
            sessionId, message, failureReason);

        var alerts = scope.ServiceProvider.GetService<IAlertService>();
        if (alerts is null)
            return;
        await alerts.RaiseAsync(
            new AlertRaise(
                AlertSeverity.Warning,
                Source: "supervisor",
                Title: $"{AgentIncidentKind.AutoCompactFailed}: idle auto-compact",
                Detail: message,
                DedupKey: AutoCompactFailedDedupKey(sessionId),
                AgentId: null,
                SessionId: sessionId),
            ct);
    }

    internal static string AutoCompactFailedDedupKey(Guid sessionId) =>
        $"supervisor:{AgentIncidentKind.AutoCompactFailed}:{sessionId:D}";

    /// <summary>A CompactBoundary or a /compact user prompt. The cooldown window is applied by the caller.</summary>
    internal static bool IsCooldownSignal(string kind, string? text) =>
        kind == TranscriptKinds.CompactBoundary || IsCompactSubmission(kind, text);

    internal static bool IsCooldownRow(string kind, string? text, DateTime at, DateTime cooldownFrom)
    {
        if (at < cooldownFrom)
            return false;
        return IsCooldownSignal(kind, text);
    }

    internal static bool IsCompactSubmission(string kind, string? text)
    {
        if (kind != TranscriptKinds.UserPrompt || text is null)
            return false;
        var name = TranscriptKinds.TryReadLocalCommandName(kind, text);
        if (string.Equals(name, CompactCommandName, StringComparison.OrdinalIgnoreCase))
            return true;

        // The raw typed line Claude records IN ADDITION to the wrapper. Matching a '/' prefix
        // alone stays rejected (a real prompt may begin with a slash); this is the command
        // followed by end-of-string or whitespace, the same shape IsRawLocalCommandEcho uses.
        var trimmed = text.TrimStart();
        if (trimmed.Length < CompactCommandName.Length)
            return false;
        if (!trimmed.StartsWith(CompactCommandName, StringComparison.OrdinalIgnoreCase))
            return false;
        return trimmed.Length == CompactCommandName.Length
            || char.IsWhiteSpace(trimmed[CompactCommandName.Length]);
    }

    /// <summary>
    /// CARD-1729 Phase 9: the tag-safe <c>file.member</c> caller the static
    /// <c>SessionMessageQueueService.IsWorkingAsync</c> took from this file's <c>IsEligibleFromStoreAsync</c>.
    /// </summary>
    private static string WorkingReadCaller(
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "") =>
        SessionMessageQueueService.FallbackCaller(callerFile, callerMember);

    private bool RecentlyAttempted(Guid sessionId, DateTime now) =>
        _attempts.TryGetValue(sessionId, out var at) && now - at < AttemptStampTtl;

    private void Stamp(Guid sessionId, DateTime now) => _attempts[sessionId] = now;

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;
}
