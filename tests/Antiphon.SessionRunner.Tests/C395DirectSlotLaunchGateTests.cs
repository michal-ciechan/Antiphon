using Antiphon.SessionRunner;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// GitHub #395: <c>POST /sessions</c> starts a session whose working directory is inside a direct workspace slot only while that slot is
/// leased, under the pool's mutation lock, so a slot clean cannot run between the check and the launch.
/// </summary>
[Category("Unit")]
public sealed class C395DirectSlotLaunchGateTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private static WorkspaceSlotRecord Slot(string state) => new() { Id = "ws-01", State = state, Path = "C:/slots/ws-01" };

    private static Task<IResult> Ok(Action started)
    {
        started();
        return Task.FromResult<IResult>(TypedResults.Ok());
    }

    [Test]
    public async Task A_start_in_a_leased_slot_runs_under_the_slot_lock_and_a_start_outside_every_slot_runs_as_before()
    {
        using var gate = new SemaphoreSlim(1, 1);

        var held = -1;
        var leased = await DirectWorkspaceSlotLaunchGate.StartAsync(gate, () => Slot(WorkspaceSlotStates.Leased), () => Ok(() => held = gate.CurrentCount),
            Wait, default);
        leased.ShouldBeOfType<Ok>();
        held.ShouldBe(0, "the start runs while the slot lock is held");
        gate.CurrentCount.ShouldBe(1, "and releases it");

        var outside = -1;
        (await DirectWorkspaceSlotLaunchGate.StartAsync(gate, () => null, () => Ok(() => outside = gate.CurrentCount), Wait, default)).ShouldBeOfType<Ok>();
        outside.ShouldBe(1, "no slot holds the directory: no lock is taken");

        var noPool = false;
        (await DirectWorkspaceSlotLaunchGate.StartAsync(null, () => Slot(WorkspaceSlotStates.Releasing), () => Ok(() => noPool = true), Wait, default))
            .ShouldBeOfType<Ok>();
        noPool.ShouldBeTrue("a runner without a direct pool starts as before");
    }

    [Test]
    public async Task A_start_in_a_slot_that_is_not_leased_is_refused_and_nothing_starts()
    {
        using var gate = new SemaphoreSlim(1, 1);
        foreach (var state in new[]
                 {
                     WorkspaceSlotStates.Releasing, WorkspaceSlotStates.ColdResetting, WorkspaceSlotStates.Rehoming, WorkspaceSlotStates.Retiring,
                     WorkspaceSlotStates.Free, WorkspaceSlotStates.Leasing,
                 })
        {
            var started = false;
            var result = await DirectWorkspaceSlotLaunchGate.StartAsync(gate, () => Slot(state), () => Ok(() => started = true), Wait, default);
            started.ShouldBeFalse(state);
            var problem = result.ShouldBeOfType<ProblemHttpResult>(state);
            (problem.StatusCode, problem.ProblemDetails.Type).ShouldBe((409, DirectWorkspaceSlotLaunchGate.NotLeased), state);
            problem.ProblemDetails.Detail.ShouldNotBeNull().ShouldContain($"ws-01 is {state}");
            gate.CurrentCount.ShouldBe(1, state);
        }

        // The slot is read again under the lock: a clean that took the lock first has moved it out of Leased by then.
        var reads = 0;
        var raced = false;
        var result2 = await DirectWorkspaceSlotLaunchGate.StartAsync(gate,
            () => ++reads == 1 ? Slot(WorkspaceSlotStates.Leased) : Slot(WorkspaceSlotStates.Releasing), () => Ok(() => raced = true), Wait, default);
        raced.ShouldBeFalse();
        result2.ShouldBeOfType<ProblemHttpResult>().ProblemDetails.Type.ShouldBe(DirectWorkspaceSlotLaunchGate.NotLeased);

        // A slot operation that keeps the lock past the wait refuses the start as busy.
        await gate.WaitAsync();
        var waited = false;
        var busy = await DirectWorkspaceSlotLaunchGate.StartAsync(gate, () => Slot(WorkspaceSlotStates.Leased), () => Ok(() => waited = true),
            TimeSpan.FromMilliseconds(50), default);
        waited.ShouldBeFalse();
        busy.ShouldBeOfType<ProblemHttpResult>().ProblemDetails.Type.ShouldBe(DirectWorkspaceSlotLaunchGate.Busy);
        gate.Release();
    }

    [Test]
    public void A_directory_is_in_a_slot_when_it_is_the_slot_directory_or_under_it()
    {
        var root = Path.Combine(Path.GetTempPath(), "c395-slots", "ws-01");
        RunnerWorkspaceSlotPool.Within(root, root).ShouldBeTrue();
        RunnerWorkspaceSlotPool.Within(root, Path.Combine(root, "src", "app")).ShouldBeTrue();
        RunnerWorkspaceSlotPool.Within(root, root + Path.DirectorySeparatorChar).ShouldBeTrue();
        RunnerWorkspaceSlotPool.Within(root, root + "0").ShouldBeFalse("ws-010 is another slot");
        RunnerWorkspaceSlotPool.Within(root, Path.GetDirectoryName(root)!).ShouldBeFalse("the pool root is in no slot");
        RunnerWorkspaceSlotPool.Within(root, "").ShouldBeFalse();
        RunnerWorkspaceSlotPool.Within("", root).ShouldBeFalse();
    }
}
