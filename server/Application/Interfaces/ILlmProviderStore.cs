using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the provider and model-routing persistence behind <c>LlmProviderService</c>. The two
/// list and get reads are admitted resilient reads on their own contexts; the rest is tracked on the scope's context
/// and saved through its <see cref="IUnitOfWork"/>.
/// </summary>
public interface ILlmProviderStore
{
    /// <summary>Every provider by name (resilient, untracked).</summary>
    Task<List<LlmProvider>> ListAsync(CancellationToken ct);

    /// <summary>One provider (resilient, untracked); a NotFoundException inside the read when it is missing.</summary>
    Task<LlmProvider> GetAsync(Guid id, CancellationToken ct);

    /// <summary>One provider, tracked, or null.</summary>
    Task<LlmProvider?> FindAsync(Guid id, CancellationToken ct);

    void Add(LlmProvider provider);

    void Remove(LlmProvider provider);

    Task<bool> ProviderExistsAsync(Guid id, CancellationToken ct);

    Task<bool> TemplateExistsAsync(Guid id, CancellationToken ct);

    /// <summary>Every model routing by stage name.</summary>
    Task<List<ModelRoutingDto>> ListRoutingsAsync(CancellationToken ct);

    /// <summary>The template's model routings by stage name.</summary>
    Task<List<ModelRoutingDto>> ListRoutingsByTemplateAsync(Guid templateId, CancellationToken ct);

    /// <summary>One model routing, tracked, or null.</summary>
    Task<ModelRouting?> FindRoutingAsync(Guid id, CancellationToken ct);

    void AddRouting(ModelRouting routing);

    void RemoveRouting(ModelRouting routing);
}
