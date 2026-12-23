using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>AgentTaskLandService</c> reads and writes on the caller's context.
/// Tracked reads are the ones the service mutates and saves through the scope's unit of work. The task row
/// lock stays <see cref="IRowLocks"/> (<c>SELECT 1 FROM "AgentTasks" ... FOR UPDATE</c>). Clearing known-broken
/// build targets stays <see cref="ISetBasedWriter"/> (<c>ExecuteUpdate</c>). The nested approval, source,
/// request, workspace and ref-retention ports are the ones the service used to construct over this context.
/// </summary>
public interface IAgentTaskLandStore
{
    /// <summary>The approval port on this context.</summary>
    ILandApprovalStore Approvals { get; }

    /// <summary>The workspace-context port on this context.</summary>
    ITaskWorkspaceContextStore WorkspaceContexts { get; }

    /// <summary>The source-resolution port on this context.</summary>
    IAgentTaskLandSourceStore Sources { get; }

    /// <summary>The land-request writer port on this context.</summary>
    IAgentTaskLandRequestStore Requests { get; }

    /// <summary>The ref-protection reader on this context.</summary>
    IRefProtectionReader RefProtection { get; }

    /// <summary>The landing-operation reader on this context.</summary>
    ILandingOperationReader LandingOperations { get; }

