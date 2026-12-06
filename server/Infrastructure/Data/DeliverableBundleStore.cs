using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class DeliverableBundleStore(AppDbContext db) : IDeliverableBundleStore
{
    public ITaskWorkspaceContextStore Workspaces { get; } = new TaskWorkspaceContextStore(db);

    public IUnitOfWork Work { get; } = new EfUnitOfWork(db);

    public IRowLocks RowLocks { get; } = new EfRowLocks(db);

    public Task<string?> FindCardIdentifierAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.AsNoTracking()
            .Where(c => c.Id == cardId)
            .Select(c => c.Identifier)
            .FirstOrDefaultAsync(ct);
}
