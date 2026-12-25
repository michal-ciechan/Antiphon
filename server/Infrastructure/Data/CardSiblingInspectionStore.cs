using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CardSiblingInspectionStore(AppDbContext db) : ICardSiblingInspectionStore
{
    public ICardSiblingInventoryStore Inventory { get; } = new CardSiblingInventoryStore(db);

    public Task<string?> FindProjectBaseBranchAsync(Guid projectId, CancellationToken ct) =>
        db.Projects.AsNoTracking().Where(p => p.Id == projectId)
            .Select(p => (string?)p.BaseBranch).FirstOrDefaultAsync(ct);

    public Task<string?> FindCardIdentifierAsync(Guid? cardId, CancellationToken ct) =>
        db.Cards.AsNoTracking()
            .Where(c => c.Id == cardId).Select(c => (string?)c.Identifier).FirstOrDefaultAsync(ct);
}
