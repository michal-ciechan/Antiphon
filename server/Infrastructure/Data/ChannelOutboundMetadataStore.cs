using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ChannelOutboundMetadataStore(AppDbContext db) : IChannelOutboundMetadataStore
{
    public Task<ChannelOutboundDelivery> ReadAsync(Guid id, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.AsNoTracking().SingleAsync(d => d.Id == id, ct);

    public Task<ChannelOutboundDelivery> ReadTrackedAsync(Guid id, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.SingleAsync(d => d.Id == id, ct);

    public Task UpdatePreviewAsync(ChannelOutboundDelivery delivery, DateTime acceptedAt, string? preview, CancellationToken ct)
    {
        var id = delivery.Id;
        return db.ChatChannels.Where(c => c.Id == delivery.ChannelId
                && (c.LastReplyAt == null || c.LastReplyAt <= acceptedAt)
                && !db.ChannelOutboundDeliveries.Any(d => d.ChannelId == c.Id
                    && d.State == ChannelOutboundDeliveryState.Published
                    && (d.PublishedAt > acceptedAt || d.PublishedAt == acceptedAt
                        && (d.CreatedAt > delivery.CreatedAt || d.CreatedAt == delivery.CreatedAt && d.Id.CompareTo(id) > 0))))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.LastReplyAt, acceptedAt)
                .SetProperty(c => c.LastReplyPreview, preview)
                .SetProperty(c => c.UpdatedAt, c => c.UpdatedAt > acceptedAt ? c.UpdatedAt : acceptedAt), ct);
    }
}
