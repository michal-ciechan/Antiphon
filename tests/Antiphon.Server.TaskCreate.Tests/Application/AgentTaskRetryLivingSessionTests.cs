using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2798. The row of a task's session says that it ended, but its process can still work on its runner. The server
/// gives the task to a second one only by the rule of CARD-2787. Everything here goes through the real composition, so
/// that a caller of any kind meets the refusal.
/// </summary>
[Category("Integration")]
[NotInParallel]
[ClassDataSource<RetryLivingSessionWebAppFactory>(Shared = SharedType.PerClass)]
public sealed class AgentTaskRetryLivingSessionTests(RetryLivingSessionWebAppFactory factory)
{
    private const string A = "runner-a";
    /// <summary>In no configuration.</summary>
    private const string Gone = "runner-gone";

    [Before(Test)]
    public void Reset() => factory.Directory.Reset();

    [Test]
    [Arguments("retry", AgentTaskStatus.Failed, true)]
    [Arguments("retry", AgentTaskStatus.Dispatched, true)]
    [Arguments("retry", AgentTaskStatus.Failed, false)]
    [Arguments("escalate", AgentTaskStatus.Failed, true)]
    public async Task A_process_that_still_lives_keeps_its_task_and_the_named_route_ends_it(
        string verb, AgentTaskStatus status, bool sameGeneration)
    {
        var task = await SeedAsync(A, status);
        factory.Directory.Lists(A, task.SessionId, sameGeneration ? task.StartedAt : task.StartedAt.AddMinutes(-5));

        foreach (var body in new[] { "{}", "{\"acceptUnverifiedRunner\":true}" })
        {
            var refused = await PostAsync(task, verb, body, OperatorToken);

            refused.Status.ShouldBe(HttpStatusCode.Conflict, refused.Text);
            refused.Code.ShouldBe("standing_resume_target_active");
            refused.Text.ShouldContain(task.SessionId.ToString("D"));
            refused.Text.ShouldContain(A);
            refused.Text.ShouldContain(sameGeneration
                ? $"POST /api/sessions/{task.SessionId:D}/kill"
                : $"POST /api/session-runners/{A}/slots/{task.SessionId:D}/release");
        }
        await ShouldBeUntouchedAsync(task);

        if (sameGeneration)
        {
            using var client = factory.CreateClient();
            using var ended = await client.PostAsync($"/api/sessions/{task.SessionId:D}/kill", null);
            ended.IsSuccessStatusCode.ShouldBeTrue(await ended.Content.ReadAsStringAsync());
        }
        else
        {
            // What the route of the release runs; the route itself needs a connected runner.
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await RunnerSlotService.ReleaseAsync(
                factory.Directory, new RunnerSlotStore(db), new EfUnitOfWork(db), A, task.SessionId, "stuck", default);
        }

        var again = await PostAsync(task, verb, "{}");
        again.Status.ShouldBe(HttpStatusCode.OK, again.Text);
        (await TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Queued);
    }

    /// <summary>Both bodies that the refusal names are sent as they are written.</summary>
    [Test]
    [Arguments("retry", A, false)]
    [Arguments("retry", A, true)]
    [Arguments("retry", Gone, true)]
    [Arguments("escalate", A, false)]
    [Arguments("escalate", A, true)]
    public async Task A_runner_that_cannot_answer_holds_the_task_until_it_does_or_the_operator_accepts(
        string verb, string runner, bool accept)
    {
        var task = await SeedAsync(runner);
        factory.Directory.Silent(runner);

        var refused = await PostAsync(task, verb, "{}");

        refused.Code.ShouldBe(runner == A ? "standing_resume_runner_unavailable" : "standing_resume_runner_unverified", refused.Text);
        refused.Text.ShouldContain($"POST /api/agent-tasks/{task.Id:D}/{verb}");
        await ShouldBeUntouchedAsync(task);
        var bodies = Regex.Matches(refused.Detail, "[{][^}]*[}]").Select(m => m.Value).ToArray();
        bodies.Length.ShouldBe(2);
        (await PostAsync(task, verb, bodies[1])).Code.ShouldBe("operator_token_required");
        await ShouldBeUntouchedAsync(task);
        if (!accept)
            factory.Directory.Reset();

        var sent = accept ? await PostAsync(task, verb, bodies[1], OperatorToken) : await PostAsync(task, verb, bodies[0]);

        sent.Status.ShouldBe(HttpStatusCode.OK, sent.Text);
        (await TaskAsync(task)).Attempt.ShouldBe(2);
        await using var scope = factory.Services.CreateAsyncScope();
        // The process that was left behind is stopped once its runner is back.
        (await RunnerSlotService.HasDeferredKillAsync(
            new RunnerSlotStore(scope.ServiceProvider.GetRequiredService<AppDbContext>()),
            runner, task.SessionId, task.StartedAt, default)).ShouldBe(accept);
    }

    [Test]
    [Arguments("exit-code")]
    [Arguments("signal")]
    [Arguments("seat-release")]
    [Arguments("never-ran")]
    [Arguments("desktop")]
    public async Task An_ordinary_retry_asks_no_runner(string how)
    {
        var task = await SeedAsync(how == "desktop" ? null : A, edit: (row, session) =>
        {
            if (how == "exit-code") session.ExitCode = 0;
            if (how == "signal") session.ExitSignal = 9;
            if (how == "never-ran") row.AgentSessionId = null;
        }, released: how == "seat-release");
        factory.Directory.Silent(A);

        var sent = await PostAsync(task, "retry", "{}");

        sent.Status.ShouldBe(HttpStatusCode.OK, sent.Text);
        factory.Directory.Asked.ShouldBeEmpty();
    }

    /// <summary>A runner that ended a process forgets its exit code, so the row has to keep the confirmed end.</summary>
    [Test]
    [Arguments(SessionStatus.Running)]
    [Arguments(SessionStatus.Failed)]
    public async Task A_delegate_that_was_stopped_properly_can_be_retried_without_its_runner(SessionStatus row)
    {
        var task = await SeedAsync(A, AgentTaskStatus.Working, (_, session) => session.Status = row);
        factory.Directory.Lists(A, task.SessionId, task.StartedAt);
        (await PostAsync(task, "cancel", "{}")).Status.ShouldBe(HttpStatusCode.OK);
        factory.Directory.Silent(A);
        factory.Directory.Asked.Clear();

        var sent = await PostAsync(task, "retry", "{}");

        sent.Status.ShouldBe(HttpStatusCode.OK, sent.Text);
        factory.Directory.Asked.ShouldBeEmpty();
    }

