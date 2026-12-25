using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CardThreadStore(AppDbContext db) : ICardThreadStore
{
    public Task<Card?> FindCardAsync(Guid cardId, CancellationToken ct) =>
        db.Cards
            .AsNoTracking()
            .Include(c => c.AgentSessions)
            .Include(c => c.AssignedAgent)
            .Include(c => c.ActiveWorkflowRun)!.ThenInclude(r => r!.CurrentStage)
            .Include(c => c.CurrentWorktree)
            .Include(c => c.ExternalIssueRef)
            .Include(c => c.Board).ThenInclude(b => b.Project)
            .FirstOrDefaultAsync(c => c.Id == cardId, ct);

    public Task<List<AgentTask>> FindCandidatesAsync(string first, string? second, string? third, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t =>
                EF.Functions.ILike(t.Title, first) || EF.Functions.ILike(t.Goal, first)
                || (second != null
                    && (EF.Functions.ILike(t.Title, second) || EF.Functions.ILike(t.Goal, second)))
                || (third != null
                    && (EF.Functions.ILike(t.Title, third) || EF.Functions.ILike(t.Goal, third))))
            .ToListAsync(ct);

    public Task<List<AgentTask>> LoadFamilyAsync(IReadOnlyList<Guid> rootIds, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => rootIds.Contains(t.RootTaskId))
            .ToListAsync(ct);

    public Task<List<CardThreadCheckEvent>> LoadChecksAsync(IReadOnlyList<Guid> taskIds, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => taskIds.Contains(e.AgentTaskId) && e.Type == AgentTaskEventType.Check)
            .Select(e => new CardThreadCheckEvent(e.AgentTaskId, e.Detail, e.At))
            .ToListAsync(ct);
}
