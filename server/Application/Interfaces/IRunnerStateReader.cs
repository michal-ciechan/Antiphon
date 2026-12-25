using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9: every persisted runner state row (<c>RunnerStateLoader</c>), untracked.</summary>
public interface IRunnerStateReader
{
    Task<IReadOnlyList<SessionRunnerState>> ListAsync(CancellationToken ct);
}
