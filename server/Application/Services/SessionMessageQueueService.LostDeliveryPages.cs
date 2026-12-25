using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

public sealed partial class SessionMessageQueueService
{
    /// <summary>
    /// CARD-2746: the only place a lost queued delivery pages. Looks at rows that were tried and
    /// are still Pending or typed and never submitted, and pages each one that no automatic retry is owed
    /// (<see cref="DeliveryFailurePage.Owed"/>) exactly once. Runs for one session after every
    /// failed attempt, and for every session on each stranded-queue watchdog tick, which is what
    /// catches a crash on the last try and a session that ends before its retry. Reads only; it
    /// never changes a row, so it needs no queue lock.
    /// </summary>
    internal async Task<int> PageLostDeliveriesAsync(Guid? sessionId, CancellationToken ct)
    {
        var paged = 0;
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var alertStore = scope.ServiceProvider.GetService<IAlertStore>();
            var alerts = scope.ServiceProvider.GetService<IAlertService>();
            if (alertStore is null || alerts is null)
                return 0;

            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var now = UtcNow();
            var missed = DeliveryFailurePage.Missed(now - DeliveryFailurePage.Window, now - InterruptedAttemptAge);
            var sessionIds = sessionId is Guid one ? [one] : await store.ListDistinctSessionIdsAsync(missed, ct);
            foreach (var sid in sessionIds)
            {
                var rows = await store.ListTrackedForSessionAsync(sid, missed, orderBySequence: true, ct);
                if (rows.Count == 0)
                    continue;

                var session = await store.FindSessionUntrackedAsync(sid, ct);
                var agent = await store.FindAgentByPersistentSessionAsync(sid.ToString("D"), ct);
                bool? channelBound = null;
                foreach (var row in rows)
                {
                    if (DeliveryFailurePage.Owed(row, session, agent, MaxAttempts) is not { } reason
                        || await alertStore.ExistsAsync(row.Id, ct))
                        continue;

                    channelBound ??= agent is not null && await store.AgentHasChatChannelAsync(agent.Id, ct);
                    await alerts.TryRaiseAsync(
                        row.Id, DeliveryFailurePage.Alert(row, sid, agent, reason, MaxAttempts, channelBound.Value), ct);
                    paged++;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Lost-delivery page pass failed (session {SessionId})", sessionId);
        }

        return paged;
    }
}
