using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>SessionMessageQueueService</c> reads and writes on the
/// caller's context. The service is a singleton and resolves this scoped store inside each
/// operation. Nested ports are the ones the service used to construct over that same context.
/// </summary>
public partial interface ISessionMessageQueueStore
{
    IUnitOfWork UnitOfWork { get; }

    IRunnerSlotStore RunnerSlots { get; }

    IAgentTaskReplyStore Replies { get; }

    ISessionDeliveryProfileStore DeliveryProfiles { get; }

    IRemoteSpillCourierStore Spills { get; }

    ITaskSupervisionNoticeStore SupervisionNotices { get; }

    IBootPromptDeliveryHistoryStore BootHistory { get; }

    IAgentTaskCheckStore Checks { get; }

    ISessionOwnerLookupStore Owners { get; }

    IBootReplyStore BootReplies { get; }

    IRowLocks RowLocks { get; }

    ISetBasedWriter SetBased { get; }

    /// <summary>Whether a transaction is open on this context.</summary>
    bool InTransaction { get; }

    /// <summary>Whether the change tracker has anything to save.</summary>
    bool HasChanges { get; }

    /// <summary>Opens a transaction. An already open transaction is an error.</summary>
    Task<ITransactionScope> BeginAsync(CancellationToken ct);

    /// <summary>
    /// Opens a transaction, or joins the one already open. Joined commit, rollback and dispose do nothing.
    /// </summary>
    Task<ITransactionScope> BeginOrJoinAsync(CancellationToken ct);

    Task SaveAsync(CancellationToken ct);

    /// <summary>
    /// Saves. Returns false and remembers the original <c>DbUpdateException</c> when Postgres reports
    /// unique violation 23505. Every other failure, including concurrency, throws that original exception.
    /// </summary>
    Task<bool> TrySaveUniqueAsync(CancellationToken ct);

    /// <summary>Rethrows the <c>DbUpdateException</c> stored by the last failed <see cref="TrySaveUniqueAsync"/>.</summary>
    void RethrowUnique();

    void Discard();

    void Add(object entity);

    void Remove(object entity);

    void Detach(object entity);

    void DetachTracked<TEntity>() where TEntity : class;

    Task ReloadAsync(object entity, CancellationToken ct);

    /// <summary>
    /// Detaches added rows, then reloads <paramref name="task"/> or detaches it when the reload fails.
    /// Matches the dispatch-brief rollback cleanup.
    /// </summary>
    Task DiscardUncommittedBriefAsync(AgentTask? task);

    ITrackedValues CaptureValues(object entity);

    void RestoreValues(object entity, ITrackedValues values);

    /// <summary><c>SELECT "Id" FROM "AgentSessions" WHERE "Id" = … FOR UPDATE</c>. The caller owns the transaction.</summary>
    Task LockSessionIdAsync(Guid sessionId, CancellationToken ct);

    /// <summary><c>SELECT * FROM "AgentSessions" WHERE "Id" = … FOR UPDATE</c>. Null when the row is missing.</summary>
    Task<AgentSession?> LockSessionRowAsync(Guid sessionId, CancellationToken ct);

    /// <summary><c>SELECT 1 FROM "AgentTasks" WHERE "Id" = … FOR UPDATE</c>. The caller owns the transaction.</summary>
    Task LockAgentTaskAsync(Guid taskId, CancellationToken ct);

    /// <summary>
    /// The working read for a caller that already holds this store. <paramref name="caller"/> is the
    /// diagnostics tag <c>SessionMessageQueueService.FallbackCaller</c> would have produced.
    /// </summary>
    Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct, string caller);

    Task<IReadOnlyDictionary<Guid, bool>> IsWorkingBatchAsync(
        IReadOnlyCollection<Guid> sessionIds, CancellationToken ct, string caller);

    Task<bool> HasTerminalCapacityHoldAsync(Guid sessionId, CancellationToken ct);

    Task ApplyCompletionStampAsync(Guid taskId, string? digest, DateTime queuedAt, CancellationToken ct);

    Task RecordCompletionReceiptsAsync(IEnumerable<SessionQueuedMessage> messages, CancellationToken ct);

    /// <summary>
    /// Runs <paramref name="work"/>. A Postgres statement timeout (57014) while <paramref name="ct"/> is
    /// not cancelled becomes <c>QueueStatementTimeoutException</c>. A cancelled caller
    /// token leaves the provider exception in place.
    /// </summary>
    Task<T> WithinStatementTimeoutAsync<T>(Func<Task<T>> work, CancellationToken ct);
}
