namespace Antiphon.Messaging.Tests;

/// <summary>
/// Times out the first request to one API method the way <see cref="HttpClient.Timeout"/> does, but on an
/// event instead of a wall-clock deadline: once the fake server has counted the request (<paramref name="arrived"/>),
/// the in-flight send is cancelled and the attempt throws what a real client timeout throws: a TaskCanceledException
/// with an inner TimeoutException while the caller's token is NOT cancelled. HttpClient passes a handler's exception
/// through unchanged (it rewraps only cancellations of its own timeout timer), so the adapter sees that shape as is.
///
/// Every other request passes straight through under HttpClient's default timeout. A real short Timeout also
/// applied to the retry, so on a busy computer a slow answer to the retry timed out too and the send posted a
/// third time (rc run f97c799e, "should be 2 but was 3"). The tests that use this no longer depend on how fast
/// the machine answers.
/// </summary>
internal sealed class TimeOutFirstRequestHandler(string pathSuffix, Func<bool> arrived) : DelegatingHandler(new HttpClientHandler())
{
    private int _timedOut;

    /// <summary>True once the first matching request has been timed out.</summary>
    public bool TimedOut => Volatile.Read(ref _timedOut) == 1;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!request.RequestUri!.AbsolutePath.EndsWith(pathSuffix, StringComparison.Ordinal)
            || Interlocked.CompareExchange(ref _timedOut, 1, 0) != 0)
            return await base.SendAsync(request, cancellationToken);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var send = base.SendAsync(request, timeout.Token);

        // A hang guard only, never the verdict: the fake counts a request before it stalls it.
        var guard = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (!arrived())
        {
            if (send.IsCompleted)
            {
                (await send).Dispose();
                throw new InvalidOperationException($"{pathSuffix} was answered before the fake counted it.");
            }
            if (DateTime.UtcNow > guard)
                throw new InvalidOperationException($"{pathSuffix} never reached the fake.");
            await Task.Delay(10, cancellationToken);
        }

        timeout.Cancel();
        try { (await send).Dispose(); }
        catch (OperationCanceledException) { }

        // Whatever the stalled request did, this attempt ends as a client timeout.
        throw new TaskCanceledException(
            $"The request to {pathSuffix} was canceled due to a client timeout (test).",
            new TimeoutException($"{pathSuffix} test client timeout."));
    }
}
