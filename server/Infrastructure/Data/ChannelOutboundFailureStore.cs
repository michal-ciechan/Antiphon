using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ChannelOutboundFailureStore(AppDbContext db) : IChannelOutboundFailureStore
{
    // Keep lock and tracked reload in one statement for both row types.
    public Task<ChannelOutboundDelivery> LockDeliveryAsync(Guid id, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.FromSqlInterpolated(
            $"SELECT * FROM \"ChannelOutboundDeliveries\" WHERE \"Id\" = {id} FOR UPDATE").SingleAsync(ct);

    public Task<SessionQueuedMessage?> LockSourceAsync(Guid id, CancellationToken ct) =>
        db.SessionQueuedMessages.FromSqlInterpolated(
            $"SELECT * FROM \"SessionQueuedMessages\" WHERE \"Id\" = {id} FOR UPDATE").SingleOrDefaultAsync(ct);

    public Task<List<SessionQueuedMessage>> ReadMembersAsync(Guid deliveryId, CancellationToken ct) =>
        db.SessionQueuedMessages.Where(m => m.ChannelOutboundDeliveryId == deliveryId).ToListAsync(ct);

    public Task<List<ChatChannel>> ReadDestinationsAsync(string[] keys, CancellationToken ct) =>
        db.ChatChannels.Where(c => keys.Contains(c.Provider + ":" + c.ExternalId)).OrderBy(c => c.Id).ToListAsync(ct);

    public Task LockDestinationAsync(Guid destinationId, CancellationToken ct)
    {
        // Capture and discovery use this same bigint advisory lock.
        var key = BitConverter.ToInt64(SHA256.HashData(
            Encoding.UTF8.GetBytes("channel-outbound:" + destinationId.ToString("N"))), 0);
        return db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({key})", ct);
    }

    public Task<Guid?> FindOwnerAsync(Guid id, CancellationToken ct) =>
        db.Agents.Where(a => a.Id == id).Select(a => (Guid?)a.Id).SingleOrDefaultAsync(ct);

    public Task<Guid?> FindSessionOwnerAsync(string sessionId, CancellationToken ct) =>
        db.Agents.Where(a => a.PersistentSessionId == sessionId).Select(a => (Guid?)a.Id).FirstOrDefaultAsync(ct);

    public void AddLoss(AgentIncident incident, Alert alert)
    {
        db.AgentIncidents.Add(incident);
        db.Alerts.Add(alert);
    }
}
