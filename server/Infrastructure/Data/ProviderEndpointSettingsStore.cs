using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ProviderEndpointSettingsStore(AppDbContext db) : IProviderEndpointSettingsStore
{
    public Task<List<string>> ReadPresentKeyNamesAsync(List<string> names, Guid? projectId, CancellationToken ct) =>
        db.ApiKeys.AsNoTracking()
            .Where(k => names.Contains(k.Name) && (k.ProjectId == null || k.ProjectId == projectId))
            .Select(k => k.Name)
            .ToListAsync(ct);
}
