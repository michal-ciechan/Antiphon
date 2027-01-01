using Antiphon.Server.Application.Dtos;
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
/// CARD-0153 S1 fingerprint and clock cases over the in-memory <see cref="ITaskProgressStore"/> (CARD-1729 Phase 9).
/// The Working read is scripted here; the cases that depend on the shared Working rule (idle tails, the historical
/// escalation shape) and the deadline pairing stay on PostgreSQL in <c>TaskProgressPolicyTests</c>.
/// </summary>
[Category("Unit")]
public sealed class TaskProgressPolicyUnitTests
{
    [Test]
    public async Task The_loop_shape_is_a_stall()
    {
        // The 2026-08-23 shape: 14 rows in 40 min alternating the same Read / the same result /
        // a fresh Think. This is the test that would have been red that morning.
        var scenario = new Scenario();
        var task = scenario.SeedTask(dispatchedMinutesAgo: 50);
        scenario.SeedLoop(rows: 14, spanMinutes: 40);

        var verdict = await scenario.EvaluateAsync(task);

        verdict.ShouldNotBeNull();
        verdict.DistinctFingerprints.ShouldBe(2);
        verdict.RowCount.ShouldBe(14);
        verdict.StalledFor.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMinutes(30));
        verdict.LastNovelKind.ShouldBe(TranscriptKinds.ToolResult);
        verdict.FailureReason.ShouldContain("rows=14");
        verdict.FailureReason.ShouldContain("distinct=2");
    }

    [Test]
    public async Task Distinct_tool_calls_are_progress_however_repetitive_the_tool_is()
    {
        var scenario = new Scenario();
        var task = scenario.SeedTask(dispatchedMinutesAgo: 50);
        for (var i = 0; i < 14; i++)
        {
            scenario.SeedEntries(
                (TranscriptKinds.ToolCall, "Edit", $"{{\"path\":\"f{i}.cs\",\"old\":\"a\",\"new\":\"b{i}\"}}", null, 40 - i));
        }

        (await scenario.EvaluateAsync(task)).ShouldBeNull();
    }

    [Test]
    public async Task Thinking_never_counts_as_progress()
    {
        var scenario = new Scenario();
        var task = scenario.SeedTask(dispatchedMinutesAgo: 50);
        for (var i = 0; i < 20; i++)
        {
            scenario.SeedEntries(
                (TranscriptKinds.Thinking, null, null, $"thinking thoughts number {i} are unique", 40 - i));
        }

        var verdict = await scenario.EvaluateAsync(task);
        verdict.ShouldNotBeNull("row count satisfies the gate; none of them is progress-bearing");
        verdict.DistinctFingerprints.ShouldBe(0);
        verdict.LastNovelKind.ShouldBeNull();
    }

    [Test]
    public async Task A_user_prompt_resets_the_clock()
    {
        var scenario = new Scenario();
        var task = scenario.SeedTask(dispatchedMinutesAgo: 50);
        scenario.SeedLoop(rows: 14, spanMinutes: 40);
        scenario.SeedEntries(
            (TranscriptKinds.UserPrompt, null, null, "continue", 5));

        (await scenario.EvaluateAsync(task)).ShouldBeNull();
    }

    /// <summary>
    /// CARD-1118. A caller that already knows the session is idle must not be overruled by a
    /// second working read. A caller that already knows it is working still gets the stall.
    /// </summary>
    [Test]
    public async Task A_pre_read_working_flag_is_honoured()
    {
        var scenario = new Scenario();
        var task = scenario.SeedTask(dispatchedMinutesAgo: 50);
        scenario.SeedLoop(rows: 14, spanMinutes: 40);

        (await scenario.EvaluateAsync(task, knownWorking: false)).ShouldBeNull(
            "the pre-read said idle; a second query must not revive the stall");

        var stalled = await scenario.EvaluateAsync(task, knownWorking: true);
        stalled.ShouldNotBeNull("the pre-read said working, and the loop is otherwise a stall");
        stalled.Summary.ShouldContain("no workspace arm");
        scenario.Store.WorkingReads.ShouldBe(0, "a pre-read flag replaces the Working read");
    }

    [Test]
    public async Task Warm_pool_tail_is_not_this_task()
    {
        var scenario = new Scenario();
        var task = scenario.SeedTask(dispatchedMinutesAgo: 40);
        scenario.SeedLoop(rows: 14, spanMinutes: 40, endMinutesAgo: 41);

        (await scenario.EvaluateAsync(task)).ShouldBeNull(
            "rows before DispatchedAt are the previous occupant's; this task has none of its own");
    }

    [Test]
    public async Task Timestamp_tie_break_matches_LoadLastEntryAsync()
    {
        // Highest Sequence is a backfilled OLD row (CARD-0055 0.27% shape). Time order sees the
        // first occurrence at T-40 and stalls; sequence order would see the first at T-5 and
        // withhold.
        var scenario = new Scenario();
        var task = scenario.SeedTask(dispatchedMinutesAgo: 50);
        var now = DateTime.UtcNow;
        for (var i = 0; i < 8; i++)
        {
            scenario.SeedEntryAt(
                TranscriptKinds.ToolCall, "Read", "{\"path\":\"loop.cs\"}", null,
                at: now.AddMinutes(-(5 - i * 0.4)), sequence: i + 1);
        }
        scenario.SeedEntryAt(
            TranscriptKinds.ToolCall, "Read", "{\"path\":\"loop.cs\"}", null,
            at: now.AddMinutes(-40), sequence: 99);

        var verdict = await scenario.EvaluateAsync(task);
        verdict.ShouldNotBeNull("the first occurrence is 40 minutes old by Timestamp, not by Sequence");
        verdict.StalledFor.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMinutes(30));
    }

    [Test]
    public void Shipped_defaults_are_the_measured_ones()
    {
        var stall = new DelegationSettings().StallDetection;
        stall.Enabled.ShouldBeTrue();
        stall.StallMinutes.ShouldBe(30);
        stall.LookBackMinutes.ShouldBe(45);
        stall.MinRowsInWindow.ShouldBe(6);
        stall.EscalateToErrorAfterMinutes.ShouldBe(90);
    }

    [Test]
    [Arguments(10, null, 0)]
    [Arguments(null, 10, 0)]
    [Arguments(45, 45, 1)]
    [Arguments(null, null, 1)]
    public async Task A_recent_file_or_commit_answers_without_the_transcript(
        int? fileMinutesAgo, int? commitMinutesAgo, int transcriptReads)
    {
        var scenario = new Scenario();
        var task = scenario.SeedTask(dispatchedMinutesAgo: 50);
        scenario.SeedLoop(rows: 14, spanMinutes: 40);

        var verdict = await scenario.EvaluateAsync(task, workspace: new WorkspaceProgressArm(
            true, Ago(fileMinutesAgo), Ago(commitMinutesAgo), SharedCheckout: false));

        (verdict is null).ShouldBe(transcriptReads == 0);
        scenario.Store.TranscriptReads.ShouldBe(transcriptReads);

        static DateTime? Ago(int? minutes) => minutes is int m ? DateTime.UtcNow.AddMinutes(-m) : null;
    }

    private sealed class Scenario
    {
        private long _seq;

        public InMemoryTaskProgressStore Store { get; } = new();

        public AgentTask SeedTask(int dispatchedMinutesAgo)
        {
            var dispatched = DateTime.UtcNow.AddMinutes(-dispatchedMinutesAgo);
            var id = Guid.NewGuid();
            return new AgentTask
            {
                Id = id, RootTaskId = id, Role = AgentTaskRole.Code, AgentSessionId = Guid.NewGuid(),
                Status = AgentTaskStatus.Working, CreatedAt = dispatched, DispatchedAt = dispatched,
            };
        }

        public void SeedLoop(int rows, int spanMinutes, int endMinutesAgo = 2)
        {
            var startMinutesAgo = endMinutesAgo + spanMinutes;
            var step = spanMinutes / Math.Max(rows - 1, 1.0);
            for (var i = 0; i < rows; i++)
            {
                var ago = startMinutesAgo - (int)Math.Round(i * step);
                var kind = i % 3 == 0 ? TranscriptKinds.ToolCall
                    : i % 3 == 1 ? TranscriptKinds.ToolResult
                    : TranscriptKinds.Thinking;
                SeedEntries(kind switch
                {
                    TranscriptKinds.ToolCall => (kind, "Read", "{\"path\":\"src/loop.cs\"}", null, ago),
                    TranscriptKinds.ToolResult => (kind, null, null, "file contents of loop.cs", ago),
                    _ => (kind, null, null, $"thinking pass {i}", ago),
                });
            }
        }

        public void SeedEntries(
            params (string Kind, string? ToolName, string? ToolInput, string? Text, int MinutesAgo)[] entries)
        {
            foreach (var (kind, toolName, toolInput, text, minutesAgo) in entries)
                Store.Rows.Add(new(++_seq, kind, toolName, toolInput, text, DateTime.UtcNow.AddMinutes(-minutesAgo)));
        }

        public void SeedEntryAt(
            string kind, string? toolName, string? toolInput, string? text, DateTime at, long sequence)
        {
            Store.Rows.Add(new(sequence, kind, toolName, toolInput, text, at));
            if (sequence > _seq) _seq = sequence;
        }

        public Task<TaskProgressPolicy.Verdict?> EvaluateAsync(
            AgentTask task, DelegationSettings? settings = null, bool? knownWorking = null,
            WorkspaceProgressArm? workspace = null) =>
            TaskProgressPolicy.EvaluateAsync(
                Store, task, DateTime.UtcNow, settings ?? new DelegationSettings(), CancellationToken.None,
                workspace, knownWorking);
    }
}
