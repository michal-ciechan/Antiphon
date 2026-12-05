namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9: the untracked owner census behind <c>WorkspaceUseAdmission</c>. Reads only;
/// never holds a row lock, so the fence still never holds one across Git.
/// </summary>
public interface IWorkspaceUseAdmissionStore
{
    /// <summary>Queued, Dispatched, Working and Blocked tasks other than <paramref name="excludedTaskId"/>.</summary>
    Task<List<LiveTaskWorkspace>> ListLiveTaskWorkspacesAsync(Guid excludedTaskId, CancellationToken ct);

    /// <summary>
    /// The cwd of every Starting, Running or Stopping session, followed by the working directory of every
    /// Running or pool-idle agent (two reads, in that order).
    /// </summary>
    Task<List<string>> ListLiveOwnerPathsAsync(CancellationToken ct);
}

public sealed record LiveTaskWorkspace(Guid Id, string? WorktreePath, string WorkingDirectory, string? WorktreeBranch);
