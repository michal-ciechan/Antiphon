using System.Collections.Concurrent;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Domain.StateMachine;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

public sealed class AgentSessionLaunchQueue : ILaunchOwnership, ILaunchDrain
{
    // Reference identity distinguishes registrations even when they name the same generation.
    private sealed class LaunchOwner(DateTime? generation)
    {
        public DateTime? Generation { get; } = generation;
        public volatile bool AdmissionDeferred;
    }

    private readonly object _gate = new();
    private readonly HashSet<Task> _launches = [];
    private readonly ConcurrentDictionary<Guid, LaunchOwner> _owned = new();
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AgentSessionLaunchQueue> _logger;
    private readonly CancellationToken _stopping;

    public AgentSessionLaunchQueue(
        IServiceScopeFactory scopeFactory,
        ILogger<AgentSessionLaunchQueue> logger,
        IHostApplicationLifetime? hostLifetime = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _stopping = hostLifetime?.ApplicationStopping ?? CancellationToken.None;
    }

    public void Enqueue(StartAgentSessionRequest request, AgentLaunchSpec spec)
    {
        Enqueue(request, spec, AgentSessionLaunchBehavior.Orchestrated);
    }

    public void EnqueueInteractive(StartAgentSessionRequest request, AgentLaunchSpec spec)
    {
        Enqueue(request, spec, AgentSessionLaunchBehavior.Interactive);
    }

    /// <summary>
    /// Background-launches a pre-created cardless interactive session (no card/worktree/workflow).
    /// On failure the session is marked Failed by <see cref="AgentSessionService.LaunchInteractiveAsync"/>.
    /// With <paramref name="resume"/> the agent's previous Claude conversation is resumed.
    /// </summary>
    public void EnqueueInteractiveSession(
        Guid sessionId, Guid agentId, DateTime acceptedGeneration, AgentLaunchSpec spec, string? remoteControlName,
        bool resume = false, LaunchNotes? notes = null, string? initialPrompt = null)
    {
        var owner = new LaunchOwner(SessionGeneration.Normalize(acceptedGeneration));
        if (!_owned.TryAdd(sessionId, owner)) return;
        StartInteractiveWorker(sessionId, agentId, acceptedGeneration, spec, remoteControlName, resume, notes, initialPrompt, owner);
    }

    internal async Task<bool> TryEnqueueInteractiveSessionAfterCommitAsync(
        Guid sessionId, Guid agentId, DateTime acceptedGeneration, AgentLaunchSpec spec, string? remoteControlName,
        bool resume, LaunchNotes? notes, string? initialPrompt, Func<Task> commit)
    {
        var owner = new LaunchOwner(SessionGeneration.Normalize(acceptedGeneration));
        if (!_owned.TryAdd(sessionId, owner))
            return false;
        var handedOff = false;
        try
        {
            await commit();
            StartInteractiveWorker(sessionId, agentId, acceptedGeneration, spec, remoteControlName, resume, notes, initialPrompt, owner);
            handedOff = true;
            return true;
        }
        finally
        {
            if (!handedOff)
                Unregister(sessionId, owner);
        }
    }

    private void StartInteractiveWorker(
        Guid sessionId, Guid agentId, DateTime acceptedGeneration, AgentLaunchSpec spec, string? remoteControlName,
        bool resume, LaunchNotes? notes, string? initialPrompt, LaunchOwner owner)
    {
        var launch = Task.Run(() => LaunchInteractiveSessionAsync(
            sessionId, agentId, acceptedGeneration, spec, remoteControlName, resume, notes, initialPrompt, owner));
        TrackLaunch(launch, sessionId, agentId, owner, interactive: true);
    }

    public bool Owns(Guid sessionId) => _owned.ContainsKey(sessionId);

    public bool OwnsGeneration(Guid sessionId, DateTime generation) =>
        _owned.TryGetValue(sessionId, out var owner) && owner.Generation == SessionGeneration.Normalize(generation);

    internal bool IsWorkspaceAdmissionDeferred(Guid sessionId) =>
        _owned.TryGetValue(sessionId, out var owner) && owner.AdmissionDeferred;

    public bool TryRegister(Guid sessionId) => _owned.TryAdd(sessionId, new(null));

    public bool TryRegister(Guid sessionId, DateTime generation) =>
        _owned.TryAdd(sessionId, new(SessionGeneration.Normalize(generation)));

    public void Unregister(Guid sessionId) => _owned.TryRemove(sessionId, out _);

    private void Unregister(Guid sessionId, LaunchOwner owner) =>
        _owned.TryRemove(KeyValuePair.Create(sessionId, owner));

    /// <summary>
    /// The session whose resume this async flow is already inside. The queue registers ownership
    /// before the service runs, so the service can tell its own handoff from a second owner.
    /// </summary>
    internal static readonly AsyncLocal<Guid?> ResumeInProgress = new();

