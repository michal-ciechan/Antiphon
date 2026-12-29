using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Services;

/// <summary>Saves the receipt of a message that already went out. Without it the next sweep sends the message again.</summary>
internal static class NotificationReceipt
{
    /// <summary>
    /// CARD-2866: stages and saves the receipt; a failed save is forgotten and tried once more on the emptied context.
    /// <paramref name="stageAsync"/> is told whether it runs after that, because rows read before are not tracked then.
    /// </summary>
    /// <returns>Whether the context was emptied, so that the caller reads its remaining rows again.</returns>
    public static async Task<bool> SaveAsync(IUnitOfWork work, Func<bool, Task> stageAsync, ILogger logger, CancellationToken ct)
    {
        try
        {
            await stageAsync(false);
            await work.SaveAsync(ct);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The receipt of a sent message was not saved; trying once more");
            work.Discard();
            await stageAsync(true);
            await work.SaveAsync(ct);
            return true;
        }
    }
}
