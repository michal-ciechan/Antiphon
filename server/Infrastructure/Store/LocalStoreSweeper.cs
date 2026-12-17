using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Store;

/// <summary>
/// GitHub #323: runs <see cref="LocalStore.Sweep"/> at startup (which also rebuilds every namespace's index from the headers) and then
/// every <c>Store:SweepInterval</c>, unless <c>Store:SweepEnabled</c> is false. Both are read on each pass.
/// </summary>
public sealed class LocalStoreSweeper(LocalStore store, IOptionsMonitor<StoreSettings> settings, TimeProvider time,
    ILogger<LocalStoreSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (settings.CurrentValue.SweepEnabled)
            {
                try
                {
                    var sweep = store.Sweep();
                    if (sweep.Archived + sweep.UnreadDeleted + sweep.Evicted + sweep.ArchiveDaysPruned > 0)
                        logger.LogInformation(
                            "Store sweep: {Archived} expired entries archived, {Unread} unread entries deleted, {Evicted} evicted for space, "
                            + "{Pruned} archive days pruned.", sweep.Archived, sweep.UnreadDeleted, sweep.Evicted, sweep.ArchiveDaysPruned);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(ex, "The store sweep at {Root} failed; it runs again at the next interval.", store.Root);
                }
            }

            try
            {
                await Task.Delay(settings.CurrentValue.SweepInterval, time, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
