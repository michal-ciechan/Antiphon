using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
        world.Runner.ReadTranscript = _ => Task.FromResult(new SessionRunnerTranscriptDto(task.SessionId, [], 0, AcceptedStartedAt: task.StartedAt));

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

        for (var i = 0; i < 5; i++)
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

    /// <summary>The report may be among the records that did not arrive, so nothing is final yet.</summary>
    [Test]
    [Arguments("runner-a", "hangs")]
    [Arguments("runner-a", "throws")]
    [Arguments(null, "hangs")]
    [Arguments(null, "throws")]
    public async Task C2796_Records_that_do_not_arrive_keep_the_task_open(string? runnerId, string pull)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync(runnerId, Unknown, AgentTaskStatus.Working, deliveryAttempts: 1);
        world.OwnerLists(runnerId, Listed(task.SessionId, "Exited", task.StartedAt, null, task.StartedAt));
        world.Runner.ReadTranscript = _ => NoRecords(world, pull);

        await world.PassGraceAsync();
        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Working, await world.HistoryAsync(task));
        (await world.NotesAsync(task)).ShouldBeEmpty();
        for (var i = 0; i < 4; i++)
            await world.PassGraceAsync();

        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Working, await world.HistoryAsync(task));
        if (runnerId is null)
            (await world.NotesAsync(task)).ShouldBeEmpty();
        else
            (await world.NotesAsync(task)).ShouldHaveSingleItem("ten minutes are counted from the first failed pull")
                .ShouldContain("does not deliver its last records");

        world.Runner.ReadTranscript = _ => Task.FromResult(ReportAtRunner(task));
        await world.PassGraceAsync();
        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Succeeded, await world.HistoryAsync(task));
    }

    [Test]
    [Arguments("runner-a")]
    [Arguments(null)]
    public async Task C2796_A_stored_report_settles_the_task_when_the_last_records_do_not_arrive(string? runnerId)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync(runnerId, Unknown, AgentTaskStatus.Working, deliveryAttempts: 1);
        world.OwnerLists(runnerId, Listed(task.SessionId, "Exited", task.StartedAt, null, task.StartedAt));
        world.Runner.ReadTranscript = _ => NoRecords(world, "throws");
        await world.AddReportAsync(task);

        await world.SweepAsync();
        world.Clock.Advance(PastGrace);
        await world.SweepAsync();

        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Succeeded, await world.HistoryAsync(task));
    }

    [Test]
    [Arguments("canceled", true)]
    [Arguments("retried", true)]
    [Arguments("relaunched", true)]
    [Arguments("canceled", false)]
    [Arguments("relaunched", false)]
    public async Task C2796_A_change_during_the_pull_is_respected(string change, bool pulled)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", Unknown, AgentTaskStatus.Working, deliveryAttempts: 1);
        world.OwnerLists("runner-a", Listed(task.SessionId, "Exited", task.StartedAt, null, task.StartedAt));
        world.Runner.ReadTranscript = async _ =>
        {
            if (change == "relaunched")
                await world.EditSessionAsync(task, row =>
                {
                    row.Status = SessionStatus.Running;
                    row.StartedAt = DateTime.UtcNow;
                    (row.FailureReason, row.EndedAt) = (null, null);
                });
            else
                await world.EditTaskAsync(task, row =>
                {
                    row.Status = change == "canceled" ? AgentTaskStatus.Canceled : AgentTaskStatus.Queued;
                    if (change == "retried")
                        (row.Attempt, row.AgentSessionId) = (row.Attempt + 1, null);
                    row.ConcurrencyToken = Guid.NewGuid();
                });
            return pulled ? new(task.SessionId, [], 0, AcceptedStartedAt: task.StartedAt) : throw new HttpRequestException("connection lost");
        };

        // Only this sweep: a whole tick would dispatch the queued one.
        await world.SweepAsync();
        world.Clock.Advance(PastGrace);
        await world.SweepAsync();

        (await world.TaskAsync(task)).Status.ShouldBe(change switch
        {
            "canceled" => AgentTaskStatus.Canceled,
            "retried" => AgentTaskStatus.Queued,
            _ => AgentTaskStatus.Working,
        }, await world.HistoryAsync(task));
        (await world.HistoryAsync(task)).ShouldNotContain(AgentTaskLiveness.DeadSessionFailurePrefix);
        (await world.NotesAsync(task)).ShouldBeEmpty();
    }

    [Test]
    public async Task C2796_One_runner_that_delivers_nothing_costs_one_limit_per_pass_and_starves_nobody()
    {
        await using var world = await OwnerWorld.OpenAsync();
        var tasks = new List<SeededAbsent>();
        for (var i = 0; i < 4; i++)
            tasks.Add(await world.SeedAsync("runner-a", Unknown, AgentTaskStatus.Working, deliveryAttempts: 1));
        world.OwnerLists("runner-a", [.. tasks.Select(t => Listed(t.SessionId, "Exited", t.StartedAt, null, t.StartedAt))]);
        var asked = new List<Guid>();
        world.Runner.ReadTranscript = id =>
        {
            asked.Add(id);
            return NoRecords(world, "hangs");
        };

        await world.SweepAsync();
        world.Clock.Advance(PastGrace);
        for (var pass = 1; pass <= tasks.Count; pass++)
        {
            var before = world.Clock.GetUtcNow();
            await world.SweepAsync();
            asked.Count.ShouldBe(pass);
            (world.Clock.GetUtcNow() - before).ShouldBe(TimeSpan.FromSeconds(5));
        }

        asked.ShouldBe(tasks.Select(t => t.SessionId), ignoreOrder: true);
        foreach (var task in tasks)
            (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Working);
    }

    /// <summary>Reconciliation writes a listed exit code within seconds, so this is the ordinary way to a failed pull.</summary>
    [Test]
    [Arguments("runner-a", "throws")]
    [Arguments("runner-a", "hangs")]
    [Arguments(null, "throws")]
    [Arguments(null, "hangs")]
    public async Task C2796_A_recorded_exit_waits_ten_minutes_for_the_last_records(string? runnerId, string pull)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync(runnerId, Unknown, AgentTaskStatus.Working, deliveryAttempts: 1);
        world.OwnerLists(runnerId, Listed(task.SessionId, "Exited", task.StartedAt, null, task.StartedAt));
        var pulls = 0;
        world.Runner.ReadTranscript = _ =>
        {
            pulls++;
            return NoRecords(world, pull);
        };

        // The first pull fails before the row has its exit code. The ten minutes count from that pull all the same.
        await world.SweepAsync();
        world.Clock.Advance(PastGrace);
        var first = world.Clock.GetUtcNow();
        await world.SweepAsync();
        pulls.ShouldBe(1);
        await world.EditSessionAsync(task, row => row.ExitCode = 0);

        while (world.Clock.GetUtcNow() - first < TimeSpan.FromMinutes(9.5))
        {
            await world.SweepAsync();
            (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Working, await world.HistoryAsync(task));
            world.Clock.Advance(TimeSpan.FromSeconds(20));
        }
        var waiting = await world.AttentionAsync(task);
        waiting.Headline.ShouldContain("has not delivered the last records");
        waiting.Headline.ShouldNotContain("does not answer");
        pulls.ShouldBeInRange(2, 4, "one retry per grace");

        while (world.Clock.GetUtcNow() - first < TimeSpan.FromMinutes(14))
        {
            await world.SweepAsync();
            world.Clock.Advance(TimeSpan.FromSeconds(20));
        }
        var closed = await world.TaskAsync(task);
        closed.Status.ShouldBe(AgentTaskStatus.Failed, await world.HistoryAsync(task));
        ShouldSayThatRecordsAreMissing(closed.FailureReason);
    }

    [Test]
    [Arguments("runner-a", 0)]
    [Arguments("runner-a", 2)]
    [Arguments(null, 0)]
    [Arguments(null, 2)]
    public async Task C2796_A_recorded_exit_pulls_the_last_records(string? runnerId, int failures)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync(runnerId, Unknown, AgentTaskStatus.Working, deliveryAttempts: 1);
        await world.EditSessionAsync(task, row => row.ExitCode = 0);
        world.OwnerLists(runnerId, Listed(task.SessionId, "Exited", task.StartedAt, null, task.StartedAt) with { ExitCode = 0 });
        world.Runner.ReadTranscript = _ => failures-- > 0 ? NoRecords(world, "throws") : Task.FromResult(ReportAtRunner(task));

        for (var i = 0; i < 3; i++)
        {
            await world.SweepAsync();
            world.Clock.Advance(PastGrace);
            await world.SweepAsync();
        }

        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Succeeded, await world.HistoryAsync(task));
    }

    /// <summary>A session without a bound transcript has its report in the native file only.</summary>
    [Test]
    [Arguments("runner-a", false)]
    [Arguments("runner-a", true)]
    [Arguments(null, false)]
    [Arguments(null, true)]
    public async Task C2796_A_report_in_the_native_file_settles_the_task_when_the_pull_fails(string? runnerId, bool exitRecorded)
    {
        var root = System.IO.Directory.CreateTempSubdirectory("c2796").FullName;
        try
        {
            await using var world = await OwnerWorld.OpenAsync(services =>
            {
                services.AddSingleton(Options.Create(new DelegateBindRefusalRecoverySettings { ClaudeProjectsRoot = root }));
                services.AddSingleton<DelegateBindRefusalRecovery>();
            });
            var task = await world.SeedAsync(runnerId, Unknown, AgentTaskStatus.Working, deliveryAttempts: 1);
            if (exitRecorded)
                await world.EditSessionAsync(task, row => row.ExitCode = 0);
            world.OwnerLists(runnerId, Listed(task.SessionId, "Exited", task.StartedAt, null, task.StartedAt));
            world.Runner.ReadTranscript = _ => NoRecords(world, "throws");
            await File.AppendAllTextAsync(WriteNativeAttempt(task, root, "native"), JsonSerializer.Serialize(new
            {
                type = "assistant", uuid = Guid.NewGuid().ToString("D"), cwd = task.Cwd,
                timestamp = task.StartedAt.AddSeconds(20).ToString("o"),
                message = new
                {
                    role = "assistant",
                    content = new[] { new { type = "text", text = "Report.\n" + DelegationReportFormatter.ReportToken(task.TaskId, "done") } },
                },
            }) + "\n");

            await world.SweepAsync();
            world.Clock.Advance(PastGrace);
            await world.SweepAsync();

            (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Succeeded, await world.HistoryAsync(task));
        }
        finally
        {
            System.IO.Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>The commit hold can last for hours. A pull on every tick would take the turn of the runner's other tasks.</summary>
    [Test]
    public async Task C2796_A_task_that_waits_for_its_commit_pulls_once_per_grace()
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", Unknown, AgentTaskStatus.Working, deliveryAttempts: 1);
        await world.EditSessionAsync(task, row => row.ExitCode = 0);
        await SeedObligationStartAsync(world.ConnectionString, task.TaskId, Guid.NewGuid(), "succeeded", world.Clock.GetUtcNow().UtcDateTime);
        var pulls = 0;
        world.Runner.ReadTranscript = _ =>
        {
            pulls++;
            return NoRecords(world, "throws");
        };

        for (var tick = 0; tick < 90; tick++)
        {
            await world.SweepAsync();
            world.Clock.Advance(TimeSpan.FromSeconds(20));
        }

        pulls.ShouldBeInRange(5, 10, "thirty minutes with a grace of three");
        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Working);
    }

    /// <summary>A runner that restarted still lists the exit, but reads no transcript of that session any more.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2796_The_failure_says_whether_the_last_records_were_read(bool hasRecords)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", Unknown, AgentTaskStatus.Working, deliveryAttempts: 1);
        world.OwnerLists("runner-a", Listed(task.SessionId, "Exited", task.StartedAt, null, task.StartedAt));
        world.Runner.ReadTranscript = _ => Task.FromResult(hasRecords
            ? ReportAtRunner(task) with { Entries = [ReportAtRunner(task).Entries[0]], LastSequence = 1 }
            : new(task.SessionId, [], 0, AcceptedStartedAt: task.StartedAt));

        await world.PassGraceAsync();

        var closed = await world.TaskAsync(task);
        closed.Status.ShouldBe(AgentTaskStatus.Failed, await world.HistoryAsync(task));
        if (hasRecords)
            closed.FailureReason.ShouldNotBeNull().ShouldContain("No report is coming");
        else
            ShouldSayThatRecordsAreMissing(closed.FailureReason);
    }

    private static void ShouldSayThatRecordsAreMissing(string? reason)
    {
        reason.ShouldNotBeNull().ShouldStartWith(AgentTaskLiveness.DeadSessionFailurePrefix);
        reason.ShouldContain("last records of the session could not be read");
        reason.ShouldNotContain("No report is coming");
    }

    private static Task<SessionRunnerTranscriptDto> NoRecords(OwnerWorld world, string how)
    {
        if (how == "throws")
            throw new HttpRequestException("connection lost");
        _ = Task.Run(() => world.Clock.Advance(TimeSpan.FromSeconds(5)));
        return new TaskCompletionSource<SessionRunnerTranscriptDto>().Task;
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
