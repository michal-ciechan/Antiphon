namespace Antiphon.Server.Infrastructure.Logging;

/// <summary>
/// Owns the exact configured bootstrap logger through host disposal. Serilog's
/// reload integration leaves this lifetime to its caller; an entry-point finally
/// can still be pending after WebApplicationFactory has disposed the host.
/// </summary>
public sealed class HostLoggerLifetime(IDisposable logger) : IDisposable
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource _flushed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IDisposable? _logger = logger;

    // A concurrent host Dispose can return while the first caller is still
    // disposing services. Only the owner can attest that every sink is closed.
    internal Task Flushed => _flushed.Task;

    public void Dispose()
    {
        // Both DI disposal and entry-point cleanup may arrive here. The second
        // caller must wait for the first flush, rather than merely observe a flag.
        lock (_gate)
        {
            var owned = _logger;
            _logger = null;
            if (owned is null) return;
            owned.Dispose();
            _flushed.SetResult();
        }
    }
}
