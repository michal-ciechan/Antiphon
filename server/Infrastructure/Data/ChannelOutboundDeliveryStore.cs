using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ChannelOutboundDeliveryStore(AppDbContext db) : IChannelOutboundDeliveryStore
{
    public async Task<List<OutboundSendCandidate>> ReadSendPageAsync(DateTime now, bool canPrepare, bool unified, DateTime? after, Guid? afterId, int pageSize, CancellationToken ct)
    {
        var query = db.ChannelOutboundDeliveries.AsNoTracking()
            .Where(d => (d.State == ChannelOutboundDeliveryState.Captured && canPrepare
                    || d.State == ChannelOutboundDeliveryState.Pending
                    || d.State == ChannelOutboundDeliveryState.Converting
                    || d.State == ChannelOutboundDeliveryState.Ready
                    || d.State == ChannelOutboundDeliveryState.Publishing)
                && (d.LeaseUntil == null || d.LeaseUntil <= now)
                && (d.State != ChannelOutboundDeliveryState.Captured
                    && (!unified || d.State != ChannelOutboundDeliveryState.Ready)
                    || d.NextAttemptAt == null || d.NextAttemptAt <= now));
        if (after is { } floor && afterId is { } key)
            query = query.Where(d => d.CreatedAt > floor
                || d.CreatedAt == floor && d.Id.CompareTo(key) > 0);
        return await query.OrderBy(d => d.CreatedAt).ThenBy(d => d.Id)
            .Take(pageSize).Select(d => new OutboundSendCandidate(d.Id, d.Version, d.State, d.CreatedAt)).ToListAsync(ct);
    }

    public async Task<List<OutboundRepairCandidate>> ReadRepairPageAsync(DateTime? after, Guid? afterId, int pageSize, CancellationToken ct)
    {
        var query = db.ChannelOutboundDeliveries.AsNoTracking().Where(d =>
            d.State == ChannelOutboundDeliveryState.Published && d.MetadataAppliedAt == null);
        if (after is { } floor && afterId is { } key)
            query = query.Where(d => d.CreatedAt > floor
                || d.CreatedAt == floor && d.Id.CompareTo(key) > 0);
        return await query.OrderBy(d => d.CreatedAt).ThenBy(d => d.Id)
            .Take(pageSize).Select(d => new OutboundRepairCandidate(d.Id, d.CreatedAt)).ToListAsync(ct);
    }

    public Task<int> ClaimAsync(Guid id, long version, Guid owner, DateTime now, DateTime leaseUntil, CancellationToken ct) =>
        db.ChannelOutboundDeliveries
            .Where(d => d.Id == id && d.Version == version
                && (d.LeaseUntil == null || d.LeaseUntil <= now))
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Version, d => d.Version + 1)
                .SetProperty(d => d.LeaseOwner, owner)
                .SetProperty(d => d.LeaseUntil, leaseUntil), ct);

    public Task<ChannelOutboundDelivery> ReadDeliveryAsync(Guid id, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.SingleAsync(d => d.Id == id, ct);

    public Task<ChannelOutboundDelivery?> FindDeliveryAsync(Guid id, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.SingleOrDefaultAsync(d => d.Id == id, ct);

    public Task ReleaseAsync(Guid id, Guid owner, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.Where(d => d.Id == id && d.LeaseOwner == owner
                && d.State != ChannelOutboundDeliveryState.Publishing)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.LeaseOwner, (Guid?)null)
                .SetProperty(d => d.LeaseUntil, (DateTime?)null), ct);

    public Task<bool> OwnsLeaseAsync(Guid id, long version, Guid owner, DateTime now, ChannelOutboundDeliveryState? state, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.AsNoTracking().AnyAsync(d => d.Id == id && d.Version == version
            && d.LeaseOwner == owner && d.LeaseUntil > now && (state == null || d.State == state), ct);

    public Task LockDestinationAsync(Guid channelId, CancellationToken ct)
    {
        var key = BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes(
            "channel-outbound:" + channelId.ToString("N"))), 0);
        return db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({key})", ct);
    }

    public Task<int> CountPendingAsync(Guid channelId, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.CountAsync(d => d.ChannelId == channelId
            && d.State == ChannelOutboundDeliveryState.Pending, ct);

    public async Task<bool> ConversionCapacityExhaustedAsync(Guid converterId, CancellationToken ct) =>
        await db.ChannelOutboundDeliveries.CountAsync(d =>
                d.State == ChannelOutboundDeliveryState.Converting, ct) >= 2
            || await db.ChannelOutboundDeliveries.AnyAsync(d =>
                d.State == ChannelOutboundDeliveryState.Converting
                && d.ConverterAgentId == converterId, ct)
            || await db.AgentTasks.AnyAsync(t => t.OutboundDeliveryId != null
                && t.AgentId == converterId
                && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working), ct);

    public async Task<IAsyncDisposable> AcquireConversionLockAsync(CancellationToken ct)
    {
        var key = BitConverter.ToInt64(SHA256.HashData(
            Encoding.UTF8.GetBytes("channel-outbound:global-conversion")), 0);
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_lock({key})", ct);
            return new ConversionLock(db, key);
        }
        catch
        {
            await db.Database.CloseConnectionAsync();
            throw;
        }
    }

    public Task CancelQueuedConversionAsync(Guid taskId, DateTime completedAt, CancellationToken ct) =>
        db.AgentTasks.Where(t => t.Id == taskId && t.Status == AgentTaskStatus.Queued)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Canceled)
                .SetProperty(t => t.CompletedAt, completedAt)
                .SetProperty(t => t.FailureReason, "Outbound conversion deadline elapsed."), ct);

    public Task<AgentTask?> FindTaskAsync(Guid id, bool tracked, CancellationToken ct) =>
        (tracked ? db.AgentTasks : db.AgentTasks.AsNoTracking()).SingleOrDefaultAsync(t => t.Id == id, ct);

    public Task<bool> HasEarlierUnsettledAsync(ChannelOutboundDelivery delivery, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.AnyAsync(d => d.ChannelId == delivery.ChannelId
            && (d.CreatedAt < delivery.CreatedAt || d.CreatedAt == delivery.CreatedAt && d.Id.CompareTo(delivery.Id) < 0)
            && d.State != ChannelOutboundDeliveryState.Published
            && d.State != ChannelOutboundDeliveryState.Suppressed
            && d.State != ChannelOutboundDeliveryState.Failed, ct);

    public Task<List<SessionQueuedMessage>> ReadMembersAsync(Guid id, CancellationToken ct) =>
        db.SessionQueuedMessages
            .Where(m => m.ChannelOutboundDeliveryId == id).ToListAsync(ct);

    public Task<ChatChannel> ReadChannelAsync(Guid id, CancellationToken ct) =>
        db.ChatChannels.SingleAsync(c => c.Id == id, ct);

    public Task<ChannelOutboundDelivery> LockPublicationAsync(Guid id, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.FromSqlInterpolated(
            $"SELECT * FROM \"ChannelOutboundDeliveries\" WHERE \"Id\" = {id} FOR UPDATE")
            .AsNoTracking().SingleAsync(ct);

    public Task RetryPublicationAsync(ChannelOutboundDelivery delivery, Guid owner, DateTime now, ChannelOutboundDeliveryState state, string reason, DateTime? due, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.Where(d => d.Id == delivery.Id && d.Version == delivery.Version
            && d.LeaseOwner == owner && d.LeaseUntil > now && d.State == ChannelOutboundDeliveryState.Publishing)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.State, state)
                .SetProperty(d => d.FailureReason, reason).SetProperty(d => d.NextAttemptAt, due)
                .SetProperty(d => d.Version, d => d.Version + 1), ct);

    public Task<ChatChannel?> FindChannelAsync(Guid id, CancellationToken ct) =>
        db.ChatChannels.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);

    public Task<Guid?> FindProjectAsync(Guid? agentId, CancellationToken ct) =>
        db.Agents.Where(a => a.Id == agentId)
            .Join(db.Boards, a => a.BoardId, b => b.Id, (a, b) => (Guid?)b.ProjectId)
            .FirstOrDefaultAsync(ct);

    public bool IsConcurrencyConflict(Exception error) =>
        error is DbUpdateConcurrencyException;

    private sealed class ConversionLock(AppDbContext db, long key) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_unlock({key})", CancellationToken.None);
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
    }
}
