using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>AgentService</c> reads and writes on the caller's context.
/// Tracked reads are the ones the service mutates and saves through the scope's unit of work. The row locks stay
/// <c>SELECT * ... FOR UPDATE</c>. The specialist disqualify stays one conditional <c>ExecuteUpdate</c>, which
/// <see cref="ISetBasedWriter"/> cannot express because the new status depends on the current status.
/// </summary>
public interface IAgentStore
{
    /// <summary>The attachment port on this context, for <c>AgentBundleAttachments</c>.</summary>
    IAgentBundleAttachmentStore Attachments { get; }

    /// <summary>The fullness port on this context, for <c>SessionContextUsage</c>.</summary>
    ISessionContextUsageStore ContextUsage { get; }

    /// <summary>The release port on this context, for <c>PoolDelegateRelease</c>.</summary>
    IPoolDelegateReleaseStore PoolRelease { get; }

    /// <summary>The endpoint-key port on this context, for <c>ProviderEndpointSettings</c>.</summary>
    IProviderEndpointSettingsStore Endpoints { get; }

    /// <summary>Unarchived agents, untracked, name order, with template, board, queue cards and the profile's active revision.</summary>
    Task<List<Agent>> ListSummariesAsync(CancellationToken ct);

    /// <summary>
    /// CARD-2932: the list without stopped task workers when <paramref name="hideStoppedWorkers"/> is set: pool delegates
    /// (<see cref="Agent.IsPoolDelegate"/>, the per-task "task-…" agents) whose status is Stopped.
    /// </summary>
    Task<List<Agent>> ListSummariesAsync(bool hideStoppedWorkers, bool includeArchived, CancellationToken ct);

    Task<bool> RestoreWorkerAsync(Guid id, DateTime now, CancellationToken ct);

    /// <summary>The agent, untracked.</summary>
    Task<Agent?> FindUntrackedAsync(Guid id, CancellationToken ct);

    /// <summary>The agent, tracked.</summary>
    Task<Agent?> FindTrackedAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// The agent with template, board, profile revision and queue cards (board, run, stage), split query.
    /// Untracked when <paramref name="asNoTracking"/> is set.
    /// </summary>
    Task<Agent?> LoadDetailAsync(Guid id, bool asNoTracking, CancellationToken ct);

    /// <summary>Newest incidents for the agent, untracked, at most <paramref name="take"/>.</summary>
    Task<List<AgentIncidentDto>> ListIncidentsAsync(Guid agentId, int take, CancellationToken ct);

