using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class PublishedCardCompletionStore(AppDbContext db) : IPublishedCardCompletionStore
{
    public object ContextIdentity => db;

    public Task<CardCompletionAcceptance?> ReadAcceptanceAsync(Guid acceptanceId, CancellationToken ct) =>
        db.CardCompletionAcceptances.AsNoTracking().SingleOrDefaultAsync(a => a.Id == acceptanceId, ct);

    public Task<AgentTaskLanding?> ReadLandingAsync(Guid? operationId, CancellationToken ct) =>
        db.AgentTaskLandings.AsNoTracking().SingleOrDefaultAsync(o => o.Id == operationId, ct);

    public Task<List<CardCompletionShadowEvent>> ListAdjudicatedShadowEventsAsync(CancellationToken ct) =>
        db.CardCompletionShadowEvents.AsNoTracking()
            .Where(e => e.ExpectedClose != null && e.AdjudicatedAt != null && e.Adjudicator != null)
            .ToListAsync(ct);

    public Task<bool> HasShadowEventAsync(Guid acceptanceId, CancellationToken ct) =>
        db.CardCompletionShadowEvents.AnyAsync(e => e.AcceptanceId == acceptanceId, ct);

    public void AddShadowEvent(CardCompletionShadowEvent shadow) => db.CardCompletionShadowEvents.Add(shadow);

    public Task<StageOutcome?> ReadStageOutcomeAsync(Guid stageOutcomeId, CancellationToken ct) =>
        db.StageOutcomes.AsNoTracking().SingleOrDefaultAsync(o => o.Id == stageOutcomeId, ct);

    public Task<AgentTask?> ReadTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == taskId, ct);

    public Task<bool> HasOpenTaskAsync(Guid cardId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().AnyAsync(t => t.CardId == cardId
            && (t.Status == AgentTaskStatus.Queued || t.Status == AgentTaskStatus.Dispatched
                || t.Status == AgentTaskStatus.Working || t.Status == AgentTaskStatus.Blocked), ct);

    public Task<List<Guid>> ListSucceededSiblingCodeTaskIdsAsync(Guid cardId, Guid implementationTaskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.CardId == cardId && t.Id != implementationTaskId
                && t.Role == AgentTaskRole.Code && t.Status == AgentTaskStatus.Succeeded)
            .Select(t => t.Id)
            .ToListAsync(ct);

    public Task<List<AgentTaskLanding>> ListLandingsAsync(List<Guid> taskIds, CancellationToken ct) =>
        db.AgentTaskLandings.AsNoTracking()
            .Where(l => taskIds.Contains(l.TaskId))
            .ToListAsync(ct);

    public Task<bool> IsOpenCompanionAsync(Guid companionId, Guid boardId, CancellationToken ct) =>
        db.Cards.AsNoTracking().AnyAsync(c => c.Id == companionId && c.BoardId == boardId && c.ArchivedAt == null
            && c.Status != CardStatus.Canceled && c.Status != CardStatus.Done, ct);
}
