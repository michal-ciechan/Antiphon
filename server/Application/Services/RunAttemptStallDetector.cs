using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Domain.StateMachine;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Marks open streaming turns that have been silent past the stall timeout. A launch whose prompt was refused is
/// typed here once its terminal takes input, and ends at the same timeout if it never does (CARD-2785): the
/// stranded-queue watchdog leaves the sessions of cards alone. CARD-1729 Phase 9: the stalled attempts
/// are read tracked (with their sessions) through <see cref="IRunAttemptStallStore"/> and saved once through
/// <see cref="IUnitOfWork"/> when any was marked, both on the scan's own scope.
/// </summary>
public sealed class RunAttemptStallDetector
{
    private const string NeverSent = "The session never received its work: its terminal took no input.";

    // DeliveryVerificationSettings.InterruptedAttemptWindowMinutes: the queue itself leaves an older one alone.
    private static readonly TimeSpan TypedWindow = TimeSpan.FromHours(1);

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
        foreach (var sessionId in await _store.ListSessionsAwaitingOwnPromptAsync(now - TypedWindow, ct))
            await _runtime.FlushQueueIfIdleAsync(sessionId, ct);

        var attempts = await _store.LoadStalledAsync(cutoff, ct);

        var stalled = 0;
        foreach (var attempt in attempts)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var unsent = attempt.Phase == RunPhase.AwaitingInput;
                if (unsent && RunAttemptStateMachine.HasAwaitingInputDuration(attempt))
                    continue; // Someone gave the agent other work.
                RunAttemptStateMachine.Transition(attempt, unsent ? RunPhase.Failed : RunPhase.Stalled, now);
                attempt.ErrorDetails = unsent ? NeverSent : "No agent output was observed before the configured stall timeout.";

                if (attempt.AgentSession is not null)
                {
                    attempt.AgentSession.Status = SessionStatus.Failed;
                    attempt.AgentSession.EndedAt = now;
                    attempt.AgentSession.LastSeenAt = now;
                    attempt.AgentSession.FailureReason = unsent ? NeverSent : "Session stalled due to idle output.";
                    SessionTermination.Record(attempt.AgentSession, SessionTerminationSource.SystemRequest);

                    await TryKillRuntimeSessionAsync(attempt.AgentSession.Id, ct);
                    await _eventBus.PublishToGroupAsync(
                        AgentSessionGroups.Session(attempt.AgentSession.Id),
                        "RunAttemptStalled",
                        new
                        {
                            runAttemptId = attempt.Id,
                            sessionId = attempt.AgentSession.Id,
                            cardId = attempt.CardId
                        },
                        ct);
                }

                stalled++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to mark run attempt {RunAttemptId} as stalled", attempt.Id);
            }
        }

        if (stalled > 0)
            await _work.SaveAsync(ct);

        return stalled;
    }

    private async Task TryKillRuntimeSessionAsync(Guid sessionId, CancellationToken ct)
    {
        try
        {
            await _runtime.KillAsync(
                sessionId,
                TimeSpan.FromMilliseconds(Math.Max(100, _settings.KillGraceMs)),
                ct);
            await _runtime.DisposeSessionAsync(sessionId);
        }
        catch (NotFoundException)
        {
            // Session may have exited and been removed between scans.
        }
    }
}
