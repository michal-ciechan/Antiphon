using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0020 S2/S3 — <c>AgentTaskDispatcher.FailOverdueTasksAsync</c>, the deadline on work that
/// STARTED and never stops. The three sweeps beside it all ask a question about DELIVERY or
/// LIVENESS, and a task whose brief landed, whose session is alive and which is simply never going
/// to finish answered every one of them for as long as it ran.
///
/// <para><b>It fails and reports; it never escalates, never kills and never retries.</b> Every test
/// here asserts the session survived — that is the CARD-0056 constraint, not a detail: the thing
/// being failed is a task that may contain real work, and unlike a never-started session there is
/// no evidence here that anything is wrong with the process.</para>
///
/// <para><b>Hermetic limits.</b> This is a fleet-global sweep against the shared test Postgres, so
/// it also walks every OTHER suite's open tasks. With the shipped 240-minute ceiling it would fail
/// rows seeded by <c>AttentionServiceTests</c> (one is dispatched exactly 240 minutes ago) as a side
/// effect of running. The harness therefore arms limits far beyond anything any other suite seeds
/// (the oldest is 400 minutes) and back-dates its own rows past them, so no other test's data can
/// reach even the 80% preview gate. <c>NotInParallel</c> with NO group key on top, per the
/// shared-database rule in CLAUDE.md.</para>
/// </summary>
[Category("Integration")]
[NotInParallel]
[ParallelLimiter<ProcessSpawnLimit>]
public class AgentTaskOverdueDeadlineTests
{
    /// <summary>Minutes. Far past anything any other suite seeds; the preview gate alone is 80 000.</summary>
    private const int Ceiling = 100_000;
    private const int ModelWait = 50_000;
    private const int LocalExecution = 60_000;

    /// <summary>
    /// CARD-0353 S1's fourth clock, armed hermetically and TIGHTER than <see cref="ModelWait"/> —
    /// which is the relationship it has in production too (8 &lt; 20). Every test below that means
    /// to exercise the GENERAL arm therefore has to seed a model row, because a lone prompt is a
    /// boot turn by definition now.
    /// </summary>
    private const int BootModelWait = 40_000;
    private const int BootStallRepeatHold = 30;

