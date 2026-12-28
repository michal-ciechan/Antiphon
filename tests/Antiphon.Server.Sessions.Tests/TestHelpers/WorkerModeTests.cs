using System.Reflection;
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
        WorkerModeCheck.ExitsBeforeTheSharedStoreOpensAsync(typeof(WorkerModeTests).Assembly, marker, "/*/*/SessionTerminationSourcePersistenceTests/*");

    [Test]
    public void The_mode_list_names_every_worker() => WorkerModeCheck.ListsEveryWorker(typeof(WorkerModeTests).Assembly, TestWorkerModes.Modes);

    [Test]
    public void Live_runner_send_input_method_carries_the_limiter()
    {
        var method = typeof(AgentSessionRuntimeTests).GetMethod(
            nameof(AgentSessionRuntimeTests.Backend_runtime_can_send_input_to_live_runner_session_after_restart),
            BindingFlags.Instance | BindingFlags.Public);
        method.ShouldNotBeNull();
        Attribute.GetCustomAttribute(method, typeof(ParallelLimiterAttribute<ProcessSpawnLimit>))
            .ShouldNotBeNull("the one method that starts a pty-host must carry the limiter; the rest of the class is fakes");
    }
}
