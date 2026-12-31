using System.Diagnostics;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Durable process-start intent and identity for a verifier's owned children.</summary>
public interface ILandingChildObserver
{
    Task BeforeStartAsync(CancellationToken ct);
    Process? Start(ProcessStartInfo start) => Process.Start(start);
    void StartFailed(Exception error) { }
    Task StartedAsync(Process child, CancellationToken ct);
    /// <summary>The exact child has exited and both redirected streams reached EOF.</summary>
    Task ExitedAsync(Process child, CancellationToken ct);
    void Completed() { }

    /// <summary>CARD-0589: a <c>BUILD SLOT ...</c> line about the verifier's host build slot.</summary>
    void Line(string line) { }

    /// <summary>
    /// CARD-1470/1467: the verifier is waiting on the runner's memory floor, or building with the
    /// memory-floor fallback (<see cref="BuildSlotMemoryWait.Fallback"/>); null once it holds a slot.
    /// </summary>
    void MemoryWait(BuildSlotMemoryWait? wait) { }
}
