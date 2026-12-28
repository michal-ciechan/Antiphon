namespace Antiphon.Tests.TestHelpers;

/// <summary>The one list of owned-child workers of this assembly (CARD-0646).</summary>
internal static class TestWorkerModes
{
    internal static WorkerModes Modes { get; } = new(
        new(CodexStartupDeliveryWorker.Marker, CodexStartupDeliveryWorker.RunAsync),
        new(LandQueueRaceWorker.Marker, LandQueueRaceWorker.RunAsync),
        new(CheckCompactionCrashWorker.Marker, CheckCompactionCrashWorker.RunAsync),
        new(LandingRemovalCrashWorker.Marker, LandingRemovalCrashWorker.RunAsync),
        new(RepositoryJournalCrashWorker.Marker, RepositoryJournalCrashWorker.RunAsync),
        new(LandProtocolCrashWorker.Marker, LandProtocolCrashWorker.RunAsync),
        new(WorktreeRetirementCrashWorker.Marker, WorktreeRetirementCrashWorker.RunAsync));
}
