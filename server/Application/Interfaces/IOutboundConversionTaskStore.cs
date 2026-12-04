using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IOutboundConversionTaskStore
{
    Task<Agent?> ReadConverterAsync(Guid id, CancellationToken ct);
    Task<bool> HasChannelAsync(Guid agentId, CancellationToken ct);
    Task FenceLeaseAsync(ChannelOutboundDelivery delivery, CancellationToken ct);
    Task<AgentTask> ReadCreatedTaskAsync(Guid taskId, CancellationToken ct);
}
