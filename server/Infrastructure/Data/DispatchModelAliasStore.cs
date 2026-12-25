using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class DispatchModelAliasStore(AppDbContext db) : IDispatchModelAliasStore
{
    public Task<string?> FindAgentModelIdAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.Id == agentId)
            .Select(a => a.ModelId)
            .FirstOrDefaultAsync(ct);
}
