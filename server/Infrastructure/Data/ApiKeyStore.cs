using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ApiKeyStore(AppDbContext db) : IApiKeyStore
{
    public Task<List<ApiKeyDto>> ListAsync(CancellationToken ct) =>
        QueryDtos(db.ApiKeys.AsNoTracking()).ToListAsync(ct);

    public Task<List<ApiKeyDto>> ListScopeAsync(Guid? projectId, CancellationToken ct) =>
        QueryDtos(db.ApiKeys.AsNoTracking().Where(k => k.ProjectId == projectId)).ToListAsync(ct);

    public Task<ApiKeyDto> GetDtoAsync(Guid id, CancellationToken ct) =>
        QueryDtos(db.ApiKeys.AsNoTracking().Where(k => k.Id == id)).SingleAsync(ct);

    public Task<bool> ProjectExistsAsync(Guid projectId, CancellationToken ct) =>
        db.Projects.AnyAsync(p => p.Id == projectId, ct);

    public Task<ApiKey?> FindAsync(Guid? projectId, string name, CancellationToken ct) =>
        db.ApiKeys.FirstOrDefaultAsync(k => k.ProjectId == projectId && k.Name == name, ct);

    public Task<ApiKey?> FindAsync(Guid id, CancellationToken ct) =>
        db.ApiKeys.FirstOrDefaultAsync(k => k.Id == id, ct);

    public void Add(ApiKey key) => db.ApiKeys.Add(key);
    public void Remove(ApiKey key) => db.ApiKeys.Remove(key);
    public void AddAudit(AuditRecord audit) => db.AuditRecords.Add(audit);

    public async Task<Exception?> SavePutAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return null;
        }
        catch (DbUpdateException exception)
        {
            return exception;
        }
    }

    private static IQueryable<ApiKeyDto> QueryDtos(IQueryable<ApiKey> source) =>
        source
            .OrderBy(k => k.ProjectId == null ? 0 : 1)
            .ThenBy(k => k.Name)
            .Select(k => new ApiKeyDto(
                k.Id,
                k.Name,
                k.ProjectId,
                k.Project == null ? null : k.Project.Name,
                k.CreatedAt,
                k.UpdatedAt));
}
