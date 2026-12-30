using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-2814. The caller hears of a wait once per start of the session, not once per session.</summary>
public partial class DelegationDispatchRecoveryBoundaryTests
{
    [Test]
    [Arguments("runner-a", "silent")]
    [Arguments("runner-a", "living")]
    [Arguments("runner-a", "no records")]
    [Arguments(null, "no records")]
    public async Task C2814_A_new_start_of_the_session_gets_its_own_note(string? runnerId, string wait)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync(runnerId, Unknown, AgentTaskStatus.Working, deliveryAttempts: 1);
        world.Runner.ReadTranscript = _ => NoRecords(world, "throws");
        StartedAt(task.StartedAt);

        await WaitAsync(world, minutes: 30);
        // Blocked for a moment is no new start.
        await world.EditTaskAsync(task, row => row.Status = AgentTaskStatus.Blocked);
        await WaitAsync(world, minutes: 1);
        await world.EditTaskAsync(task, row => row.Status = AgentTaskStatus.Working);
        await WaitAsync(world, minutes: 30);
        (await world.NotesAsync(task)).Count.ShouldBe(1);

        await world.EditSessionAsync(task, row => row.StartedAt = task.StartedAt.AddMinutes(1));
        StartedAt(task.StartedAt.AddMinutes(1));
        await WaitAsync(world, minutes: 30);

        (await world.NotesAsync(task)).Count.ShouldBe(2);
        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Working);

        void StartedAt(DateTime generation)
        {
            world.Runner.Sessions.Clear();
            if (wait == "silent")
                world.Directory.Silent(runnerId!, "unavailable", world.Clock);
            else
                world.OwnerLists(runnerId, Listed(task.SessionId, wait == "living" ? "Running" : "Exited", generation, null, generation));
        }
    }

    /// <summary>
    /// "Still starting" and a later "cannot read its last records" are different notes for the same start.
    /// The second is sent once. A repeat of either note is not.
    /// </summary>
    [Test]
    public async Task C2890_Unread_records_after_still_starting_is_sent_once()
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync(null, null, session: SessionStatus.Starting, deliveryAttempts: 1);
        world.Runner.ThrowOnList = new HttpRequestException("connection refused");

        await world.TickAsync();
        var starting = await world.NotesAsync(task);
        starting.Count.ShouldBe(1);
        starting[0].ShouldContain("still starting");

        world.Runner.ThrowOnList = null;
        world.Runner.ReadTranscript = _ => NoRecords(world, "throws");
        await world.EditSessionAsync(task, row =>
        {
            row.Status = SessionStatus.Failed;
            row.FailureReason = Unknown;
            row.EndedAt = world.Clock.GetUtcNow().UtcDateTime;
        });
        world.OwnerLists(null, Listed(task.SessionId, "Exited", task.StartedAt, null, task.StartedAt));

        // A hold clears the grace stamp, so the ten minutes are checked only on a later sweep that is past grace again.
        await world.SweepAsync();
        world.Clock.Advance(PastGrace);
        await world.SweepAsync();
        world.Clock.Advance(PastGrace);
        await world.SweepAsync();
        world.Clock.Advance(TimeSpan.FromMinutes(10));
        await world.SweepAsync();

        var notes = await world.NotesAsync(task);
        notes.Count.ShouldBe(2, string.Join(" | ", notes));
        notes.ShouldContain(note => note.Contains("cannot read its last records", StringComparison.Ordinal));
        world.Clock.Advance(PastGrace);
        await world.SweepAsync();
        world.Clock.Advance(PastGrace);
        await world.SweepAsync();
        (await world.NotesAsync(task)).Count.ShouldBe(2);
    }

    /// <summary>The delivery watchdog and the sweep report the same start only once.</summary>
    [Test]
    public async Task C2814_The_sweep_does_not_repeat_the_note_of_the_watchdog()
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", null, session: SessionStatus.Starting, deliveryAttempts: 1);
        world.Directory.Silent("runner-a", "unavailable", world.Clock);
        await WaitAsync(world, minutes: 15);
        (await world.NotesAsync(task)).Count.ShouldBe(1);

        await world.EditSessionAsync(task, row => (row.Status, row.FailureReason, row.EndedAt) = (SessionStatus.Failed, Unknown, DateTime.UtcNow));
        await WaitAsync(world, minutes: 30);
        (await world.NotesAsync(task)).Count.ShouldBe(1);

        await world.EditSessionAsync(task, row => row.StartedAt = row.StartedAt.AddMinutes(1));
        await WaitAsync(world, minutes: 30);
        (await world.NotesAsync(task)).Count.ShouldBe(2);
    }

    /// <summary>The next start comes before the sweep has seen the reported one dead.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2814_A_new_start_after_the_note_of_the_watchdog_gets_its_own_note(bool diesAtOnce)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", null, session: SessionStatus.Starting, deliveryAttempts: 1);
        world.Directory.Silent("runner-a", "unavailable", world.Clock);
        await WaitAsync(world, minutes: 15);
        (await world.NotesAsync(task)).Count.ShouldBe(1);

        await world.EditSessionAsync(task, row => row.StartedAt = row.StartedAt.AddMinutes(1));
        if (!diesAtOnce)
        {
            await WaitAsync(world, minutes: 30);
            (await world.NotesAsync(task)).Count.ShouldBe(2, "the watchdog reports the new start");
        }
        await world.EditSessionAsync(task, row => (row.Status, row.FailureReason, row.EndedAt) = (SessionStatus.Failed, Unknown, DateTime.UtcNow));
        await WaitAsync(world, minutes: 30);

        (await world.NotesAsync(task)).Count.ShouldBe(2);
    }

    private static async Task WaitAsync(OwnerWorld world, int minutes)
    {
        for (var i = 0; i < minutes; i++)
        {
            await world.TickAsync();
            world.Clock.Advance(TimeSpan.FromMinutes(1));
        }
    }
}
