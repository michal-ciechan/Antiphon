using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads and adds behind <c>DelegationCapabilityService</c>, on the scope's context.
/// The capability rows and their events are saved through the scope's <see cref="IUnitOfWork"/>.
/// </summary>
public interface IDelegationCapabilityStore
{
    /// <summary>Whether an unrevoked capability already has <paramref name="name"/>.</summary>
    Task<bool> IsNameTakenAsync(string name, CancellationToken ct);

    Task<bool> BoardExistsAsync(Guid boardId, CancellationToken ct);

    Task<bool> ProjectExistsAsync(Guid projectId, CancellationToken ct);

    void AddCapability(DelegationCapability capability);

    void AddEvent(DelegationCapabilityEvent capabilityEvent);

    /// <summary>The capability, tracked, or null (first row).</summary>
    Task<DelegationCapability?> FindTrackedAsync(Guid id, CancellationToken ct);

    /// <summary>The capability, untracked, or null (first row).</summary>
    Task<DelegationCapability?> FindAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// CARD-2315: the conditional revoke, <c>UPDATE ... SET "RevokedAt" = now WHERE "Id" = id AND "RevokedAt" IS NULL</c>.
    /// True only when this call changed the row; a concurrent revoke blocks on the row lock and then sees false.
    /// </summary>
    Task<bool> TryRevokeAsync(Guid id, DateTime now, CancellationToken ct);

    /// <summary>Every capability, untracked, newest first.</summary>
    Task<List<DelegationCapability>> ListAsync(CancellationToken ct);

    /// <summary>Whether <paramref name="exception"/> is a failed save (any database update failure).</summary>
    bool IsSaveFailure(Exception exception);
}
