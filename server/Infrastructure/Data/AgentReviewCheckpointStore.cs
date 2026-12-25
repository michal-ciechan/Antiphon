using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IAgentReviewCheckpointStore"/> over the context. Each query is the one the service
/// ran, over a parameter of the name it captured (<c>agentId</c>), so its SQL is unchanged.
/// </summary>
public sealed class AgentReviewCheckpointStore(AppDbContext db) : IAgentReviewCheckpointStore
{
    public Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId, ct);

    public void AddCheckpoint(AgentReviewCheckpoint checkpoint) => db.AgentReviewCheckpoints.Add(checkpoint);

    public Task<AgentReviewCheckpoint?> LatestAsync(Guid agentId, CancellationToken ct) =>
        db.AgentReviewCheckpoints.AsNoTracking()
            .Where(c => c.AgentId == agentId)
            .OrderByDescending(c => c.CreatedAt)
            .FirstOrDefaultAsync(ct);
}
