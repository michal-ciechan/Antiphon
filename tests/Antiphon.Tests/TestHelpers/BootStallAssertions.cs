using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// What detection must leave alone in a <see cref="BootStallWorld"/>: the runner, the attempt and the failure records. The
/// boot-stall tests and the dispatch recovery tests use it.
/// </summary>
internal static class BootStallAssertions
{
    internal static void AssertNothingDestructive(BootStallWorld world)
    {
        world.Stopper.Killed.ShouldBeEmpty(world.Warnings());
        world.Runner.Kills.ShouldBe(0);
        world.Runner.GenerationStops.ShouldBe(0);
        world.Runner.Starts.ShouldBe(0);
        world.Runner.Releases.ShouldBe(0);
        world.Runner.CompactionStops.ShouldBe(0);
        world.Runner.Inputs.ShouldBe(0);
    }

    internal static async Task AssertSameAttemptAsync(
        BootStallWorld world, AgentTask before, SessionStatus session = SessionStatus.Running)
    {
        var task = await world.TaskAsync();
        task.Status.ShouldBe(before.Status, world.Warnings());
        task.Attempt.ShouldBe(before.Attempt);
        task.ConcurrencyToken.ShouldBe(before.ConcurrencyToken);
        task.AgentSessionId.ShouldBe(world.SessionId);
        task.AgentId.ShouldBe(before.AgentId);
        task.DispatchedAt.ShouldBe(before.DispatchedAt);
        task.CompletedAt.ShouldBeNull();
        task.FailureCode.ShouldBeNull();
        task.FailureReason.ShouldBeNull();
        (await world.SessionAsync()).Status.ShouldBe(session);
    }

    internal static async Task AssertNoFailureTraceAsync(BootStallWorld world)
    {
        var events = await world.EventsAsync();
        events.ShouldNotContain(e => e.Type == AgentTaskEventType.Failed, world.Warnings());
        events.ShouldNotContain(e => e.Type == AgentTaskEventType.Retried);
        await using var db = world.Read();
        (await db.AgentIncidents.AnyAsync(i => i.SessionId == world.SessionId
            && i.Kind == AgentIncidentKind.ProviderUnresponsive)).ShouldBeFalse("detection writes no incident");
        (await db.ModelAvailabilityHolds.AnyAsync(h => h.ClearedAt == null))
            .ShouldBeFalse("detection holds no alias");
    }
}