    [Test]
    [Arguments("retry", SessionStatus.Running)]
    [Arguments("retry", SessionStatus.Stopping)]
    [Arguments("escalate", SessionStatus.Running)]
    public async Task A_task_that_still_runs_is_retried_in_one_request(string verb, SessionStatus row)
    {
        var task = await SeedLiveAsync(row);
        factory.Directory.Lists(A, task.SessionId, task.StartedAt);

        var sent = await PostAsync(task, verb, "{}");

        sent.Status.ShouldBe(HttpStatusCode.OK, sent.Text);
        StopsOf(task).ShouldBe(1);
        factory.Directory.Asked.Count.ShouldBe(1);
        var again = await TaskAsync(task);
        (again.Status, again.Attempt).ShouldBe((AgentTaskStatus.Queued, 2));
        again.ModelLevel.ShouldBe(verb == "escalate" ? AgentModelLevel.High : AgentModelLevel.Medium);
        again.EscalatedFrom.ShouldBe(verb == "escalate" ? AgentModelLevel.Medium : null);
    }

    /// <summary>The stop cannot reach the process, so a second one would work beside it.</summary>
    [Test]
    [Arguments("retry", SessionStatus.Running, false, false)]
    [Arguments("retry", SessionStatus.Running, false, true)]
    [Arguments("retry", SessionStatus.Running, true, false)]
    [Arguments("retry", SessionStatus.Running, true, true)]
    [Arguments("retry", SessionStatus.Stopping, false, false)]
    [Arguments("retry", SessionStatus.Starting, false, true)]
    [Arguments("escalate", SessionStatus.Running, false, false)]
    [Arguments("escalate", SessionStatus.Running, false, true)]
    public async Task A_task_that_still_runs_on_a_silent_runner_waits_for_it(
        string verb, SessionStatus row, bool canceled, bool accept)
    {
        var task = await SeedLiveAsync(row);
        factory.Directory.Lists(A, task.SessionId, task.StartedAt);
        factory.Directory.Silent(A);
        if (canceled)
        {
            (await PostAsync(task, "cancel", "{}")).Status.ShouldBe(HttpStatusCode.OK);
            task = task with { Status = AgentTaskStatus.Canceled };
        }

        var refused = await PostAsync(task, verb, "{}");

        refused.Status.ShouldBe(HttpStatusCode.ServiceUnavailable, refused.Text);
        refused.Code.ShouldBe("standing_resume_runner_unavailable");
        refused.Text.ShouldContain($"POST /api/agent-tasks/{task.Id:D}/{verb}");
        await ShouldBeUntouchedAsync(task);

        if (accept)
        {
            var body = Regex.Matches(refused.Detail, "[{][^}]*[}]")[1].Value;
            (await PostAsync(task, verb, body)).Code.ShouldBe("operator_token_required");
            var accepted = await PostAsync(task, verb, body, OperatorToken);
            accepted.Status.ShouldBe(HttpStatusCode.OK, accepted.Text);
            (await OwesStopAsync(task)).ShouldBeTrue();
        }
        else
        {
            factory.Directory.Answers(A);
            var sent = await PostAsync(task, verb, "{}");
            sent.Status.ShouldBe(HttpStatusCode.OK, sent.Text);
            (await factory.Directory.Remote.ListAsync(default)).ShouldBeEmpty();
        }
        (await TaskAsync(task)).Attempt.ShouldBe(2);
    }

    /// <summary>The runner answered and got the stop, but the process has not ended yet.</summary>
    [Test]
    [Arguments("retry")]
    [Arguments("escalate")]
    public async Task A_stop_that_is_not_confirmed_holds_the_task_until_the_process_ended(string verb)
    {
        var task = await SeedLiveAsync(SessionStatus.Running);
        factory.Directory.Lists(A, task.SessionId, task.StartedAt);
        factory.Directory.StopsSlowly = true;

        foreach (var body in new[] { "{}", "{\"acceptUnverifiedRunner\":true}" })
        {
            var refused = await PostAsync(task, verb, body, OperatorToken);

            refused.Status.ShouldBe(HttpStatusCode.ServiceUnavailable, refused.Text);
            refused.Code.ShouldBe("standing_resume_runner_unavailable");
            refused.Detail.ShouldContain("stop of conversation");
            refused.Detail.ShouldContain("is on its way");
            refused.Detail.ShouldContain($"then send POST /api/agent-tasks/{task.Id:D}/{verb}");
            await ShouldBeUntouchedAsync(task, stopped: true);
        }

        factory.Directory.Ends(task.SessionId, task.StartedAt);
        var sent = await PostAsync(task, verb, "{}");
        sent.Status.ShouldBe(HttpStatusCode.OK, sent.Text);
        (await TaskAsync(task)).Attempt.ShouldBe(2);
    }

    /// <summary>The runner lists no process of a launch that is still in its sign-in probes.</summary>
    [Test]
    public async Task A_launch_that_its_runner_does_not_fence_holds_the_task()
    {
        var task = await SeedLiveAsync(SessionStatus.Starting);

        var refused = await PostAsync(task, "retry", "{}");

        refused.Status.ShouldBe(HttpStatusCode.ServiceUnavailable, refused.Text);
        refused.Detail.ShouldContain("is on its way");
        await ShouldBeUntouchedAsync(task);
    }

    [Test]
    public async Task Another_generation_of_a_live_row_is_not_reached_by_the_stop()
    {
        var task = await SeedLiveAsync(SessionStatus.Running);
        factory.Directory.Lists(A, task.SessionId, task.StartedAt.AddMinutes(-5));

        var refused = await PostAsync(task, "retry", "{}");

        refused.Code.ShouldBe("standing_resume_target_active", refused.Text);
        refused.Text.ShouldContain($"POST /api/session-runners/{A}/slots/{task.SessionId:D}/release");
        await ShouldBeUntouchedAsync(task);
    }

    /// <summary>The block takes the session from the task, so the next escalation would have nobody left to ask.</summary>
    [Test]
    public async Task A_repeat_whose_old_process_still_lives_is_not_blocked()
    {
        var task = await SeedRepeatAsync(A, SessionStatus.Failed);
        factory.Directory.Lists(A, task.SessionId, task.StartedAt);

        foreach (var verb in new[] { "retry", "escalate" })
            (await PostAsync(task, verb, "{}")).Code.ShouldBe("standing_resume_target_active");
        await ShouldBeUntouchedAsync(task);
    }

