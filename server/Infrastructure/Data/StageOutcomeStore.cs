using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class StageOutcomeStore(AppDbContext db) : IStageOutcomeStore
{
    public async Task<IReadOnlyList<StageOutcome>> ListAsync(DateTime? since, DateTime? until,
        OrchestrationStage? stage, Guid? cardId, bool activeOnly, CancellationToken ct)
    {
        var query = db.StageOutcomes.AsNoTracking().AsQueryable();
        if (since is not null)
            query = query.Where(o => o.RecordedAt >= since);
        if (until is not null)
            query = query.Where(o => o.RecordedAt <= until);
        if (stage is not null)
            query = query.Where(o => o.Stage == stage);
        if (cardId is not null)
            query = query.Where(o => o.CardId == cardId);
        if (activeOnly)
            query = ActiveQuery(query, db);

        return await query.OrderBy(o => o.RecordedAt).ThenBy(o => o.Id).ToListAsync(ct);
    }

    /// <summary>Successors are checked against the full relation, even outside a caller's filters.</summary>
    public static IQueryable<StageOutcome> ActiveQuery(IQueryable<StageOutcome> query, AppDbContext db) =>
        query.Where(o => !db.StageOutcomes.Any(successor => successor.SupersedesId == o.Id));

    public Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.FirstOrDefaultAsync(t => t.Id == id, ct);

    public Task ReloadTaskAsync(AgentTask task, CancellationToken ct) => db.Entry(task).ReloadAsync(ct);

    public Task<AgentTask?> ReadTaskAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct);

    public Task<StageOutcome?> FindPredecessorAsync(Guid taskId, OrchestrationStage stage, CancellationToken ct) =>
        ActiveQuery(db.StageOutcomes.AsNoTracking(), db)
            .Where(o => o.Stage == stage && (o.StageTaskId == taskId || o.SubjectTaskId == taskId))
            .OrderByDescending(o => o.RecordedAt).ThenByDescending(o => o.Id).FirstOrDefaultAsync(ct);

    public Task<StageOutcome?> FindMergeFindingAsync(Guid parentId, CancellationToken ct) =>
        db.StageOutcomes
            .Where(o => o.SubjectTaskId == parentId
                && o.Stage == OrchestrationStage.Rebase
                && o.Outcome == StageOutcomeKind.Found)
            .OrderByDescending(o => o.RecordedAt)
            .ThenByDescending(o => o.Id)
            .FirstOrDefaultAsync(ct);

    public void AddFinding(StageOutcome outcome, AgentTaskEvent audit)
    {
        db.StageOutcomes.Add(outcome);
        db.AgentTaskEvents.Add(audit);
    }
}
