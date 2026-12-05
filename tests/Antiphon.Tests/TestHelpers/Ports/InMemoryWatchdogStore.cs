using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9: the watchdog scan's reads without a database. <see cref="ActiveSessions"/> are
/// already the Starting/Running rows; <see cref="BoundTasks"/> are already the Dispatched/Working ids.
/// </summary>
internal sealed class InMemoryWatchdogStore : IWatchdogStore
{
    public List<WatchdogActiveSession> ActiveSessions { get; } = [];
    public Dictionary<Guid, List<Guid>> BoundTasks { get; } = [];
    public int ActiveSessionReads { get; private set; }

    public Task<List<WatchdogActiveSession>> ListActiveSessionsAsync(IReadOnlyList<Guid> liveSessionIds, CancellationToken ct)
    {
        ActiveSessionReads++;
        return Task.FromResult(ActiveSessions.Where(s => liveSessionIds.Contains(s.Id)).ToList());
    }

    public Task<List<Guid>> ListBoundWorkingTaskIdsAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(BoundTasks.TryGetValue(sessionId, out var ids) ? ids.Take(2).ToList() : []);
}
