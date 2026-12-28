using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9: the workspace-use owner census without a database. <see cref="LiveTasks"/> are
/// already the live-status rows; <see cref="OwnerPaths"/> are already the live session and agent paths.
/// </summary>
internal sealed class InMemoryWorkspaceUseAdmissionStore : IWorkspaceUseAdmissionStore
{
    public List<LiveTaskWorkspace> LiveTasks { get; } = [];
    public List<string> OwnerPaths { get; } = [];

    public Task<List<LiveTaskWorkspace>> ListLiveTaskWorkspacesAsync(Guid excludedTaskId, CancellationToken ct) =>
        Task.FromResult(LiveTasks.Where(t => t.Id != excludedTaskId).ToList());

    public Task<List<string>> ListLiveOwnerPathsAsync(CancellationToken ct) => Task.FromResult(OwnerPaths.ToList());
}
