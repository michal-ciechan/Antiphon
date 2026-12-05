using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IApiKeyStore
{
    Task<List<ApiKeyDto>> ListAsync(CancellationToken ct);
    Task<List<ApiKeyDto>> ListScopeAsync(Guid? projectId, CancellationToken ct);
    Task<ApiKeyDto> GetDtoAsync(Guid id, CancellationToken ct);
    Task<bool> ProjectExistsAsync(Guid projectId, CancellationToken ct);
    Task<ApiKey?> FindAsync(Guid? projectId, string name, CancellationToken ct);
    Task<ApiKey?> FindAsync(Guid id, CancellationToken ct);
    void Add(ApiKey key);
    void Remove(ApiKey key);
    void AddAudit(AuditRecord audit);

    /// <summary>
    /// Saves the staged put and its audit together. Returns the original persistence update
    /// failure, if any, so the caller can translate it to the write conflict contract.
    /// </summary>
    Task<Exception?> SavePutAsync(CancellationToken ct);
}
