using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IChannelOutboundMetadataStore
{
    Task<ChannelOutboundDelivery> ReadAsync(Guid id, CancellationToken ct);
    Task<ChannelOutboundDelivery> ReadTrackedAsync(Guid id, CancellationToken ct);
    Task UpdatePreviewAsync(ChannelOutboundDelivery delivery, DateTime acceptedAt, string? preview, CancellationToken ct);
}
