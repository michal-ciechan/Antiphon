using Antiphon.Tests.Application;

namespace Antiphon.Tests.TestHelpers;

/// <summary>The one list of owned-child workers of this assembly (CARD-0646).</summary>
internal static class TestWorkerModes
{
    internal static WorkerModes Modes { get; } = new(
        new WorkerMode(TaskCompletionCrashWorker.Marker, TaskCompletionCrashWorker.RunAsync));
}
