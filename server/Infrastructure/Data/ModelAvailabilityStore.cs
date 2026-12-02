using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9: <see cref="IModelAvailabilityStore"/> over the caller's <see cref="AppDbContext"/>, with the
/// queries <c>ModelAvailability</c> ran. The context is the unit of work, so a staged hold still commits with the
/// caller's own save.
/// </summary>
public sealed class ModelAvailabilityStore(AppDbContext db) : IModelAvailabilityStore
{
    public async Task<IReadOnlyList<ModelAvailabilityHold>> ListLiveAsync(DateTime now, CancellationToken ct) =>
        await db.ModelAvailabilityHolds
            .Where(h => h.ClearedAt == null && (h.DisabledUntil == null || h.DisabledUntil > now))
            .OrderBy(h => h.Kind)
            .ThenBy(h => h.ModelAlias)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<(AgentKind Kind, string ModelAlias)>> LiveKeysAsync(DateTime now, CancellationToken ct) =>
        (await db.ModelAvailabilityHolds.AsNoTracking()
            .Where(h => h.ClearedAt == null && (h.DisabledUntil == null || h.DisabledUntil > now))
            .Select(h => new { h.Kind, h.ModelAlias })
            .ToListAsync(ct))
        .Select(h => (h.Kind, h.ModelAlias))
        .ToList();

    public async Task<IReadOnlyList<ModelAvailabilityHold>> ListSweepableAsync(DateTime now, CancellationToken ct) =>
        await db.ModelAvailabilityHolds
            .Where(h => h.ClearedAt == null && (
                (h.DisabledUntil != null && h.DisabledUntil <= now)
                || (h.DisabledUntil == null && h.Source == ModelAvailabilitySource.AutoDetected)))
            .ToListAsync(ct);

    // The alias parameter keeps the name the service's query gave it (@__canonical_*): tests fault this query by it.
    public Task<ModelAvailabilityHold?> FindOpenAsync(AgentKind kind, string canonical, CancellationToken ct) =>
        db.ModelAvailabilityHolds
            .FirstOrDefaultAsync(h => h.Kind == kind && h.ModelAlias == canonical && h.ClearedAt == null, ct);

    public async Task<IReadOnlyList<ModelAvailabilityHold>> ListOpenForAliasAsync(
        AgentKind kind, string canonical, string kindWideAlias, CancellationToken ct) =>
        await db.ModelAvailabilityHolds
            .Where(h => h.Kind == kind
                && h.ClearedAt == null
                && (h.ModelAlias == canonical || h.ModelAlias == kindWideAlias))
            .ToListAsync(ct);

    public void Add(ModelAvailabilityHold hold) => db.ModelAvailabilityHolds.Add(hold);

    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);
}
