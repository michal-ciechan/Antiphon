using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class DelegationCapabilityStore(AppDbContext db) : IDelegationCapabilityStore
{
    public Task<bool> IsNameTakenAsync(string name, CancellationToken ct) =>
        db.DelegationCapabilities.AnyAsync(c => c.Name == name && c.RevokedAt == null, ct);

    public Task<bool> BoardExistsAsync(Guid boardId, CancellationToken ct) =>
        db.Boards.AsNoTracking().AnyAsync(b => b.Id == boardId, ct);

    public Task<bool> ProjectExistsAsync(Guid projectId, CancellationToken ct) =>
        db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId, ct);

    public void AddCapability(DelegationCapability capability) => db.DelegationCapabilities.Add(capability);

    public void AddEvent(DelegationCapabilityEvent capabilityEvent) => db.DelegationCapabilityEvents.Add(capabilityEvent);

    public Task<DelegationCapability?> FindTrackedAsync(Guid id, CancellationToken ct) =>
        db.DelegationCapabilities.FirstOrDefaultAsync(c => c.Id == id, ct);

    public Task<DelegationCapability?> FindAsync(Guid id, CancellationToken ct) =>
        db.DelegationCapabilities.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);

    // CARD-2315 S1 stub: no behaviour yet.
    public Task<bool> TryRevokeAsync(Guid id, DateTime now, CancellationToken ct) => Task.FromResult(false);

    public Task<List<DelegationCapability>> ListAsync(CancellationToken ct) =>
        db.DelegationCapabilities.AsNoTracking().OrderByDescending(c => c.CreatedAt).ToListAsync(ct);

    public bool IsSaveFailure(Exception exception) => exception is DbUpdateException;
}
