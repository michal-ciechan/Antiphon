namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the untracked attachment reads behind <c>EntityArchive</c>'s board and project archive
/// guards, on the caller's context. Live sessions are Created, Starting, Running or Stopping; open tasks are Queued,
/// Dispatched, Working or Blocked.
/// </summary>
public interface IEntityArchiveStore
{
    /// <summary>The names of the agents attached to the board.</summary>
    Task<List<string>> ListBoardAgentNamesAsync(Guid boardId, CancellationToken ct);

    /// <summary>The names of the agents in the project's pool or attached to one of its boards.</summary>
    Task<List<string>> ListProjectAgentNamesAsync(Guid projectId, CancellationToken ct);

    /// <summary>The ids of the project's boards.</summary>
    Task<List<Guid>> ListProjectBoardIdsAsync(Guid projectId, CancellationToken ct);

    /// <summary>Whether a live session is bound to a card on the board.</summary>
    Task<bool> AnyLiveCardSessionOnBoardAsync(Guid boardId, CancellationToken ct);

    /// <summary>The raw persistent session ids of the board's agents that have one.</summary>
    Task<List<string>> ListBoardPersistentSessionIdsAsync(Guid boardId, CancellationToken ct);

    /// <summary>Whether any of <paramref name="sessionIds"/> is live.</summary>
    Task<bool> AnyLiveSessionAsync(List<Guid> sessionIds, CancellationToken ct);

    /// <summary>Whether an open task is bound to a card on the board.</summary>
    Task<bool> AnyOpenCardTaskOnBoardAsync(Guid boardId, CancellationToken ct);

    /// <summary>Whether an open task carries the project id.</summary>
    Task<bool> AnyOpenProjectTaskAsync(Guid projectId, CancellationToken ct);
}
