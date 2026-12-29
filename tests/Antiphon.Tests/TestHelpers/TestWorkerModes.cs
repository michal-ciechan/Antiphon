namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// The one list of owned-child worker modes. A child launched with a worker marker runs that
/// worker against a parent-owned connection and exits before the shared-store warm-up, so it
/// never starts its own container regardless of assembly-hook ordering (CARD-0646).
/// </summary>
internal static class TestWorkerModes
{
    internal sealed record Mode(string Marker, Func<string, Task> RunAsync);

    internal static IReadOnlyList<Mode> All { get; } =
    [
        new(CodexStartupDeliveryWorker.Marker, CodexStartupDeliveryWorker.RunAsync),
        new(LandQueueRaceWorker.Marker, LandQueueRaceWorker.RunAsync),
        new(CheckCompactionCrashWorker.Marker, CheckCompactionCrashWorker.RunAsync),
        new(Application.TaskCompletionCrashWorker.Marker, Application.TaskCompletionCrashWorker.RunAsync),
        new(LandingRemovalCrashWorker.Marker, LandingRemovalCrashWorker.RunAsync),
        new(RepositoryJournalCrashWorker.Marker, RepositoryJournalCrashWorker.RunAsync),
        new(LandProtocolCrashWorker.Marker, LandProtocolCrashWorker.RunAsync),
        new(WorktreeRetirementCrashWorker.Marker, WorktreeRetirementCrashWorker.RunAsync),
    ];

    internal static (Mode Mode, string Payload)? Requested()
    {
        foreach (var mode in All)
        {
            if (Environment.GetEnvironmentVariable(mode.Marker) is { } payload)
                return (mode, payload);
        }

        return null;
    }

    /// <summary>Runs the requested worker and exits: 0 on success, 1 on failure.</summary>
    internal static Task RunAndExitAsync(Mode mode, string payload) =>
        OwnedWorkerExit.RunAndExitAsync(mode.Marker, mode.RunAsync, payload);
}
