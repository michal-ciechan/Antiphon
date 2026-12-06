using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class OrchestratorInstructionsSnapshotStore(AppDbContext db) : IOrchestratorInstructionsSnapshotStore
{
    public Task<List<ModelAvailabilityHold>> ListActiveHoldsAsync(DateTime now, CancellationToken ct) =>
        db.ModelAvailabilityHolds.AsNoTracking()
            .Where(hold => hold.ClearedAt == null && (hold.DisabledUntil == null || hold.DisabledUntil > now))
            .OrderByDescending(hold => hold.HitAt)
            .ThenBy(hold => hold.ModelAlias)
            .ToListAsync(ct);

    public Task<List<RoutingPin>> ListActivePinsAsync(DateTime now, CancellationToken ct) =>
        db.RoutingPins.AsNoTracking()
            .Where(pin => pin.ClearedAt == null && (pin.NotAfter == null || pin.NotAfter > now))
            .ToListAsync(ct);

    public Task<List<PinnedCardLabel>> ListCardLabelsAsync(Guid[] cardIds, CancellationToken ct) =>
        (
            from card in db.Cards.AsNoTracking()
            join board in db.Boards.AsNoTracking() on card.BoardId equals board.Id
            where cardIds.Contains(card.Id)
            select new PinnedCardLabel(card.Id, card.Identifier, board.Name)).ToListAsync(ct);
}
