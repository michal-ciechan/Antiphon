using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Domain.StateMachine;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Marks open streaming turns that have been silent past the stall timeout. A launch whose prompt was refused before
/// any of it was typed gets it here once its terminal takes input, and one whose prompt is still unsent ends at the
/// same timeout (CARD-2785): the stranded-queue watchdog leaves the sessions of cards alone. CARD-1729 Phase 9: the stalled attempts
/// are read tracked (with their sessions) through <see cref="IRunAttemptStallStore"/> and saved once through
/// <see cref="IUnitOfWork"/> when any was marked, both on the scan's own scope.
/// </summary>
public sealed class RunAttemptStallDetector
{
    private const string NeverSent = "The session never received its work: its terminal took no input.";

    private readonly IRunAttemptStallStore _store;
    private readonly IUnitOfWork _work;
    private readonly AgentSessionRuntime _runtime;
    private readonly IEventBus _eventBus;
    private readonly AgentSessionSettings _settings;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<RunAttemptStallDetector> _logger;

    public RunAttemptStallDetector(
        IRunAttemptStallStore store,
        IUnitOfWork work,
        AgentSessionRuntime runtime,
        IEventBus eventBus,
        IOptions<AgentSessionSettings> settings,
        TimeProvider timeProvider,
        ILogger<RunAttemptStallDetector> logger)
    {
        _store = store;
        _work = work;
        _runtime = runtime;
        _eventBus = eventBus;
        _settings = settings.Value;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<int> ScanAsync(CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var cutoff = now - TimeSpan.FromMilliseconds(_settings.StallTimeoutMs);
        var attempts = await _store.LoadStalledAsync(cutoff, ct);

        var stopped = new List<RunAttempt>();
        foreach (var attempt in attempts)
        {
            ct.ThrowIfCancellationRequested();
            var unsent = attempt.Phase == RunPhase.AwaitingInput;
            if (unsent && RunAttemptStateMachine.HasAwaitingInputDuration(attempt))
                continue; // Someone gave the agent other work.
            if (!RunAttemptStateMachine.CanTransition(attempt.Phase, unsent ? RunPhase.Failed : RunPhase.Stalled))
                continue;
            try
            {
                if (attempt.AgentSession is { } session)
                {
                    var killed = await _runtime.RequestGenerationKillAsync(session, ct);
                    _runtime.TakeStopRefusal(session.Id);
                    if (killed)
                        stopped.Add(attempt);
                }
                else
                    stopped.Add(attempt);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to stop stalled run attempt {RunAttemptId}", attempt.Id);
            }
        }

        if (stopped.Count > 0)
            await MarkStalledAsync(stopped, now, ct);

        // Last and side by side: typing one prompt can take a minute, and the next scan waits for this one.
        await Task.WhenAll((await _store.ListSessionsAwaitingOwnPromptAsync(ct)).Select(id => _runtime.FlushQueueIfIdleAsync(id, ct)));
        return stopped.Count;
    }

    private async Task MarkStalledAsync(List<RunAttempt> stopped, DateTime now, CancellationToken ct)
    {
        // A resume can commit during any of the RPCs. Lock only for the final batch write
        // and removal of runtime state, after all the runner calls have returned.
        await using (var transaction = await _work.BeginAsync(ct))
        {
            var ids = stopped.Where(a => a.AgentSession != null).Select(a => a.AgentSession!.Id).ToArray();
            var current = await _store.LockGenerationsAsync(ids, ct);
            stopped.RemoveAll(a => a.AgentSession is { } s &&
                (!current.TryGetValue(s.Id, out var generation) || !SessionGeneration.Equal(generation, s.StartedAt)));
            foreach (var attempt in stopped)
            {
                var unsent = attempt.Phase == RunPhase.AwaitingInput;
                RunAttemptStateMachine.Transition(attempt, unsent ? RunPhase.Failed : RunPhase.Stalled, now);
                attempt.ErrorDetails = unsent ? NeverSent : "No agent output was observed before the configured stall timeout.";
                if (attempt.AgentSession is not { } session) continue;
                session.Status = SessionStatus.Failed;
                session.EndedAt = now;
                session.LastSeenAt = now;
                session.FailureReason = unsent ? NeverSent : "Session stalled due to idle output.";
                SessionTermination.Record(session, SessionTerminationSource.SystemRequest);
                await _runtime.DisposeSessionAsync(session.Id);
            }
            if (stopped.Count > 0) await _work.SaveAsync(ct);
            await transaction.CommitAsync(ct);
        }

        foreach (var attempt in stopped)
        {
            if (attempt.AgentSession is not { } session) continue;
            await _eventBus.PublishToGroupAsync(
                AgentSessionGroups.Session(session.Id), "RunAttemptStalled",
                new { runAttemptId = attempt.Id, sessionId = session.Id, cardId = attempt.CardId }, ct);
        }
    }
}
