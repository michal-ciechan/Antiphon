using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IHostCleanupStore
{
    Task<HostCleanupRun?> FindAsync(Guid id, CancellationToken ct);
    Task<HostCleanupRun?> FindForBoardAsync(Guid boardId, Guid id, CancellationToken ct);
    Task<HostCleanupRun?> FindPendingAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<Guid>> ListPendingIdsAsync(CancellationToken ct);
    Task<(int Count, IReadOnlyList<HostCleanupCandidate> Rows)> ReadCandidatesAsync(
        Guid runId, int offset, int take, CancellationToken ct);
    void Add(HostCleanupRun run);
}
