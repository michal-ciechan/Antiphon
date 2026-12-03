using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CardCompletionAcceptanceStore(AppDbContext db) : ICardCompletionAcceptanceStore
{
    public Task<Card?> ReadCardAsync(Guid cardId, bool includeBoard, CancellationToken ct)
    {
        var cards = db.Cards.AsNoTracking();
        if (includeBoard)
            cards = cards.Include(card => card.Board);
        return cards.SingleOrDefaultAsync(card => card.Id == cardId, ct);
    }

    public Task<CardCompletionAcceptance?> ReadLatestAsync(Guid cardId, CancellationToken ct) =>
        db.CardCompletionAcceptances.AsNoTracking().Where(a => a.CardId == cardId)
            .OrderByDescending(a => a.Revision).FirstOrDefaultAsync(ct);

    public Task<CardWorkflowRun?> ReadWorkflowAsync(Guid runId, CancellationToken ct) =>
        db.CardWorkflowRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == runId, ct);

    public Task<StageOutcome?> ReadEvidenceAsync(Guid evidenceId, CancellationToken ct) =>
        db.StageOutcomes.AsNoTracking().SingleOrDefaultAsync(o => o.Id == evidenceId, ct);

    public Task<AgentTask?> ReadTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == taskId, ct);

    public Task<AgentTaskLanding?> ReadPublicationAsync(Guid operationId, CancellationToken ct) =>
        db.AgentTaskLandings.AsNoTracking().SingleOrDefaultAsync(o => o.Id == operationId, ct);

    public Task<CardCompletionReceipt?> ReadReceiptAsync(Guid cardId, CancellationToken ct) =>
        db.CardCompletionReceipts.AsNoTracking().Where(r => r.CardId == cardId)
            .OrderByDescending(r => r.RecordedAt).FirstOrDefaultAsync(ct);

    public void Add(CardCompletionAcceptance row) => db.CardCompletionAcceptances.Add(row);
}
