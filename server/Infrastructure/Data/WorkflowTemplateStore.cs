using Antiphon.Resilience;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Resilience;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class WorkflowTemplateStore(AppDbContext db, DatabaseResilienceExecutor reads) : IWorkflowTemplateStore
{
    public Task<List<WorkflowTemplate>> ListAsync(CancellationToken cancellationToken) =>
        reads.ExecuteReadAsync(
            ResilienceOperations.WorkflowTemplatesList,
            (context, ct) => context.WorkflowTemplates
                .AsNoTracking()
                .Include(t => t.TemplateGroup)
                .OrderBy(t => t.Name)
                .ToListAsync(ct),
            cancellationToken);

    public Task<WorkflowTemplate> GetAsync(Guid id, CancellationToken cancellationToken) =>
        reads.ExecuteReadAsync(
            ResilienceOperations.WorkflowTemplatesGet,
            async (context, ct) => await context.WorkflowTemplates
                .AsNoTracking()
                .Include(t => t.TemplateGroup)
                .FirstOrDefaultAsync(t => t.Id == id, ct)
                ?? throw new NotFoundException(nameof(WorkflowTemplate), id),
            cancellationToken);

    public Task<WorkflowTemplate?> FindWithGroupAsync(Guid id, CancellationToken ct) =>
        db.WorkflowTemplates
            .Include(t => t.TemplateGroup)
            .FirstOrDefaultAsync(t => t.Id == id, ct);

    public Task<WorkflowTemplate?> FindAsync(Guid id, CancellationToken ct) =>
        db.WorkflowTemplates.FirstOrDefaultAsync(t => t.Id == id, ct);

    public void Add(WorkflowTemplate template) => db.WorkflowTemplates.Add(template);

    public void Remove(WorkflowTemplate template) => db.WorkflowTemplates.Remove(template);

    public Task LoadGroupAsync(WorkflowTemplate template, CancellationToken ct) =>
        db.Entry(template).Reference(t => t.TemplateGroup).LoadAsync(ct);
}