    /// <summary>The session can belong to a person or to another task by now, and nothing would be started in its place.</summary>
    [Test]
    [Arguments(A, SessionStatus.Running)]
    [Arguments(A, SessionStatus.Stopping)]
    [Arguments(null, SessionStatus.Running)]
    public async Task A_repeat_with_a_live_session_changes_and_stops_nothing(string? runner, SessionStatus row)
    {
        var task = await SeedRepeatAsync(runner, row);
        if (runner is not null)
            factory.Directory.Lists(runner, task.SessionId, task.StartedAt);

        ShouldNameTheWayOut(await PostAsync(task, "retry", "{}"), task);

        await ShouldBeUntouchedAsync(task);
        await using var scope = factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<AppDbContext>().AgentSessions.AsNoTracking()
            .SingleAsync(s => s.Id == task.SessionId)).Status.ShouldBe(row);
    }

    [Test]
    public async Task A_repeat_with_an_accepted_end_changes_nothing_and_owes_no_stop()
    {
        var task = await SeedRepeatAsync(A, SessionStatus.Failed);
        factory.Directory.Silent(A);
        (await PostAsync(task, "retry", "{}")).Code.ShouldBe("standing_resume_runner_unavailable");

        ShouldNameTheWayOut(await PostAsync(task, "retry", "{\"acceptUnverifiedRunner\":true}", OperatorToken), task);

        await ShouldBeUntouchedAsync(task);
        (await OwesStopAsync(task)).ShouldBeFalse();
    }

    [Test]
    public async Task A_repeat_with_a_proven_end_is_blocked()
    {
        var task = await SeedRepeatAsync(A, SessionStatus.Failed, exitCode: 1);

        (await PostAsync(task, "retry", "{}")).Status.ShouldBe(HttpStatusCode.OK);

        var blocked = await TaskAsync(task);
        (blocked.Status, blocked.AgentSessionId).ShouldBe((AgentTaskStatus.Blocked, (Guid?)null));
        StopsOf(task).ShouldBe(0);
    }

    /// <summary>The only automatic caller of a retry. An accepted answer continues the task, so it is no repeat.</summary>
    [Test]
    public async Task An_accepted_answer_to_a_released_seat_is_not_refused_as_a_repeat()
    {
        var task = await SeedRepeatAsync(A, SessionStatus.Running, released: true, edit: row =>
        {
            row.Status = AgentTaskStatus.Blocked;
            (row.ReleasedSeatAnswer, row.ReleasedSeatAnswerId, row.ReleasedSeatAnswerRoundId) = ("go on", Guid.NewGuid(), Guid.NewGuid());
            (row.ReleasedSeatAnswerTargetAttempt, row.ReleasedSeatAnswerAcceptedAt) = (2, DateTime.UtcNow);
        });

        for (var tick = 0; tick < 2; tick++)
            await using (var scope = factory.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().RecoverReleasedSeatAnswersAsync(default);

        var row = await TaskAsync(task);
        (row.Status, row.Attempt).ShouldBe((AgentTaskStatus.Queued, 2));
        row.ReleasedSeatAnswer.ShouldBe("go on");
    }

    private static void ShouldNameTheWayOut(Answer refused, Seeded task)
    {
        refused.Status.ShouldBe(HttpStatusCode.Conflict, refused.Text);
        refused.Code.ShouldBe("launch_failure_repeat");
        refused.Detail.ShouldContain(task.SessionId.ToString("D"));
        refused.Detail.ShouldContain("was not stopped");
        refused.Detail.ShouldContain("changed goal or another agent kind");
    }

    /// <summary>
    /// Nobody repeats the request after the 503. The stop is confirmed later, and then the row has to say so, or no
    /// sweep closes the task.
    /// </summary>
    [Test]
    [Arguments(SessionStatus.Running)]
    [Arguments(SessionStatus.Starting)]
    public async Task A_stop_that_is_confirmed_later_closes_the_task_and_frees_its_retry(SessionStatus row)
    {
        var task = await SeedLiveAsync(row, edit => edit.Goal = "late stop " + Guid.NewGuid());
        if (row == SessionStatus.Running)
            factory.Directory.Lists(A, task.SessionId, task.StartedAt);
        factory.Directory.StopsSlowly = true;
        (await PostAsync(task, "retry", "{}")).Status.ShouldBe(HttpStatusCode.ServiceUnavailable);
        factory.Directory.StopsSlowly = false;
        factory.Directory.Fences = true;

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            // The next try is due.
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().AgentIncidents
                .Where(i => i.SessionId == task.SessionId).ExecuteUpdateAsync(u => u.SetProperty(i => i.Message, "due"));
            await scope.ServiceProvider.GetRequiredService<RunnerSlotReconcileJob>().ExecuteAsync(default);
        }
        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<SessionReconciliationService>().ScanAsync(default);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var ended = await scope.ServiceProvider.GetRequiredService<AppDbContext>().AgentSessions.AsNoTracking()
                .SingleAsync(s => s.Id == task.SessionId);
            (ended.Status, ended.FailureReason).ShouldBe((SessionStatus.Stopped, SessionEndProof.Runner));
            ended.EndedAt.ShouldNotBeNull();
            scope.ServiceProvider.GetRequiredService<DeadSessionFirstSeenState>()
                .Observe(task.Id, ended.StartedAt, TimeProvider.System.GetTimestamp() - 600 * TimeProvider.System.TimestampFrequency);
            await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().FailDeadSessionTasksAsync(default);
        }
        var closed = await TaskAsync(task);
        (closed.Status, closed.FailureCode).ShouldBe((AgentTaskStatus.Failed, (AgentTaskFailureCode?)null), closed.FailureReason);

        (await PostAsync(task, "retry", "{}")).Status.ShouldBe(HttpStatusCode.OK);
        (await TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Queued, "Antiphon ended that launch, so it is no failure to repeat");
    }

    /// <summary>A stop of an older generation says nothing about the one that runs now.</summary>
    [Test]
    public async Task A_confirmed_stop_of_another_generation_leaves_the_row_open()
    {
        var task = await SeedLiveAsync(SessionStatus.Stopping);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await RunnerSlotService.RecordDeferredKillAsync(
            new RunnerSlotStore(db), new EfUnitOfWork(db), A, task.SessionId, task.StartedAt.AddMinutes(-5), "old", default);

        await scope.ServiceProvider.GetRequiredService<RunnerSlotReconcileJob>().ExecuteAsync(default);

        // The job also delivers the stops that other tests of this class left owed.
        factory.Directory.Kills.ShouldContain(task.SessionId);
        (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == task.SessionId)).Status.ShouldBe(SessionStatus.Stopping);
    }

    /// <summary>The sweep shares one context for the whole tick, so half a change would be saved by the next task.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_refused_automatic_escalation_leaves_nothing_behind(bool silent)
    {
        var task = await SeedLiveAsync(SessionStatus.Running, row =>
            (row.Role, row.DispatchedAt) = (AgentTaskRole.Debug, DateTime.UtcNow.AddMinutes(-60)));
        factory.Directory.Lists(A, task.SessionId, task.StartedAt);
        factory.Directory.StopsSlowly = true;
        if (silent)
            factory.Directory.Silent(A);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().AutoEscalateStalledAsync(default);
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().SaveChangesAsync();
        }

        factory.Directory.Asked.ShouldNotBeEmpty();
        await ShouldBeUntouchedAsync(task, stopped: !silent);
        (await TaskAsync(task)).FailureReason.ShouldBeNull();
    }

    /// <summary>A confirmed end names no cause, so it does not take the place of what the task says.</summary>
    [Test]
    [Arguments(null)]
    [Arguments(SessionEndProof.Runner)]
    [Arguments(SessionEndProof.Operator)]
    public async Task The_attention_feed_keeps_the_reason_of_the_task(string? sessionReason)
    {
        var task = await SeedAsync(A, AgentTaskStatus.Working, (row, session) =>
        {
            row.FailureReason = "the build host was full";
            (session.Status, session.EndedAt, session.FailureReason) =
                (SessionStatus.Stopped, DateTime.UtcNow.AddMinutes(-5), sessionReason);
        });

        using var client = factory.CreateClient();
        using var feed = JsonDocument.Parse(await client.GetStringAsync("/api/attention"));

        feed.RootElement.GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("taskId").ValueKind == JsonValueKind.String && item.GetProperty("taskId").GetGuid() == task.Id)
            .GetRawText().ShouldContain("the build host was full");
    }

    /// <summary>
    /// CARD-2805. The session went on without the task: a person resumed the standing agent, or another task works in it.
    /// The new attempt leaves it alone, also when its runner cannot answer, and starts by the usual rules.
    /// </summary>
    [Test]
    [Arguments("standing", "resumed", A)]
    [Arguments("standing", "resumed", null)]
    [Arguments("standing", "kept", A)]
    [Arguments("standing", "kept", null)]
    [Arguments("standing", "task", A)]
    [Arguments("standing", "task", null)]
    [Arguments("pool", "task", A)]
    [Arguments("pool", "task", null)]
    public async Task A_new_attempt_leaves_a_session_that_others_use(string agent, string use, string? runner)
    {
        foreach (var verb in new[] { "retry", "escalate" })
        {
            factory.Directory.Reset();
            var (task, agentId) = await SeedUsedAsync(agent, use, runner, AgentTaskStatus.Failed);
            if (verb == "escalate")
                factory.Directory.Silent(A);

            var sent = await PostAsync(task, verb, "{}");

            sent.Status.ShouldBe(HttpStatusCode.OK, sent.Text);
            await ShouldStillRunAsync(task);
            var again = await TaskAsync(task);
            (again.Status, again.Attempt, again.AgentSessionId).ShouldBe((AgentTaskStatus.Queued, 2, (Guid?)null));
            again.AgentId.ShouldBe(agent == "pool" ? null : agentId, "a standing agent keeps its task, a pool task gets a new delegate");
            await using var scope = factory.Services.CreateAsyncScope();
            (await scope.ServiceProvider.GetRequiredService<AppDbContext>().Agents.AnyAsync(a => a.Id == agentId)).ShouldBeTrue();
        }
    }

    /// <summary>A question can stay open while a person resumes the agent. Its cancel, and its retry, are not about that session.</summary>
    [Test]
    [Arguments("cancel", A)]
    [Arguments("cancel", null)]
    [Arguments("retry", A)]
    public async Task An_open_task_does_not_stop_a_newer_generation_of_its_standing_agent(string verb, string? runner)
    {
        var (task, _) = await SeedUsedAsync("standing", "resumed", runner, AgentTaskStatus.Blocked);

        (await PostAsync(task, verb, "{}")).Status.ShouldBe(HttpStatusCode.OK);

        await ShouldStillRunAsync(task);
        (await TaskAsync(task)).Status.ShouldBe(verb == "cancel" ? AgentTaskStatus.Canceled : AgentTaskStatus.Queued);
    }

    /// <summary>Whoever cancels expects the process to end. So the event says that it goes on, why, and how to stop it.</summary>
    [Test]
    [Arguments("resumed", AgentTaskStatus.Blocked, null, "standing agent")]
    [Arguments("resumed", AgentTaskStatus.Working, "not needed", "standing agent")]
    [Arguments("task", AgentTaskStatus.Working, null, "another open task")]
    [Arguments("kept", AgentTaskStatus.Working, null, null)]
    [Arguments("kept", AgentTaskStatus.Working, "not needed", null)]
    public async Task A_cancel_says_which_session_it_did_not_stop(string use, AgentTaskStatus status, string? reason, string? why)
    {
        var (task, _) = await SeedUsedAsync("standing", use, A, status);

        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AgentTaskService>().CancelAsync(task.Id, default, reason);

        var text = (await scope.ServiceProvider.GetRequiredService<AppDbContext>().AgentTaskEvents.AsNoTracking()
            .SingleAsync(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Canceled)).Detail;
        var plain = reason is null ? "Canceled." : "Canceled: " + reason;
        if (why is null)
        {
            StopsOf(task).ShouldBe(1);
            text.ShouldBe(plain);
            return;
        }
        await ShouldStillRunAsync(task);
        text.ShouldStartWith(plain);
        text.ShouldContain($"Session {task.SessionId:D} was not stopped");
        text.ShouldContain(why);
        text.ShouldContain($"POST /api/sessions/{task.SessionId:D}/kill");
    }

    /// <summary>What the task itself still occupies is stopped as before.</summary>
    [Test]
    [Arguments("standing", AgentTaskStatus.Working)]
    [Arguments("pool", AgentTaskStatus.Working)]
    [Arguments("pool", AgentTaskStatus.Failed)]
    public async Task A_new_attempt_stops_the_session_of_the_task_itself(string agent, AgentTaskStatus status)
    {
        var (task, _) = await SeedUsedAsync(agent, "kept", A, status);

        (await PostAsync(task, "retry", "{}")).Status.ShouldBe(HttpStatusCode.OK);

        StopsOf(task).ShouldBe(1);
    }

    /// <summary>The stop of a launch that this host refused can arrive after its test, so only the own session counts.</summary>
    private int StopsOf(Seeded task) => factory.Directory.Kills.Count(id => id == task.SessionId);

    private async Task ShouldStillRunAsync(Seeded task)
    {
        StopsOf(task).ShouldBe(0);
        await using var scope = factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<AppDbContext>().AgentSessions.AsNoTracking()
            .SingleAsync(s => s.Id == task.SessionId)).Status.ShouldBe(SessionStatus.Running);
    }

    private async Task<(Seeded Task, Guid AgentId)> SeedUsedAsync(string agent, string use, string? runner, AgentTaskStatus status)
    {
        var id = Guid.NewGuid();
        var name = "used-" + id.ToString("N")[..8];
        var started = default(DateTime);
        var task = await SeedAsync(runner, status, (row, session) =>
        {
            (row.AgentId, row.Ephemeral, row.Goal) = (id, agent == "pool", name);
            (session.Status, session.FailureReason) = (SessionStatus.Running, null);
            if (use == "resumed")
                session.StartedAt = session.StartedAt.AddMinutes(6);
            started = session.StartedAt;
        });
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Agents.Add(new Agent
        {
            Id = id, Name = name, Slug = name, WorkingDirectory = Path.GetTempPath(), Details = "", IsPoolDelegate = agent == "pool",
            Kind = AgentKind.ClaudeCode, PersistentSessionId = task.SessionId.ToString("D"), CreatedAt = started, UpdatedAt = started,
        });
        if (use == "task")
        {
            var other = Guid.NewGuid();
            db.AgentTasks.Add(new AgentTask
            {
                Id = other, RootTaskId = other, Title = "other", Goal = "other " + name, Role = AgentTaskRole.Code, Kind = AgentTaskKind.Worker,
                AgentKind = AgentKind.ClaudeCode, ModelLevel = AgentModelLevel.Medium, Workspace = WorkspaceMode.Shared,
                WorkingDirectory = Path.GetTempPath(), RunnerId = runner, Status = AgentTaskStatus.Working, Attempt = 1, MaxAttempts = 3,
                AgentSessionId = task.SessionId, AgentId = id, DispatchedAt = started.AddMinutes(6), CreatedAt = started,
            });
        }
        await db.SaveChangesAsync();
        if (runner is not null)
            factory.Directory.Lists(runner, task.SessionId, started);
        return (task, id);
    }

    /// <summary>
    /// CARD-2806. Nobody reads a refusal after a usage wall, so the task waits in the queue, says for what, and goes on
    /// by itself when the late stop is confirmed.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task After_a_wall_the_next_attempt_waits_for_the_end_of_the_old_process(bool silent)
    {
        var task = await SeedWalledAsync();
        factory.Directory.StopsSlowly = !silent;
        if (silent)
            factory.Directory.Silent(A);
        await RerouteAsync(task, AgentTaskService.WallRerouteKind.Rerouted);

        await DispatchAsync();
        await DispatchAsync();

        (await TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Queued);
        var held = (await HoldsAsync(task)).ShouldHaveSingleItem();
        held.ShouldContain(task.SessionId.ToString("D"));
        held.ShouldContain("not confirmed");

        factory.Directory.StopsSlowly = false;
        factory.Directory.Answers(A);
        await ConfirmLateStopAsync(task);
        await DispatchAsync();

        await ShouldRunAgainAsync(task);
    }

    [Test]
    public async Task After_a_wall_a_confirmed_stop_costs_no_wait()
    {
        var task = await SeedWalledAsync();

        await RerouteAsync(task, AgentTaskService.WallRerouteKind.Rerouted);
        await DispatchAsync();

        await ShouldRunAgainAsync(task);
        (await HoldsAsync(task)).ShouldBeEmpty();
        factory.Directory.Kills.ShouldContain(task.SessionId);
    }

    /// <summary>The wait ends. The failed task has its old session again, so a retry asks about it, and the operator can accept.</summary>
    [Test]
    public async Task After_a_wall_the_wait_for_the_old_process_ends_with_a_failure()
    {
        var parent = await SeedLiveAsync(SessionStatus.Running);
        var task = await SeedWalledAsync();
        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().AgentTasks.Where(t => t.Id == task.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.ReplyTo, AgentTaskReplyTo.Session)
                    .SetProperty(t => t.ParentSessionId, parent.SessionId));
        factory.Directory.Silent(A);
        await RerouteAsync(task, AgentTaskService.WallRerouteKind.Rerouted);
        await DispatchAsync();
        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().AgentTaskEvents
                .Where(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Held)
                .ExecuteUpdateAsync(u => u.SetProperty(e => e.At, e => e.At.AddMinutes(-31)));

        await DispatchAsync();

        var failed = await TaskAsync(task);
        (failed.Status, failed.AgentSessionId).ShouldBe((AgentTaskStatus.Failed, (Guid?)task.SessionId), failed.FailureReason);
        failed.FailureReason.ShouldNotBeNull().ShouldContain("was not started");
        failed.FailureReason.ShouldContain(task.SessionId.ToString("D"));
        await using (var scope = factory.Services.CreateAsyncScope())
            (await scope.ServiceProvider.GetRequiredService<AppDbContext>().AgentTaskLandNotifications
                .SingleAsync(n => n.TaskId == task.Id)).Body.ShouldContain("was not started");

        (await PostAsync(task, "retry", "{}")).Code.ShouldBe("standing_resume_runner_unavailable");
        (await PostAsync(task, "retry", "{\"acceptUnverifiedRunner\":true}", OperatorToken)).Status.ShouldBe(HttpStatusCode.OK);
        await DispatchAsync();
        await ShouldRunAgainAsync(task);
    }

    /// <summary>Blocked for a human choice, the task has no session any more. Its next attempt waits all the same.</summary>
    [Test]
    public async Task After_a_block_at_the_wall_the_next_attempt_waits_too()
    {
        var task = await SeedWalledAsync(reroutes: 2);
        factory.Directory.Silent(A);
        await RerouteAsync(task, AgentTaskService.WallRerouteKind.Blocked);

        (await PostAsync(task, "retry", "{}")).Status.ShouldBe(HttpStatusCode.OK);
        await DispatchAsync();

        (await TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Queued);
        (await HoldsAsync(task)).ShouldHaveSingleItem().ShouldContain(task.SessionId.ToString("D"));
    }

    /// <summary>The server resumes a task that waits for a free model by itself, and that is no new attempt.</summary>
    [Test]
    public async Task After_a_block_at_the_wall_the_resume_by_the_server_waits_too()
    {
        var task = await SeedWalledAsync();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var level in new[] { AgentModelLevel.High, AgentModelLevel.Low })
                db.ModelAvailabilityHolds.Add(new ModelAvailabilityHold
                {
                    Id = Guid.NewGuid(), Kind = AgentKind.ClaudeCode, ModelAlias = ModelLevelAliases.For(AgentKind.ClaudeCode, level),
                    HitAt = DateTime.UtcNow, DisabledUntil = DateTime.UtcNow.AddHours(1), Reason = task.Id.ToString(),
                });
            await db.SaveChangesAsync();
        }
        try
        {
            factory.Directory.Silent(A);
            await RerouteAsync(task, AgentTaskService.WallRerouteKind.Blocked);
        }
        finally
        {
            await using var scope = factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().ModelAvailabilityHolds
                .Where(h => h.Reason == task.Id.ToString()).ExecuteDeleteAsync();
        }

        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().TickAsync(default);

        var row = await TaskAsync(task);
        (row.Status, row.Attempt).ShouldBe((AgentTaskStatus.Queued, 1), row.FailureReason);
        (await HoldsAsync(task)).ShouldHaveSingleItem().ShouldContain(task.SessionId.ToString("D"));
    }

    /// <summary>The task has lost its session, so the acceptance is about the one that the wall ended.</summary>
    [Test]
    [Arguments("blocked")]
    [Arguments("held and canceled")]
    public async Task After_a_wall_an_accepted_risk_ends_the_wait(string state)
    {
        var blocked = state == "blocked";
        var task = await SeedWalledAsync(reroutes: blocked ? 2 : 0);
        factory.Directory.Silent(A);
        await RerouteAsync(task, blocked ? AgentTaskService.WallRerouteKind.Blocked : AgentTaskService.WallRerouteKind.Rerouted);
        if (!blocked)
        {
            await DispatchAsync();
            (await HoldsAsync(task)).ShouldHaveSingleItem();
            (await PostAsync(task, "cancel", "{}")).Status.ShouldBe(HttpStatusCode.OK);
        }
        (await PostAsync(task, "retry", "{\"acceptUnverifiedRunner\":true}")).Status.ShouldBe(HttpStatusCode.Forbidden);

        var sent = await PostAsync(task, "retry", "{\"acceptUnverifiedRunner\":true}", OperatorToken);
        await DispatchAsync();

        sent.Status.ShouldBe(HttpStatusCode.OK, sent.Text);
        await ShouldRunAgainAsync(task);
        await using var scope = factory.Services.CreateAsyncScope();
        var retried = await scope.ServiceProvider.GetRequiredService<AppDbContext>().AgentTaskEvents.AsNoTracking()
            .SingleAsync(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Retried);
        retried.AgentSessionId.ShouldBe(task.SessionId);
        retried.Detail.ShouldContain(task.SessionId.ToString("D"));
    }

    /// <summary>As before a wall: accepting is for an unknown end, and never for a process that its runner reports alive.</summary>
    [Test]
    public async Task After_a_wall_nobody_accepts_a_process_that_is_reported_alive()
    {
        var task = await SeedWalledAsync(reroutes: 2);
        factory.Directory.StopsSlowly = true;
        await RerouteAsync(task, AgentTaskService.WallRerouteKind.Blocked);

        var sent = await PostAsync(task, "retry", "{\"acceptUnverifiedRunner\":true}", OperatorToken);

        (sent.Status, sent.Code).ShouldBe((HttpStatusCode.ServiceUnavailable, "standing_resume_runner_unavailable"), sent.Text);
        (await TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Blocked);
    }

    [Test]
    public async Task After_a_wall_the_acceptance_for_another_session_does_not_count()
    {
        var other = await SeedLiveAsync(SessionStatus.Running);
        var task = await SeedWalledAsync(reroutes: 2);
        factory.Directory.Silent(A);
        await RerouteAsync(task, AgentTaskService.WallRerouteKind.Blocked);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.AgentTaskEvents.Add(new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = task.Id, AgentSessionId = other.SessionId, Type = AgentTaskEventType.Retried,
                Detail = "accepted for another session", At = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        (await PostAsync(task, "retry", "{}")).Status.ShouldBe(HttpStatusCode.OK);
        await DispatchAsync();

        (await TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Queued);
        (await HoldsAsync(task)).ShouldHaveSingleItem().ShouldContain(task.SessionId.ToString("D"));
    }

    /// <summary>Another open task works in the session, so it is not stopped, and there is no end to wait for.</summary>
    [Test]
    public async Task After_a_wall_nobody_waits_for_a_session_that_others_use()
    {
        var task = await SeedWalledAsync();
        await SeedLiveAsync(SessionStatus.Running, other =>
            (other.AgentSessionId, other.Goal, other.Workspace) = (task.SessionId, "other " + task.Id, WorkspaceMode.ReadOnly));

        await RerouteAsync(task, AgentTaskService.WallRerouteKind.Rerouted);
        await DispatchAsync();

        await ShouldRunAgainAsync(task);
        // This host refuses the new launch, whose clean-up is a stop too.
        factory.Directory.Kills.ShouldNotContain(task.SessionId);
    }

    private async Task<Seeded> SeedWalledAsync(int reroutes = 0)
    {
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.AgentTasks.ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, AgentTaskStatus.Canceled));
            if (!await db.ComplexityChains.AnyAsync())
                db.ComplexityChains.Add(new ComplexityChain
                {
                    Id = Guid.NewGuid(), Complexity = TaskComplexity.Hard, Provenance = RoutingPinProvenance.Human, Reason = "test",
                    CandidatesJson = ComplexityChain.SerializeCandidates(
                        [new(AgentKind.ClaudeCode, AgentModelLevel.High), new(AgentKind.ClaudeCode, AgentModelLevel.Low)]),
                    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                });
            await db.SaveChangesAsync();
        }
        // The next attempt runs on the desktop, where this host can start it.
        var task = await SeedLiveAsync(SessionStatus.Running, row =>
            (row.Complexity, row.RunnerId, row.Goal) = (TaskComplexity.Hard, null, "wall " + Guid.NewGuid()));
        factory.Directory.Lists(A, task.SessionId, task.StartedAt);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            for (var i = 0; i < reroutes; i++)
                db.AgentTaskEvents.Add(new AgentTaskEvent
                {
                    Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Rerouted, Detail = "earlier", At = task.StartedAt,
                });
            await db.SaveChangesAsync();
        }
        return task;
    }

    private async Task RerouteAsync(Seeded task, AgentTaskService.WallRerouteKind expected)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<AppDbContext>().AgentTasks.SingleAsync(t => t.Id == task.Id);
        (await scope.ServiceProvider.GetRequiredService<AgentTaskService>()
            .RerouteOnWallAsync(row, "sonnet", "429 too many requests", false, default)).Kind.ShouldBe(expected);
    }

    private async Task DispatchAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().DispatchQueuedAsync(default);
    }

    private async Task<List<string>> HoldsAsync(Seeded task)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Held).Select(e => e.Detail).ToListAsync();
    }

    private async Task ShouldRunAgainAsync(Seeded task)
    {
        var row = await TaskAsync(task);
        row.Status.ShouldBe(AgentTaskStatus.Dispatched, row.FailureReason);
        row.AgentSessionId.ShouldNotBeNull().ShouldNotBe(task.SessionId);
    }

    private async Task ConfirmLateStopAsync(Seeded task)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        // The next try is due.
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().AgentIncidents
            .Where(i => i.SessionId == task.SessionId).ExecuteUpdateAsync(u => u.SetProperty(i => i.Message, "due"));
        await scope.ServiceProvider.GetRequiredService<RunnerSlotReconcileJob>().ExecuteAsync(default);
    }

    private Task<Seeded> SeedLiveAsync(SessionStatus row, Action<AgentTask>? edit = null) =>
        SeedAsync(A, AgentTaskStatus.Working, (task, session) =>
        {
            (session.Status, session.FailureReason) = (row, null);
            edit?.Invoke(task);
        });

    /// <summary>A task whose goal failed the same way before, so that its retry is a repeat.</summary>
    private async Task<Seeded> SeedRepeatAsync(
        string? runner, SessionStatus row, int? exitCode = null, bool released = false, Action<AgentTask>? edit = null)
    {
        var goal = "repeat " + Guid.NewGuid();
        await SeedAsync(A, edit: (prior, session) =>
            (prior.Goal, prior.FailureCode, session.ExitCode) = (goal, AgentTaskFailureCode.AuthenticationRequired, 1));
        return await SeedAsync(runner, AgentTaskStatus.Failed, (task, session) =>
        {
            (task.Goal, session.Status, session.ExitCode) = (goal, row, exitCode);
            edit?.Invoke(task);
        }, released);
    }

    private async Task<bool> OwesStopAsync(Seeded task)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await RunnerSlotService.HasDeferredKillAsync(new RunnerSlotStore(db), A, task.SessionId, task.StartedAt, default)
            // A launch is stopped by its fence instead.
            || DirectResumeCancellation.IsPending(await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == task.SessionId));
    }

    private string OperatorToken => OperatorTokenFile.ReadOrCreate(factory.OperatorTokenPath);

    private sealed record Seeded(Guid Id, Guid SessionId, DateTime StartedAt, AgentTaskStatus Status);

    private sealed record Answer(HttpStatusCode Status, string Text)
    {
        private JsonElement Problem => JsonSerializer.Deserialize<JsonElement>(Text);
        public string? Code => Problem.TryGetProperty("code", out var code) ? code.GetString() : null;
        public string Detail => Problem.GetProperty("detail").GetString()!;
    }

    private async Task<Answer> PostAsync(Seeded task, string verb, string body, string? token = null)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/agent-tasks/{task.Id:D}/{verb}")
        {
            Content = new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue("application/json")),
        };
        if (token is not null)
            request.Headers.Add(OperatorTokenFile.Header, token);
        using var response = await client.SendAsync(request);
        return new(response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task<AgentTask> TaskAsync(Seeded task)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
    }

    private async Task ShouldBeUntouchedAsync(Seeded task, bool stopped = false)
    {
        var row = await TaskAsync(task);
        (row.Status, row.Attempt, row.AgentSessionId, row.ModelLevel, row.EscalatedFrom)
            .ShouldBe((task.Status, 1, (Guid?)task.SessionId, AgentModelLevel.Medium, (AgentModelLevel?)null));
        if (!stopped)
            StopsOf(task).ShouldBe(0);
    }

    private async Task<Seeded> SeedAsync(string? runner, AgentTaskStatus status = AgentTaskStatus.Failed,
        Action<AgentTask, AgentSession>? edit = null, bool released = false)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var at = SessionGeneration.Normalize(DateTime.UtcNow.AddMinutes(-10));
        var (id, session, store) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var sessionRow = new AgentSession
        {
            Id = session, DefinitionName = "claude", AgentKind = AgentKind.ClaudeCode, Cwd = Path.GetTempPath(),
            RunnerId = runner, RunnerStoreId = runner is null ? null : store, RunnerCwd = runner is null ? null : "/work",
            Status = SessionStatus.Failed, FailureReason = "connection lost", CreatedAt = at, StartedAt = at, LastSeenAt = at,
        };
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, Title = "retry", Goal = "do it", Role = AgentTaskRole.Code, Kind = AgentTaskKind.Worker,
            AgentKind = AgentKind.ClaudeCode, ModelLevel = AgentModelLevel.Medium, Workspace = WorkspaceMode.Shared,
            WorkingDirectory = Path.GetTempPath(), RunnerId = runner, Status = status, Attempt = 1, MaxAttempts = 3,
            AgentSessionId = session, DispatchedAt = at, CreatedAt = at,
            CompletedAt = status == AgentTaskStatus.Failed ? at.AddMinutes(5) : null,
        };
        edit?.Invoke(task, sessionRow);
        db.AgentSessions.Add(sessionRow);
        db.AgentTasks.Add(task);
        var release = Guid.NewGuid();
        if (released && task.ReleasedSeatAnswerId is not null)
            task.ReleasedSeatAnswerReleaseId = release;
        if (released)
            db.RunnerSeatReleases.Add(new RunnerSeatRelease
            {
                Id = release, RunnerId = runner!, RunnerStoreId = store, SessionId = session, AcceptedStartedAt = at,
                TaskId = id, Attempt = 1, SettlementRevision = task.ConcurrencyToken, SettledAt = task.CompletedAt,
                State = RunnerSeatReleaseState.Confirmed, ActionId = Guid.NewGuid(), OutcomeCode = "Released",
                CreatedAt = at, UpdatedAt = at, ConfirmedAt = at.AddMinutes(6),
            });
        await db.SaveChangesAsync();
        return new(id, session, at, status);
    }
}

