using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2796. A row closed as "unknown to the session runner" is ended by the runner's own later answer about exactly
/// that process. Before, a listed session kept its task open for ever, also one that is listed as exited.
/// </summary>
public partial class DelegationDispatchRecoveryBoundaryTests
{
    private const string Unknown = SessionReconciliationService.RunnerUnknownSessionReason;

    [Test]
    [Arguments("runner-a", 0, AgentTaskStatus.Dispatched, 1)]
    [Arguments("runner-a", 1, AgentTaskStatus.Dispatched, 1)]
    [Arguments("runner-a", 1, AgentTaskStatus.Working, 1)]
    // Past the delivery deadline the watchdog has an opinion too.
    [Arguments("runner-a", 1, AgentTaskStatus.Dispatched, 20)]
    [Arguments(null, 0, AgentTaskStatus.Dispatched, 1)]
    [Arguments(null, 1, AgentTaskStatus.Dispatched, 1)]
    [Arguments(null, 1, AgentTaskStatus.Dispatched, 20)]
    public async Task C2796_An_exit_that_the_runner_reports_later_closes_the_task_once(
        string? runnerId, int deliveryAttempts, AgentTaskStatus status, int age)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync(runnerId, Unknown, status, age: age, deliveryAttempts: deliveryAttempts);
        world.OwnerLists(runnerId, Listed(task.SessionId, "Exited", task.StartedAt, null, task.StartedAt));

        await world.TickAsync();
        (await world.TaskAsync(task)).Status.ShouldBe(status, "a late report still has its grace");
        for (var i = 0; i < 3; i++)
            await world.PassGraceAsync();

        var closed = await world.TaskAsync(task);
        closed.Status.ShouldBe(AgentTaskStatus.Failed, await world.HistoryAsync(task));
        closed.FailureReason.ShouldNotBeNull().ShouldStartWith(AgentTaskLiveness.DeadSessionFailurePrefix);
        (await world.NotesAsync(task)).ShouldHaveSingleItem().ShouldContain(DelegationReportFormatter.Short(task.TaskId));
        // The brief may have been delivered, so nothing gives it to anybody again.
        closed.Attempt.ShouldBe(task.Attempt);
        closed.AgentSessionId.ShouldBe(task.SessionId);
        (await world.BriefsAsync(task)).ShouldHaveSingleItem().DeliveryAttempts.ShouldBe(deliveryAttempts);
        world.Runner.Starts.ShouldBe(0);
        world.Runner.Inputs.ShouldBe(0);
        world.Stopper.Killed.ShouldBeEmpty();
    }

    [Test]
    [Arguments("runner-a", "silent")]
    [Arguments("runner-a", "lists-it")]
    [Arguments(null, "lists-it")]
    public async Task C2796_A_recorded_exit_closes_the_task_whatever_the_runner_says(string? runnerId, string answer)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync(runnerId, Unknown, deliveryAttempts: 1);
        await world.EditSessionAsync(task, row => row.ExitCode = 0);
        if (answer == "silent")
            world.Directory.Silent(runnerId!, "unavailable", world.Clock);
        else
            world.OwnerLists(runnerId, Listed(task.SessionId, "Exited", task.StartedAt, null, task.StartedAt) with { ExitCode = 0 });

        await world.PassGraceAsync();

        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Failed, await world.HistoryAsync(task));
    }

    /// <summary>The runner was away when the row was closed, so its last records can still be missing here.</summary>
    [Test]
    [Arguments("stored")]
    [Arguments("only-at-the-runner")]
    public async Task C2796_A_report_settles_the_task_before_the_exit_does(string report)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", Unknown, AgentTaskStatus.Working, deliveryAttempts: 1);
        world.OwnerLists("runner-a", Listed(task.SessionId, "Exited", task.StartedAt, null, task.StartedAt));
        if (report == "stored")
            await world.AddReportAsync(task);
        else
            world.Runner.ReadTranscript = _ => Task.FromResult(ReportAtRunner(task));

        // Only the dead-session sweep: the sweep for deferred reports finds a marked one too.
        await world.SweepAsync();
        world.Clock.Advance(PastGrace);
        await world.SweepAsync();

        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Succeeded, await world.HistoryAsync(task));
        (await world.NotesAsync(task)).ShouldHaveSingleItem().ShouldContain("Shipped the work");
    }

    [Test]
    [Arguments("runner-a", "silent")]
    [Arguments("runner-a", "hangs")]
    [Arguments("runner-a", "running")]
    [Arguments("runner-a", "other-generation")]
    [Arguments("runner-a", "no-generation")]
    [Arguments(null, "silent")]
    [Arguments(null, "running")]
    [Arguments(null, "other-generation")]
    [Arguments(null, "no-generation")]
    public async Task C2796_Anything_but_the_exit_of_this_very_process_closes_nothing(string? runnerId, string answer)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync(runnerId, Unknown, deliveryAttempts: 1);
        if (answer is "silent" or "hangs")
        {
            if (runnerId is null)
                world.Runner.ThrowOnList = new HttpRequestException("connection refused");
            else
                world.Directory.Silent(runnerId, answer == "hangs" ? "hangs" : "unavailable", world.Clock);
        }
        else
            world.OwnerLists(runnerId, Listed(task.SessionId, answer == "running" ? "Running" : "Exited", task.StartedAt, null, answer switch
            {
                "running" => task.StartedAt,
                "other-generation" => task.StartedAt.AddMinutes(5),
                _ => null,
            }));

        for (var i = 0; i < 3; i++)
            await world.PassGraceAsync();

        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Dispatched, await world.HistoryAsync(task));
        world.Stopper.Killed.ShouldBeEmpty();
    }

    private static SessionRunnerTranscriptDto ReportAtRunner(SeededAbsent task)
    {
        var at = DateTime.UtcNow.AddSeconds(-30);
        var sequence = 0;
        SessionRunnerTranscriptEvent Entry(string kind, string role, string? text, string? stop = null) =>
            new(task.SessionId, ++sequence, kind, Guid.NewGuid().ToString("N"), null, at, role, text, null, null, null, null, stop);
        SessionRunnerTranscriptEvent[] entries =
        [
            Entry(TranscriptKinds.UserPrompt, "user", DelegationReportFormatter.TaskMarker(task.TaskId) + "\n\nDo the thing."),
            Entry(TranscriptKinds.AssistantText, "assistant", "Shipped the work.\n" + DelegationReportFormatter.ReportToken(task.TaskId, "done")),
            Entry(TranscriptKinds.TurnEnd, "assistant", null, TranscriptKinds.StopReasons.EndTurn),
        ];
        return new(task.SessionId, entries, sequence, AcceptedStartedAt: task.StartedAt);
    }
}
