using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class SlashCommandCatalogStore(AppDbContext db) : ISlashCommandCatalogStore
{
    public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == sessionId, ct);
}