public sealed class RetryLivingSessionWebAppFactory : AntiphonWebAppFactory
{
    internal OneRunnerDirectory Directory { get; } = new();

    protected override void ApplyTestOverrides(IServiceCollection services)
    {
        services.RemoveAll<IHostedService>();
        services.RemoveAll<ISessionRunnerDirectory>();
        services.AddSingleton<ISessionRunnerDirectory>(Directory);
        services.RemoveAll<ISessionRunnerClient>();
        services.AddSingleton(Directory.Remote);
        services.PostConfigure<DelegationSettings>(settings => settings.RolePolicy["Debug"].EscalateAfterMinutes = 25);
        services.PostConfigure<PhoneHomeRunnerSettings>(settings =>
        {
            settings.Enabled = true;
            settings.AllowedRunnerId = "runner-a";
            settings.AllowDelegatedTasks = true;
            settings.HostWorkspaceRoot = Path.GetTempPath();
            settings.CallbackOrigin = "http://127.0.0.1:1";
            settings.SharedSecret = new string('x', 64);
            settings.ClaudeAuthProbeEnabled = false;
        });
    }

    /// <summary>A remote runner that holds at most one process, and answers or does not.</summary>
    internal sealed class OneRunnerDirectory : ISessionRunnerDirectory
    {
        private readonly RemoteRunner _remote = new();
        public ISessionRunnerClient Remote => _remote;
        private readonly ConcurrentDictionary<string, bool> _silent = new();

