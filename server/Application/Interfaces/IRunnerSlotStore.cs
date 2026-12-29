using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the persistence behind <c>RunnerSlotService</c> (slot listing, release intents and their
/// reconcile). The intent markers are <see cref="RunnerSlotIntentMarkers"/>. Writes the service stages here are committed
/// by the same scope's <see cref="IUnitOfWork"/>; the set-based marks and claims write at once. The intent row lock is
/// <c>FOR UPDATE SKIP LOCKED</c> and the obligation lock is <c>pg_advisory_xact_lock(hashtextextended(key, 0))</c>, which
/// <see cref="IRowLocks"/> and <see cref="IAdvisoryLocks"/> do not express, so they stay here with their SQL unchanged.
/// </summary>
public interface IRunnerSlotStore
{
    IUnitOfWork UnitOfWork { get; }
    Task StopReleasedAsync(Guid sessionId, DateTime requestedAt, string reason, DateTime now, CancellationToken ct);

    /// <summary>The shared desktop join (sessions, owner tasks, parks) for the given session ids.</summary>
    Task<Dictionary<Guid, SeatDesktopRow>> LoadDesktopAsync(Guid[] sessionIds, CancellationToken ct);

    /// <summary>
    /// Pending release intents, oldest first, untracked. <paramref name="localCustodyOnly"/> keeps only local
    /// custody-release and generation stop retries.
    /// </summary>
    Task<List<RunnerSlotPendingIntent>> ListPendingAsync(bool localCustodyOnly, CancellationToken ct);

    /// <summary>The given intents' session and marker, oldest first, untracked.</summary>
    Task<List<RunnerSlotIntentState>> ListIntentStatesAsync(IReadOnlyCollection<Guid> intentIds, CancellationToken ct);

    /// <summary>A release intent's history row, or null when no release intent has that id.</summary>
    Task<RunnerSlotIntentHistoryDto?> FindIntentAsync(Guid intentId, CancellationToken ct);

    /// <summary>One id-ordered page (<paramref name="take"/> rows) of pending intents, optionally for one runner's markers, one session, after a cursor.</summary>
    Task<List<RunnerSlotIntentHistoryDto>> ListPendingPageAsync(
        RunnerSlotPendingRunnerFilter? runner, Guid? sessionId, Guid? after, int take, CancellationToken ct);

    /// <summary>Sets the marker of a still-pending release intent; the number of rows changed (0 or 1).</summary>
    Task<int> MarkPendingAsync(Guid intentId, string failureReason, CancellationToken ct);

    /// <summary>Save the next attempt on the locked intent without changing its identity or creation time.</summary>
    Task SetRetryMessageAsync(Guid intentId, string message, CancellationToken ct);

    /// <summary>Marks every pending direct or orphan-sweep intent of the seat reconciled; the number claimed.</summary>
    Task<int> ClaimPendingAsync(Guid sessionId, string direct, string swept, CancellationToken ct);

    /// <summary>Locks the intent row <c>FOR UPDATE SKIP LOCKED</c> and returns it untracked; null when absent or held.</summary>
    Task<AgentIncident?> LockIntentAsync(Guid intentId, CancellationToken ct);

    /// <summary>Waits for the transaction-scoped obligation lock <c>pg_advisory_xact_lock(hashtextextended(key, 0))</c>.</summary>
    Task LockObligationAsync(string key, CancellationToken ct);

    /// <summary>
    /// The oldest release intent of the session with exactly <paramref name="failureReason"/>, or, for a custody identity,
    /// the oldest pending, reconciled or closed one carrying it.
    /// </summary>
    Task<Guid?> FindObligationAsync(Guid? sessionId, string? failureReason, string? custodyIdentity, CancellationToken ct);

    void AddIncident(AgentIncident incident);

    /// <summary>The desktop session row, tracked.</summary>
    Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// CARD-2787: adds the <c>SessionEndProof</c> to the reason of an ended standing conversation, only while its row still
    /// holds <paramref name="generation"/>. A reason in <paramref name="keep"/> stays as it is.
    /// </summary>
    Task RecordEndProofAsync(Guid sessionId, DateTime generation, string proof, string[] keep, CancellationToken ct);

    /// <summary>
    /// CARD-2798: ends a row that still says Stopping after its deferred kill was confirmed, only while it holds
    /// <paramref name="generation"/>. A canceled resume is ended by its fence instead.
    /// </summary>
    Task CloseStoppingAsync(Guid sessionId, DateTime generation, DateTime now, string proof, CancellationToken ct);

    /// <summary>The agent whose persistent-session pointer is <paramref name="sessionKey"/>, untracked.</summary>
    Task<Guid?> FindPointerAgentIdAsync(string sessionKey, CancellationToken ct);

    /// <summary>The verification execution of that generation, untracked.</summary>
    Task<VerificationExecution?> FindExecutionAsync(Guid executionId, Guid sessionId, DateTime generation, CancellationToken ct);
}

public sealed record RunnerSlotPendingIntent(Guid Id, Guid? SessionId, string? FailureReason, string Message, DateTime CreatedAt);

public sealed record RunnerSlotIntentState(Guid Id, Guid? SessionId, string? FailureReason);

/// <summary>The markers one runner's pending intents carry: direct, orphan-sweep, kill-generation and custody prefixes.</summary>
public sealed record RunnerSlotPendingRunnerFilter(string Direct, string Orphan, string Kill, string Custody);
