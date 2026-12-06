using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the untracked candidate reads behind <c>SessionHealthService</c>. Its incident saves
/// go through the scope's <see cref="IUnitOfWork"/>.
/// </summary>
public interface ISessionHealthStore
{
    Task<List<Agent>> ListAlwaysOnAgentsAsync(CancellationToken ct);

    /// <summary>
    /// The session when it is card-free, of one of <paramref name="kinds"/>, and live (Starting, Running or Stopping).
    /// </summary>
    Task<AgentSession?> FindCandidateSessionAsync(Guid sessionId, AgentKind[] kinds, CancellationToken ct);
}