    public void ResumeInterrupted(Guid sessionId, Guid agentId)
    {
        var owner = new LaunchOwner(null);
        if (!_owned.TryAdd(sessionId, owner))
            return;

        var launch = Task.Run(() => ResumeOwnedAsync(sessionId, agentId));
        TrackLaunch(launch, sessionId, agentId, owner, interactive: false);
    }

    private async Task ResumeOwnedAsync(Guid sessionId, Guid agentId)
    {
        using var span = Antiphon.Observability.AntiphonTrace.Span("session.resume");
        ResumeInProgress.Value = sessionId;
        try
        {
            await ResumeInterruptedLaunchAsync(sessionId, agentId);
        }
        finally
        {
            ResumeInProgress.Value = null;
        }
    }

    private void TrackLaunch(Task launch, Guid sessionId, Guid agentId, LaunchOwner owner, bool interactive)
    {
        lock (_gate)
            _launches.Add(launch);

        launch.ContinueWith(
            task =>
            {
                lock (_gate)
                    _launches.Remove(task);
                Unregister(sessionId, owner);

                if (task.Exception is not null)
                {
                    if (interactive)
                    {
                        _logger.LogWarning(task.Exception, "Queued interactive session launch failed for session {SessionId}", sessionId);
                        if (new RestartFailurePolicy().Classify(task.Exception) == RestartFailureKind.ContinuityUnavailable)
                            return; // The durable continuity decision already owns operator attention.
                        _ = RaiseLaunchAlertAsync(
                            $"Interactive launch failed for agent session {sessionId}",
                            task.Exception.GetBaseException().Message,
                            $"launch:interactive:{agentId}",
                            agentId,
                            sessionId);
                    }
                    else
                    {
                        _logger.LogWarning(task.Exception, "Resumed launch after a server restart failed for session {SessionId}", sessionId);
                        _ = RaiseLaunchAlertAsync(
                            $"Resumed launch failed for agent session {sessionId}",
                            task.Exception.GetBaseException().Message,
                            $"launch:resume:{sessionId}",
                            agentId,
                            sessionId);
                    }
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task ResumeInterruptedLaunchAsync(Guid sessionId, Guid agentId)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<AgentSessionService>();
        await service.ResumeInterruptedLaunchAsync(sessionId, agentId, CancellationToken.None);
    }

    // Fire-and-forget by design: alerting must never affect the launch pipeline.
    private async Task RaiseLaunchAlertAsync(
        string title, string detail, string dedupKey, Guid? agentId, Guid? sessionId)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IAlertService>().RaiseAsync(
                new AlertRaise(
                    Domain.Enums.AlertSeverity.Error, "launch", title, detail, dedupKey, agentId, sessionId),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Launch alert failed");
        }
    }

    private async Task LaunchInteractiveSessionAsync(
        Guid sessionId, Guid agentId, DateTime acceptedGeneration, AgentLaunchSpec spec, string? remoteControlName, bool resume, LaunchNotes? notes,
        string? initialPrompt, LaunchOwner owner)
    {
        using var span = Antiphon.Observability.AntiphonTrace.Span("session.launch-interactive");
        while (true)
        {
            await using (var scope = _scopeFactory.CreateAsyncScope())
            {
                if (owner.AdmissionDeferred)
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    if (!await db.AgentSessions.AsNoTracking().AnyAsync(s => s.Id == sessionId
                            && s.StartedAt == acceptedGeneration && s.Status == SessionStatus.Starting,
                            _stopping))
                        return;
                }
                try
                {
                    var service = scope.ServiceProvider.GetRequiredService<AgentSessionService>();
                    await service.LaunchInteractiveAsync(sessionId, agentId, spec, remoteControlName, resume, notes,
                        CancellationToken.None, initialPrompt, acceptedGeneration,
                        releaseLaunchOwnership: () => Unregister(sessionId, owner));
                    return;
                }
                catch (WorkspaceAdmissionBusyException)
                {
                    // The committed Starting generation still owns its brief and this queue entry.
                    // No adapter has started. Retry admission without repeating the dispatch claim.
                    if (!owner.AdmissionDeferred)
                    {
                        owner.AdmissionDeferred = true;
                        _logger.LogInformation("Workspace admission deferred interactive launch for session {SessionId}", sessionId);
                    }
                }
            }
            await Task.Delay(WorkspaceAdmissionBusyException.RetryDelay(), _stopping);
        }
    }

    private void Enqueue(
        StartAgentSessionRequest request,
        AgentLaunchSpec spec,
        AgentSessionLaunchBehavior behavior)
    {
        var launch = Task.Run(() => LaunchAsync(request, spec, behavior));
        lock (_gate)
            _launches.Add(launch);

        launch.ContinueWith(
            task =>
            {
                lock (_gate)
                    _launches.Remove(task);

                if (task.Exception is not null)
                {
                    _logger.LogWarning(task.Exception, "Queued agent session launch failed for card {CardId}", request.CardId);
                    _ = RaiseLaunchAlertAsync(
                        $"Card launch failed for card {request.CardId}",
                        task.Exception.GetBaseException().Message,
                        $"launch:card:{request.CardId}",
                        agentId: null,
                        sessionId: null);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public Task WaitForIdleAsync(TimeSpan timeout, CancellationToken ct) =>
        WaitForIdleAsync(timeout, ct, TimeProvider.System);

    /// <summary>
    /// <paramref name="timeout"/> follows <paramref name="clock"/>. Callers that pass
    /// <see cref="TimeProvider.System"/> keep a wall-clock budget. A test clock that is not
    /// advanced does not expire while a launch is still in flight.
    /// </summary>
    public Task WaitForIdleAsync(TimeSpan timeout, CancellationToken ct, TimeProvider clock) =>
        WaitForPendingAsync(PendingLaunches, timeout, ct, clock);

    internal static async Task WaitForPendingAsync(
        Func<Task[]> pending, TimeSpan timeout, CancellationToken ct, TimeProvider clock)
    {
        using var budget = new CancellationTokenSource(timeout, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);

        while (true)
        {
            // Completed-but-not-yet-removed tasks count as settled (the cleanup continuation
            // races this snapshot); including them would make WhenAll rethrow immediately.
            var launches = pending().Where(t => !t.IsCompleted).ToArray();
            if (launches.Length == 0)
                return;

            try
            {
                await Task.WhenAll(launches).WaitAsync(linked.Token);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                throw; // timeout / caller cancellation — the only failures idle-waiting owns
            }
            catch
            {
                // A faulted launch is still a SETTLED launch. Its failure is already logged by the
                // enqueue continuation and persisted as a Failed session; "wait for idle" must not
                // re-throw it at whoever happens to be waiting.
            }
        }
    }

    private Task[] PendingLaunches()
    {
        lock (_gate)
            return _launches.Where(t => !t.IsCompleted).ToArray();
    }

    private async Task LaunchAsync(
        StartAgentSessionRequest request,
        AgentLaunchSpec spec,
        AgentSessionLaunchBehavior behavior)
    {
        using var span = Antiphon.Observability.AntiphonTrace.Span("session.launch");
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var retryScheduler = scope.ServiceProvider.GetRequiredService<RetryScheduler>();
        var timeProvider = scope.ServiceProvider.GetRequiredService<TimeProvider>();
        var eventBus = scope.ServiceProvider.GetRequiredService<IEventBus>();

        try
        {
            var service = scope.ServiceProvider.GetRequiredService<AgentSessionService>();
            var result = await service.StartAsync(request, spec, CancellationToken.None);
            var attempt = await db.RunAttempts
                .AsNoTracking()
                .SingleAsync(a => a.Id == result.RunAttemptId, CancellationToken.None);
            var now = timeProvider.GetUtcNow().UtcDateTime;

            if (attempt.Phase == RunPhase.Succeeded)
            {
                CardChangedNotification? notification = null;
                AgentQueueRemoval? queueRemoval = null;
                if (behavior.MoveToReviewOnSuccess)
                {
                    (notification, queueRemoval) = await MoveCardToReviewAsync(
                        db,
                        request.CardId,
                        now,
                        CancellationToken.None);
                }

                if (behavior.ScheduleContinuationOnSuccess)
                    await retryScheduler.ScheduleContinuationAsync(db, request.CardId, now, CancellationToken.None);
                if (behavior.StopOnSuccess)
                    await StopCompletedSessionAsync(service, result.SessionId, CancellationToken.None);
                if (behavior.ReleaseClaimOnSuccess)
                {
                    notification = await CompleteClaimAsync(
                        db,
                        request.CardId,
                        SessionStatus.Stopped,
                        null,
                        now,
                        CancellationToken.None) ?? notification;
                }

                await db.SaveChangesAsync(CancellationToken.None);
                await PublishCardChangedAsync(eventBus, notification, CancellationToken.None);
                if (queueRemoval is not null)
                    await CardLifecycleTransitions.PublishQueueRemovalAsync(eventBus, queueRemoval, CancellationToken.None);
                return;
            }
            else if (RunAttemptStateMachine.IsTerminal(attempt.Phase))
            {
                if (behavior.ScheduleRetryOnFailure)
                {
                    await retryScheduler.ScheduleFailureAsync(
                        db,
                        request.CardId,
                        attempt.ErrorDetails ?? $"Run attempt ended in phase {attempt.Phase}.",
                        now,
                        CancellationToken.None);
                }
                var notification = await CompleteClaimAsync(
                    db,
                    request.CardId,
                    SessionStatus.Failed,
                    attempt.ErrorDetails ?? $"Run attempt ended in phase {attempt.Phase}.",
                    now,
                    CancellationToken.None);
                await db.SaveChangesAsync(CancellationToken.None);
                await PublishCardChangedAsync(eventBus, notification, CancellationToken.None);
                return;
            }

            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            var now = timeProvider.GetUtcNow().UtcDateTime;
            if (behavior.ScheduleRetryOnFailure)
                await retryScheduler.ScheduleFailureAsync(db, request.CardId, ex.Message, now, CancellationToken.None);
            var notification = await CompleteClaimAsync(db, request.CardId, SessionStatus.Failed, ex.Message, now, CancellationToken.None);
            await db.SaveChangesAsync(CancellationToken.None);
            await PublishCardChangedAsync(eventBus, notification, CancellationToken.None);
            throw;
        }
    }

    private static async Task<(CardChangedNotification? Notification, AgentQueueRemoval? QueueRemoval)> MoveCardToReviewAsync(
        AppDbContext db,
        Guid cardId,
        DateTime utcNow,
        CancellationToken ct)
    {
        var card = await db.Cards
            .Include(c => c.BoardColumn)
            .Include(c => c.Board).ThenInclude(b => b.Columns)
            .FirstOrDefaultAsync(c => c.Id == cardId, ct);
        if (card is null)
            return (null, null);

        if (!CardLifecycleTransitions.TryMoveToReview(card, utcNow))
            return (null, null);

        // Reaching Review finishes the card's queue entry — leaving it enqueued makes the next
        // agent start re-spawn a session onto it (CARD-0001 respawn loop).
        var queueRemoval = await CardLifecycleTransitions.DequeueFinishedCardAsync(db, card, utcNow, ct);
        return (new CardChangedNotification(card.BoardId, card.Id), queueRemoval);
    }

    private async Task StopCompletedSessionAsync(
        AgentSessionService service,
        Guid sessionId,
        CancellationToken ct)
    {
        try
        {
            await service.KillAsync(sessionId, ct);
        }
        catch (NotFoundException ex)
        {
            _logger.LogWarning(ex, "Completed agent session {SessionId} was missing from runtime cleanup", sessionId);
        }
    }

    private static async Task<CardChangedNotification?> CompleteClaimAsync(
        AppDbContext db,
        Guid cardId,
        SessionStatus sessionStatus,
        string? failureReason,
        DateTime utcNow,
        CancellationToken ct)
    {
        var card = await db.Cards
            .Include(c => c.OwnerSession)
            .FirstOrDefaultAsync(c => c.Id == cardId, ct);
        if (card is null)
            return null;

        if (card.OwnerSession is not null)
        {
            card.OwnerSession.Status = sessionStatus;
            card.OwnerSession.EndedAt ??= utcNow;
            card.OwnerSession.LastSeenAt = utcNow;
            card.OwnerSession.FailureReason = failureReason;
            SessionTermination.Record(card.OwnerSession, SessionTerminationSource.SystemRequest);
        }

        card.OwnerSessionId = null;
        card.ConcurrencyToken = Guid.NewGuid();
        card.UpdatedAt = utcNow;
        return new CardChangedNotification(card.BoardId, card.Id);
    }

    private static async Task PublishCardChangedAsync(
        IEventBus eventBus,
        CardChangedNotification? notification,
        CancellationToken ct)
    {
        if (notification is null)
            return;

        await eventBus.PublishToAllAsync(
            "CardChanged",
            new { boardId = notification.BoardId, cardId = notification.CardId },
            ct);
    }

    private sealed record CardChangedNotification(Guid BoardId, Guid CardId);

    private sealed record AgentSessionLaunchBehavior(
        bool StopOnSuccess,
        bool ReleaseClaimOnSuccess,
        bool ScheduleContinuationOnSuccess,
        bool ScheduleRetryOnFailure,
        bool MoveToReviewOnSuccess)
    {
        public static AgentSessionLaunchBehavior Orchestrated { get; } =
            new(
                StopOnSuccess: true,
                ReleaseClaimOnSuccess: true,
                ScheduleContinuationOnSuccess: false,
                ScheduleRetryOnFailure: true,
                MoveToReviewOnSuccess: true);

        public static AgentSessionLaunchBehavior Interactive { get; } =
            new(
                StopOnSuccess: false,
                ReleaseClaimOnSuccess: false,
                ScheduleContinuationOnSuccess: false,
                ScheduleRetryOnFailure: false,
                MoveToReviewOnSuccess: true);
    }
}