    [Test]
    public async Task a_task_past_its_role_ceiling_is_failed_with_the_clock_and_the_phase_named()
    {
        var (harness, stopper) = CreateHarness();
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(dispatchedMinutesAgo: 150_000);
        // Idle tail: the ceiling is the only clock that can apply.
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.UserPrompt, "the brief", 149_000),
            (TranscriptKinds.TurnEnd, null, 148_000));

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var failed = await verify.AgentTasks.SingleAsync(t => t.Id == task);
        failed.Status.ShouldBe(AgentTaskStatus.Failed);
        failed.FailureReason.ShouldNotBeNull();
        failed.FailureReason.ShouldContain($"{Ceiling}-minute ceiling for role Code", customMessage:
            "the reason must name the clock that fired");
        failed.FailureReason.ShouldContain("Last transcript entry: TurnEnd", customMessage:
            "and the phase, so the failure is diagnosable without opening the session");
        failed.FailureReason.ShouldContain("not escalated and not retried");
        failed.FailureReason.ShouldContain("idle");
        failed.FailureReason.ShouldContain("checkout");
        stopper.Killed.ShouldBeEmpty("a deadline is not evidence that the session is broken");
        (await verify.AgentTaskEvents.AnyAsync(
            e => e.AgentTaskId == task && e.Type == AgentTaskEventType.Failed)).ShouldBeTrue();
    }

    /// <summary>The sweep goes on with the next task after one that could not be failed. The save of the next one must
    /// not fail the first as well: nobody would hear of it, because its caller is told only after its own save.</summary>
    [Test]
    public async Task a_failure_that_was_not_saved_is_not_written_with_the_next_overdue_task()
    {
        await using var one = new Scenario();
        await using var two = new Scenario();
        Guid[] tasks = [await one.SeedTaskAsync(dispatchedMinutesAgo: 150_000), await two.SeedTaskAsync(dispatchedMinutesAgo: 150_000)];
        foreach (var scenario in new[] { one, two })
            await scenario.SeedEntriesAsync(
                (TranscriptKinds.UserPrompt, "the brief", 149_000),
                (TranscriptKinds.TurnEnd, null, 148_000));
        // The order of the sweep is not stated, so the fault takes whichever of the two comes first.
        var (harness, _) = CreateHarness(saveInterceptor: new ThrowOnceSaveInterceptor(when: db => db.ChangeTracker
            .Entries<AgentTask>().Any(e => tasks.Contains(e.Entity.Id) && e.Entity.Status == AgentTaskStatus.Failed)));

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        Guid open;
        await using (var verify = CreateContext())
        {
            var rows = await verify.AgentTasks.Where(t => tasks.Contains(t.Id)).ToListAsync();
            rows.Count(t => t.Status == AgentTaskStatus.Failed).ShouldBe(1, "the task after the fault is still failed");
            open = rows.Single(t => t.Status == AgentTaskStatus.Working).Id;
            (await verify.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == open && e.Type == AgentTaskEventType.Failed))
                .ShouldBeFalse();
        }

        await harness.FailOverdueTasksAsync(CancellationToken.None);
        await using var after = CreateContext();
        (await after.AgentTasks.SingleAsync(t => t.Id == open)).Status.ShouldBe(AgentTaskStatus.Failed, "the next sweep retries it");
        (await after.AgentTaskEvents.CountAsync(e => e.AgentTaskId == open && e.Type == AgentTaskEventType.Failed)).ShouldBe(1);
    }

    /// <summary>Related tasks are read as one graph. The one whose failure was not saved must not come back with another
    /// one as Failed in memory: the same sweep or the next one on that context would then skip it.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task a_failure_that_was_not_saved_does_not_come_back_with_a_related_task(bool parentsFirst)
    {
        await using var one = new Scenario();
        await using var two = new Scenario();
        await using var three = new Scenario();
        Scenario[] scenarios = [one, two, three];
        var ids = new List<Guid>();
        foreach (var scenario in scenarios)
        {
            ids.Add(await scenario.SeedTaskAsync(dispatchedMinutesAgo: 150_000));
            await scenario.SeedEntriesAsync((TranscriptKinds.UserPrompt, "the brief", 149_000), (TranscriptKinds.TurnEnd, null, 148_000));
        }

        await using (var db = CreateContext())
            for (var i = 0; i < 2; i++)
            {
                var (child, parent) = parentsFirst ? (ids[i + 1], ids[i]) : (ids[i], ids[i + 1]);
                await db.AgentTasks.Where(t => t.Id == child).ExecuteUpdateAsync(u => u.SetProperty(t => t.ParentTaskId, parent));
            }

        Guid faulted = default;
        var (harness, _) = CreateHarness(saveInterceptor: new ThrowOnceSaveInterceptor(when: db =>
        {
            var hit = db.ChangeTracker.Entries<AgentTask>().FirstOrDefault(e => ids.Contains(e.Entity.Id)
                && e.State == EntityState.Modified && e.Entity.Status == AgentTaskStatus.Failed);
            if (hit is not null && faulted == default)
                faulted = hit.Entity.Id;
            return hit is not null;
        }));
        try
        {
            await harness.FailOverdueTasksAsync(CancellationToken.None);
            await using (var verify = CreateContext())
                foreach (var id in ids)
                {
                    (await verify.AgentTasks.SingleAsync(t => t.Id == id)).Status
                        .ShouldBe(id == faulted ? AgentTaskStatus.Working : AgentTaskStatus.Failed);
                    (await verify.AgentTaskEvents.CountAsync(e => e.AgentTaskId == id && e.Type == AgentTaskEventType.Failed))
                        .ShouldBe(id == faulted ? 0 : 1);
                }

            await harness.FailOverdueTasksAsync(CancellationToken.None);
            await using var after = CreateContext();
            foreach (var id in ids)
            {
                (await after.AgentTasks.SingleAsync(t => t.Id == id)).Status.ShouldBe(AgentTaskStatus.Failed);
                (await after.AgentTaskEvents.CountAsync(e => e.AgentTaskId == id && e.Type == AgentTaskEventType.Failed)).ShouldBe(1);
            }
        }
        finally
        {
            await using var db = CreateContext();
            await db.AgentTasks.Where(t => ids.Contains(t.Id)).ExecuteUpdateAsync(u => u.SetProperty(t => t.ParentTaskId, (Guid?)null));
        }
    }

    [Test]
    public async Task an_overdue_pool_delegate_keeps_its_row_idle_while_the_session_lives()
    {
        // CARD-0691 D-3: this sweep fails WITHOUT a kill, and used to delete the pool row anyway,
        // leaving a live session no agent owned. The row now stays, Idle, for the janitor.
        var (harness, stopper) = CreateHarness();
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(dispatchedMinutesAgo: 150_000, withAgent: true);
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.UserPrompt, "the brief", 149_000),
            (TranscriptKinds.TurnEnd, null, 148_000));
        Guid agentId;
        await using (var seeded = CreateContext())
            agentId = (await seeded.AgentTasks.SingleAsync(t => t.Id == task)).AgentId!.Value;

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var failed = await verify.AgentTasks.SingleAsync(t => t.Id == task);
        failed.Status.ShouldBe(AgentTaskStatus.Failed);
        stopper.Killed.ShouldBeEmpty();
        (await verify.AgentSessions.SingleAsync(s => s.Id == scenario.SessionId)).Status
            .ShouldBe(SessionStatus.Running);
        var agent = await verify.Agents.SingleOrDefaultAsync(a => a.Id == agentId);
        agent.ShouldNotBeNull("the live session's only owner must not be deleted");
        agent.Status.ShouldBe(AgentStatus.Idle);
        agent.PoolIdleSince.ShouldNotBeNull();
    }

    [Test]
    public async Task a_task_under_its_ceiling_is_left_completely_alone()
    {
        var (harness, stopper) = CreateHarness();
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(dispatchedMinutesAgo: 50_000);
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.UserPrompt, "the brief", 49_000),
            (TranscriptKinds.TurnEnd, null, 48_000));

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task))
            .Status.ShouldBe(AgentTaskStatus.Working, "half way through a ceiling is not overdue");
        stopper.Killed.ShouldBeEmpty();
    }

    [Test]
    public async Task a_deferred_dispatched_task_still_fails_on_the_model_wait_deadline()
    {
        // CARD-0117 D8: the delivery watchdog hands a Pending-brief + working session to
        // TaskDeadlinePolicy. The bound is ModelWaitDeadlineMinutes, and this sweep already
        // covers Dispatched rows, already pulls, already does not kill.
        var (harness, stopper) = CreateHarness();
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(
            dispatchedMinutesAgo: 70_000, status: AgentTaskStatus.Dispatched);
        // The assistant row is what makes this the GENERAL arm: the session has produced
        // something, so CARD-0353's boot arm (which kills) is out and CARD-0117 D8's non-killing
        // deadline is the one under test.
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.AssistantText, "some earlier work", 69_500),
            (TranscriptKinds.UserPrompt, "the brief", 69_000));
        await scenario.SeedPendingBriefAsync(task);

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var failed = await verify.AgentTasks.SingleAsync(t => t.Id == task);
        failed.Status.ShouldBe(AgentTaskStatus.Failed, "the deferred case is not open-ended");
        failed.FailureReason.ShouldContain("waiting on the model");
        failed.FailureReason.ShouldContain($"{ModelWait}-minute deadline");
        stopper.Killed.ShouldBeEmpty();
    }

    [Test]
    public async Task a_mid_turn_session_past_the_model_wait_deadline_is_failed_naming_the_phase()
    {
        // The S3 tightening: the ceiling has not been reached, and the task is failed anyway
        // because the session has been mid-turn with the model owing the next token for longer
        // than a model wait is ever allowed to take.
        var (harness, stopper) = CreateHarness();
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(dispatchedMinutesAgo: 70_000);
        // Mid-TASK, not mid-boot: the session has answered before, so the general 20-minute-class
        // arm applies and nothing is killed (CARD-0353 S1 owns the lone-prompt shape).
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.AssistantText, "some earlier work", 69_500),
            (TranscriptKinds.UserPrompt, "the brief", 69_000));

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var failed = await verify.AgentTasks.SingleAsync(t => t.Id == task);
        failed.Status.ShouldBe(AgentTaskStatus.Failed, "under the ceiling, but the phase clock fired");
        failed.FailureReason.ShouldNotBeNull();
        failed.FailureReason.ShouldContain("waiting on the model", customMessage:
            "the phase, not just the elapsed time");
        failed.FailureReason.ShouldContain($"{ModelWait}-minute deadline");
        stopper.Killed.ShouldBeEmpty();
    }

    [Test]
    public async Task an_idle_session_never_takes_the_phase_deadline_however_long_it_has_sat()
    {
        // The partition with PastExpectedIdle, enforced end to end: the phase clock owns
        // working == true and nothing else, so an idle tail this old is still only the ceiling's
        // business — and the ceiling is nowhere near.
        var (harness, _) = CreateHarness();
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(dispatchedMinutesAgo: 70_000);
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.UserPrompt, "the brief", 69_500),
            (TranscriptKinds.TurnEnd, null, 69_000));

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task)).Status.ShouldBe(AgentTaskStatus.Working);
    }

    [Test]
    public async Task a_compaction_tail_does_not_read_as_a_stalled_model_call()
    {
        // The measured defect (plan section 3.1): every UserPrompt-headed gap over 10 minutes in
        // the live corpus — up to 45.5 hours — is a /compact housekeeping record. Keyed on the raw
        // Kind this task would be failed; through IsWorkingAsync it is correctly left alone.
        var (harness, _) = CreateHarness();
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(dispatchedMinutesAgo: 70_000);
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.UserPrompt, "the brief", 69_500),
            (TranscriptKinds.TurnEnd, null, 69_400),
            (TranscriptKinds.UserPrompt,
                $"{TranscriptKinds.LocalCommandStdoutPrefix}Compacted (ctrl+o to see full summary)</local-command-stdout>",
                69_000));

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task)).Status.ShouldBe(AgentTaskStatus.Working);
    }

    [Test]
    public async Task an_unresolved_api_error_recovery_stands_the_sweep_down()
    {
        // CARD-0072's ladder is the more specific mechanism: it schedules its own resumes and
        // escalates to Critical on its own caps. Failing the task underneath it would settle work
        // the ladder is still reviving.
        var (harness, stopper) = CreateHarness();
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(dispatchedMinutesAgo: 150_000);
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.UserPrompt, "the brief", 149_000),
            (TranscriptKinds.TurnEnd, null, 148_000));
        await scenario.SeedApiErrorRecoveryAsync(resolved: false);

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task))
            .Status.ShouldBe(AgentTaskStatus.Working, "the retry ladder owns this session");
    }

    [Test]
    public async Task a_resolved_api_error_recovery_does_not_stand_the_sweep_down()
    {
        // The gate is "the ladder is still working on it", not "the ladder ever touched it".
        var (harness, _) = CreateHarness();
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(dispatchedMinutesAgo: 150_000);
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.UserPrompt, "the brief", 149_000),
            (TranscriptKinds.TurnEnd, null, 148_000));
        await scenario.SeedApiErrorRecoveryAsync(resolved: true);

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task)).Status.ShouldBe(AgentTaskStatus.Failed);
    }

    [Test]
    public async Task bind_refusal_recovery_still_wins_over_the_deadline()
    {
        // CARD-0085: an unbound session is not evidence the work did not happen. The deadline is
        // the last gate before Failed, and the evidence in the working directory outranks it.
        using var repo = new ScratchGitRepo("card0020-overdue-recovery");
        await repo.CommitFileAsync("README.md", "base\n");
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "plan.md"), "the plan\n");
        await repo.GitAsync("add", ".");
        await repo.GitAsync("commit", "-m", "docs(providers): CARD-0083 plan - the contract");
        var sha = (await repo.GitReadAsync("rev-parse", "--short", "HEAD")).Trim();

        var (harness, stopper) = CreateHarness();
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(
            dispatchedMinutesAgo: 150_000,
            workingDirectory: repo.Path,
            title: "CARD-0083 plan the provider contract",
            withAgent: true);
        // No transcript at all — the unbound shape. The ceiling is breached on the wall clock.

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var recovered = await verify.AgentTasks.SingleAsync(t => t.Id == task);
        recovered.Status.ShouldBe(AgentTaskStatus.Succeeded, "the work is in the repo; the row was wrong");
        recovered.Result.ShouldContain(sha);
        stopper.Killed.ShouldBeEmpty();
    }

    [Test]
    public async Task an_overdue_mid_turn_session_with_rows_is_failed_not_recovered_from_workspace_commits()
    {
        // T-1 / CARD-0551: the a2e66829 shape — mid-turn with a bound transcript — plus the
        // existing Gate 3 git fixture. Recovery must not run; the sweep fails without killing.
        using var repo = new ScratchGitRepo("card0551-overdue-t1");
        await repo.CommitFileAsync("README.md", "base\n");
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "plan.md"), "the plan\n");
        await repo.GitAsync("add", ".");
        await repo.GitAsync("commit", "-m", "docs(providers): CARD-0083 plan - the contract");

        var (harness, stopper) = CreateHarness();
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(
            dispatchedMinutesAgo: 70_000,
            workingDirectory: repo.Path,
            title: "CARD-0083 plan the provider contract",
            withAgent: true);
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.AssistantText, "earlier work", 69_500),
            (TranscriptKinds.UserPrompt, "the brief", 69_000),
            (TranscriptKinds.ToolCall, "Bash", 51_500),
            (TranscriptKinds.ToolResult, "ok", 51_000));

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var failed = await verify.AgentTasks.SingleAsync(t => t.Id == task);
        failed.Status.ShouldBe(AgentTaskStatus.Failed);
        failed.FailureReason.ShouldNotBeNull();
        failed.FailureReason.ShouldContain("waiting on the model");
        failed.FailureReason.ShouldContain("NOT killed");
        failed.RecoveredAt.ShouldBeNull();
        failed.Result.ShouldBeNull();
        (await verify.AgentTaskEvents.AnyAsync(
            e => e.AgentTaskId == task && e.Type == AgentTaskEventType.Warning)).ShouldBeFalse();
        (await verify.AgentIncidents.AnyAsync(
            i => i.Kind == AgentIncidentKind.DelegateBindRefusalRecovered
                && i.SessionId == scenario.SessionId)).ShouldBeFalse();
        stopper.Killed.ShouldBeEmpty();
    }

    [Test]
    [Arguments("model-wait")]
    [Arguments("local-execution")]
    public async Task an_overdue_mid_turn_session_with_rows_is_not_recovered_from_jsonl(string shape)
    {
        // T-2 / CARD-0551: the two live tails, plus a JSONL file that would recover a zero-row
        // session. Rows present → Gate 3 must not read the file.
        var projectsRoot = Directory.CreateTempSubdirectory("card0551-t2-projects").FullName;
        var cwd = Directory.CreateTempSubdirectory("card0551-t2-cwd").FullName;
        try
        {
            var (harness, stopper) = CreateHarness(claudeProjectsRoot: projectsRoot);
            await using var scenario = new Scenario();
            var task = await scenario.SeedTaskAsync(
                dispatchedMinutesAgo: 70_000, workingDirectory: cwd, withAgent: true);
            if (shape == "model-wait")
            {
                await scenario.SeedEntriesAsync(
                    (TranscriptKinds.AssistantText, "earlier work", 69_500),
                    (TranscriptKinds.UserPrompt, "the brief", 69_000),
                    (TranscriptKinds.ToolCall, "Bash", 51_500),
                    (TranscriptKinds.ToolResult, "ok", 51_000));
            }
            else
            {
                await scenario.SeedEntriesAsync(
                    (TranscriptKinds.AssistantText, "earlier work", 69_500),
                    (TranscriptKinds.UserPrompt, "the brief", 69_000),
                    (TranscriptKinds.ToolCall, "Bash", 61_000));
            }

            await WriteJsonlBriefAndDoneAsync(projectsRoot, cwd, scenario.SessionId, task);

            await harness.FailOverdueTasksAsync(CancellationToken.None);

            await using var verify = CreateContext();
            var failed = await verify.AgentTasks.SingleAsync(t => t.Id == task);
            failed.Status.ShouldBe(AgentTaskStatus.Failed, "rows present: the sweep fails, it does not recover");
            failed.Status.ShouldNotBe(AgentTaskStatus.Succeeded);
            var events = await verify.AgentTaskEvents.Where(e => e.AgentTaskId == task).ToListAsync();
            events.ShouldNotContain(e => e.Detail.Contains("ingested transcript rows"));
            stopper.Killed.ShouldBeEmpty();
        }
        finally
        {
            TryDeleteTree(projectsRoot);
            TryDeleteTree(cwd);
        }
    }

    [Test]
    public async Task a_zero_row_overdue_session_still_recovers_from_jsonl_done_report()
    {
        // T-3 / CARD-0551: the CARD-0085 population Gate 3 still owns — zero rows, ceiling
        // breached, JSONL with brief + done.
        var projectsRoot = Directory.CreateTempSubdirectory("card0551-t3-projects").FullName;
        var cwd = Directory.CreateTempSubdirectory("card0551-t3-cwd").FullName;
        try
        {
            var (harness, stopper) = CreateHarness(claudeProjectsRoot: projectsRoot);
            await using var scenario = new Scenario();
            var task = await scenario.SeedTaskAsync(
                dispatchedMinutesAgo: 150_000, workingDirectory: cwd, withAgent: true);
            var jsonl = await WriteJsonlBriefAndDoneAsync(projectsRoot, cwd, scenario.SessionId, task);

            await harness.FailOverdueTasksAsync(CancellationToken.None);

            await using var verify = CreateContext();
            var recovered = await verify.AgentTasks.SingleAsync(t => t.Id == task);
            recovered.Status.ShouldBe(AgentTaskStatus.Succeeded);
            recovered.RecoveredAt.ShouldNotBeNull();
            recovered.RecoveredAt.ShouldBe(recovered.CompletedAt);
            recovered.Result.ShouldNotBeNull();
            recovered.Result.ShouldContain(jsonl);
            stopper.Killed.ShouldBeEmpty();
        }
        finally
        {
            TryDeleteTree(projectsRoot);
            TryDeleteTree(cwd);
        }
    }

    [Test]
    public async Task an_idle_bound_session_past_the_ceiling_is_failed_not_recovered_from_jsonl()
    {
        // T-4 / CARD-0551: idle tail with rows, ceiling breached, JSONL with brief + done.
        // The report path owns an idle bound session; the sweep must not read the file.
        var projectsRoot = Directory.CreateTempSubdirectory("card0551-t4-projects").FullName;
        var cwd = Directory.CreateTempSubdirectory("card0551-t4-cwd").FullName;
        try
        {
            var (harness, stopper) = CreateHarness(claudeProjectsRoot: projectsRoot);
            await using var scenario = new Scenario();
            var task = await scenario.SeedTaskAsync(
                dispatchedMinutesAgo: 150_000, workingDirectory: cwd, withAgent: true);
            await scenario.SeedEntriesAsync(
                (TranscriptKinds.UserPrompt, "the brief", 149_000),
                (TranscriptKinds.TurnEnd, null, 148_000));
            await WriteJsonlBriefAndDoneAsync(projectsRoot, cwd, scenario.SessionId, task);

            await harness.FailOverdueTasksAsync(CancellationToken.None);

            await using var verify = CreateContext();
            var failed = await verify.AgentTasks.SingleAsync(t => t.Id == task);
            failed.Status.ShouldBe(AgentTaskStatus.Failed);
            failed.RecoveredAt.ShouldBeNull();
            failed.FailureReason.ShouldContain($"{Ceiling}-minute ceiling for role Code");
            stopper.Killed.ShouldBeEmpty();
        }
        finally
        {
            TryDeleteTree(projectsRoot);
            TryDeleteTree(cwd);
        }
    }

    [Test]
    public async Task the_caller_is_told_rather_than_left_to_discover_it()
    {
        var (harness, _) = CreateHarness();
        await using var scenario = new Scenario();
        var parent = await scenario.SeedSessionAsync();
        var task = await scenario.SeedTaskAsync(
            dispatchedMinutesAgo: 150_000, replyToSession: parent);
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.UserPrompt, "the brief", 149_000),
            (TranscriptKinds.TurnEnd, null, 148_000));

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task)).Status.ShouldBe(AgentTaskStatus.Failed);
        var note = await verify.SessionQueuedMessages
            .Where(m => m.AgentSessionId == parent && m.Origin == QueuedMessageOrigin.Delegation)
            .SingleAsync();
        note.Body.ShouldContain("ceiling for role Code", customMessage:
            "the completion note carries the same reason the board shows");
    }

    // ---- CARD-0353 S2 -> CARD-1151: the boot-turn stall is detection only --------------------------

    [Test]
    public async Task a_working_boot_stall_warns_without_failure_stop_or_retry()
    {
        // CARD-1151 (option B) deliberately reverses CARD-0353 S2's kill-and-retry: a session that
        // produced nothing since its own prompt is still a Working session, and CARD-0079 is the only
        // automatic stop of one. The failure, kill, incident and parent note are replaced by one
        // Warning and an unchanged attempt; a human Retry is the only retry.
        var (harness, stopper) = CreateHarness();
        await using var scenario = new Scenario();
        var parent = await scenario.SeedSessionAsync();
        var task = await scenario.SeedTaskAsync(
            dispatchedMinutesAgo: 45_000, withAgent: true, replyToSession: parent);
        await scenario.SeedEntriesAsync((TranscriptKinds.UserPrompt, "the brief", 44_000));

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var open = await verify.AgentTasks.SingleAsync(t => t.Id == task);
        open.FailureCode.ShouldBeNull();
        open.FailureReason.ShouldBeNull();
        open.Status.ShouldBe(AgentTaskStatus.Working, "detection never requeues");
        open.Attempt.ShouldBe(1);
        open.AgentSessionId.ShouldBe(scenario.SessionId);
        stopper.Killed.ShouldBeEmpty("a boot stall is a detection state, never an automatic kill");

        (await verify.AgentIncidents.AnyAsync(
            i => i.SessionId == scenario.SessionId
                && i.Kind == AgentIncidentKind.ProviderUnresponsive)).ShouldBeFalse(
            "no failure, so no incident explaining one");
        (await verify.SessionQueuedMessages.CountAsync(
            m => m.AgentSessionId == parent && m.Origin == QueuedMessageOrigin.Delegation)).ShouldBe(0,
            "nothing failed, so the parent's queue is unchanged");
        var warnings = await verify.AgentTaskEvents
            .Where(e => e.AgentTaskId == task && e.Type == AgentTaskEventType.Warning)
            .Select(e => e.Detail)
            .ToListAsync();
        warnings.Count.ShouldBe(1);
        warnings[0].ShouldStartWith(BootStallPolicy.DetectedToken + " ");
    }

    [Test]
    public async Task a_session_that_produced_one_thinking_row_takes_the_old_non_killing_failure()
    {
        // The guard that keeps the boot arm a tightening rather than a widening.
        var (harness, stopper) = CreateHarness();
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(dispatchedMinutesAgo: 70_000, withAgent: true);
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.Thinking, "considering", 69_500),
            (TranscriptKinds.UserPrompt, "the brief", 69_000));

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var failed = await verify.AgentTasks.SingleAsync(t => t.Id == task);
        failed.Status.ShouldBe(AgentTaskStatus.Failed);
        failed.FailureCode.ShouldBeNull("the general arm has no failure code and no retry");
        failed.FailureReason.ShouldNotBeNull();
        failed.FailureReason.ShouldContain("The session was NOT killed");
        stopper.Killed.ShouldBeEmpty();
    }

    [Test]
    public async Task a_second_boot_episode_on_an_exhausted_attempt_still_only_detects()
    {
        // CARD-1151 reverses "a second stall fails without retrying": attempt exhaustion is not
        // evidence that a Working session may be failed or stopped (A-9).
        var (harness, stopper) = CreateHarness();
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(
            dispatchedMinutesAgo: 45_000, withAgent: true, attempt: 2);
        await scenario.SeedEntriesAsync((TranscriptKinds.UserPrompt, "the brief", 44_000));

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var open = await verify.AgentTasks.SingleAsync(t => t.Id == task);
        open.Status.ShouldBe(AgentTaskStatus.Working, "exhaustion never authorizes a boot failure");
        open.Attempt.ShouldBe(2);
        open.FailureCode.ShouldBeNull();
        open.FailureReason.ShouldBeNull();
        stopper.Killed.ShouldBeEmpty();
        (await verify.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task
            && e.Type == AgentTaskEventType.Warning
            && e.Detail.StartsWith(BootStallPolicy.DetectedToken))).ShouldBe(1);
    }

    [Test]
    public async Task repeated_boot_detections_never_hold_the_model()
    {
        // The first-scenario "no hold" is kept. CARD-1151 (option B) retires the repeat hold with the
        // boot failure it counted: two detections on one alias inside the old window hold nothing
        // and write no ProviderUnresponsive incident on either session.
        var (harness, _) = CreateHarness();
        await using var scenario = new Scenario();
        var alias = ModelLevelAliases.For(AgentKind.ClaudeCode, AgentModelLevel.Frontier);
        var first = await scenario.SeedTaskAsync(dispatchedMinutesAgo: 45_000, withAgent: true);
        await scenario.SeedEntriesAsync((TranscriptKinds.UserPrompt, "the brief", 44_000));

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using (var afterFirst = CreateContext())
        {
            (await afterFirst.ModelAvailabilityHolds.AnyAsync(
                h => h.Kind == AgentKind.ClaudeCode && h.ModelAlias == alias && h.ClearedAt == null))
                .ShouldBeFalse("one hung request is not evidence about a provider");
        }

        // A SECOND task, on a second session, stalls the same way inside the window.
        await using var second = new Scenario();
        var secondTask = await second.SeedTaskAsync(dispatchedMinutesAgo: 45_000, withAgent: true);
        await second.SeedEntriesAsync((TranscriptKinds.UserPrompt, "the brief", 44_000));

        var (harness2, _) = CreateHarness();
        await harness2.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var hold = await verify.ModelAvailabilityHolds.FirstOrDefaultAsync(
            h => h.Kind == AgentKind.ClaudeCode && h.ModelAlias == alias && h.ClearedAt == null);
        try
        {
            hold.ShouldBeNull("detection is not a provider verdict; no alias is held on boot silence");
            (await verify.AgentIncidents.AnyAsync(i => (i.SessionId == scenario.SessionId || i.SessionId == second.SessionId)
                && i.Kind == AgentIncidentKind.ProviderUnresponsive)).ShouldBeFalse();
            (await verify.AgentTasks.CountAsync(t => (t.Id == first || t.Id == secondTask)
                && t.Status == AgentTaskStatus.Working)).ShouldBe(2);
        }
        finally
        {
            await verify.ModelAvailabilityHolds
                .Where(h => h.Kind == AgentKind.ClaudeCode && h.ModelAlias == alias)
                .ExecuteDeleteAsync();
        }
    }
    [Test]
    public async Task a_boot_stall_whose_workspace_shows_progress_is_neither_killed_nor_failed_early()
    {
        // The second, independent subsystem. If files moved, the boot arm's licence to kill is
        // gone — and so is its tighter clock: failing here would apply the boot deadline to a
        // session the general one has not yet judged.
        using var repo = new ScratchGitRepo("card0353-boot-progress");
        await repo.CommitFileAsync("README.md", "base\n");
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "work.txt"), "the delegate wrote this\n");

        var (harness, stopper) = CreateHarness();
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(
            dispatchedMinutesAgo: 45_000, workingDirectory: repo.Path, withAgent: true);
        await scenario.SeedEntriesAsync((TranscriptKinds.UserPrompt, "the brief", 44_000));

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var untouched = await verify.AgentTasks.SingleAsync(t => t.Id == task);
        untouched.Status.ShouldBe(AgentTaskStatus.Working, customMessage:
            "45 000 minutes is past the boot deadline but not the general one");
        untouched.FailureCode.ShouldBeNull();
        stopper.Killed.ShouldBeEmpty();
        // CARD-1151: workspace progress neither withholds nor authorizes anything now; the boot
        // episode is detected exactly as it would be on a quiet workspace, and nothing failed.
        (await verify.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task
            && e.Type == AgentTaskEventType.Failed)).ShouldBe(0);
        (await verify.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task
            && e.Type == AgentTaskEventType.Warning
            && e.Detail.StartsWith(BootStallPolicy.DetectedToken))).ShouldBe(1);
    }

    // ---- CARD-0547: commit-recovery hold ---------------------------------------------------------

    [Test]
    public async Task an_overdue_task_with_a_young_commit_recovery_obligation_is_held_before_the_runner_is_asked()
    {
        var (harness, stopper) = CreateHarness();
        await using var scenario = new Scenario();
        var parent = await scenario.SeedSessionAsync();
        var task = await scenario.SeedTaskAsync(dispatchedMinutesAgo: 150_000, replyToSession: parent);
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.UserPrompt, "the brief", 149_000),
            (TranscriptKinds.TurnEnd, null, 148_000));
        await scenario.SeedCommitRecoveryObligationAsync(task, minutesAgo: 10);
        var pulled = 0;
        harness.CatchUpOverride = (_, _) => { Interlocked.Increment(ref pulled); return Task.CompletedTask; };

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var held = await verify.AgentTasks.SingleAsync(t => t.Id == task);
        held.Status.ShouldBe(AgentTaskStatus.Working);
        held.FailureReason.ShouldBeNull();
        (await verify.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == task && e.Type == AgentTaskEventType.Failed)).ShouldBeFalse();
        (await verify.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == task && e.Type == AgentTaskEventType.CommitRecoveryAbandoned)).ShouldBeFalse();
        stopper.Killed.ShouldBeEmpty();
        (await verify.SessionQueuedMessages.AnyAsync(m => m.AgentSessionId == parent)).ShouldBeFalse();
        pulled.ShouldBe(0);
    }

    [Test]
    public async Task an_overdue_task_whose_commit_recovery_hold_expired_is_failed_with_the_obligation_abandoned_by_name()
    {
        var (harness, stopper) = CreateHarness();
        await using var scenario = new Scenario();
        var parent = await scenario.SeedSessionAsync();
        var task = await scenario.SeedTaskAsync(dispatchedMinutesAgo: 150_000, replyToSession: parent);
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.UserPrompt, "the brief", 149_000),
            (TranscriptKinds.TurnEnd, null, 148_000));
        var (eventId, digest) = await scenario.SeedCommitRecoveryObligationAsync(task, minutesAgo: 800);

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var failed = await verify.AgentTasks.SingleAsync(t => t.Id == task);
        failed.Status.ShouldBe(AgentTaskStatus.Failed);
        var abandoned = await verify.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == task && e.Type == AgentTaskEventType.CommitRecoveryAbandoned);
        abandoned.Detail.ShouldStartWith($"{eventId:D} ");
        abandoned.Detail.ShouldContain("overdue-task deadline");
        failed.FailureReason.ShouldNotBeNull();
        failed.FailureReason.ShouldContain(eventId.ToString("D"));
        failed.FailureReason.ShouldContain(digest);
        (await verify.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == task && e.Type == AgentTaskEventType.Failed))
            .Detail.ShouldBe(failed.FailureReason);
        // Substitute for delivery: the composed, enqueued row. Recipient evidence is the C547 E2E.
        var note = await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == parent && m.Origin == QueuedMessageOrigin.Delegation);
        note.NoteHeader.ShouldNotBeNull();
        note.NoteHeader.ShouldContain($"git=commit-recovery-abandoned:{eventId.ToString("N")[..8]}");
        note.Body.ShouldContain(digest);
        note.Body.ShouldContain($"git log --all --reflog --fixed-strings --all-match --grep={task:D} --grep={digest} --format=%H");
        note.Body.ShouldContain("nothing was pushed", Case.Insensitive);
        stopper.Killed.ShouldBeEmpty();
        (await CommitRecoveryObligations.LoadUnresolvedAsync(new CommitRecoveryObligationsStore(verify), task, CancellationToken.None)).ShouldBeEmpty();
    }

    [Test]
    public async Task an_expired_hold_whose_note_cannot_be_enqueued_still_records_the_abandonment()
    {
        var (harness, stopper) = CreateHarness();
        await using var scenario = new Scenario();
        var missingParent = Guid.NewGuid();
        var task = await scenario.SeedTaskAsync(dispatchedMinutesAgo: 150_000, replyToSession: missingParent);
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.UserPrompt, "the brief", 149_000),
            (TranscriptKinds.TurnEnd, null, 148_000));
        var (eventId, _) = await scenario.SeedCommitRecoveryObligationAsync(task, minutesAgo: 800);

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var failed = await verify.AgentTasks.SingleAsync(t => t.Id == task);
        failed.Status.ShouldBe(AgentTaskStatus.Failed);
        (await verify.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == task && e.Type == AgentTaskEventType.CommitRecoveryAbandoned))
            .ShouldBeTrue();
        failed.FailureReason!.ShouldContain(eventId.ToString("D"));
        (await verify.SessionQueuedMessages.AnyAsync(m => m.AgentSessionId == missingParent)).ShouldBeFalse();
        stopper.Killed.ShouldBeEmpty();
    }

    [Test]
    public async Task an_expired_hold_abandons_every_unresolved_obligation()
    {
        var (harness, _) = CreateHarness();
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(dispatchedMinutesAgo: 150_000);
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.UserPrompt, "the brief", 149_000),
            (TranscriptKinds.TurnEnd, null, 148_000));
        var young = await scenario.SeedCommitRecoveryObligationAsync(task, minutesAgo: 10);
        var old = await scenario.SeedCommitRecoveryObligationAsync(task, minutesAgo: 800);

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task)).Status.ShouldBe(AgentTaskStatus.Failed);
        var rows = await verify.AgentTaskEvents
            .Where(e => e.AgentTaskId == task && e.Type == AgentTaskEventType.CommitRecoveryAbandoned).ToListAsync();
        rows.Count.ShouldBe(2);
        rows.ShouldContain(r => r.Detail.StartsWith($"{young.Id:D} "));
        rows.ShouldContain(r => r.Detail.StartsWith($"{old.Id:D} "));
        (await CommitRecoveryObligations.LoadUnresolvedAsync(new CommitRecoveryObligationsStore(verify), task, CancellationToken.None)).ShouldBeEmpty();
    }

    [Test]
    [Arguments(0)]
    [Arguments(-5)]
    public async Task a_non_positive_commit_recovery_hold_fails_immediately_but_still_annotates(int hold)
    {
        var (harness, _) = CreateHarness(s => s.CommitRecoveryHoldMinutes = hold);
        await using var scenario = new Scenario();
        var parent = await scenario.SeedSessionAsync();
        var task = await scenario.SeedTaskAsync(dispatchedMinutesAgo: 150_000, replyToSession: parent);
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.UserPrompt, "the brief", 149_000),
            (TranscriptKinds.TurnEnd, null, 148_000));
        await scenario.SeedCommitRecoveryObligationAsync(task, minutesAgo: 1);

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task)).Status.ShouldBe(AgentTaskStatus.Failed);
        (await verify.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == task && e.Type == AgentTaskEventType.CommitRecoveryAbandoned))
            .ShouldBeTrue();
        (await verify.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == parent)).NoteHeader
            .ShouldNotBeNull().ShouldContain("git=commit-recovery-abandoned:");
    }

    /// <summary>
    /// G-547-11d. Every other test here asks only what the database holds AFTER the sweep, and the
    /// answer is identical whether the <c>CommitRecoveryAbandoned</c> adds are tracked before
    /// <c>FailAsync</c> (one save with the Failed status, the contract) or after it (a second,
    /// separate save later in <c>FailAndNotifyAsync</c>). CARD-0547's round-2 Review moved those
    /// three lines back and watched the whole suite stay green. This test looks at the saves
    /// themselves: the save that turns the task Failed must ALSO carry the abandonment rows, so a
    /// crash between the two — Cut 1 of DL-547-A — can never leave a Failed task whose obligation
    /// was silently dropped.
    /// </summary>
    [Test]
    public async Task an_expired_hold_writes_the_abandonment_in_the_same_save_as_the_failed_status()
    {
        var saves = new SaveSnapshotInterceptor();
        var (harness, _) = CreateHarness(saveInterceptor: saves);
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(dispatchedMinutesAgo: 150_000);
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.UserPrompt, "the brief", 149_000),
            (TranscriptKinds.TurnEnd, null, 148_000));
        var (eventId, _) = await scenario.SeedCommitRecoveryObligationAsync(task, minutesAgo: 800);

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == task)).Status.ShouldBe(AgentTaskStatus.Failed);

        bool FailedHere(SaveSnapshotInterceptor.Entry e) =>
            e.State == EntityState.Modified
            && e.Entity is AgentTask t && t.Id == task && t.Status == AgentTaskStatus.Failed;
        bool AbandonedHere(SaveSnapshotInterceptor.Entry e) =>
            e.State == EntityState.Added
            && e.Entity is AgentTaskEvent ev
            && ev.AgentTaskId == task
            && ev.Type == AgentTaskEventType.CommitRecoveryAbandoned
            && ev.Detail.StartsWith($"{eventId:D} ", StringComparison.Ordinal);

        // The FIRST save that writes Failed for this task. Under the contract that is FailAsync's
        // own SaveChangesAsync, and the abandonment rows are already tracked when it runs.
        var failing = saves.Saves
            .FirstOrDefault(s => s.Any(FailedHere))
            .ShouldNotBeNull(customMessage:
                "no save carried this task's Failed status; the sweep did not fail it through FailAsync");
        failing.Any(AbandonedHere).ShouldBeTrue(
            "the save carrying Status=Failed did not also carry the Added CommitRecoveryAbandoned row: "
            + "the abandonment is in a LATER save, so a crash in between orphans the obligation");
        // And exactly one save wrote it — not once tracked, once retried.
        saves.Saves.Count(s => s.Any(AbandonedHere)).ShouldBe(1);
    }

    /// <summary>
    /// CARD-1151 R1. A prompt that was only QUEUED (a <c>QueuedUserPrompt</c>, never accepted by
    /// the session) is not a boot episode. dispatched-idle retains its ceiling failure;
    /// CARD-1610 holds a positively Working session and leaves terminal-session ownership
    /// to the dead-session reconciler. dispatched-idle is the Review's shape
    /// (Dispatched, Working false); working-inherited-mid-turn keeps the session Working through
    /// an inherited ToolCall from before dispatch; terminal-session has a Stopped, ended row. Uses
    /// the same queued-only cases and the no-boot/no-stop protection across all three owners.
    /// </summary>
    [Test]
    [Arguments("dispatched-idle")]
    [Arguments("working-inherited-mid-turn")]
    [Arguments("terminal-session")]
    public async Task a_queued_only_prompt_is_no_boot_and_keeps_the_ceiling_failure(string shape)
    {
        var (harness, stopper) = CreateHarness();
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(
            dispatchedMinutesAgo: 150_000,
            status: shape == "working-inherited-mid-turn" ? AgentTaskStatus.Working : AgentTaskStatus.Dispatched);
        if (shape == "working-inherited-mid-turn")
            await scenario.SeedEntriesAsync((TranscriptKinds.ToolCall, "the previous task's tool", 150_100));
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.QueuedUserPrompt, "[antiphon-task:queued] queued only, never accepted", 149_000));
        if (shape == "terminal-session")
        {
            await using var db = CreateContext();
            await db.AgentSessions.Where(s => s.Id == scenario.SessionId).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, SessionStatus.Stopped)
                .SetProperty(x => x.EndedAt, DateTime.UtcNow.AddMinutes(-148_000)));
        }

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var failed = await verify.AgentTasks.SingleAsync(t => t.Id == task);
        if (shape == "working-inherited-mid-turn")
        {
            failed.Status.ShouldBe(AgentTaskStatus.Working, "a Working ceiling is a counted decision hold");
            CeilingHoldFacts.Active(failed).ShouldBeTrue();
            failed.CeilingHoldEpisodeId.ShouldNotBeNull();
            failed.CompletedAt.ShouldBeNull();
            failed.FailureReason.ShouldBeNull();
            (await verify.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task
                && e.Type == AgentTaskEventType.Held)).ShouldBe(1);
            (await verify.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task
                && e.Type == AgentTaskEventType.Failed)).ShouldBe(0);
        }
        else if (shape == "terminal-session")
        {
            failed.Status.ShouldBe(AgentTaskStatus.Dispatched, "the live-ceiling sweep does not own terminal reconciliation");
            failed.CeilingHoldEpisodeId.ShouldBeNull();
            failed.CompletedAt.ShouldBeNull();
            failed.FailureReason.ShouldBeNull();
            (await verify.AgentSessions.SingleAsync(s => s.Id == scenario.SessionId)).Status.ShouldBe(SessionStatus.Stopped);
            (await verify.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task
                && (e.Type == AgentTaskEventType.Failed || e.Type == AgentTaskEventType.Held))).ShouldBe(0);
        }
        else
        {
            failed.Status.ShouldBe(AgentTaskStatus.Failed, "an idle queued-only prompt earns no boot protection");
            failed.CompletedAt.ShouldNotBeNull();
            failed.FailureReason.ShouldNotBeNull();
            failed.FailureReason.ShouldContain($"{Ceiling}-minute ceiling for role Code");
            failed.FailureReason.ShouldContain("Last transcript entry: QueuedUserPrompt");
            (await verify.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task
                && e.Type == AgentTaskEventType.Failed)).ShouldBe(1);
        }
        failed.FailureCode.ShouldBeNull();
        failed.Attempt.ShouldBe(1);
        failed.AgentSessionId.ShouldBe(scenario.SessionId);
        stopper.Killed.ShouldBeEmpty("ceiling decisions never stop the session");
        (await verify.AgentTaskEvents.AnyAsync(
            e => e.AgentTaskId == task && e.Detail.StartsWith("BootStall"))).ShouldBeFalse(
            "a queued-only prompt is no boot episode, so there is nothing to detect");
    }

    // ---- Codex token_count heartbeat -------------------------------------------------------------

    [Test]
    public async Task a_recent_codex_token_count_keeps_a_dispatched_task_and_does_not_kill_the_session()
    {
        // Hermetic model wait is 50_000 minutes. 12_500 is the same 5-inside-20 ratio as a
        // token_count five minutes old against the production 20-minute deadline. The assistant
        // row at 51_000 is the production 21-minute silence, scaled the same way.
        var (harness, stopper) = CreateHarness();
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(
            dispatchedMinutesAgo: 70_000, status: AgentTaskStatus.Dispatched);
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.AssistantText, "earlier", 52_000),
            (TranscriptKinds.AssistantText, "still reasoning", 51_000));
        await scenario.SetCodexTokenCountAsync(12_500);

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var open = await verify.AgentTasks.SingleAsync(t => t.Id == task);
        open.Status.ShouldBe(AgentTaskStatus.Dispatched);
        open.FailureReason.ShouldBeNull();
        stopper.Killed.ShouldBeEmpty();
        (await verify.AgentSessions.SingleAsync(s => s.Id == scenario.SessionId)).Status
            .ShouldBe(SessionStatus.Running);
        (await verify.TranscriptEntries.CountAsync(t => t.AgentSessionId == scenario.SessionId)).ShouldBe(2);
        (await verify.AgentTaskEvents.AnyAsync(
            e => e.AgentTaskId == task && e.Type == AgentTaskEventType.Failed)).ShouldBeFalse();
    }

    [Test]
    public async Task neither_signal_for_the_scaled_model_wait_fails_without_killing_the_session()
    {
        var (harness, stopper) = CreateHarness();
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(
            dispatchedMinutesAgo: 70_000, status: AgentTaskStatus.Dispatched);
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.AssistantText, "earlier", 52_000),
            (TranscriptKinds.AssistantText, "silent", 51_000));
        await scenario.SetCodexTokenCountAsync(null);

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var failed = await verify.AgentTasks.SingleAsync(t => t.Id == task);
        failed.Status.ShouldBe(AgentTaskStatus.Failed);
        failed.FailureReason.ShouldNotBeNull();
        failed.FailureReason.ShouldContain("waiting on the model");
        failed.FailureReason.ShouldContain("NOT killed");
        stopper.Killed.ShouldBeEmpty();
        (await verify.AgentSessions.SingleAsync(s => s.Id == scenario.SessionId)).Status
            .ShouldBe(SessionStatus.Running);
    }

    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Grok)]
    public async Task a_non_codex_task_with_no_token_count_still_fails_the_model_wait(AgentKind kind)
    {
        var (harness, stopper) = CreateHarness();
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(
            dispatchedMinutesAgo: 70_000, status: AgentTaskStatus.Dispatched);
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.AssistantText, "earlier", 52_000),
            (TranscriptKinds.AssistantText, "silent", 51_000));
        await scenario.SetCodexTokenCountAsync(null, kind);

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var failed = await verify.AgentTasks.SingleAsync(t => t.Id == task);
        failed.Status.ShouldBe(AgentTaskStatus.Failed);
        failed.FailureReason.ShouldNotBeNull();
        failed.FailureReason.ShouldContain("waiting on the model");
        failed.FailureReason.ShouldContain($"{ModelWait}-minute deadline");
        stopper.Killed.ShouldBeEmpty();
    }

    [Test]
    [Arguments(TranscriptKinds.ToolResult)]
    [Arguments(TranscriptKinds.ToolCall)]
    public async Task phase_failure_requires_a_confirmed_pull_in_this_sweep(string tail)
    {
        var clock = new FixedClock(new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var now = clock.GetUtcNow().UtcDateTime;
        var runner = new TokenCountRunner();
        var built = OverdueSweepHarness.Create(s =>
        {
            s.ModelWaitDeadlineMinutes = 20;
            s.LocalExecutionDeadlineMinutes = 90;
        }, clock: clock, runner: runner);
        await using var provider = built.Provider;
        await using var scenario = new Scenario { Clock = now };
        var id = await scenario.SeedTaskAsync(100);
        await scenario.SeedEntriesAsync((TranscriptKinds.AssistantText, "started", 99), (tail, "work", 95));
        var snapshot = await scenario.SnapshotAsync();

        // An unreachable runner, a previous generation and a reader still catching up.
        foreach (var unavailable in new SessionRunnerTranscriptDto?[]
        {
            null, snapshot with { AcceptedStartedAt = now.AddDays(-1) },
            snapshot with { Readiness = new("Ready", "file", 1, 2) },
        })
        {
            runner.Transcript = unavailable;
            (await built.Dispatcher.FailOverdueTasksAsync(default)).ShouldBe(0);
            await using var db = CreateContext();
            (await db.AgentTasks.SingleAsync(t => t.Id == id)).Status.ShouldBe(AgentTaskStatus.Working);
            (await db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == id && e.Type == AgentTaskEventType.Failed))
                .ShouldBeFalse();
        }
        await using var view = CreateContext();
        var warning = await view.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == id && e.Type == AgentTaskEventType.Warning);
        warning.Detail.ShouldContain("transcript could not be confirmed");
        var attention = new AttentionService(new AttentionStore(view), runner, Options.Create(new SupervisionSettings()),
            provider.GetRequiredService<IOptions<DelegationSettings>>(), clock, NullLogger<AttentionService>.Instance);
        var item = (await attention.GetAsync(default)).Items.Single(i => i.TaskId == id);
        item.Headline.ShouldContain("held");
        item.Headline.ShouldContain("transcript");

        // A complete observation with no new rows is still proof of the overdue phase.
        runner.Transcript = snapshot;
        (await built.Dispatcher.FailOverdueTasksAsync(default)).ShouldBe(1);
        runner.Pulls.ShouldBe(4);
        (await view.AgentTasks.SingleAsync(t => t.Id == id)).Status.ShouldBe(AgentTaskStatus.Failed);
        built.Stopper.Killed.ShouldBeEmpty();
    }

    /// <summary>
    /// CARD-1604 D-1. The stored heartbeat is already past 20 minutes, so the sweep's first
    /// pass is breached and gate 2 pulls. A fresh <c>token_count</c> on that pull keeps the
    /// task Dispatched; an older or empty follow-up pull does not move the column backwards;
    /// a confirmed silent snapshot still fails the model wait. The clock is year 2000 so every other open task
    /// has zero elapsed against it.
    /// </summary>
    [Test]
    public async Task a_stale_stored_token_count_is_replaced_by_a_fresh_pull_and_silence_still_fails()
    {
        var now = new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var fresh = SessionGeneration.Normalize(now.AddMinutes(-5));
        var stale = SessionGeneration.Normalize(now.AddMinutes(-25));
        var runner = new TokenCountRunner { CodexTokenCountAt = fresh };
        var built = OverdueSweepHarness.Create(
            s => s.ModelWaitDeadlineMinutes = 20,
            clock: new FixedClock(now),
            runner: runner);
        await using var provider = built.Provider;
        var harness = built.Dispatcher;
        var stopper = built.Stopper;
        var runtime = provider.GetRequiredService<AgentSessionRuntime>();

        await using var held = new Scenario { Clock = now };
        var heldTask = await held.SeedTaskAsync(
            dispatchedMinutesAgo: 30, status: AgentTaskStatus.Dispatched);
        await held.SeedEntriesAsync(
            (TranscriptKinds.AssistantText, "earlier", 28),
            (TranscriptKinds.AssistantText, "still reasoning", 25));
        await held.SetCodexTokenCountAsync(25);
        runner.Transcript = (await held.SnapshotAsync()) with { Readiness = null };

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using (var verify = CreateContext())
        {
            var open = await verify.AgentTasks.SingleAsync(t => t.Id == heldTask);
            open.Status.ShouldBe(AgentTaskStatus.Dispatched);
            open.FailureReason.ShouldBeNull();
            (await verify.AgentSessions.SingleAsync(s => s.Id == held.SessionId)).CodexTokenCountAt
                .ShouldBe(fresh);
            (await verify.TranscriptEntries.CountAsync(t => t.AgentSessionId == held.SessionId))
                .ShouldBe(2);
        }
        runner.Pulls.ShouldBeGreaterThan(0);
        stopper.Killed.ShouldBeEmpty();

        runner.CodexTokenCountAt = stale;
        await runtime.CatchUpTranscriptAsync(held.SessionId, CancellationToken.None);
        runner.CodexTokenCountAt = null;
        await runtime.CatchUpTranscriptAsync(held.SessionId, CancellationToken.None);
        await using (var verify = CreateContext())
        {
            (await verify.AgentSessions.SingleAsync(s => s.Id == held.SessionId)).CodexTokenCountAt
                .ShouldBe(fresh);
        }

        await using var silent = new Scenario { Clock = now };
        var silentTask = await silent.SeedTaskAsync(
            dispatchedMinutesAgo: 30, status: AgentTaskStatus.Dispatched);
        await silent.SeedEntriesAsync(
            (TranscriptKinds.AssistantText, "earlier", 28),
            (TranscriptKinds.AssistantText, "silent", 25));
        await silent.SetCodexTokenCountAsync(25);
        runner.Transcript = (await silent.SnapshotAsync()) with { Readiness = null };
        var pullsBeforeSilence = runner.Pulls;

        await harness.FailOverdueTasksAsync(CancellationToken.None);

        await using var after = CreateContext();
        var failed = await after.AgentTasks.SingleAsync(t => t.Id == silentTask);
        failed.Status.ShouldBe(AgentTaskStatus.Failed);
        failed.FailureReason.ShouldNotBeNull();
        failed.FailureReason.ShouldContain("waiting on the model");
        failed.FailureReason.ShouldContain("20-minute deadline");
        failed.FailureReason.ShouldContain("NOT killed");
        (await after.AgentSessions.SingleAsync(s => s.Id == silent.SessionId)).CodexTokenCountAt
            .ShouldBe(stale);
        (await after.TranscriptEntries.CountAsync(t => t.AgentSessionId == silent.SessionId))
            .ShouldBe(2);
        (await after.AgentTasks.SingleAsync(t => t.Id == heldTask)).Status
            .ShouldBe(AgentTaskStatus.Dispatched);
        (await after.AgentSessions.SingleAsync(s => s.Id == held.SessionId)).CodexTokenCountAt
            .ShouldBe(fresh);
        runner.Pulls.ShouldBeGreaterThan(pullsBeforeSilence);
        stopper.Killed.ShouldBeEmpty();
    }

    // ---- helpers ---------------------------------------------------------------------------------

    private static (AgentTaskDispatcher Dispatcher, RecordingSessionStopper Stopper) CreateHarness(
        Action<DelegationSettings>? configure = null,
        SaveChangesInterceptor? saveInterceptor = null,
        string? claudeProjectsRoot = null)
    {
        var built = OverdueSweepHarness.Create(
            configure, saveInterceptor: saveInterceptor, claudeProjectsRoot: claudeProjectsRoot);
        return (built.Dispatcher, built.Stopper);
    }

    private static async Task<string> WriteJsonlBriefAndDoneAsync(
        string projectsRoot, string cwd, Guid sessionId, Guid taskId)
    {
        var encoded = DelegateBindRefusalRecovery.EncodeClaudeProjectDir(cwd);
        var projectDir = Path.Combine(projectsRoot, encoded);
        Directory.CreateDirectory(projectDir);
        var jsonl = Path.Combine(projectDir, sessionId.ToString("D") + ".jsonl");
        var started = DateTime.UtcNow;
        await File.WriteAllTextAsync(jsonl,
            JsonlUser(cwd, $"{DelegationReportFormatter.TaskMarker(taskId)} the plan is written.", started)
            + "\n"
            + JsonlAssistant(
                cwd,
                "Report.\n" + DelegationReportFormatter.ReportToken(taskId, "done"),
                started.AddMinutes(2))
            + "\n");
        return jsonl;
    }

    private static string JsonlUser(string cwd, string text, DateTimeOffset timestamp) =>
        JsonSerializer.Serialize(new
        {
            type = "user",
            uuid = Guid.NewGuid().ToString("D"),
            cwd,
            timestamp = timestamp.UtcDateTime.ToString("o"),
            message = new { role = "user", content = text },
        });

    private static string JsonlAssistant(string cwd, string text, DateTimeOffset timestamp) =>
        JsonSerializer.Serialize(new
        {
            type = "assistant",
            uuid = Guid.NewGuid().ToString("D"),
            cwd,
            timestamp = timestamp.UtcDateTime.ToString("o"),
            message = new { role = "assistant", content = new[] { new { type = "text", text } } },
        });

    private static void TryDeleteTree(string path)
    {
        try
        {
            if (!Directory.Exists(path))
                return;
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());

    private sealed class FixedClock(DateTime utc) : TimeProvider
    {
        private readonly DateTimeOffset _now = new(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class TokenCountRunner : ISessionRunnerClient
    {
        private int _pulls;

        public DateTime? CodexTokenCountAt { get; set; }
        public SessionRunnerTranscriptDto? Transcript { get; set; }

        public int Pulls => Volatile.Read(ref _pulls);

        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);

        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerBufferDto(sessionId, string.Empty, 0));

        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct)
        {
            Interlocked.Increment(ref _pulls);
            if (Transcript is null) throw new HttpRequestException("runner offline");
            return Task.FromResult(Transcript with { CodexTokenCountAt = CodexTokenCountAt });
        }

        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) => Task.CompletedTask;

        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;

        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => Task.CompletedTask;

        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    
        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
}

    /// <summary>Seeds rows, remembers their ids, deletes exactly those — the shared-database rule.</summary>
    private sealed class Scenario : IAsyncDisposable
    {
        private readonly Guid _sessionId = Guid.NewGuid();
        private readonly List<Guid> _sessions = [];
        private readonly List<Guid> _tasks = [];
        private readonly List<Guid> _agents = [];
        private long _seq;

        public Scenario() => _sessions.Add(_sessionId);

        /// <summary>When set, seeded ages are measured from this UTC instant instead of the wall clock.</summary>
        public DateTime? Clock { get; set; }

        public Guid SessionId => _sessionId;

        private DateTime Origin => Clock ?? DateTime.UtcNow;

        public async Task<Guid> SeedSessionAsync()
        {
            var id = Guid.NewGuid();
            await using var db = CreateContext();
            db.AgentSessions.Add(NewSession(id, DateTime.UtcNow.AddMinutes(-5)));
            await db.SaveChangesAsync();
            _sessions.Add(id);
            return id;
        }

        public async Task<Guid> SeedTaskAsync(
            int dispatchedMinutesAgo,
            string? workingDirectory = null,
            string? title = null,
            bool withAgent = false,
            Guid? replyToSession = null,
            AgentTaskStatus status = AgentTaskStatus.Working,
            int attempt = 1)
        {
            var dispatched = Origin.AddMinutes(-dispatchedMinutesAgo);
            var cwd = workingDirectory ?? Path.GetTempPath();
            await using var db = CreateContext();
            if (!await db.AgentSessions.AnyAsync(s => s.Id == _sessionId))
                db.AgentSessions.Add(NewSession(_sessionId, dispatched, cwd));

            Guid? agentId = null;
            if (withAgent)
            {
                agentId = Guid.NewGuid();
                var name = $"ovd-{agentId:N}"[..16];
                db.Agents.Add(new Agent
                {
                    Id = agentId.Value,
                    Name = name,
                    Slug = name,
                    WorkingDirectory = cwd,
                    Details = "CARD-0020 overdue-deadline test delegate.",
                    Status = AgentStatus.Running,
                    ModelLevel = AgentModelLevel.Frontier,
                    IsPoolDelegate = true,
                    PersistentSessionId = _sessionId.ToString("D"),
                    CreatedAt = dispatched,
                    UpdatedAt = dispatched,
                });
                _agents.Add(agentId.Value);
            }

            var id = Guid.NewGuid();
            db.AgentTasks.Add(new AgentTask
            {
                Id = id,
                RootTaskId = id,
                Title = title ?? "Overdue deadline test",
                Goal = "Run forever.",
                Role = AgentTaskRole.Code,
                ModelLevel = AgentModelLevel.Frontier,
                Workspace = WorkspaceMode.Shared,
                WorkingDirectory = cwd,
                AgentId = agentId,
                AgentSessionId = _sessionId,
                Status = status,
                Attempt = attempt,
                ReplyTo = replyToSession is null ? AgentTaskReplyTo.None : AgentTaskReplyTo.Session,
                ParentSessionId = replyToSession,
                CreatedAt = dispatched,
                DispatchedAt = dispatched,
            });
            await db.SaveChangesAsync();
            _tasks.Add(id);
            return id;
        }

        /// <param name="entries">Kind, text, and how many minutes ago the record is stamped.</param>
        public async Task SeedEntriesAsync(params (string Kind, string? Text, int MinutesAgo)[] entries)
        {
            await using var db = CreateContext();
            foreach (var (kind, text, minutesAgo) in entries)
            {
                var at = Origin.AddMinutes(-minutesAgo);
                db.TranscriptEntries.Add(new TranscriptEntry
                {
                    Id = Guid.NewGuid(),
                    AgentSessionId = _sessionId,
                    Sequence = ++_seq,
                    Kind = kind,
                    Uuid = $"overdue-{Guid.NewGuid():N}",
                    Role = kind == TranscriptKinds.UserPrompt ? "user" : "assistant",
                    Text = text,
                    Timestamp = at,
                    CreatedAt = at,
                    StopReason = kind == TranscriptKinds.TurnEnd ? "end_turn" : null,
                });
            }

            await db.SaveChangesAsync();
        }

        public async Task<SessionRunnerTranscriptDto> SnapshotAsync()
        {
            await using var db = CreateContext();
            return await ConfirmedTranscript.SnapshotAsync(db, SessionId);
        }

        /// <summary>CARD-0547: a hand-seeded type-34 row, production-shaped (64-hex digest, At = start).</summary>
        public async Task<(Guid Id, string Digest)> SeedCommitRecoveryObligationAsync(Guid taskId, int minutesAgo)
        {
            var id = Guid.NewGuid();
            var digest = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            await using var db = CreateContext();
            db.AgentTaskEvents.Add(new AgentTaskEvent
            {
                Id = id,
                AgentTaskId = taskId,
                Type = AgentTaskEventType.CommitRecoveryStarted,
                Detail = digest,
                At = DateTime.UtcNow.AddMinutes(-minutesAgo),
            });
            await db.SaveChangesAsync();
            return (id, digest);
        }

        public async Task SetCodexTokenCountAsync(int? minutesAgo, AgentKind kind = AgentKind.Codex)
        {
            await using var db = CreateContext();
            var session = await db.AgentSessions.SingleAsync(s => s.Id == _sessionId);
            session.AgentKind = kind;
            (await db.AgentTasks.SingleAsync(t => t.AgentSessionId == _sessionId)).AgentKind = kind;
            session.CodexTokenCountAt = minutesAgo is int ago ? Origin.AddMinutes(-ago) : null;
            await db.SaveChangesAsync();
        }

        public async Task SeedPendingBriefAsync(Guid taskId)
        {
            await using var db = CreateContext();
            db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(),
                AgentSessionId = _sessionId,
                Body = DelegationReportFormatter.TaskMarker(taskId) + "\n\nRun forever.",
                Status = QueuedMessageStatus.Pending,
                Sequence = 1,
                Origin = QueuedMessageOrigin.Delegation,
                CreatedAt = DateTime.UtcNow.AddMinutes(-1),
            });
            await db.SaveChangesAsync();
        }

        public async Task SeedApiErrorRecoveryAsync(bool resolved)
        {
            await using var db = CreateContext();
            db.ApiErrorRecoveries.Add(new ApiErrorRecovery
            {
                Id = Guid.NewGuid(),
                AgentSessionId = _sessionId,
                StubSequence = 1,
                Classification = ApiErrorClassification.Transient,
                DetectedAt = DateTime.UtcNow.AddMinutes(-30),
                AttemptCount = 1,
                NextAttemptAt = resolved ? null : DateTime.UtcNow.AddMinutes(30),
                ResolvedAt = resolved ? DateTime.UtcNow.AddMinutes(-1) : null,
                ResolvedReason = resolved ? ApiErrorRecoveryReasons.Superseded : null,
            });
            await db.SaveChangesAsync();
        }

        private static AgentSession NewSession(Guid id, DateTime at, string? cwd = null) => new()
        {
            Id = id,
            DefinitionName = "overdue-test",
            AgentKind = AgentKind.ClaudeCode,
            Status = SessionStatus.Running,
            Cwd = cwd ?? Path.GetTempPath(),
            Cols = 120,
            Rows = 30,
            CreatedAt = at,
            StartedAt = at,
            LastSeenAt = DateTime.UtcNow,
        };

        public async ValueTask DisposeAsync()
        {
            await using var db = CreateContext();
            await db.ApiErrorRecoveries.Where(r => _sessions.Contains(r.AgentSessionId)).ExecuteDeleteAsync();
            await db.TranscriptEntries.Where(e => _sessions.Contains(e.AgentSessionId)).ExecuteDeleteAsync();
            await db.SessionQueuedMessages.Where(m => _sessions.Contains(m.AgentSessionId)).ExecuteDeleteAsync();
            await db.AgentTaskLandNotifications.Where(n => _tasks.Contains(n.TaskId)).ExecuteDeleteAsync();
            await db.AgentTaskEvents.Where(e => _tasks.Contains(e.AgentTaskId)).ExecuteDeleteAsync();
            await db.AgentIncidents.Where(i => i.AgentId != null && _agents.Contains(i.AgentId.Value)).ExecuteDeleteAsync();
            // CARD-0353 S2 writes the boot-stall incident with a NULL AgentId for a pool delegate
            // (its Agent row is retired by the failure), and those rows are the repeat-hold
            // LEDGER — left behind they would make the next test in this class read as a repeat.
            await db.AgentIncidents.Where(i => i.SessionId != null && _sessions.Contains(i.SessionId.Value)).ExecuteDeleteAsync();
            await db.AgentTasks.Where(t => _tasks.Contains(t.Id)).ExecuteDeleteAsync();
            await db.AgentSessions.Where(s => _sessions.Contains(s.Id)).ExecuteDeleteAsync();
            await db.Agents.Where(a => _agents.Contains(a.Id)).ExecuteDeleteAsync();
        }
    }
}

