using System.Collections.Concurrent;
using System.Diagnostics;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0334 S2/S3: once-a-minute idle-boundary relaunch or WhenIdle notify when a live
/// standing agent's bundles or instruction files have drifted from the repo. Singleton so
/// the in-memory per-agent attempt stamp survives the hosted service's per-tick scope.
///
/// <para>Kill uses <see cref="SessionTerminationSource.PolicyRefresh"/>, never
/// <c>StopAsync</c> (that suspends supervision). A cleanup refusal retains the stopped
/// generation's policy stamps as the source for the next refresh attempt.</para>
/// </summary>
public sealed class PolicyRefreshService
{
    internal static readonly TimeSpan KillConfirmTimeout = TimeSpan.FromSeconds(30);

    public const string SessionWorkingCode = "session_working";
    public const string NotResumableCode = "not_resumable";

    private readonly ConcurrentDictionary<Guid, DateTime> _attempts = new();
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AgentSessionRuntime _runtime;
    private readonly ISessionRunnerClient _runner;
    private readonly PolicyRefreshSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<PolicyRefreshService> _logger;

    public PolicyRefreshService(
        IServiceScopeFactory scopeFactory,
        AgentSessionRuntime runtime,
        ISessionRunnerClient runner,
        IOptions<SupervisionSettings> settings,
        TimeProvider time,
        ILogger<PolicyRefreshService> logger)
    {
        _scopeFactory = scopeFactory;
        _runtime = runtime;
        _runner = runner;
        _settings = settings.Value.PolicyRefresh ?? new PolicyRefreshSettings();
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Scan standing agents with a live session or a policy-stopped generation awaiting relaunch.
    /// Returns how many relaunches
    /// <c>StartAsync</c> accepted. Notify-lane deliveries are not counted — callers must not
    /// assert on this number as a global count.
    /// </summary>
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        if (!_settings.Enabled)
            return 0;

        try
        {
            await _runner.ListAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogDebug(ex, "Policy-refresh sweep skipped: session runner unreachable");
            return 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogTrace(ex, "Policy-refresh runner probe failed non-transport; continuing");
        }

        List<Agent> agents;
        Dictionary<Guid, AgentSession> sessions;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            agents = await db.Agents.AsNoTracking()
                .Where(a => a.PersistentSessionId != null && !a.IsPoolDelegate)
                .ToListAsync(ct);
            if (agents.Count == 0)
                return 0;

            var sessionIds = new List<Guid>(agents.Count);
            foreach (var agent in agents)
            {
                if (Guid.TryParse(agent.PersistentSessionId, out var id))
                    sessionIds.Add(id);
            }

            sessions = await RefreshCandidates(db)
                .Where(s => sessionIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, ct);
        }

