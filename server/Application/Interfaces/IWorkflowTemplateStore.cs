using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9: workflow template persistence for <c>WorkflowTemplateService</c>. The two list/get reads are the
/// admitted resilient reads (a fresh context per attempt, untracked); the rest work on the caller's unit of work, whose
/// <see cref="IUnitOfWork.SaveAsync"/> commits them.
/// </summary>
public interface IWorkflowTemplateStore
{
    /// <summary>Every template with its group, by name; untracked, through the resilient read path.</summary>
    Task<List<WorkflowTemplate>> ListAsync(CancellationToken ct);

    /// <summary>
    /// One template with its group; untracked, through the resilient read path. A missing template throws
    /// <c>NotFoundException</c> inside the read, as the service's read always did.
    /// </summary>
    Task<WorkflowTemplate> GetAsync(Guid id, CancellationToken ct);

    /// <summary>One tracked template with its group (for an update), or null.</summary>
    Task<WorkflowTemplate?> FindWithGroupAsync(Guid id, CancellationToken ct);

    /// <summary>One tracked template, without its group (for a delete), or null.</summary>
    Task<WorkflowTemplate?> FindAsync(Guid id, CancellationToken ct);

    void Add(WorkflowTemplate template);

    void Remove(WorkflowTemplate template);

    /// <summary>Loads (or refreshes) the template's group navigation from the database.</summary>
    Task LoadGroupAsync(WorkflowTemplate template, CancellationToken ct);
}
