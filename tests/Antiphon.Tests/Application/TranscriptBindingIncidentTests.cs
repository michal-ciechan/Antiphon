using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Server half of CARD-0006: what the operator actually sees when the runner refuses to bind a
/// transcript. The refusal itself is the safe outcome (the alternative bound an agent to the human
/// operator's own Claude conversation on 2026-08-09), but a session with no transcript ingests
/// nothing, reads permanently idle, and cannot dispatch channel replies — so it has to surface as
/// an incident rather than one WRN line in the runner log.
///
/// Every assertion is scoped to the row this test created (CLAUDE.md: the integration suite shares
/// one Postgres, so an unscoped count also asserts "no other test has data right now").
///
/// <para>CARD-1729 Phase 9: the severity, escalation, claim-revoked and unowned-session decisions run over
/// in-memory ports in <see cref="TranscriptBindingIncidentServiceUnitTests"/>. What stays here needs Postgres: the
/// end-to-end incident and supervisor alert rows, the owner lookup through delegate task rows (and its dangling
/// agent filter), and the backstop's naming of a real database error.</para>
/// </summary>
[Category("Integration")]
[NotInParallel("TranscriptBindingIncidents")]
public class TranscriptBindingIncidentTests
{
    [Test]
    public async Task Transcript_fault_event_creates_incident_and_alert()
    {
        await using var harness = await ClaudeDialogFixture.CreateBridgeAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = false,
            ConfigureServices = s => s.AddSingleton<TranscriptBindingIncidentService>(),
        });

        await harness.Provider.GetRequiredService<TranscriptBindingIncidentService>()
            .OnTranscriptFaultAsync(
                new SessionRunnerTranscriptFaultEvent(
                    harness.SessionId,
                    TranscriptFaultKinds.AdoptionRefused,
                    "no prompt in it matches input delivered to this session",
                    CandidatePath: @"C:\Users\someone\.claude\projects\C--src-Antiphon\37512455.jsonl"),
                CancellationToken.None);

        await using var db = BridgeQueueHarness.CreateContext();
        var incident = await db.AgentIncidents.SingleAsync(
            i => i.AgentId == harness.AgentId && i.Kind == AgentIncidentKind.TranscriptBindFailed);
        incident.Severity.ShouldBe(AlertSeverity.Warning, "no channel binding — degraded, not urgent");
        incident.SessionId.ShouldBe(harness.SessionId);
        incident.FailureReason.ShouldBe(TranscriptFaultKinds.AdoptionRefused);
        incident.Message.ShouldContain("37512455.jsonl", customMessage: "the refused candidate must be named");

        // Incidents are the supervisor's alerts 1:1, deduped per agent+kind.
        var alert = await db.Alerts.SingleAsync(
            a => a.AgentId == harness.AgentId
                && a.DedupKey == $"supervisor:{AgentIncidentKind.TranscriptBindFailed}:{harness.AgentId}");
        alert.Severity.ShouldBe(AlertSeverity.Warning);
    }

    /// <summary>
    /// Pins the §6 decision so nobody "fixes" it later: a session with NO transcript reads IDLE, not
    /// working. The launch flow depends on it — the boot prompt and launch note are enqueued
    /// <c>WhenIdle</c> BEFORE any transcript exists, so "no transcript ⇒ working" would deadlock
    /// every fresh launch, and a transcript-less session would never receive anything at all.
    /// </summary>
    [Test]
    public async Task Empty_transcript_still_reads_idle()
    {
        await using var harness = await ClaudeDialogFixture.CreateBridgeAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = false,
        });

        await using var db = BridgeQueueHarness.CreateContext();
        (await db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == harness.SessionId))
            .ShouldBeFalse("precondition: this session has ingested nothing");

        (await SessionMessageQueueService.IsWorkingAsync(db, harness.SessionId, CancellationToken.None))
            .ShouldBeFalse("no transcript must read idle, or every WhenIdle delivery strands");
    }

    /// <summary>
    /// CARD-0073 S1: a delegate task session has no Agents.PersistentSessionId pointing at it —
    /// the owner is on the task row. Dropping that lookup silenced every bind/fault outcome for
    /// the population the card measured (57 discovery binds, 5 incidents).
    /// </summary>
    [Test]
    public async Task Delegate_task_session_fault_records_incident_on_the_task_agent()
    {
        await using var harness = await ClaudeDialogFixture.CreateBridgeAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = false,
            ConfigureServices = s => s.AddSingleton<TranscriptBindingIncidentService>(),
        });

        var delegateSessionId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        await using (var db = BridgeQueueHarness.CreateContext())
        {
            var now = DateTime.UtcNow;
            db.AgentSessions.Add(new AgentSession
            {
                Id = delegateSessionId,
                DefinitionName = "fake",
                AgentKind = AgentKind.ClaudeCode,
                Status = SessionStatus.Running,
                Cwd = Path.Combine(harness.TempRoot, "delegate-cwd"),
                Cols = 120,
                Rows = 30,
                CreatedAt = now,
                StartedAt = now,
                LastSeenAt = now,
            });
            db.AgentTasks.Add(new AgentTask
            {
                Id = taskId,
                RootTaskId = taskId,
                Title = "delegate owner drop",
                Goal = "delegate owner drop",
                WorkingDirectory = Path.Combine(harness.TempRoot, "delegate-cwd"),
                AgentId = harness.AgentId,
                AgentSessionId = delegateSessionId,
                AgentName = "task-delegate",
                Status = AgentTaskStatus.Dispatched,
                Ephemeral = true,
                CreatedAt = now,
                DispatchedAt = now,
            });
            await db.SaveChangesAsync();
        }

        try
        {
            await harness.Provider.GetRequiredService<TranscriptBindingIncidentService>()
                .OnTranscriptFaultAsync(
                    new SessionRunnerTranscriptFaultEvent(
                        delegateSessionId,
                        TranscriptFaultKinds.TranscriptMissing,
                        "No cwd-matching transcript candidates after 60s (0 file(s) under the transcript root, 0 cwd-matched, 0 refused).",
                        CandidatePath: null),
                    CancellationToken.None);

            await using var db = BridgeQueueHarness.CreateContext();
            var incident = await db.AgentIncidents.SingleAsync(
                i => i.AgentId == harness.AgentId
                    && i.SessionId == delegateSessionId
                    && i.Kind == AgentIncidentKind.TranscriptBindFailed);
            incident.FailureReason.ShouldBe(TranscriptFaultKinds.TranscriptMissing);
            incident.Message.ShouldContain("0 cwd-matched");
        }
        finally
        {
            await using var cleanup = BridgeQueueHarness.CreateContext();
            await cleanup.AgentTasks.Where(t => t.Id == taskId).ExecuteDeleteAsync();
        }
    }

    [Test]
    public async Task Delegate_task_session_heuristic_bind_records_incident_on_the_task_agent()
    {
        await using var harness = await ClaudeDialogFixture.CreateBridgeAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = false,
            ConfigureServices = s => s.AddSingleton<TranscriptBindingIncidentService>(),
        });

        var delegateSessionId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        await using (var db = BridgeQueueHarness.CreateContext())
        {
            var now = DateTime.UtcNow;
            db.AgentSessions.Add(new AgentSession
            {
                Id = delegateSessionId,
                DefinitionName = "fake",
                AgentKind = AgentKind.ClaudeCode,
                Status = SessionStatus.Running,
                Cwd = Path.Combine(harness.TempRoot, "delegate-bind-cwd"),
                Cols = 120,
                Rows = 30,
                CreatedAt = now,
                StartedAt = now,
                LastSeenAt = now,
            });
            db.AgentTasks.Add(new AgentTask
            {
                Id = taskId,
                RootTaskId = taskId,
                Title = "delegate bind owner",
                Goal = "delegate bind owner",
                WorkingDirectory = Path.Combine(harness.TempRoot, "delegate-bind-cwd"),
                AgentId = harness.AgentId,
                AgentSessionId = delegateSessionId,
                AgentName = "task-delegate",
                Status = AgentTaskStatus.Dispatched,
                Ephemeral = true,
                CreatedAt = now,
                DispatchedAt = now,
            });
            await db.SaveChangesAsync();
        }

        try
        {
            await harness.Provider.GetRequiredService<TranscriptBindingIncidentService>()
                .OnHeuristicBindAsync(
                    new SessionRunnerTranscriptBoundEvent(
                        delegateSessionId,
                        @"C:\Users\lndco\.claude\projects\C--tmp-worktree\deadbeef.jsonl",
                        TranscriptBindMethods.Discovery),
                    CancellationToken.None);

            await using var db = BridgeQueueHarness.CreateContext();
            var incident = await db.AgentIncidents.SingleAsync(
                i => i.AgentId == harness.AgentId
                    && i.SessionId == delegateSessionId
                    && i.Kind == AgentIncidentKind.TranscriptBoundByDiscovery);
            incident.Severity.ShouldBe(AlertSeverity.Info);
            incident.Message.ShouldContain(TranscriptBindMethods.Discovery);
        }
        finally
        {
            await using var cleanup = BridgeQueueHarness.CreateContext();
            await cleanup.AgentTasks.Where(t => t.Id == taskId).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// CARD-0195. A settled delegate task keeps its <c>AgentId</c> after the agent row is deleted —
    /// <c>AgentTasks.AgentId</c> has no foreign key, deliberately, so retiring an agent does not
    /// cascade the delegation history away. Measured 2026-08-25: 447 of the 539 task rows carrying
    /// an <c>AgentId</c> pointed at an agent that no longer existed, so this is the ordinary end
    /// state, not a race.
    ///
    /// <para>The old lookup handed that dead id back, the insert died 23503 on
    /// <c>FK_AgentIncidents_Agents_AgentId</c>, and the catch logged "Recording a transcript fault
    /// for session X failed" with no cause and no surface — seven times across two days, the last
    /// of them the CARD-0194 casualty (session <c>8be1afc5</c>). The fault is real either way, so
    /// it must degrade to the unowned branch's standalone alert rather than vanish.</para>
    /// </summary>
    [Test]
    public async Task Fault_for_a_task_whose_agent_row_is_gone_alerts_instead_of_swallowing_a_foreign_key_error()
    {
        var logs = new List<string>();
        await using var harness = await ClaudeDialogFixture.CreateBridgeAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = false,
            ConfigureServices = s =>
            {
                s.AddSingleton<TranscriptBindingIncidentService>();
                s.AddSingleton<ILogger<TranscriptBindingIncidentService>>(new ListLogger<TranscriptBindingIncidentService>(logs));
            },
        });

        var delegateSessionId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var deletedAgentId = Guid.NewGuid(); // never inserted: the reaped delegate agent
        await using (var db = BridgeQueueHarness.CreateContext())
        {
            var now = DateTime.UtcNow;
            db.AgentSessions.Add(new AgentSession
            {
                Id = delegateSessionId,
                DefinitionName = "fake",
                AgentKind = AgentKind.Codex,
                Status = SessionStatus.Running,
                Cwd = Path.Combine(harness.TempRoot, "reaped-cwd"),
                Cols = 120,
                Rows = 30,
                CreatedAt = now,
                StartedAt = now,
                LastSeenAt = now,
            });
            db.AgentTasks.Add(new AgentTask
            {
                Id = taskId,
                RootTaskId = taskId,
                Title = "reaped delegate",
                Goal = "reaped delegate",
                WorkingDirectory = Path.Combine(harness.TempRoot, "reaped-cwd"),
                AgentId = deletedAgentId,
                AgentSessionId = delegateSessionId,
                AgentName = "task-delegate",
                Status = AgentTaskStatus.Failed,
                Ephemeral = true,
                CreatedAt = now,
                DispatchedAt = now,
            });
            await db.SaveChangesAsync();
        }

        try
        {
            await harness.Provider.GetRequiredService<TranscriptBindingIncidentService>()
                .OnTranscriptFaultAsync(
                    new SessionRunnerTranscriptFaultEvent(
                        delegateSessionId,
                        TranscriptFaultKinds.TranscriptMissing,
                        "the child exited without ever producing a Codex rollout we could identify",
                        CandidatePath: null),
                    CancellationToken.None);

            await using var db = BridgeQueueHarness.CreateContext();
            (await db.AgentIncidents.AnyAsync(i => i.SessionId == delegateSessionId))
                .ShouldBeFalse("there is no agent row left to hang an incident on");

            logs.ShouldNotContain(
                l => l.Contains("Recording a transcript fault", StringComparison.Ordinal),
                "the dead id must never reach SaveChanges, so nothing should have been caught");

            var alert = await db.Alerts.SingleAsync(
                a => a.DedupKey == TranscriptBindingIncidentService.UnownedFaultDedupKey(delegateSessionId));
            alert.Severity.ShouldBe(AlertSeverity.Warning);
            alert.SessionId.ShouldBe(delegateSessionId);
            alert.AgentId.ShouldBeNull();
        }
        finally
        {
            await using var cleanup = BridgeQueueHarness.CreateContext();
            await cleanup.AgentTasks.Where(t => t.Id == taskId).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// CARD-0195, the backstop half: whatever else ever breaks the write, the log must name what
    /// the database said (AGENTS.md: "never report a DB failure without the DB's own message") and
    /// the fault must still reach a surface.
    ///
    /// <para>Still forced with an over-length message, because that fails deterministically on a
    /// real Postgres without needing the FK shape the fix above removed — but forced BELOW the
    /// service now. CARD-0205 clips <c>Message</c> on the way in, so an over-length detail no
    /// longer breaks this write at all (which is the point of that card); the interceptor
    /// re-inflates the row in the instant before Postgres sees it, so the error the backstop has
    /// to describe is still a real 22001 from the database rather than a synthetic one.</para>
    /// </summary>
    [Test]
    public async Task A_fault_whose_incident_cannot_be_written_names_the_database_error_and_still_alerts()
    {
        var logs = new List<string>();
        await using var harness = await ClaudeDialogFixture.CreateBridgeAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = false,
            ConfigureServices = s =>
            {
                s.AddSingleton<TranscriptBindingIncidentService>();
                s.AddSingleton<ILogger<TranscriptBindingIncidentService>>(new ListLogger<TranscriptBindingIncidentService>(logs));
            },
            ConfigureDbContext = o => o.AddInterceptors(new UnwritableIncidentInterceptor()),
        });

        await harness.Provider.GetRequiredService<TranscriptBindingIncidentService>()
            .OnTranscriptFaultAsync(
                new SessionRunnerTranscriptFaultEvent(
                    harness.SessionId,
                    TranscriptFaultKinds.TranscriptMissing,
                    "the transcript this session should have been reading is not there",
                    CandidatePath: null),
                CancellationToken.None);

        await using var db = BridgeQueueHarness.CreateContext();
        (await db.AgentIncidents.AnyAsync(
            i => i.AgentId == harness.AgentId && i.Kind == AgentIncidentKind.TranscriptBindFailed))
            .ShouldBeFalse("the row is what failed to write");

        logs.ShouldContain(
            l => l.Contains("[Error]", StringComparison.Ordinal)
                && l.Contains(harness.SessionId.ToString("D"), StringComparison.OrdinalIgnoreCase)
                && l.Contains("22001", StringComparison.Ordinal),
            customMessage: "the log must carry Postgres's own error, not just \"failed\". Saw:\n"
                + string.Join('\n', logs));

        var alert = await db.Alerts.SingleAsync(
            a => a.DedupKey == TranscriptBindingIncidentService.WriteFailureDedupKey(harness.SessionId));
        alert.SessionId.ShouldBe(harness.SessionId);
        alert.AgentId.ShouldBeNull();
    }

    /// <summary>
    /// Makes an <see cref="AgentIncident"/> insert unwritable at the last possible moment, past
    /// every clip the application does, so the failure the backstop reports is Postgres's own.
    /// </summary>
    private sealed class UnwritableIncidentInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            foreach (var entry in eventData.Context!.ChangeTracker.Entries<AgentIncident>()
                         .Where(e => e.State == EntityState.Added))
            {
                entry.Entity.Message = new string('x', AgentIncident.MessageMaxLength + 1_000);
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class ListLogger<T>(List<string> sink) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (sink)
                sink.Add($"[{logLevel}] {formatter(state, exception)}");
        }
    }
}
