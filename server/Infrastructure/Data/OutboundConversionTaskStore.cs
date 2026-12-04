using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class OutboundConversionTaskStore(AppDbContext db) : IOutboundConversionTaskStore
{
    public Task<Agent?> ReadConverterAsync(Guid id, CancellationToken ct) =>
        db.Agents.Include(a => a.Board).SingleOrDefaultAsync(a => a.Id == id, ct);

    public Task<bool> HasChannelAsync(Guid agentId, CancellationToken ct) =>
        db.ChatChannels.AnyAsync(c => c.AgentId == agentId, ct);

    public async Task FenceLeaseAsync(ChannelOutboundDelivery delivery, CancellationToken ct)
    {
        var fenced = await db.ChannelOutboundDeliveries
            .Where(d => d.Id == delivery.Id && d.Version == delivery.Version
                && d.LeaseOwner == delivery.LeaseOwner
                && d.State == ChannelOutboundDeliveryState.Pending
                && d.LeaseUntil > DateTime.UtcNow)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Version, d => d.Version + 1), ct);
        if (fenced != 1)
            throw new DbUpdateConcurrencyException("The outbound conversion lease changed before task creation.");
        delivery.Version++;
        db.Entry(delivery).Property(d => d.Version).OriginalValue = delivery.Version;
    }

    public Task<AgentTask> ReadCreatedTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.SingleAsync(t => t.Id == taskId, ct);
}
