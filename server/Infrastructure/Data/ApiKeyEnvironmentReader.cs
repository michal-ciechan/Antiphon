using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9: <see cref="IApiKeyEnvironmentReader"/> over the scoped <see cref="AppDbContext"/>.</summary>
public sealed class ApiKeyEnvironmentReader(AppDbContext db) : IApiKeyEnvironmentReader
{
    public Task<Guid?> ProjectIdForBoardAsync(Guid boardId, CancellationToken ct) =>
        db.Boards
            .AsNoTracking()
            .Where(b => b.Id == boardId)
            .Select(b => (Guid?)b.ProjectId)
            .FirstOrDefaultAsync(ct);

    public Task<string?> ProjectDefaultLaunchEnvJsonAsync(Guid projectId, CancellationToken ct) =>
        db.Projects
            .AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => p.DefaultLaunchEnvJson)
            .FirstOrDefaultAsync(ct);

    public Task<string?> ProjectProviderEndpointsJsonAsync(Guid projectId, CancellationToken ct) =>
        db.Projects
            .AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => p.ProviderEndpointsJson)
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<StoredApiKey>> KeysAsync(
        Guid? projectId, IReadOnlyCollection<string> names, CancellationToken ct) =>
        await db.ApiKeys
            .AsNoTracking()
            .Where(k => (k.ProjectId == null || k.ProjectId == projectId) && names.Contains(k.Name))
            .Select(k => new StoredApiKey(k.Id, k.Name, k.ProjectId, k.Ciphertext))
            .ToListAsync(ct);
}