/// <summary>
/// The one thing the sweep tests above cannot catch: the WIRING. <c>AgentSessionRuntime</c> is an
/// OPTIONAL constructor dependency — every harness that predates it still constructs the dispatcher
/// — so a missing registration in the real container would not throw. It would leave the two sweeps
/// that make irreversible decisions judging whatever happened to stream, forever, with no symptom
/// anywhere. That is exactly the CARD-0055 failure the pull exists to prevent.
///
/// <c>[NotInParallel]</c> is REQUIRED here, not stylistic: the session-shared
/// <see cref="AntiphonWebAppFactory"/> is a <c>WebApplicationFactory</c>, whose first-touch
/// <c>EnsureServer()</c> is not thread-safe. Every other consumer of the same shared instance
/// carries <c>[NotInParallel]</c>, so this class was the only one that could touch it
/// concurrently — and when it won that race the shared factory was left holding a TestServer
/// that had never been started, failing all 32 tests across the other six classes with
/// "The server has not been started or no web application was configured." while this one
/// passed. Any new class taking the shared factory must carry this attribute too.
/// </summary>
[Category("Integration")]
[NotInParallel]
[ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerTestSession)]
public class AgentTaskDispatcherWiringTests
{
    private readonly AntiphonWebAppFactory _factory;

    public AgentTaskDispatcherWiringTests(AntiphonWebAppFactory factory) => _factory = factory;

    [Test]
    public void the_real_container_gives_the_dispatcher_a_live_transcript_pull()
    {
        using var scope = _factory.Services.CreateScope();

        scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>()
            .TranscriptPullArmed
            .ShouldBeTrue("AgentSessionRuntime must reach the dispatcher, not default to null");
    }
}
