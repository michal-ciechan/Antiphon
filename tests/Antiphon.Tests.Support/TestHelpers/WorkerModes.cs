namespace Antiphon.Tests.TestHelpers;

/// <summary>One owned child that a test starts on its own assembly: the variable that asks for it, and its work.</summary>
internal sealed record WorkerMode(string Marker, Func<string, Task> RunAsync);

/// <summary>
/// The owned-child workers of one test assembly. A child launched with a worker marker runs that worker against a
/// parent-owned connection and exits before the shared-store warm-up, so it never starts its own container regardless of
/// assembly-hook ordering (CARD-0646).
/// </summary>
internal sealed class WorkerModes(params WorkerMode[] modes)
{
    internal IReadOnlyList<WorkerMode> All { get; } = modes;

    /// <summary>Runs the requested worker and exits: 0 on success, 1 on failure. Returns when no worker is requested.</summary>
    internal async Task RunRequestedAsync()
    {
        foreach (var mode in All)
            if (Environment.GetEnvironmentVariable(mode.Marker) is { } payload)
                await OwnedWorkerExit.RunAndExitAsync(mode.Marker, mode.RunAsync, payload);
    }
}
