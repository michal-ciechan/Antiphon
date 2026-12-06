using Antiphon.Resilience;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Resilience;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class LlmProviderStore(AppDbContext db, DatabaseResilienceExecutor reads) : ILlmProviderStore
{
    public Task<List<LlmProvider>> ListAsync(CancellationToken cancellationToken) =>
        reads.ExecuteReadAsync(
            ResilienceOperations.LlmProvidersList,
            (context, ct) => context.LlmProviders.AsNoTracking().OrderBy(p => p.Name).ToListAsync(ct),
            cancellationToken);

    public Task<LlmProvider> GetAsync(Guid id, CancellationToken cancellationToken) =>
        reads.ExecuteReadAsync(
            ResilienceOperations.LlmProvidersGet,
            async (context, ct) => await context.LlmProviders.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct)
                ?? throw new NotFoundException(nameof(LlmProvider), id),
            cancellationToken);

    public Task<LlmProvider?> FindAsync(Guid id, CancellationToken ct) =>
        db.LlmProviders.FirstOrDefaultAsync(p => p.Id == id, ct);

    public void Add(LlmProvider provider) => db.LlmProviders.Add(provider);

    public void Remove(LlmProvider provider) => db.LlmProviders.Remove(provider);

    public Task<bool> ProviderExistsAsync(Guid id, CancellationToken ct) =>
        db.LlmProviders.AnyAsync(p => p.Id == id, ct);

    public Task<bool> TemplateExistsAsync(Guid id, CancellationToken ct) =>
        db.WorkflowTemplates.AnyAsync(t => t.Id == id, ct);

    public Task<List<ModelRoutingDto>> ListRoutingsAsync(CancellationToken ct) =>
        db.ModelRoutings
            .OrderBy(r => r.StageName)
            .Select(r => new ModelRoutingDto(r.Id, r.StageName, r.ModelName, r.ProviderId, r.WorkflowTemplateId, r.CreatedAt))
            .ToListAsync(ct);

    public Task<List<ModelRoutingDto>> ListRoutingsByTemplateAsync(Guid templateId, CancellationToken ct) =>
        db.ModelRoutings
            .Where(r => r.WorkflowTemplateId == templateId)
            .OrderBy(r => r.StageName)
            .Select(r => new ModelRoutingDto(r.Id, r.StageName, r.ModelName, r.ProviderId, r.WorkflowTemplateId, r.CreatedAt))
            .ToListAsync(ct);

    public Task<ModelRouting?> FindRoutingAsync(Guid id, CancellationToken ct) =>
        db.ModelRoutings.FirstOrDefaultAsync(r => r.Id == id, ct);

    public void AddRouting(ModelRouting routing) => db.ModelRoutings.Add(routing);

    public void RemoveRouting(ModelRouting routing) => db.ModelRoutings.Remove(routing);
}
