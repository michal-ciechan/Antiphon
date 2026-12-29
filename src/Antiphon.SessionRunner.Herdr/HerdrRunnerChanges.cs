namespace Antiphon.SessionRunner;

internal sealed class HerdrResultUnknownException(string message, Exception inner) : IOException(message, inner);

/// <summary>
/// Runner policy for a single change. A launch can span several changes and a separate detection
/// window. Input, cleanup and background updates may have only a disconnect or shutdown token.
/// </summary>
internal static class HerdrRunnerChanges
{
    private static readonly TimeSpan DefaultLimit = TimeSpan.FromSeconds(30);

    internal static Task ChangeAsync(this HerdrClient client, CancellationToken caller,
        Func<CancellationToken, Task> change, TimeSpan? limit = null) =>
        client.ChangeAsync(caller, async token =>
        {
            await change(token);
            return true;
        }, limit);

    internal static async Task<T> ChangeAsync<T>(this HerdrClient client, CancellationToken caller,
        Func<CancellationToken, Task<T>> change, TimeSpan? limit = null)
    {
        using var deadline = new CancellationTokenSource(limit ?? DefaultLimit, client.Clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, deadline.Token);
        try
        {
            return await change(linked.Token);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !caller.IsCancellationRequested)
        {
            throw new HerdrResultUnknownException("Herdr change deadline expired, result unknown.", ex);
        }
    }
}
