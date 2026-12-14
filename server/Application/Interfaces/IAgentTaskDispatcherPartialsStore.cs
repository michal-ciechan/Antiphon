using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the persistence behind <c>AgentTaskDispatcher</c>'s small partial files (provider waits, desktop
/// memory, ceiling hold, boot stall and admission faults). It shares the dispatcher's scoped context, so the tracked task the
/// dispatcher holds is the one reloaded, stamped and saved here. The main dispatcher file still uses the context directly.
/// </summary>
public interface IAgentTaskDispatcherPartialsStore
{
    // --- PermissionWait ---

    /// <summary>The Dispatched or Working Claude Code tasks with a session and a dispatch time, oldest dispatch first, untracked.</summary>
    Task<List<AgentTaskProviderWaitRow>> ProviderWaitCandidatesAsync(CancellationToken ct);

    // --- DesktopMemory ---

    /// <summary>The agent <paramref name="pinnedId"/>, untracked (first or default).</summary>
    Task<Agent?> PinnedAgentAsync(Guid pinnedId, CancellationToken ct);

    /// <summary>
    /// The idle pool delegates of <paramref name="task"/>'s model level, project, kind and runner with no task launched with a requested
    /// model alias, untracked.
    /// </summary>
    Task<List<Agent>> WarmPoolCandidatesAsync(AgentTask task, CancellationToken ct);

    // --- CeilingHold ---

    /// <summary>Reloads <paramref name="task"/> from the database (its tracked entry).</summary>
    Task ReloadAsync(AgentTask task, CancellationToken ct);

    /// <summary>The held task's session <paramref name="sessionId"/>, untracked (single or default).</summary>
    Task<AgentSession?> CeilingSessionAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The parent session <paramref name="parentId"/>, untracked (single or default).</summary>
    Task<AgentSession?> ParentSessionAsync(Guid parentId, CancellationToken ct);

    /// <summary>The highest transcript sequence of <paramref name="parent"/>, or null when it has none.</summary>
    Task<long?> TranscriptFloorAsync(AgentSession parent, CancellationToken ct);

    /// <summary>
    /// The newest active Review outcome (Found or Clean) on <paramref name="cardId"/> recorded by a stage task other than
    /// <paramref name="task"/>, untracked.
    /// </summary>
    Task<StageOutcome?> PriorReviewOutcomeAsync(Guid cardId, AgentTask task, CancellationToken ct);

    /// <summary>The deadline reads over the same context.</summary>
    ITaskDeadlineStore Deadlines { get; }

    /// <summary>The ceiling hold fact reads over the same context.</summary>
    ICeilingHoldFactsStore CeilingFacts { get; }

    void AddTaskEvent(AgentTaskEvent taskEvent);

    void AddSupervisionNotice(TaskSupervisionNotice notice);

    /// <summary>
    /// Saves the context's changes under the runtime action fence of (<paramref name="taskId"/>, <paramref name="attempt"/>,
    /// <paramref name="sessionId"/>, <paramref name="generation"/>), then restores the previous fence. A concurrency conflict clears the
    /// change tracker and returns false.
    /// </summary>
    Task<bool> TrySaveFencedAsync(Guid taskId, int attempt, Guid sessionId, DateTime generation, CancellationToken ct);

    // --- BootStall ---

    /// <summary>
    /// The session <paramref name="sessionId"/>'s status and end, with the status of its first Delegation queued message created at or
    /// after <paramref name="dispatched"/> (when set) whose body contains <paramref name="marker"/>; null when there is no such session.
    /// </summary>
    Task<BootStallOwnershipRow?> BootStallOwnershipAsync(Guid sessionId, DateTime? dispatched, string marker, CancellationToken ct);

    /// <summary>
    /// The boot warning writer's store over a fresh context on this context's options (one per write), so every interceptor registered
    /// on them sees the telemetry statements too. <paramref name="readBootTurn"/> reads the accepted boot prompt over the writer's context.
    /// </summary>
    internal IBootStallWarningStore OpenBootStallWarningStore(BootTurnReader readBootTurn);

    // --- AdmissionFaults ---

    /// <summary>
    /// Records an admission database fault for the Queued task <paramref name="taskId"/> at <paramref name="revision"/> (the
    /// <c>AgentTaskAdmissionRetries</c> upsert: the first fault, or a due transient retry, or the terminal reason).
    /// </summary>
    Task UpsertAdmissionRetryAsync(Guid taskId, Guid revision, int attempts, DateTime now, DateTime next, string? terminal,
        Guid? waitId, string? actionKey, int? grantVersion, bool transient, string reason, string exhausted, int backoffSeconds,
        int attemptLimit, CancellationToken ct);

    /// <summary>The admission retry row of <paramref name="taskId"/> at <paramref name="revision"/>, untracked (single or default).</summary>
    Task<AgentTaskAdmissionRetry?> AdmissionRetryAsync(Guid taskId, Guid revision, CancellationToken ct);

    /// <summary>Opens a transaction of its own on the context (never joins one).</summary>
    Task<ITransactionScope> BeginTransactionAsync(CancellationToken ct);

    /// <summary>
    /// Whether the task <paramref name="taskId"/> is still Queued at <paramref name="revision"/> and its row is not locked by another
    /// transaction (<c>FOR UPDATE SKIP LOCKED</c>; the lock is held until the transaction ends).
    /// </summary>
    Task<bool> IsQueuedRevisionUnlockedAsync(Guid taskId, Guid revision, CancellationToken ct);
}

/// <summary>The accepted boot prompt of a session on a launch clock, read over the boot warning writer's own context.</summary>
public delegate Task<(long? Sequence, DateTime? At)?> BootTurnReader(IBootReplyStore replies, Guid sessionId, DateTime clock,
    CancellationToken ct);

/// <summary>A provider wait candidate: the task and its session.</summary>
public sealed record AgentTaskProviderWaitRow
{
    public Guid Id { get; init; }
    public Guid? AgentSessionId { get; init; }
}

/// <summary>A session's status and end, with its brief's queue status (null when there is no brief row).</summary>
public sealed record BootStallOwnershipRow
{
    public SessionStatus Status { get; init; }
    public DateTime? EndedAt { get; init; }
    public QueuedMessageStatus? Brief { get; init; }
}
