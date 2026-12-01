using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9: in-memory <see cref="IStandingSpecialistStore"/>. Its finds match the EF store's queries (ordinal
/// slug equality, Postgres' default collation; the seat owner is the row whose owner id is its own id). Like the EF
/// store, an agent it returns is written back only by <see cref="SaveAsync"/>. <see cref="Agents"/> is the table a test
/// seeds, edits and asserts on.
/// </summary>
internal sealed class InMemoryStandingSpecialistStore : IStandingSpecialistStore
{
    public InMemoryRows<Agent> Agents { get; } = new(agent => agent.Id);

    public Task<Agent?> FindBySlugAsync(string slug, CancellationToken ct) =>
        Task.FromResult(Agents.FirstOrDefault(agent => string.Equals(agent.Slug, slug, StringComparison.Ordinal)));

    public Task<Agent?> FindSeatOwnerAsync(AgentTaskRole role, CancellationToken ct) =>
        Task.FromResult(Agents.FirstOrDefault(agent => agent.StandingSpecialistRole == role
            && agent.StandingSpecialistOwnerId == agent.Id));

    public Task AddAsync(Agent agent, CancellationToken ct)
    {
        // EF assigns a key on Add when the entity has none.
        if (agent.Id == Guid.Empty)
            agent.Id = Guid.NewGuid();
        // Agents.Slug is uniquely indexed.
        if (!Agents.TryInsert(agent, existing => string.Equals(existing.Slug, agent.Slug, StringComparison.Ordinal)))
            throw new InvalidOperationException($"An agent with slug '{agent.Slug}' already exists.");
        return Task.CompletedTask;
    }

    public Task SaveAsync(Agent agent, CancellationToken ct)
    {
        // EF's UPDATE of a row that is gone affects nothing and fails the save.
        if (!Agents.Update(agent))
            throw new InvalidOperationException($"Agent {agent.Id} no longer exists.");
        return Task.CompletedTask;
    }

    /// <summary>A copy of the stored row, as a fresh database read would return it.</summary>
    public Agent Reload(Guid id) => Agents.FirstOrDefault(agent => agent.Id == id)
        ?? throw new InvalidOperationException($"Agent {id} does not exist.");
}