        public ConcurrentQueue<string> Asked { get; } = new();
        public ConcurrentQueue<Guid> Kills => _remote.Kills;

        public void Reset()
        {
            _silent.Clear();
            Asked.Clear();
            Kills.Clear();
            _remote.Sessions = [];
            StopsSlowly = false;
            Fences = false;
        }

        public void Silent(string runner) => _silent[runner] = true;
        public void Answers(string runner) => _silent.TryRemove(runner, out _);
        public bool StopsSlowly { set => _remote.StopsSlowly = value; }
        public bool Fences { set => _remote.Fences = value; }

        /// <summary>The runner keeps the entry of a process that ended after the stop had given up on it.</summary>
        public void Ends(Guid session, DateTime generation)
        {
            Lists("", session, generation);
            _remote.Sessions = [_remote.Sessions[0] with { Status = "Exited", ExitCode = 0 }];
        }

        public void Lists(string runner, Guid session, DateTime generation) => _remote.Sessions =
            [new(session, 1, generation, "Running", null, AgentExitReason.Unknown, 0) { AcceptedStartedAt = generation }];

        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct)
        {
            if (runnerId is null)
                return Task.FromResult<RunnerInventory>(new RunnerInventory.Unavailable("not in use here"));
            Asked.Enqueue(runnerId);
            return Task.FromResult<RunnerInventory>(_silent.ContainsKey(runnerId!)
                ? new RunnerInventory.Unavailable("disconnected") : new RunnerInventory.Available(_remote.Sessions));
        }

