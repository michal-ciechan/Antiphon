using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-0440: <see cref="IRegisteredProjectRootStore"/> over one context.</summary>
public sealed class RegisteredProjectRootStore(AppDbContext db) : IRegisteredProjectRootStore
{
    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) =>
        await db.Projects.AsNoTracking()
            .Where(p => p.ArchivedAt == null && p.LocalRepositoryPath != null && p.LocalRepositoryPath != "")
            .Select(p => p.LocalRepositoryPath!)
            .ToListAsync(ct);
}
