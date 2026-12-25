using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9: <see cref="IChannelIngressIncidentStore"/> over the scoped <see cref="AppDbContext"/>. The
/// existence check answers a replay; the unique index IX_ChannelIngressIncidents_Topic_Partition_Offset answers a
/// concurrent insert, whose failed save clears the context's tracker as the service did before the port.
/// </summary>
public sealed class ChannelIngressIncidentStore(AppDbContext db) : IChannelIngressIncidentStore
{
    public async Task<bool> TryAddAsync(ChannelIngressIncident incident, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(incident);
        var exists = await db.ChannelIngressIncidents.AnyAsync(
            i => i.Topic == incident.Topic && i.Partition == incident.Partition && i.Offset == incident.Offset, ct);
        if (exists)
            return false;

        db.ChannelIngressIncidents.Add(incident);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return false;
        }

        return true;
    }
}
