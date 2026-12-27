using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-2807. What the dead-session sweep remembers belongs to an open task and to one start of its session.</summary>
public partial class DelegationDispatchRecoveryBoundaryTests
{
    /// <summary>The sweep forgets only what it settles itself, so a cancel or a report from elsewhere left the entries behind.</summary>
    [Test]
    [Arguments(AgentTaskStatus.Canceled, true)]
    [Arguments(AgentTaskStatus.Canceled, false)]
    [Arguments(AgentTaskStatus.Succeeded, true)]
    [Arguments(AgentTaskStatus.Succeeded, false)]
    public async Task C2807_A_task_that_ended_elsewhere_leaves_nothing_in_memory(AgentTaskStatus ended, bool anotherIsOpen)
    {
        await using var world = await OwnerWorld.OpenAsync();
        world.Directory.Silent("runner-a", "unavailable", world.Clock);
        var task = await world.SeedAsync("runner-a", Unknown, deliveryAttempts: 1);
        var other = anotherIsOpen ? await world.SeedAsync("runner-a", Unknown, deliveryAttempts: 1) : null;
        await world.SweepAsync();
        world.Clock.Advance(PastGrace);
        await world.SweepAsync();
        await world.SweepAsync();
        world.State.HoldOf(task.TaskId).ShouldNotBeNull();
        world.State.IsTracking(task.TaskId).ShouldBeTrue();
        var kept = other is null ? null : world.State.HoldOf(other.TaskId).ShouldNotBeNull();

        await world.EditTaskAsync(task, row => row.Status = ended);
        await world.SweepAsync();

        world.State.HoldOf(task.TaskId).ShouldBeNull();
        world.State.IsTracking(task.TaskId).ShouldBeFalse();
        if (other is not null)
        {
            world.State.HoldOf(other.TaskId).ShouldBe(kept, "the wait of an open task goes on");
            world.State.IsTracking(other.TaskId).ShouldBeTrue();
        }
    }

    /// <summary>The session was started again and died between two sweeps. That is a new death with its own grace.</summary>
    [Test]
    [Arguments("runner-a")]
    [Arguments(null)]
    public async Task C2807_A_new_death_of_the_same_session_gets_its_own_grace(string? runnerId)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync(runnerId, "process vanished", deliveryAttempts: 1);
        await world.EditSessionAsync(task, row => row.ExitCode = 1);
        await world.SweepAsync();
        world.Clock.Advance(PastGrace);
        await world.EditSessionAsync(task, row => row.StartedAt = row.StartedAt.AddMinutes(1));

        await world.SweepAsync();
        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Dispatched, await world.HistoryAsync(task));

        world.Clock.Advance(PastGrace);
        await world.SweepAsync();
        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Failed, await world.HistoryAsync(task));
    }

    /// <summary>The ten minutes for the last records are those of the process that ended last.</summary>
    [Test]
    [Arguments("runner-a")]
    [Arguments(null)]
    public async Task C2807_A_new_death_of_the_same_session_waits_ten_minutes_for_its_own_records(string? runnerId)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync(runnerId, Unknown, AgentTaskStatus.Working, deliveryAttempts: 1);
        await world.EditSessionAsync(task, row => row.ExitCode = 0);
        world.Runner.ReadTranscript = _ => NoRecords(world, "throws");
        for (var i = 0; i < 3; i++)
        {
            await world.SweepAsync();
            world.Clock.Advance(PastGrace);
        }
        // Right after a failed pull, when no grace runs.
        await world.SweepAsync();
        await world.EditSessionAsync(task, row => row.StartedAt = row.StartedAt.AddMinutes(1));

        for (var i = 0; i < 4; i++)
        {
            await world.SweepAsync();
            world.Clock.Advance(PastGrace);
            (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Working, await world.HistoryAsync(task));
        }
        for (var i = 0; i < 4; i++)
        {
            await world.SweepAsync();
            world.Clock.Advance(PastGrace);
        }
        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Failed, await world.HistoryAsync(task));
    }

    /// <summary>Nothing ends this wait on the desktop either, so its caller hears of it, once, and in words that fit.</summary>
    [Test]
    public async Task C2807_The_caller_of_a_desktop_task_hears_once_that_its_last_records_are_missing()
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync(null, Unknown, AgentTaskStatus.Working, deliveryAttempts: 1);
        world.OwnerLists(null, Listed(task.SessionId, "Exited", task.StartedAt, null, task.StartedAt));
        world.Runner.ReadTranscript = _ => NoRecords(world, "throws");

        await world.SweepAsync();
        world.Clock.Advance(PastGrace);
        var first = world.Clock.GetUtcNow();
        while (world.Clock.GetUtcNow() - first < TimeSpan.FromMinutes(9.5))
        {
            await world.SweepAsync();
            world.Clock.Advance(TimeSpan.FromSeconds(20));
        }
        (await world.NotesAsync(task)).ShouldBeEmpty("ten minutes are counted from the first failed pull");
        while (world.Clock.GetUtcNow() - first < TimeSpan.FromMinutes(40))
        {
            await world.SweepAsync();
            world.Clock.Advance(TimeSpan.FromSeconds(20));
        }

        var note = (await world.NotesAsync(task)).ShouldHaveSingleItem();
        note.ShouldContain("the local runner cannot read its last records");
        note.ShouldContain("was not failed");
        note.ShouldContain($"/api/agent-tasks/{task.TaskId:D}/cancel");
        note.ShouldContain($"/api/agent-tasks/{task.TaskId:D}/retry");
        note.ShouldNotContain("runner 'local'");
        note.ShouldNotContain("no longer configured");
        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Working, "a note closes nothing");
    }
}