    /// <summary>Supervision rows for the agents, untracked.</summary>
    Task<Dictionary<Guid, AgentSupervisionState>> LoadSupervisionAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken ct);

    /// <summary>
    /// Live sessions among <paramref name="sessionIds"/> whose status is in <paramref name="liveStatuses"/>, untracked.
    /// The stop-intent JSON stays a string; the service parses it.
    /// </summary>
    Task<List<AgentLiveSessionRow>> LoadLiveSessionsAsync(
        IReadOnlyCollection<Guid> sessionIds, SessionStatus[] liveStatuses, CancellationToken ct);

    /// <summary>
    /// The transcript working read (<c>TranscriptWorkingStateQuery</c>) tagged
    /// <c>session-state.fallback.<paramref name="caller"/></c>.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, bool>> ReadWorkingAsync(
        IReadOnlyCollection<Guid> sessionIds, string caller, CancellationToken ct);

    Task<bool> WorkflowTemplateExistsAsync(Guid id, CancellationToken ct);

    Task<bool> BoardExistsAsync(Guid id, CancellationToken ct);

    /// <summary>The board with its project, tracked.</summary>
    Task<Board?> FindBoardWithProjectAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Projects whose stored path matches <paramref name="pattern"/> (the working-directory candidate pattern), tracked.
    /// The caller still applies <c>WorkingDirectoryIdentity.Same</c>.
    /// </summary>
    Task<List<Project>> ListWorkingDirectoryCandidatesAsync(string pattern, CancellationToken ct);

    /// <summary>The project's boards with their projects, name order, tracked.</summary>
    Task<List<Board>> ListProjectBoardsAsync(Guid projectId, CancellationToken ct);

    Task<bool> ProjectNameTakenAsync(string name, CancellationToken ct);

    Task<bool> BoardNameTakenAsync(Guid projectId, string name, CancellationToken ct);

    /// <summary>True when another agent already has <paramref name="slug"/>. <paramref name="excludeAgentId"/> null excludes nothing.</summary>
    Task<bool> SlugTakenAsync(string slug, Guid? excludeAgentId, CancellationToken ct);

    /// <summary>True when the agent has a task in <paramref name="statuses"/>.</summary>
    Task<bool> AnyTaskInStatusAsync(Guid agentId, AgentTaskStatus[] statuses, CancellationToken ct);

    /// <summary>
    /// Clears <c>QualifiedAt</c> on the agent's candidate rows and sets a non-quarantined row to Unqualified.
    /// A quarantined row stays quarantined. One statement.
    /// </summary>
    Task DisqualifySpecialistCandidatesAsync(Guid agentId, CancellationToken ct);

    /// <summary>Standing agents with no board that are not pool delegates.</summary>
    Task<List<Guid>> ListBoardlessStandingIdsAsync(CancellationToken ct);

    /// <summary>Board ids some agent already claims.</summary>
    Task<List<Guid>> ListClaimedBoardIdsAsync(CancellationToken ct);

    /// <summary>The oldest board of the project with this name that no agent claims, tracked.</summary>
    Task<Board?> FindAdoptableBoardAsync(Guid projectId, string name, List<Guid> claimedBoardIds, CancellationToken ct);

    /// <summary>The persistent-session pointer. Throws when the agent is missing, as <c>SingleAsync</c> did.</summary>
    Task<string?> ReadPersistentSessionIdAsync(Guid agentId, CancellationToken ct);

    /// <summary>The pointer, or null when the agent is missing (<c>SingleOrDefault</c>).</summary>
    Task<string?> ReadPersistentSessionIdOrDefaultAsync(Guid agentId, CancellationToken ct);

    /// <summary><c>SELECT * FROM "AgentSessions" WHERE "Id" = @id FOR UPDATE</c>, untracked. Null when the row is missing.</summary>
    Task<AgentSession?> LockSessionUntrackedAsync(Guid sessionId, CancellationToken ct);

    /// <summary><c>SELECT * FROM "Agents" WHERE "Id" = @id FOR UPDATE</c>, untracked. The result is the lock.</summary>
    Task LockAgentUntrackedAsync(Guid agentId, CancellationToken ct);

    /// <summary><c>SELECT * FROM "Agents" WHERE "Id" = @id FOR UPDATE</c>, tracked. Null when the row is missing.</summary>
    Task<Agent?> LockAgentTrackedAsync(Guid id, CancellationToken ct);

    Task ReloadAsync(object entity, CancellationToken ct);

    Task<bool> SessionInStatusAsync(Guid sessionId, SessionStatus[] statuses, CancellationToken ct);

    /// <summary>The session's started-at, untracked. Null when the row is missing.</summary>
    Task<DateTime?> ReadSessionStartedAtAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session's runner id, untracked. Null when the row is missing or the session is local.</summary>
    Task<string?> ReadSessionRunnerIdAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Cards assigned to the agent, tracked, in no particular order.</summary>
    Task<List<Card>> ListCardsAssignedToAsync(Guid agentId, CancellationToken ct);

    /// <summary>The card with its board, tracked.</summary>
    Task<Card?> FindCardWithBoardAsync(Guid cardId, CancellationToken ct);

    /// <summary>The card, tracked.</summary>
    Task<Card?> FindCardAsync(Guid cardId, CancellationToken ct);

    /// <summary>The highest queue position on the agent, or null when none is set.</summary>
    Task<int?> MaxQueuePositionAsync(Guid agentId, CancellationToken ct);

    /// <summary>Cards assigned to the agent, queue position then created-at, tracked.</summary>
    Task<List<Card>> ListAssignedCardsOrderedAsync(Guid agentId, CancellationToken ct);

    /// <summary>Assigned cards except <paramref name="excludedCardId"/>, queue position then created-at, tracked.</summary>
    Task<List<Card>> ListAssignedCardsExceptOrderedAsync(Guid agentId, Guid excludedCardId, CancellationToken ct);

    /// <summary>The newest PolicyRefreshed incident per agent, untracked.</summary>
    Task<Dictionary<Guid, DateTime>> LoadLastPolicyRefreshAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken ct);

    /// <summary>The board's project id, untracked. Null when the board is missing.</summary>
    Task<Guid?> ReadBoardProjectIdAsync(Guid boardId, CancellationToken ct);

    /// <summary>The profile with its active revision and models, tracked.</summary>
    Task<AgentTuiProfile?> FindProfileWithModelsAsync(Guid id, CancellationToken ct);

    /// <summary>The default profile with its active revision and models, tracked.</summary>
    Task<AgentTuiProfile?> FindDefaultProfileWithModelsAsync(CancellationToken ct);

    /// <summary>The profile's display name and kind, untracked. Null when it is missing.</summary>
    Task<ProfileKindRow?> ReadProfileKindAsync(Guid id, CancellationToken ct);

    /// <summary>The profile, untracked. Null when it is missing.</summary>
    Task<AgentTuiProfile?> FindProfileUntrackedAsync(Guid id, CancellationToken ct);

    /// <summary>Bound channels, oldest provider then title, untracked. A blank title uses the external id.</summary>
    Task<List<BoundChannelRow>> ListBoundChannelsAsync(Guid agentId, CancellationToken ct);

    void Add(Project project);

    void Add(Board board);

    void Add(Agent agent);

    void Remove(Agent agent);

    /// <summary>Whether <paramref name="exception"/> is a failed save (a database update failure).</summary>
    bool IsSaveFailure(Exception exception);

    /// <summary>Whether the failed save is a concurrency token mismatch.</summary>
    bool IsConcurrencyConflict(Exception exception);

    /// <summary>
    /// Whether the save failed because a generated slug, board name or project name was taken
    /// (<c>IX_Agents_Slug</c>, <c>IX_Boards_ProjectId_Name</c> or <c>IX_Projects_Name</c>).
    /// </summary>
    bool IsGeneratedNameCollision(Exception exception);

    /// <summary>The failed save's constraint or table and kind, as <c>DescribeDbFailure</c> names it.</summary>
    string DescribeSaveFailure(Exception exception);
}

/// <summary>One live session's columns. The service builds the summary DTO and parses the stop intent.</summary>
public sealed record AgentLiveSessionRow(
    Guid Id,
    string DefinitionName,
    AgentKind AgentKind,
    SessionStatus Status,
    string Cwd,
    DateTime CreatedAt,
    DateTime StartedAt,
    DateTime LastSeenAt,
    DateTime? EndedAt,
    int? ExitCode,
    string? FailureReason,
    Guid? TuiProfileRevisionId,
    string? EffectiveModelId,
    SessionTerminationSource? TerminationSource,
    int? ExitSignal,
    string? ExitStopIntentJson,
    string? BundleStamp,
    string? FileStamp,
    string? RemoteRunnerId);

/// <summary>The profile's display name and kind, the assert-or-set read.</summary>
public readonly record struct ProfileKindRow(string DisplayName, AgentKind Kind);
