using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0020 S2/S3 ceiling, phase-classification and Codex heartbeat cases over the scripted
/// <see cref="ITaskDeadlineStore"/> (CARD-1729 Phase 9). The Working read, the boot predicate, housekeeping tails and
/// the last-entry tie-break stay on PostgreSQL in <see cref="TaskDeadlinePolicyTests"/>.
/// </summary>
[Category("Unit")]
public sealed class TaskDeadlinePolicyUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    // ---- the ceiling -----------------------------------------------------------------------------

    [Test]
    public async Task a_task_nowhere_near_a_limit_costs_one_comparison_and_returns_nothing()
    {
        // The cheap gate: 5 minutes in, no clock is within its preview fraction, so the policy must
        // not even look at the transcript. This is what keeps it off a 5 s tick's hot path.
        var (store, task) = Seed(dispatchedMinutesAgo: 5);

        (await EvaluateAsync(store, task)).ShouldBeNull();
        store.Reads.ShouldBe(0, "no transcript or session read past the Grok gate");
    }

    [Test]
    public async Task a_task_past_the_role_ceiling_is_breached_on_the_wall_clock()
    {
        var (store, task) = Seed(dispatchedMinutesAgo: 300);
        // Idle: a finished turn. Nothing phase-aware applies, so the ceiling is the only clock.
        store.LastEntry = Entry(TranscriptKinds.TurnEnd, 280);

        var verdict = await EvaluateAsync(store, task);

        verdict.ShouldNotBeNull();
        verdict.Kind.ShouldBe(TaskDeadlinePolicy.DeadlineKind.Ceiling);
        verdict.Breached.ShouldBeTrue();
        verdict.Limit.ShouldBe(TimeSpan.FromMinutes(240), "role Code ships the 240-minute ceiling");
        verdict.Summary.ShouldContain("240-minute ceiling for role Code", customMessage:
            "the reason must name the clock that fired without opening the session");
    }

    [Test]
    public async Task an_unarmed_ceiling_and_unarmed_phases_evaluate_nothing_at_all()
    {
        var (store, task) = Seed(dispatchedMinutesAgo: 5_000);
        store.LastEntry = Entry(TranscriptKinds.UserPrompt, 4_900);
        store.Working = true;

        var verdict = await EvaluateAsync(store, task, new DelegationSettings
        {
            DefaultTimeoutMinutes = 0,
            ModelWaitDeadlineMinutes = 0,
            LocalExecutionDeadlineMinutes = 0,
            // CARD-0353 S1 added a fourth limit, so "all off" now needs four zeros.
            BootModelWaitDeadlineMinutes = 0,
            RolePolicy = new(StringComparer.OrdinalIgnoreCase)
            {
                ["Code"] = new DelegationSettings.RolePolicyEntry { TimeoutMinutes = 0 },
            },
        });

        verdict.ShouldBeNull("0 is the documented off switch on every one of the four limits");
    }

    [Test]
    public async Task a_role_with_no_policy_entry_falls_back_to_the_default_ceiling()
    {
        // Custom and Check ship without a RolePolicy entry. Unconfigured is not unwatched.
        var (store, task) = Seed(dispatchedMinutesAgo: 300, role: AgentTaskRole.Custom);
        store.LastEntry = Entry(TranscriptKinds.TurnEnd, 280);

        var verdict = await EvaluateAsync(store, task);

        verdict.ShouldNotBeNull();
        verdict.Limit.ShouldBe(TimeSpan.FromMinutes(240), "DefaultTimeoutMinutes covers an unlisted role");
        verdict.Breached.ShouldBeTrue();
    }

    [Test]
    public void an_unclassified_tail_arms_no_phase_deadline_at_all()
    {
        // ClassifyPhase directly: TurnEnd, the boundaries and anything added to TranscriptKinds in
        // future fall through to a ZERO limit, which the caller reads as "no phase applies". A new
        // kind must be classified deliberately rather than inherit the tightest clock we have.
        var modelWait = TimeSpan.FromMinutes(20);
        var localExecution = TimeSpan.FromMinutes(90);

        foreach (var kind in new[]
        {
            TranscriptKinds.TurnEnd, TranscriptKinds.TurnTitle, TranscriptKinds.CompactBoundary,
            TranscriptKinds.SessionRestartBoundary, "SomethingAddedNextYear",
        })
        {
            var (phase, limit) = TaskDeadlinePolicy.ClassifyPhase(kind, modelWait, localExecution);
            phase.ShouldBe(TaskDeadlinePolicy.DeadlineKind.Ceiling, $"{kind} arms no phase clock");
            limit.ShouldBe(TimeSpan.Zero, $"{kind} arms no phase clock");
        }
    }

    // ---- the numbers themselves ------------------------------------------------------------------

    [Test]
    public void the_shipped_deadlines_are_the_measured_ones_and_the_ceiling_is_not_60()
    {
        var settings = new DelegationSettings();

        // 240 = ~3x the measured p99 of 88.6 minutes. Emphatically NOT the 60 this field declared
        // for a year while being read NOWHERE: 5 of 247 successful tasks (2.0%) ran past 60 minutes
        // and the longest Succeeded task ran 2 732, so giving the dead default teeth would have
        // killed real work on the day it shipped. This is the one decision on this card that a
        // future edit is most likely to make casually, so it is pinned.
        settings.RolePolicy["Code"].TimeoutMinutes.ShouldBe(240);
        settings.RolePolicy["Debug"].TimeoutMinutes.ShouldBe(240);
        settings.DefaultTimeoutMinutes.ShouldBe(
            240, "Custom and Check have no RolePolicy entry — unconfigured is not unwatched");

        // ~3x the measured maxima: 217 s for a first token after a prompt, 1 478 s after a tool
        // result, 5 311 s for a local tool. The card's own proposal of ~60 s sits between p95 (41 s)
        // and p99 (163 s) — roughly 1 turn in 25.
        settings.ModelWaitDeadlineMinutes.ShouldBe(20);
        settings.LocalExecutionDeadlineMinutes.ShouldBe(90);

        // And the preview band the attention row uses, which is what makes Overdue a warning a human
        // can still act on rather than a report of a task that has already been failed.
        TaskDeadlinePolicy.PreviewFraction.ShouldBe(0.8);
    }

    // ---- Codex token_count heartbeat -------------------------------------------------------------

    [Test]
    public async Task twenty_one_minutes_without_a_transcript_row_or_a_token_count_still_breaches_model_wait()
    {
        var (store, task) = Seed(dispatchedMinutesAgo: 30);
        store.LastEntry = Entry(TranscriptKinds.AssistantText, 21);
        store.Working = true;
        store.CodexTokenCountAt = Now.AddMinutes(-21);

        var verdict = await EvaluateAsync(store, task);

        verdict.ShouldNotBeNull();
        verdict.Kind.ShouldBe(TaskDeadlinePolicy.DeadlineKind.ModelWait);
        verdict.Breached.ShouldBeTrue();
        verdict.Limit.ShouldBe(TimeSpan.FromMinutes(20));
        verdict.Summary.ShouldContain("waiting on the model");
        verdict.Summary.ShouldContain("AssistantText");
    }

    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Grok)]
    public async Task a_session_without_a_token_count_still_breaches_model_wait_at_twenty_one_minutes(AgentKind kind)
    {
        // The policy never reads the session kind: a missing heartbeat is the same answer for every provider.
        var (store, task) = Seed(dispatchedMinutesAgo: 30);
        task.AgentKind = kind;
        store.LastEntry = Entry(TranscriptKinds.AssistantText, 21);
        store.Working = true;

        var verdict = await EvaluateAsync(store, task);

        verdict.ShouldNotBeNull();
        verdict.Kind.ShouldBe(TaskDeadlinePolicy.DeadlineKind.ModelWait);
        verdict.Breached.ShouldBeTrue();
        verdict.Limit.ShouldBe(TimeSpan.FromMinutes(20));
    }

    [Test]
    public async Task a_token_count_does_not_reset_the_local_tool_clock()
    {
        var (store, task) = Seed(dispatchedMinutesAgo: 100);
        store.LastEntry = Entry(TranscriptKinds.ToolCall, 100);
        store.Working = true;
        store.CodexTokenCountAt = Now.AddMinutes(-5);

        var verdict = await EvaluateAsync(store, task);

        verdict.ShouldNotBeNull();
        verdict.Kind.ShouldBe(TaskDeadlinePolicy.DeadlineKind.LocalExecution);
        verdict.Breached.ShouldBeTrue();
    }

    [Test]
    public async Task a_token_count_does_not_reset_the_role_ceiling()
    {
        var (store, task) = Seed(dispatchedMinutesAgo: 241);
        store.LastEntry = Entry(TranscriptKinds.TurnEnd, 1);
        store.CodexTokenCountAt = Now.AddMinutes(-1);

        var verdict = await EvaluateAsync(store, task);

        verdict.ShouldNotBeNull();
        verdict.Kind.ShouldBe(TaskDeadlinePolicy.DeadlineKind.Ceiling);
        verdict.Breached.ShouldBeTrue();
    }

    private static (InMemoryTaskDeadlineStore Store, AgentTask Task) Seed(
        int dispatchedMinutesAgo, AgentTaskRole role = AgentTaskRole.Code)
    {
        var dispatched = Now.AddMinutes(-dispatchedMinutesAgo);
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, Role = role, Status = AgentTaskStatus.Working,
            AgentSessionId = Guid.NewGuid(), CreatedAt = dispatched, DispatchedAt = dispatched,
        };
        return (new InMemoryTaskDeadlineStore { Launch = new(null, dispatched) }, task);
    }

    private static TaskDeadlineTranscriptEntry Entry(string kind, int minutesAgo) =>
        new(1, kind, Now.AddMinutes(-minutesAgo));

    private static Task<TaskDeadlinePolicy.Verdict?> EvaluateAsync(
        InMemoryTaskDeadlineStore store, AgentTask task, DelegationSettings? settings = null) =>
        TaskDeadlinePolicy.EvaluateAsync(store, task, Now, settings ?? new DelegationSettings(), CancellationToken.None);
}