        var fired = 0;
        foreach (var agent in agents)
        {
            ct.ThrowIfCancellationRequested();
            if (!Guid.TryParse(agent.PersistentSessionId, out var sessionId)
                || !sessions.TryGetValue(sessionId, out var session))
            {
                continue;
            }

            try
            {
                var outcome = await ActAsync(agent, session, force: false, throwOnBlock: false, ct);
                if (outcome.Refreshed)
                    fired++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex, "Policy-refresh sweep failed for agent {AgentId} ({AgentName})",
                    agent.Id, agent.Name);
            }
        }

        return fired;
    }

    /// <summary>
    /// CARD-0334 S3. Manual front door. Idle-gated like the sweep; <paramref name="force"/>
    /// skips only the idle-minutes floor and the cooldown. A working session is always
    /// 409 <see cref="SessionWorkingCode"/>; an agent that cannot be resumed or is out of
    /// population is 409 <see cref="NotResumableCode"/>.
    /// </summary>
    public async Task<PolicyRefreshOutcome> RefreshAgentAsync(
        Guid agentId, bool force, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var agent = await db.Agents.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == agentId, ct)
            ?? throw new NotFoundException(nameof(Agent), agentId);

        if (agent.IsPoolDelegate
            || !Guid.TryParse(agent.PersistentSessionId, out var sessionId))
        {
            throw new ConflictException(
                "This agent has no live session to refresh.", NotResumableCode);
        }

        var session = await RefreshCandidates(db)
            .FirstOrDefaultAsync(s => s.Id == sessionId, ct)
            ?? throw new ConflictException(
                "This agent has no live session to refresh.", NotResumableCode);

        return await ActAsync(agent, session, force, throwOnBlock: true, ct);
    }

    private async Task<PolicyRefreshOutcome> ActAsync(
        Agent agent,
        AgentSession session,
        bool force,
        bool throwOnBlock,
        CancellationToken ct)
    {
        if (session.SessionBackend == SessionBackend.Herdr
            || session.CardId is not null
            || (session.ComposedBundleStamp is null && session.InstructionFileStamp is null))
        {
            return Refuse(
                throwOnBlock,
                "This session cannot be policy-refreshed (no stamp, a card session, or a Herdr pane).");
        }

        var mode = agent.PolicyRefreshMode ?? PolicyRefreshMode.Auto;
        if (mode == PolicyRefreshMode.Off)
        {
            return Refuse(throwOnBlock, "Policy refresh is off for this agent.");
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var attached = await AgentBundleAttachments.LoadAsync(db, agent.Id, _logger, ct);
        var composed = InstructionBundleComposer.Compose(
            attached,
            AgentReplyStyles.ComposedKey(agent.ReplyStyle),
            agent.SystemPromptAppend);
        var files = InstructionFileStamps.Compute(
            agent.WorkingDirectory,
            _settings.InstructionFiles ?? PolicyRefreshSettings.DefaultInstructionFiles);
        var drift = PolicyDrift.Of(
            session.ComposedBundleStamp,
            composed.StampLine,
            session.InstructionFileStamp,
            files.StampLine,
            mode);
        if (!drift.HasDrift)
            return PolicyRefreshOutcome.None;

        if (session.AgentKind == AgentKind.Grok)
        {
            var composition = await scope.ServiceProvider.GetRequiredService<AgentSessionLaunchComposer>().ComposeForAgentAsync(agent, ct);
            GrokRulesRefreshService.PreflightResume(session, composition.GrokRulesPayload);
        }

        var stoppedForRefresh = IsStoppedForRefresh(session);
        var lane = ResolveLane(agent, session, mode, stoppedForRefresh || IsTranscriptBound(session.Id));
        if (lane == Lane.None || (stoppedForRefresh && lane != Lane.Relaunch))
            return Refuse(throwOnBlock, "This agent cannot be policy-refreshed.");

        if (!await PrepareToActAsync(scope, db, agent, session, force, throwOnBlock, ct))
            return PolicyRefreshOutcome.None;

        if (lane == Lane.Notify)
        {
            if (StandingSpecialistSeatPolicy.IsCheck(agent))
                return Refuse(throwOnBlock, "The Check interpreter needs idle requalification; no workspace-reading notification is sent.");
            return await NotifyAsync(
                scope, db, agent, session, composed.StampLine, files.StampLine, ct);
        }

        return await RelaunchAsync(
            scope, db, agent, session, composed.StampLine, files.StampLine, ct);
    }

    private async Task<bool> PrepareToActAsync(
        IServiceScope scope,
        AppDbContext db,
        Agent agent,
        AgentSession session,
        bool force,
        bool throwOnBlock,
        CancellationToken ct)
    {
        var block = await EvaluateGatesAsync(scope, db, agent, session, force, ct);
        if (!ApplyBlock(block, throwOnBlock))
            return false;
        if (IsStoppedForRefresh(session))
            return true;

        // Pull before acting: never kill or notify on a stale working/idle read (gotchas #49/#50).
        await _runtime.CatchUpTranscriptAsync(session.Id, ct);

        block = await EvaluateGatesAsync(scope, db, agent, session, force, ct);
        return ApplyBlock(block, throwOnBlock);
    }

    private static bool ApplyBlock(GateBlock block, bool throwOnBlock)
    {
        if (block.Working || block.QueueBusy)
        {
            if (throwOnBlock)
            {
                throw new ConflictException(
                    "The session is working; wait until it is idle.", SessionWorkingCode);
            }

            return false;
        }

        if (block.NotLive || block.Suspended || block.HeldModel)
        {
            if (throwOnBlock)
            {
                throw new ConflictException(
                    block.NotLive
                        ? "This agent has no live session to refresh."
                        : block.Suspended
                            ? "Supervision is suspended for this agent."
                            : "This agent's model is held.",
                    NotResumableCode);
            }

            return false;
        }

        // Idle floor / cooldown: force already folded these off. Sweep and a non-force
        // POST skip the same way — not a 409.
        return !block.IdleTooRecent && !block.Cooldown;
    }

    private static PolicyRefreshOutcome Refuse(bool throwOnBlock, string message)
    {
        if (throwOnBlock)
            throw new ConflictException(message, NotResumableCode);
        return PolicyRefreshOutcome.None;
    }

    private async Task<PolicyRefreshOutcome> NotifyAsync(
        IServiceScope scope,
        AppDbContext db,
        Agent agent,
        AgentSession session,
        string currentBundles,
        string currentFiles,
        CancellationToken ct)
    {
        var stamp = ComposeNotifyStamp(currentBundles, currentFiles);
        var live = await db.AgentSessions.FirstAsync(s => s.Id == session.Id, ct);
        if (string.Equals(live.PolicyNotifiedStamp, stamp, StringComparison.Ordinal))
            return PolicyRefreshOutcome.None;

        var delta = PolicyRefreshDelta.FormatNotify(
            session.ComposedBundleStamp,
            currentBundles,
            session.InstructionFileStamp,
            currentFiles);
        var body = ChannelPreamble.PolicyDriftNotifyBody(delta);

        var queue = scope.ServiceProvider.GetRequiredService<SessionMessageQueueService>();
        await queue.EnqueueAsync(
            session.Id, body, MessageSendMode.WhenIdle, ct, origin: QueuedMessageOrigin.System);

        live.PolicyNotifiedStamp = stamp;
        await db.SaveChangesAsync(ct);

        Stamp(agent.Id, UtcNow());
        await RecordAsync(
            scope, db, agent.Id, session.Id,
            AgentIncidentKind.PolicyDriftNotified, AlertSeverity.Info,
            $"Policy drift notified: {delta}",
            raiseAlert: false, ct);

        _logger.LogInformation(
            "Policy-refresh notified agent {AgentName} ({AgentId}) session {SessionId}: {Delta}",
            agent.Name, agent.Id, session.Id, delta);
        return new PolicyRefreshOutcome(Refreshed: false, Notified: true);
    }

    private async Task<PolicyRefreshOutcome> RelaunchAsync(
        IServiceScope scope,
        AppDbContext db,
        Agent agent,
        AgentSession session,
        string currentBundles,
        string currentFiles,
        CancellationToken ct)
    {
        if (session.AgentKind == AgentKind.Grok)
        {
            var composition = await scope.ServiceProvider.GetRequiredService<AgentSessionLaunchComposer>().ComposeForAgentAsync(agent, ct);
            GrokRulesRefreshService.PreflightResume(session, composition.GrokRulesPayload);
        }
        var now = UtcNow();
        Stamp(agent.Id, now);

        var delta = PolicyRefreshDelta.Format(
            session.ComposedBundleStamp,
            currentBundles,
            session.InstructionFileStamp,
            currentFiles);

        if (!IsStoppedForRefresh(session))
        {
            var sessions = scope.ServiceProvider.GetRequiredService<AgentSessionService>();
            try
            {
                await sessions.KillAsync(session.Id, SessionTerminationSource.PolicyRefresh, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await RecordAsync(
                    scope, db, agent.Id, session.Id,
                    AgentIncidentKind.PolicyRefreshFailed, AlertSeverity.Warning,
                    $"Policy refresh kill failed: {ex.Message}",
                    raiseAlert: true, ct);
                return PolicyRefreshOutcome.None;
            }

            if (!await WaitUntilStoppedAsync(session.Id, ct))
            {
                await RecordAsync(
                    scope, db, agent.Id, session.Id,
                    AgentIncidentKind.PolicyRefreshFailed, AlertSeverity.Warning,
                    "Policy refresh kill did not reach Stopped within 30s; not starting.",
                    raiseAlert: true, ct);
                return PolicyRefreshOutcome.None;
            }
        }

        var control = scope.ServiceProvider.GetRequiredService<AgentControlService>();
        try
        {
            await control.StartPolicyRefreshAsync(agent.Id, session.Id, session.StartedAt, delta, ct);
        }
        catch (ConflictException ex) when (ex.Code == AgentControlService.StandingStartCleanupPendingCode)
        {
            _attempts.TryRemove(KeyValuePair.Create(agent.Id, now));
            return PolicyRefreshOutcome.Deferred;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RecordAsync(
                scope, db, agent.Id, session.Id,
                AgentIncidentKind.PolicyRefreshFailed, AlertSeverity.Warning,
                $"Policy refresh start failed: {ex.Message}",
                raiseAlert: true, ct);
            return PolicyRefreshOutcome.None;
        }

        await RecordAsync(
            scope, db, agent.Id, session.Id,
            AgentIncidentKind.PolicyRefreshed, AlertSeverity.Info,
            $"Policy refreshed: {delta}",
            raiseAlert: false, ct);

        _logger.LogInformation(
            "Policy-refresh resumed agent {AgentName} ({AgentId}) session {SessionId}: {Delta}",
            agent.Name, agent.Id, session.Id, delta);
        return new PolicyRefreshOutcome(Refreshed: true, Notified: false);
    }

    /// <summary>
    /// D4 lane. Unbound transcript demotes Relaunch to Notify (a resume would fall back
    /// to fresh and lose the conversation). Tick-skips (suspended, held model, NextRestartAt)
    /// are not a lane.
    /// </summary>
    internal static Lane ResolveLane(
        Agent agent, AgentSession session, PolicyRefreshMode mode, bool transcriptBound)
    {
        if (mode == PolicyRefreshMode.Off)
            return Lane.None;
        if (session.ComposedBundleStamp is null && session.InstructionFileStamp is null)
            return Lane.None;
        if (session.SessionBackend == SessionBackend.Herdr)
            return Lane.None;

        var supported = agent.Kind == AgentKind.ClaudeCode
            || (agent.Kind == AgentKind.Grok && GrokRulesRefreshService.Receipt(session)?.TransportVersion == 1);
        var relaunchEligible = supported && agent.AlwaysOn && transcriptBound;
        return mode switch
        {
            PolicyRefreshMode.Relaunch when relaunchEligible => Lane.Relaunch,
            PolicyRefreshMode.Notify => Lane.Notify,
            PolicyRefreshMode.Auto when relaunchEligible => Lane.Relaunch,
            PolicyRefreshMode.Auto => Lane.Notify,
            PolicyRefreshMode.Relaunch => Lane.Notify,
            _ => Lane.None,
        };
    }

    internal static string ComposeNotifyStamp(string? bundles, string? files) =>
        $"{bundles ?? ""}\n{files ?? ""}";

    internal static bool IsStoppedForRefresh(AgentSession session) =>
        session.Status == SessionStatus.Stopped && session.TerminationSource == SessionTerminationSource.PolicyRefresh;

    private static IQueryable<AgentSession> RefreshCandidates(AppDbContext db) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Status == SessionStatus.Running
            || (s.Status == SessionStatus.Stopped && s.TerminationSource == SessionTerminationSource.PolicyRefresh));

    internal enum Lane
    {
        None,
        Notify,
        Relaunch,
    }

    private readonly record struct GateBlock(
        bool NotLive,
        bool Suspended,
        bool HeldModel,
        bool Working,
        bool QueueBusy,
        bool IdleTooRecent,
        bool Cooldown);

    private async Task<GateBlock> EvaluateGatesAsync(
        IServiceScope scope,
        AppDbContext db,
        Agent agent,
        AgentSession session,
        bool force,
        CancellationToken ct)
    {
        var sessionId = session.Id;
        var stoppedForRefresh = IsStoppedForRefresh(session);
        var notLive = !stoppedForRefresh && !_runtime.ListLiveSessions().Contains(sessionId)
            && !_runtime.TryGetLiveMetadata(sessionId, out _);

        var state = await db.AgentSupervisionStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.AgentId == agent.Id, ct);
        var suspended = state is { Suspended: true } || state?.LivenessLatchedAt is not null
            || (!stoppedForRefresh && state?.NextRestartAt is not null);

        var held = false;
        var availability = scope.ServiceProvider.GetService<IModelAvailability>()
            ?? scope.ServiceProvider.GetService<ModelAvailability>();
        if (availability is not null)
        {
            var alias = ModelAlias.Normalize(agent.Kind, agent.ModelId)
                ?? ModelLevelAliases.For(agent.Kind, agent.ModelLevel);
            held = await availability.IsHeldAsync(agent.Kind, alias, ct);
        }

        var working = await SessionMessageQueueService.IsWorkingAsync(db, sessionId, ct);
        var queueBusy = await HasBlockingQueueRowAsync(db, sessionId, stoppedForRefresh, ct);
        if (queueBusy && scope.ServiceProvider.GetService<RemoteControlRecoveryService>() is { } recovery
            && await recovery.ReconcileEndedArmSubmissionsAsync(sessionId, ct))
        {
            queueBusy = await HasBlockingQueueRowAsync(db, sessionId, stoppedForRefresh, ct);
        }
        var idleTooRecent = !force && !stoppedForRefresh && !await HasBeenIdleLongEnoughAsync(db, sessionId, ct);
        var cooldown = !force
            && (RecentlyAttempted(agent.Id, UtcNow())
                || await HasRecentPolicyActionAsync(db, agent.Id, stoppedForRefresh ? session : null, ct));

        return new GateBlock(notLive, suspended, held, working, queueBusy, idleTooRecent, cooldown);
    }

    private bool IsTranscriptBound(Guid sessionId)
    {
        if (_runtime.TryGetLiveMetadata(sessionId, out var meta) && meta.TranscriptBound is bool bound)
            return bound;
        return false;
    }

    private static Task<bool> HasBlockingQueueRowAsync(
        AppDbContext db, Guid sessionId, bool stoppedForRefresh, CancellationToken ct)
    {
        var rows = db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && m.Status != QueuedMessageStatus.Canceled);
        if (stoppedForRefresh)
        {
            // Untouched input can be delivered after resuming this same conversation.
            // Automatic arms persist submission intent before the first possible write.
            rows = rows.Where(m => m.Status != QueuedMessageStatus.Pending
                || m.SubmissionStartedAt != null || m.DeliveryAttempts != 0
                || m.LastDeliveryStartedAt != null || m.LastDeliveryGeneration != null
                || m.LastDeliveryBaselineSequence != null || m.DeliveryVerdict != null || m.DeliveryVerdictAt != null
                || m.SentAt != null || m.CanceledAt != null || m.ChannelReplySettledAt != null);
        }

        return rows.AnyAsync(m => m.Status == QueuedMessageStatus.Pending
            || (m.Status == QueuedMessageStatus.Sent && m.DeliveryVerdict == null)
            || (m.Origin == QueuedMessageOrigin.Channel && m.ChannelReplySettledAt == null), ct);
    }

    private async Task<bool> HasBeenIdleLongEnoughAsync(
        AppDbContext db, Guid sessionId, CancellationToken ct)
    {
        // CARD-1888 S4: the aggregate runs in SQL instead of reading every row of the session.
        var newest = await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId)
            .MaxAsync(t => (DateTime?)(t.Timestamp ?? t.CreatedAt), ct);
        if (newest is not DateTime stamp)
            return false;

        var idleFor = UtcNow() - stamp;
        return idleFor >= TimeSpan.FromMinutes(Math.Max(1, _settings.IdleMinutes));
    }

    private async Task<bool> HasRecentPolicyActionAsync(
        AppDbContext db, Guid agentId, AgentSession? stoppedForRefresh, CancellationToken ct)
    {
        var since = UtcNow() - Cooldown();
        var incidents = db.AgentIncidents.AsNoTracking().Where(i => i.AgentId == agentId && i.CreatedAt >= since);
        if (stoppedForRefresh is { } stopped)
            return await incidents.AnyAsync(i => i.SessionId == stopped.Id
                && i.Kind == AgentIncidentKind.PolicyRefreshFailed && i.CreatedAt >= stopped.EndedAt, ct);

        return await incidents.AnyAsync(i => i.Kind == AgentIncidentKind.PolicyRefreshed
            || i.Kind == AgentIncidentKind.PolicyRefreshFailed || i.Kind == AgentIncidentKind.PolicyDriftNotified, ct);
    }

    private async Task<bool> WaitUntilStoppedAsync(Guid sessionId, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < KillConfirmTimeout)
        {
            ct.ThrowIfCancellationRequested();
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var status = await db.AgentSessions.AsNoTracking()
                .Where(s => s.Id == sessionId)
                .Select(s => (SessionStatus?)s.Status)
                .FirstOrDefaultAsync(ct);
            if (status == SessionStatus.Stopped)
                return true;
            if (status is SessionStatus.Failed or null)
                return false;
            await Task.Delay(50, ct);
        }

        return false;
    }

    private async Task RecordAsync(
        IServiceScope scope,
        AppDbContext db,
        Guid agentId,
        Guid sessionId,
        AgentIncidentKind kind,
        AlertSeverity severity,
        string message,
        bool raiseAlert,
        CancellationToken ct)
    {
        var supervisor = scope.ServiceProvider.GetRequiredService<AgentSupervisorService>();
        await supervisor.RecordIncidentAsync(
            agentId, sessionId, kind, severity, message, raiseAlert: raiseAlert, ct: ct);
        await db.SaveChangesAsync(ct);
    }

    private TimeSpan Cooldown() =>
        TimeSpan.FromMinutes(Math.Max(5, _settings.CooldownMinutes));

    private bool RecentlyAttempted(Guid agentId, DateTime now) =>
        _attempts.TryGetValue(agentId, out var at) && now - at < Cooldown();

    private void Stamp(Guid agentId, DateTime now) => _attempts[agentId] = now;

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;
}

/// <summary>CARD-0334 S3. Result of one notify or relaunch attempt.</summary>
public readonly record struct PolicyRefreshOutcome(bool Refreshed, bool Notified, bool Pending = false)
{
    public static PolicyRefreshOutcome None { get; } = new(false, false);
    public static PolicyRefreshOutcome Deferred { get; } = new(false, false, Pending: true);
}
