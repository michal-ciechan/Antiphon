using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CardDiagnosisSweepStore(AppDbContext db) : ICardDiagnosisSweepStore
{
    public Task<List<Card>> ListCandidatesAsync(
        CardStatus[] openStatuses, DateTime retryAfter, int maxAttempts, CancellationToken ct) =>
        (
            from card in db.Cards.AsNoTracking()
            join board in db.Boards.AsNoTracking() on card.BoardId equals board.Id
            where board.ArchivedAt == null
                  && card.ArchivedAt == null
                  && openStatuses.Contains(card.Status)
                  && !db.Diagnoses.Any(d =>
                      d.CardId == card.Id
                      && d.Kind == DiagnosisKind.Labels
                      && d.CreatedAt >= retryAfter)
                  && db.Diagnoses.Count(d =>
                      d.CardId == card.Id
                      && d.Kind == DiagnosisKind.Labels
                      && d.Outcome != DiagnosisOutcome.Applied
                      && d.CreatedAt > card.UpdatedAt) < maxAttempts
            select card).ToListAsync(ct);

    public Task<decimal?> SumDiagnoseCostAsync(DateTime start, DateTime end, CancellationToken ct) =>
        db.AgentTasks
            .Where(t => t.Role == AgentTaskRole.Diagnose && t.CreatedAt >= start && t.CreatedAt < end)
            .SumAsync(t => (decimal?)t.CostUsd, ct);
}
