using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class WorkerModeTests
{
    public static IEnumerable<string> Markers() => TestWorkerModes.Modes.All.Select(mode => mode.Marker);

    [Test]
    [MethodDataSource(nameof(Markers))]
    public Task A_worker_child_exits_before_the_shared_store_opens(string marker) =>
        WorkerModeCheck.ExitsBeforeTheSharedStoreOpensAsync(typeof(WorkerModeTests).Assembly, marker, "/*/*/WorktreeResidueCandidateRowTests/*");

    [Test]
    public void The_mode_list_names_every_worker() => WorkerModeCheck.ListsEveryWorker(typeof(WorkerModeTests).Assembly, TestWorkerModes.Modes);
}
