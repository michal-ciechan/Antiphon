using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface IReviewWorkflowEditorStore
{
    Task LockScopeAsync(ReviewWorkflowScope scope, string? repositoryKey, CancellationToken ct);
    Task<Guid?> FindNewestIdAsync(ReviewWorkflowScope scope, string? repositoryKey, CancellationToken ct);
    Task<(IReadOnlyList<ReviewWorkflowRevision> Items, int Total)> ListAsync(
        ReviewWorkflowScope scope, string? repositoryKey, int skip, int size, CancellationToken ct);
    void Add(ReviewWorkflowRevision revision);
}
