using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ChannelOutboundDiscoveryStore(AppDbContext db) : IChannelOutboundDiscoveryStore
{
    public Task<List<SessionQueuedMessage>> ListSourcesAsync(DateTime? afterCreatedAt, Guid afterId, int take,
        CancellationToken ct)
    {
        var query = ChannelOutboundEvidence.DiscoverySources(db).AsNoTracking();
        if (afterCreatedAt is DateTime after)
            query = query.Where(m => m.CreatedAt > after
                || m.CreatedAt == after && m.Id.CompareTo(afterId) > 0);
        return query.OrderBy(m => m.CreatedAt).ThenBy(m => m.Id)
            .Take(take).ToListAsync(ct);
    }

    public Task<List<ChannelOutboundDelivery>> ListOpenRootsAsync(DateTime? afterCreatedAt, Guid afterId, int take,
        CancellationToken ct)
    {
        var rootsQuery = db.ChannelOutboundDeliveries.AsNoTracking().Where(d =>
            d.CaptureJson != null && d.RootDeliveryId == null && d.ReservedThroughSequence != null
            && d.TailClosedAt == null && (d.SendKind == "main" || d.SendKind == "machine"));
        if (afterCreatedAt is DateTime afterRoot)
            rootsQuery = rootsQuery.Where(d => d.CreatedAt > afterRoot
                || d.CreatedAt == afterRoot && d.Id.CompareTo(afterId) > 0);
        return rootsQuery.OrderBy(d => d.CreatedAt).ThenBy(d => d.Id)
            .Take(take).ToListAsync(ct);
    }
}
