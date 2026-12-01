using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9: the standing-specialist rows <c>StandingSpecialistProvisioner</c> reads and writes.
/// An agent returned by a find is the store's own instance: change it, then <see cref="SaveAsync"/>.
/// </summary>
public interface IStandingSpecialistStore
{
    /// <summary>The agent whose slug is exactly <paramref name="slug"/> (ordinal), or null.</summary>
    Task<Agent?> FindBySlugAsync(string slug, CancellationToken ct);

    /// <summary>The agent that owns the standing seat for <paramref name="role"/> (its owner id is its own id), or null.</summary>
    Task<Agent?> FindSeatOwnerAsync(AgentTaskRole role, CancellationToken ct);

    /// <summary>Inserts a new agent and commits.</summary>
    Task AddAsync(Agent agent, CancellationToken ct);

    /// <summary>Commits the changes made to an agent this store returned.</summary>
    Task SaveAsync(Agent agent, CancellationToken ct);
}
