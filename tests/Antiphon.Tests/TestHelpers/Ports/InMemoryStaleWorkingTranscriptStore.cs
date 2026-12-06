using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9, round (d): in-memory <see cref="IStaleWorkingTranscriptStore"/>. The discovery page applies the
/// EF store's local-runner filter in id order; <see cref="Working"/> is the transcript Working answer per session.
/// </summary>
internal sealed class InMemoryStaleWorkingTranscriptStore : IStaleWorkingTranscriptStore
{
    public List<StaleWorkingOwnerRow> Rows { get; } = [];
    public HashSet<Guid> Working { get; } = [];
    public List<Guid?> DiscoveryCursors { get; } = [];

    public Task<List<StaleWorkingOwnerRow>> ListLocalRunningPageAsync(Guid? after, int pageSize, CancellationToken ct)
    {
        DiscoveryCursors.Add(after);
        return Task.FromResult(Rows
            .Where(s => s.Status == SessionStatus.Running && s.StartedAt != default
                && (s.RunnerId == null || s.RunnerId.Trim() == "" || s.RunnerId == PhoneHomeProtocol.LocalRunnerId)
                && s.RunnerStoreId == null && s.RunnerCwd == null)
            .Where(s => after is not Guid cursor || s.Id.CompareTo(cursor) > 0)
            .OrderBy(s => s.Id).Take(pageSize).ToList());
    }

    public Task<List<StaleWorkingOwnerRow>> ListOwnersAsync(Guid[] sessionIds, int pageSize, CancellationToken ct) =>
        Task.FromResult(Rows.Where(s => sessionIds.Contains(s.Id)).Take(pageSize).ToList());

    public Task<IReadOnlyDictionary<Guid, bool>> ReadWorkingAsync(Guid[] sessionIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<Guid, bool>>(sessionIds.ToDictionary(id => id, Working.Contains));
}