        public ISessionRunnerClient Local { get; } = new RefusingSessionRunnerClient();
        public ISessionRunnerClient Resolve(string? runnerId) => runnerId is null ? Local
            : _silent.ContainsKey(runnerId) ? throw new HttpRequestException("connection lost") : _remote;
        public IReadOnlyList<string> KnownRunnerIds => [PhoneHomeProtocol.LocalRunnerId, "runner-a"];
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => Task.FromResult<SessionRunnerOwner?>(null);
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerBinding>(SessionRunnerBinding.Local.Instance);
        public Guid? GetLiveStoreId(string? runnerId) => null;
    }

    /// <summary>As the runner: a kill of another generation does nothing, and a process that ended is forgotten.</summary>
    private sealed class RemoteRunner : ISessionRunnerClient
    {
        public IReadOnlyList<SessionRunnerSessionDto> Sessions { get; set; } = [];
        public ConcurrentQueue<Guid> Kills { get; } = new();
        public bool StopsSlowly { get; set; }
        public bool Fences { get; set; }

        public Task<bool> CancelLaunchGenerationAsync(Guid sessionId, DateTime generation, Guid runnerStoreId, CancellationToken ct) =>
            Task.FromResult(Fences);

        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expected, CancellationToken ct)
        {
            Kills.Enqueue(sessionId);
            var held = Sessions.SingleOrDefault(s => s.SessionId == sessionId);
            if (held is null)
                return Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing));
            if (!SessionGeneration.Equal(held.AcceptedStartedAt!.Value, expected))
                return Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Mismatch));
            if (StopsSlowly)
                return Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.ExitUnconfirmed, expected));
            Sessions = [];
            return Task.FromResult(new RunnerKillGenerationResult(sessionId, true, KillGenerationOutcomes.Killed, expected));
        }

        public Task<SessionRunnerSessionDto> ReleaseSlotAsync(Guid sessionId, string reason, CancellationToken ct)
        {
            var held = Sessions.SingleOrDefault(s => s.SessionId == sessionId);
            Sessions = [];
            return Task.FromResult(new SessionRunnerSessionDto(sessionId, held?.Pid, DateTime.UtcNow, "Exited", null,
                AgentExitReason.Unknown, 0) { AcceptedStartedAt = held?.AcceptedStartedAt });
        }

        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) => Task.FromResult(Sessions);
        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) => throw Forgotten;
        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) => throw Forgotten;
        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) => throw Forgotten;
        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) => throw Forgotten;
        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) => throw Forgotten;
        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct) =>
            throw new InvalidOperationException("nothing is launched here");
        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) => throw Forgotten;
        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;
        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => Task.CompletedTask;
        public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct) => throw Forgotten;

        private static RunnerProblemException Forgotten => new(404, "The runner does not hold this session.", "not_found");

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
    }
}
