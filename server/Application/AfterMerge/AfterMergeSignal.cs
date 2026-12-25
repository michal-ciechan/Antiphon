namespace Antiphon.Server.Application.AfterMerge;

/// <summary>GitHub #239: wakes the after-merge loop early when a deploy or rollback was queued, so a click does not wait for the next sweep.</summary>
public sealed class AfterMergeSignal
{
    private readonly SemaphoreSlim gate = new(0, 1);

    public void Nudge()
    {
        try
        {
            gate.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already nudged.
        }
    }

    /// <summary>True when nudged before the delay ran out.</summary>
    public Task<bool> WaitAsync(TimeSpan delay, CancellationToken ct) => gate.WaitAsync(delay, ct);
}