    /// <summary>The task, tracked. Null when the row is missing.</summary>
    Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct);

    /// <summary>The task, untracked. Null when the row is missing.</summary>
    Task<AgentTask?> FindTaskUntrackedAsync(Guid id, CancellationToken ct);

    Task ReloadAsync(object entity, CancellationToken ct);

    /// <summary>
    /// The current request is pending, needs resolution, and is not a recovery. Untracked.
    /// </summary>
    Task<bool> ResumeConflictPendingAsync(Guid requestId, CancellationToken ct);

    /// <summary>The landing, untracked. Null when the row is missing.</summary>
    Task<AgentTaskLanding?> FindLandingUntrackedAsync(Guid id, CancellationToken ct);

    /// <summary>The landing, tracked. Null when the row is missing.</summary>
    Task<AgentTaskLanding?> FindLandingTrackedAsync(Guid id, CancellationToken ct);

    /// <summary>The landing, untracked. Throws when the row is missing, as <c>SingleAsync</c> did.</summary>
    Task<AgentTaskLanding> GetLandingUntrackedAsync(Guid id, CancellationToken ct);

    /// <summary>Whether the task has a pending land request.</summary>
    Task<bool> AnyPendingRequestAsync(Guid taskId, CancellationToken ct);

    /// <summary>Live merge helpers of the owner, tracked.</summary>
    Task<List<AgentTask>> ListLiveMergeHelpersAsync(Guid parentId, CancellationToken ct);

    /// <summary>The session is open in Starting, Running or Stopping. Untracked.</summary>
    Task<bool> CancelHelperSessionLiveAsync(Guid sessionId, CancellationToken ct);

    void AddEvent(AgentTaskEvent taskEvent);

    void AddRequest(AgentTaskLandRequest request);

    void AddNotification(AgentTaskLandNotification notification);

    void AddStage(StageOutcome outcome);

    /// <summary>The endpoint with its target, untracked. Throws when the row is missing.</summary>
    Task<CardWorktreeCleanupEndpoint> GetEndpointUntrackedAsync(Guid id, CancellationToken ct);

    /// <summary>The request, untracked. Null when the row is missing.</summary>
    Task<AgentTaskLandRequest?> FindRequestUntrackedAsync(Guid id, CancellationToken ct);

    /// <summary>The request, tracked. Throws when the row is missing, as <c>SingleAsync</c> did.</summary>
    Task<AgentTaskLandRequest> GetRequestAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// The newest tracked terminal land event for the request, the in-memory change tracker the profile log read.
    /// </summary>
    AgentTaskEvent? FindTrackedTerminal(Guid taskId, Guid requestId);

    /// <summary>The tracked landing with this id, from the change tracker. Null when it is not tracked.</summary>
    AgentTaskLanding? FindTrackedLanding(Guid id);

    /// <summary>
    /// Active non-specialist writers other than <paramref name="taskId"/>, untracked
    /// (<c>AgentTaskRoles.NotSpecialist</c>).
    /// </summary>
    Task<List<AgentTask>> ListWriterCandidatesAsync(Guid taskId, CancellationToken ct);

    /// <summary>The session is open in Starting or Running. Untracked. Stopping is not live for a merge helper.</summary>
    Task<bool> MergeHelperSessionLiveAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session has a user-prompt transcript row. Untracked.</summary>
    Task<bool> HasUserPromptAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Same-card kept Worktree siblings that succeeded or blocked, untracked.</summary>
    Task<List<LandSiblingRow>> ListSiblingWorktreesAsync(AgentTask task, CancellationToken ct);

    /// <summary>The card's identifier, untracked. Null when the card is missing.</summary>
    Task<string?> ReadCardIdentifierAsync(Guid cardId, CancellationToken ct);

    /// <summary>Sibling tasks that already have a Landed or LandedWithResidue event. Untracked.</summary>
    Task<List<Guid>> ListCompletedSiblingIdsAsync(IReadOnlyCollection<Guid> siblingIds, CancellationToken ct);

    /// <summary>Tasks with a land request that are neither Succeeded nor Blocked, tracked.</summary>
    Task<List<AgentTask>> ListStaleLandTasksAsync(CancellationToken ct);

    /// <summary>Worktree tasks still eligible for the land sweep, tracked.</summary>
    Task<List<AgentTask>> ListSweepCandidatesAsync(CancellationToken ct);

    /// <summary>The cleanup attempt, tracked. Throws when the row is missing, as <c>SingleAsync</c> did.</summary>
    Task<WorktreeCleanupAttempt> GetCleanupAttemptAsync(Guid id, CancellationToken ct);

    /// <summary>The Added Cleanup stage outcome for the task, from the local tracker. Null when none is pending.</summary>
    StageOutcome? FindAddedCleanupStage(Guid taskId);

    Task<CleanupAuthority> ReadCleanupAuthorityAsync(Guid requestId, CancellationToken ct);

    /// <summary>One charged visit for the current pending request, under the owner's task lock.</summary>
    Task<WorktreeResidueRunCandidate?> FindRecoveryVisitAsync(AgentTaskLandRequest request, Guid operationId,
        Guid? endpointId, CancellationToken ct);

    /// <summary>The accepted visit and its publication cursor, tracked for the request commit.</summary>
    Task<PublicationVisit?> FindPublicationVisitAsync(Guid runId, Guid taskId, Guid operationId, Guid? endpointId,
        string cursorKey, CancellationToken ct);

    /// <summary>The cleanup endpoint bound to this request, operation and task, with its target, tracked.</summary>
    Task<CardWorktreeCleanupEndpoint?> FindCleanupEndpointTrackedAsync(
        Guid requestId, Guid operationId, Guid taskId, CancellationToken ct);

    /// <summary>Whether a Landed, LandedWithResidue or AlreadyPresent event already names the operation.</summary>
    Task<bool> LandingAlreadyReportedAsync(Guid taskId, Guid operationId, CancellationToken ct);

    /// <summary>Whether a Held notification already exists for the request. Untracked.</summary>
    Task<bool> AnyHeldNotificationAsync(Guid requestId, CancellationToken ct);
}

/// <summary>One kept sibling worktree. The service still decides containment.</summary>
public sealed record LandSiblingRow(Guid Id, string? WorktreeBranch, string? RepoPath, string? WorktreePath);

public sealed record CleanupAuthority(DateTime? DoneAt, bool Preview, bool ExecutingSweep, bool Linked);
public sealed record PublicationVisit(WorktreeResidueRunCandidate Candidate, WorktreeResidueCandidateCursor Cursor);
