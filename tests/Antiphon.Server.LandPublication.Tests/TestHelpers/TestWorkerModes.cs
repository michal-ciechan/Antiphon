namespace Antiphon.Tests.TestHelpers;

/// <summary>The one list of owned-child workers of this assembly (CARD-0646).</summary>
internal static class TestWorkerModes
{
    internal static WorkerModes Modes { get; } = new(
        new(LandQueueRaceWorker.Marker, LandQueueRaceWorker.RunAsync),
        new(LandingRemovalCrashWorker.Marker, LandingRemovalCrashWorker.RunAsync),
        new(LandProtocolCrashWorker.Marker, LandProtocolCrashWorker.RunAsync));
}
