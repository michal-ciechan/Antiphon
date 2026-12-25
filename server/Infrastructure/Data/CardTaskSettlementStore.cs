using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CardTaskSettlementStore(AppDbContext db) : ICardTaskSettlementStore
{
    private static readonly AgentTaskStatus[] OpenStatuses =
    [
        AgentTaskStatus.Queued,
        AgentTaskStatus.Dispatched,
        AgentTaskStatus.Working,
        AgentTaskStatus.Blocked,
    ];

    public ITranscriptPromptSpanStore PromptSpans { get; } = new TranscriptPromptSpanStore(db);

    public Task<List<AgentTask>> ListOpenBoundTasksAsync(Guid cardId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.CardId == cardId)
            .Where(AgentTaskRoles.NotSpecialist)
            .Where(t => OpenStatuses.Contains(t.Status))
            .OrderBy(t => t.CreatedAt)
            .ThenBy(t => t.Id)
            .ToListAsync(ct);

    public Task<List<AgentTask>> ListOpenCardBoundTasksAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.CardId != null)
            .Where(AgentTaskRoles.NotSpecialist)
            .Where(t => OpenStatuses.Contains(t.Status))
            .OrderBy(t => t.CreatedAt)
            .ThenBy(t => t.Id)
            .ToListAsync(ct);

    public Task<Dictionary<Guid, Card>> MapClosedCardsAsync(List<Guid> cardIds, CancellationToken ct) =>
        db.Cards.AsNoTracking()
            .Where(c => cardIds.Contains(c.Id)
                && (c.Status == CardStatus.Done || c.Status == CardStatus.Canceled || c.ArchivedAt != null))
            .ToDictionaryAsync(c => c.Id, ct);

    public async Task<QueuedMessageStatus?> FindBriefStatusAsync(Guid sessionId, string marker, DateTime? dispatchedAt,
        CancellationToken ct)
    {
        var brief = await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId
                && m.Origin == QueuedMessageOrigin.Delegation
                && (dispatchedAt == null || m.CreatedAt >= dispatchedAt)
                && m.Body.Contains(marker))
            .OrderBy(m => m.Sequence)
            .Select(m => new { m.Status })
            .FirstOrDefaultAsync(ct);
        return brief?.Status;
    }

    public void AddEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Add(taskEvent);
}
