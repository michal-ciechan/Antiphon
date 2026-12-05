using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// The hand-off between the schedule sweep and the worker that fires a claimed row (CARD-0057 D4).
/// The producer advances NextFireAt before enqueue, so a bounded channel could lose a claimed fire.
/// Disk retries stay durable until the worker claims them and share one queue entry per fire.
/// </summary>
public sealed class ScheduleFireQueue
{
    private readonly Channel<FireClaim> _channel = Channel.CreateUnbounded<FireClaim>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    private readonly ConcurrentDictionary<(Guid ScheduleId, int FireNumber), byte> _diskRetries = new();

    public bool TryEnqueue(FireClaim claim)
    {
        var key = (claim.ScheduleId, claim.FireNumber);
        if (claim.DiskRetry is not null && !_diskRetries.TryAdd(key, 0))
            return false;
        if (_channel.Writer.TryWrite(claim))
            return true;
        RemovePendingRetry(claim);
        return false;
    }

    public async IAsyncEnumerable<FireClaim> ReadAllAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var claim in _channel.Reader.ReadAllAsync(ct))
        {
            RemovePendingRetry(claim);
            yield return claim;
        }
    }

    public int PendingCount => _channel.Reader.Count;

    public bool TryDequeue(out FireClaim claim)
    {
        if (!_channel.Reader.TryRead(out claim!))
            return false;
        RemovePendingRetry(claim);
        return true;
    }

    private void RemovePendingRetry(FireClaim claim)
    {
        if (claim.DiskRetry is not null)
            _diskRetries.TryRemove((claim.ScheduleId, claim.FireNumber), out _);
    }
}

/// <param name="DueAt">The NextFireAt value this claim won, i.e. the occurrence that was due.</param>
/// <param name="Manual">fire-now: bypasses grace and does not advance recurrence.</param>
public sealed record FireClaim(Guid ScheduleId, DateTime DueAt, int FireNumber, bool Manual = false)
{
    internal ScheduleFire? DiskRetry { get; init; }
    internal DateTime? RetryLeaseAt { get; init; }
}
