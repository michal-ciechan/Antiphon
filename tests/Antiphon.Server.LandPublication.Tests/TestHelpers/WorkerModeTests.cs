using Antiphon.Tests.Application;
using Shouldly;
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
        WorkerModeCheck.ExitsBeforeTheSharedStoreOpensAsync(typeof(WorkerModeTests).Assembly, marker, "/*/*/AgentTaskLandTargetRaceFakeTests/*");

    [Test]
    public void The_mode_list_names_every_worker() => WorkerModeCheck.ListsEveryWorker(typeof(WorkerModeTests).Assembly, TestWorkerModes.Modes);

    [Test]
    public void C1514_Checkpoint_workers_are_separate_from_the_git_lane()
    {
        // The 41 git-only cases are in Antiphon.Server.LandCleanup.Tests. Its assembly hook checks their git lane and that
        // the worker-death cases are not among them.
        var worker = typeof(AgentTaskLandCheckpointWorkerTests);
        Attribute.GetCustomAttribute(worker, typeof(ParallelLimiterAttribute<ProcessSpawnLimit>)).ShouldNotBeNull();
        Attribute.GetCustomAttribute(worker, typeof(ParallelLimiterAttribute<GitProcessSpawnLimit>)).ShouldBeNull();
        const string method = "C665_WorkerDeathKeepsRecordedTreeAcrossActualRegistrationDrop";
        worker.GetMethod(method).ShouldNotBeNull()
            .GetCustomAttributes(typeof(ArgumentsAttribute), inherit: true).Length.ShouldBe(2, "both worker cuts remain");
    }
}
