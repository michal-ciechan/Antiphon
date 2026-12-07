using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>AgentSessionLaunchQueue</c> reads and changes in a launch scope. The card reads are
/// tracked (the queue moves or releases the card and the scope's unit of work saves it); the session and attempt reads are
/// untracked. Each read takes its values under the names the queue captured (<c>sessionId</c>, <c>acceptedGeneration</c>,
/// <c>result</c>, <c>cardId</c>), so the SQL and its parameter names are unchanged.
/// </summary>
public interface IAgentSessionLaunchQueueStore
{
    /// <summary>The retry scheduler's rows, over the scope's context.</summary>
    IRetrySchedulerStore RetrySchedules { get; }

    /// <summary>The card lifecycle's queue rows, over the scope's context.</summary>
    ICardLifecycleTransitionsStore CardLifecycle { get; }

    /// <summary>Whether the session is still Starting on the accepted generation.</summary>
    Task<bool> StartingGenerationExistsAsync(Guid sessionId, DateTime acceptedGeneration, CancellationToken ct);

    /// <summary>The start's run attempt, untracked (it must exist).</summary>
    Task<RunAttempt> RunAttemptAsync(AgentSessionStartResult result, CancellationToken ct);

    /// <summary>The card with its column and its board's columns, tracked, or null.</summary>
    Task<Card?> FindCardWithColumnsAsync(Guid cardId, CancellationToken ct);

    /// <summary>The card with its owner session, tracked, or null.</summary>
    Task<Card?> FindCardWithOwnerSessionAsync(Guid cardId, CancellationToken ct);
}
