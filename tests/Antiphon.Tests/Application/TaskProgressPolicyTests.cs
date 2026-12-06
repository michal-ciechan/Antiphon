using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0153 S1 — the shared progress policy, tested on its own because both callers act on it:
/// the dispatcher's sweep RAISES on a verdict and the attention projection lists one. A
/// disagreement between the two would have no single place to fix.
///
/// <para>Every assertion is scoped to the session this test seeded (the shared-Postgres rule),
/// and the policy only ever reads rows for one session id, so no test here needs the sweep
/// suites' <c>NotInParallel</c>.</para>
/// </summary>
[Category("Integration")]
public class TaskProgressPolicyTests
{
    // The fingerprint and clock cases that do not depend on the shared Working rule run over the
    // in-memory store in TaskProgressPolicyUnitTests (CARD-1729 Phase 9).

    [Test]
    public async Task A_slow_single_tool_call_is_not_a_stall()
    {
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(dispatchedMinutesAgo: 40);
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.ToolCall, "Read", "{\"path\":\"slow.cs\"}", null, 35));

        var stall = await scenario.EvaluateAsync(task);
        stall.ShouldBeNull("MinRowsInWindow is 6; one ToolCall is a slow tool, not a loop");

        var deadline = await scenario.EvaluateDeadlineAsync(task, new DelegationSettings
        {
            LocalExecutionDeadlineMinutes = 20,
            ModelWaitDeadlineMinutes = 0,
            DefaultTimeoutMinutes = 240,
        });
        deadline.ShouldNotBeNull();
        deadline.Kind.ShouldBe(TaskDeadlinePolicy.DeadlineKind.LocalExecution);
        deadline.Breached.ShouldBeTrue("the phase deadline owns 'nothing landed'");
    }

    [Test]
    public async Task Idle_is_out_of_scope()
    {
        await using var scenario = new Scenario();
        var task = await scenario.SeedTaskAsync(dispatchedMinutesAgo: 50);
        await scenario.SeedLoopAsync(rows: 14, spanMinutes: 40);
        await scenario.SeedEntriesAsync(
            (TranscriptKinds.TurnEnd, null, null, null, 3),
            (TranscriptKinds.UserPrompt, null, null,
                $"{TranscriptKinds.LocalCommandStdoutPrefix}status</local-command-stdout>", 1));

        (await scenario.EvaluateAsync(task)).ShouldBeNull(
            "IsWorkingAsync is the shared one: a <local-command-stdout> tail is not activity");
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions()))
        {
            (await SessionMessageQueueService.IsWorkingAsync(
                    db, scenario.SessionId, CancellationToken.None))
                .ShouldBeFalse("a naive last-kind rule would mis-read the local-command as working");
        }
    }

    /// <summary>
    /// CARD-0158 V3 — the investigation's central negative finding as executable documentation.
    /// Re-keying AutoEscalateStalledAsync onto TaskProgressPolicy would have made the only two
    /// historical escalations (both idle-after-TurnEnd, working=false) impossible. Anyone
    /// proposing that re-key trips over this comment first.
    /// </summary>
    [Test]
    public async Task The_fingerprint_detector_declines_the_2026_08_11_shape_by_design()
    {
        var (task, _) = await EscalateClockHistoricalFixture.Seed_9775fe45Async(
            status: AgentTaskStatus.Working);

        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        var verdict = await TaskProgressPolicy.EvaluateAsync(
            new TaskProgressStore(db), task, DateTime.UtcNow, new DelegationSettings(), CancellationToken.None);

        verdict.ShouldBeNull(
            "working=false after TurnEnd: the fingerprint detector declines idle-after-done by design");
        await EscalateClockHistoricalFixture.RetireAsync(task.Id);
    }

    private sealed class Scenario : IAsyncDisposable
    {
        private readonly Guid _sessionId = Guid.NewGuid();
        private readonly List<Guid> _tasks = [];
        private long _seq;

        public Guid SessionId => _sessionId;

        public async Task<AgentTask> SeedTaskAsync(
            int dispatchedMinutesAgo, AgentTaskRole role = AgentTaskRole.Code)
        {
            var dispatched = DateTime.UtcNow.AddMinutes(-dispatchedMinutesAgo);
            await using var db = CreateContext();
            if (!await db.AgentSessions.AnyAsync(s => s.Id == _sessionId))
            {
                db.AgentSessions.Add(new AgentSession
                {
                    Id = _sessionId,
                    DefinitionName = "progress-policy-test",
                    AgentKind = AgentKind.ClaudeCode,
                    Status = SessionStatus.Running,
                    Cwd = Path.GetTempPath(),
                    Cols = 120,
                    Rows = 30,
                    CreatedAt = dispatched,
                    StartedAt = dispatched,
                    LastSeenAt = DateTime.UtcNow,
                });
            }

            var id = Guid.NewGuid();
            var task = new AgentTask
            {
                Id = id,
                RootTaskId = id,
                Title = "progress policy test",
                Goal = "loop or work",
                Role = role,
                ModelLevel = AgentModelLevel.Frontier,
                Workspace = WorkspaceMode.Shared,
                WorkingDirectory = Path.GetTempPath(),
                AgentSessionId = _sessionId,
                Status = AgentTaskStatus.Working,
                CreatedAt = dispatched,
                DispatchedAt = dispatched,
            };
            db.AgentTasks.Add(task);
            await db.SaveChangesAsync();
            _tasks.Add(id);
            return task;
        }

        public async Task SeedLoopAsync(int rows, int spanMinutes, int endMinutesAgo = 2)
        {
            var startMinutesAgo = endMinutesAgo + spanMinutes;
            var step = spanMinutes / Math.Max(rows - 1, 1.0);
            for (var i = 0; i < rows; i++)
            {
                var ago = startMinutesAgo - (int)Math.Round(i * step);
                var kind = i % 3 == 0 ? TranscriptKinds.ToolCall
                    : i % 3 == 1 ? TranscriptKinds.ToolResult
                    : TranscriptKinds.Thinking;
                await SeedEntriesAsync(kind switch
                {
                    TranscriptKinds.ToolCall => (kind, "Read", "{\"path\":\"src/loop.cs\"}", null, ago),
                    TranscriptKinds.ToolResult => (kind, null, null, "file contents of loop.cs", ago),
                    _ => (kind, null, null, $"thinking pass {i}", ago),
                });
            }
        }

        public async Task SeedEntriesAsync(
            params (string Kind, string? ToolName, string? ToolInput, string? Text, int MinutesAgo)[] entries)
        {
            await using var db = CreateContext();
            foreach (var (kind, toolName, toolInput, text, minutesAgo) in entries)
            {
                var at = DateTime.UtcNow.AddMinutes(-minutesAgo);
                db.TranscriptEntries.Add(Entry(kind, toolName, toolInput, text, at, ++_seq));
            }
            await db.SaveChangesAsync();
        }

        public async Task SeedEntryAtAsync(
            string kind, string? toolName, string? toolInput, string? text, DateTime at, long sequence)
        {
            await using var db = CreateContext();
            db.TranscriptEntries.Add(Entry(kind, toolName, toolInput, text, at, sequence));
            if (sequence > _seq) _seq = sequence;
            await db.SaveChangesAsync();
        }

        public async Task<TaskProgressPolicy.Verdict?> EvaluateAsync(
            AgentTask task, DelegationSettings? settings = null, bool? knownWorking = null)
        {
            await using var db = CreateContext();
            return await TaskProgressPolicy.EvaluateAsync(
                new TaskProgressStore(db), task, DateTime.UtcNow, settings ?? new DelegationSettings(), CancellationToken.None,
                knownWorking: knownWorking);
        }

        public async Task<TaskDeadlinePolicy.Verdict?> EvaluateDeadlineAsync(
            AgentTask task, DelegationSettings settings)
        {
            await using var db = CreateContext();
            return await TaskDeadlinePolicy.EvaluateAsync(
                new TaskDeadlineStore(db), task, DateTime.UtcNow, settings, CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            await using var db = CreateContext();
            await db.TranscriptEntries.Where(e => e.AgentSessionId == _sessionId).ExecuteDeleteAsync();
            await db.AgentTasks.Where(t => _tasks.Contains(t.Id)).ExecuteDeleteAsync();
            await db.AgentSessions.Where(s => s.Id == _sessionId).ExecuteDeleteAsync();
        }

        private TranscriptEntry Entry(
            string kind, string? toolName, string? toolInput, string? text, DateTime at, long sequence) => new()
        {
            Id = Guid.NewGuid(),
            AgentSessionId = _sessionId,
            Sequence = sequence,
            Kind = kind,
            Uuid = $"progress-{Guid.NewGuid():N}",
            Role = kind == TranscriptKinds.UserPrompt ? "user" : "assistant",
            Text = text,
            ToolName = toolName,
            ToolInput = toolInput,
            Timestamp = at,
            CreatedAt = at,
            StopReason = kind == TranscriptKinds.TurnEnd ? "end_turn" : null,
        };

        private static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());
    }
}
