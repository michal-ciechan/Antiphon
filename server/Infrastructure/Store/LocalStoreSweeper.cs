using Antiphon.Server.Application.Core;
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
    ILogger<LocalStoreSweeper> logger, BackgroundCosts? costs = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ReportRoot(store, logger);
        while (!stoppingToken.IsCancellationRequested)
        {
            if (settings.CurrentValue.SweepEnabled)
            {
                try
                {
                    using var passCost = costs?.Start(nameof(LocalStoreSweeper));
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

    /// <summary>
    /// GitHub #323 follow-up: once at start, the store's resolved root (<c>Store:Root</c>, else beside the key ring, else the platform
    /// data folder) and whether it can be written, so a deployment whose default lands on a read-only file system is told at startup
    /// rather than finding every read a miss.
    /// </summary>
    public static void ReportRoot(LocalStore store, ILogger logger)
    {
        if (store.RootProblem() is { } problem)
            logger.LogWarning("The store root {Root} cannot be written ({Reason}): cached data such as CODEOWNERS is fetched again on every use. "
                + "Set Store:Root to a writable directory on a persistent volume.", store.Root, problem);
        else
            logger.LogInformation("Store root: {Root} (writable).", store.Root);
    }
}
