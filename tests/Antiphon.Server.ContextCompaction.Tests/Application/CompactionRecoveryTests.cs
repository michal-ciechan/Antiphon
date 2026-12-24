using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// PR 7 of the Telegram bot agents plan: a CompactBoundary transcript event produces an Info-level
/// ContextCompacted incident (timeline row, NO alert), a persisted watermark that survives the
/// tailer's replay-from-offset-0 behaviour AND incident pruning, and — only for agents with a
/// channel preamble — one verified recovery note. Driven through the REAL
/// AgentSessionRuntime.ObserveTranscriptAsync path (persist + lazy dispatch), not by calling the
/// service directly.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
public class CompactionRecoveryTests
{
    private static AppDbContext CreateContext() => BridgeQueueHarness.CreateContext();

    private static Task<BridgeQueueHarness> CreateHarnessAsync() =>
        ClaudeDialogFixture.CreateBridgeAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = true,
            ConfigureServices = services => services.AddSingleton<CompactionRecoveryService>(),
        });

    private static async Task SetPreambleAsync(BridgeQueueHarness h)
    {
        await using var db = CreateContext();
        await db.Agents.Where(a => a.Id == h.AgentId)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.SystemPromptAppend, "You are {agentName}."));
    }

    private static SessionRunnerTranscriptEvent Boundary(Guid sessionId, long sequence) =>
        Boundary(sessionId, sequence, "Context compacted (manual)");

    private static SessionRunnerTranscriptEvent Boundary(Guid sessionId, long sequence, string text) => new(
        sessionId, sequence, TranscriptKinds.CompactBoundary,
        Guid.NewGuid().ToString(), null, DateTimeOffset.UtcNow, null,
        text, null, null, null, null, null);

    private static async Task ObserveAsync(BridgeQueueHarness h, SessionRunnerTranscriptEvent boundary)
    {
        await h.Runtime.ObserveTranscriptAsync(boundary, CancellationToken.None);
        // Ingestion commits the action; the coordinator owns its deferred recovery effects.
        await h.Provider.GetRequiredService<SessionRuntimeActionCoordinator>()
            .DrainPageAsync(h.SessionId, CancellationToken.None);
    }

    [Test]
    public async Task Compact_boundary_records_info_incident_and_enqueues_one_recovery_note()
    {
        await using var h = await CreateHarnessAsync();
        await SetPreambleAsync(h);

        await ObserveAsync(h, Boundary(h.SessionId, 5));

        await using var db = CreateContext();
        var incident = await db.AgentIncidents.SingleAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.ContextCompacted);
        incident.Severity.ShouldBe(AlertSeverity.Info);

        // Idle session + the PR 6 exclusion → the WhenIdle note takes the idle fast-path,
        // delivered VERIFIED (composer echo + submit ack) right away.
        h.Adapter.SubmittedBodies.ShouldBe([ChannelPreamble.RecoveryNoteBody]);

        (await db.AgentSessions.SingleAsync(s => s.Id == h.SessionId))
            .CompactionRecoveryWatermark.ShouldBe(5);
    }

    [Test]
    public async Task Compaction_incident_does_not_raise_alert()
    {
        await using var h = await CreateHarnessAsync();
        await SetPreambleAsync(h);

        await ObserveAsync(h, Boundary(h.SessionId, 3));

        await using var db = CreateContext();
        (await db.AgentIncidents.AnyAsync(
            i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.ContextCompacted)).ShouldBeTrue();
        (await db.Alerts.AnyAsync(a => a.AgentId == h.AgentId))
            .ShouldBeFalse("compaction is normal operation — an incident row, never an alert");
    }

    [Test]
    public async Task Duplicate_boundary_events_are_deduped_after_simulated_replay()
    {
        await using var h = await CreateHarnessAsync();
        await SetPreambleAsync(h);

        await ObserveAsync(h, Boundary(h.SessionId, 7));
        h.Adapter.SubmittedBodies.Count.ShouldBe(1);

        // Prove the dedupe is independent of incident rows (PruneIncidentsAsync would delete them).
        await using (var db = CreateContext())
        {
            await db.AgentIncidents.Where(i => i.AgentId == h.AgentId).ExecuteDeleteAsync();
        }

        // A runner restart replays the tail from offset 0 through a FRESH service instance (the
        // in-memory latch is gone) — the persisted watermark must still hold.
        var fresh = new CompactionRecoveryService(
            h.Provider.GetRequiredService<IServiceScopeFactory>());
        await fresh.OnCompactBoundaryAsync(h.SessionId, 7, CancellationToken.None);
        await fresh.OnCompactBoundaryAsync(h.SessionId, 3, CancellationToken.None);

        h.Adapter.SubmittedBodies.Count.ShouldBe(1, "replayed boundaries must not re-fire the note");
        await using var verify = CreateContext();
        (await verify.AgentIncidents.CountAsync(i => i.AgentId == h.AgentId))
            .ShouldBe(0, "replayed boundaries must not re-record incidents either");
    }

    [Test]
    public async Task Failed_incident_write_rolls_back_watermark_and_leaves_boundary_retryable()
    {
        var failure = new IncidentFailure();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = true,
            ConfigureServices = services =>
            {
                services.AddSingleton<CompactionRecoveryService>();
                services.AddScoped<CompactionRecoveryRuntime>();
                services.AddScoped<ICompactionRecoveryRuntime>(sp =>
                    new FailIncidentOnce(sp.GetRequiredService<CompactionRecoveryRuntime>(), failure));
            },
        });
        var service = h.Provider.GetRequiredService<CompactionRecoveryService>();
        var error = await Should.ThrowAsync<InvalidOperationException>(() =>
            service.OnCompactBoundaryAsync(h.SessionId, 5, default));
        error.Message.ShouldBe("fixture incident failure");

        await using var observer = CreateContext();
        (await observer.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == h.SessionId))
            .CompactionRecoveryWatermark.ShouldBeNull();

        await service.OnCompactBoundaryAsync(h.SessionId, 5, default);
        (await observer.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == h.SessionId))
            .CompactionRecoveryWatermark.ShouldBe(5);
        (await observer.AgentIncidents.CountAsync(i => i.AgentId == h.AgentId
            && i.Kind == AgentIncidentKind.ContextCompacted)).ShouldBe(1);
    }

    private sealed class IncidentFailure
    {
        public bool Pending { get; set; } = true;
    }

    private sealed class FailIncidentOnce(ICompactionRecoveryRuntime inner, IncidentFailure failure) : ICompactionRecoveryRuntime
    {
        public Task<string?> ReadInstructionsNoteAsync(AgentSession session, CancellationToken ct) =>
            inner.ReadInstructionsNoteAsync(session, ct);

        public Task EnqueueAsync(Guid sessionId, string body, string actionKey, CancellationToken ct) =>
            inner.EnqueueAsync(sessionId, body, actionKey, ct);

        public async Task RecordIncidentAsync(Guid agentId, Guid sessionId, long sequence, CancellationToken ct)
        {
            await inner.RecordIncidentAsync(agentId, sessionId, sequence, ct);
            if (failure.Pending)
            {
                failure.Pending = false;
                throw new InvalidOperationException("fixture incident failure");
            }
        }
    }

    // CARD-0041 end to end: the note is enqueued WhenIdle at the boundary, with every other
    // post-compaction record ALREADY stored — the raw typed "/compact …" prompt, the continuation
    // prompt, and the <command-name>/<local-command-stdout> pair. Before the fix the first two
    // outranked the last turn end and the note sat Pending on a session that would never take
    // another turn (this is how the CARD-0029 delegation brief was lost).
    [Test]
    public async Task Recovery_note_is_delivered_even_with_the_full_post_compaction_record_set()
    {
        await using var h = await CreateHarnessAsync();
        await SetPreambleAsync(h);

        await h.InsertTurnAsync("the real work", "done");
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, "/compact hand this session new work");
        await h.InsertTranscriptEntryAsync(
            TranscriptKinds.UserPrompt,
            "This session is being continued from a previous conversation that ran out of context.");
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, "<command-name>/compact</command-name>");
        await h.InsertTranscriptEntryAsync(
            TranscriptKinds.UserPrompt, "<local-command-stdout>Compacted</local-command-stdout>");

        await ObserveAsync(h, Boundary(h.SessionId, 11));

        h.Adapter.SubmittedBodies.ShouldBe([ChannelPreamble.RecoveryNoteBody]);
        await using var db = CreateContext();
        (await db.SessionQueuedMessages.AnyAsync(
            m => m.AgentSessionId == h.SessionId && m.Status == QueuedMessageStatus.Pending))
            .ShouldBeFalse("nothing may strand behind a compaction");
    }

    // AUTO compaction is the mid-work one: it fires when a request starts over the context
    // threshold, so the turn is still running and the boundary proves nothing (CARD-0041 —
    // a manual /compact cannot happen mid-work, which is why this case is the auto shape).
    [Test]
    public async Task Mid_work_compaction_defers_the_note_to_the_next_turn_end()
    {
        await using var h = await CreateHarnessAsync();
        await SetPreambleAsync(h);
        await h.MarkWorkingAsync(); // activity after the (nonexistent) last turn end → working

        await ObserveAsync(h, Boundary(h.SessionId, 9, "Context compacted (auto)"));

        h.Adapter.SubmittedBodies.ShouldBeEmpty("a working session must not be interrupted");
        await using (var db = CreateContext())
        {
            (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId))
                .Status.ShouldBe(QueuedMessageStatus.Pending);
        }

        // The turn ends → the queued note flushes through the normal idle path.
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);
        h.Adapter.SubmittedBodies.ShouldBe([ChannelPreamble.RecoveryNoteBody]);
    }

    [Test]
    public async Task Compact_boundary_on_a_non_claude_orchestrator_session_queues_the_instructions_re_read_note()
    {
        var settings = new Antiphon.Server.Application.Settings.DelegationSettings();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = true,
            Delegation = settings,
            ConfigureServices = services => services.AddSingleton<CompactionRecoveryService>(),
        });
        settings.OrchestratorInstructions.Path = Path.Combine(h.TempRoot, "ANTIPHON_ORCHESTRATOR_INSTRUCTIONS.md");
        await using var db = CreateContext();
        await db.AgentSessions.Where(session => session.Id == h.SessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(session => session.AgentKind, AgentKind.Grok));
        db.AgentBundleAttachments.Add(new Antiphon.Server.Domain.Entities.AgentBundleAttachment
        {
            AgentId = h.AgentId,
            BundleKey = InstructionBundles.Orchestrator,
            Position = 0,
            CreatedAt = h.Now,
        });
        await db.SaveChangesAsync();

        await ObserveAsync(h, Boundary(h.SessionId, 6));

        h.Adapter.SubmittedBodies.Count.ShouldBe(1);
        var body = h.Adapter.SubmittedBodies[0];
        body.ShouldBe(ChannelPreamble.OrchestratorInstructionsCompactionBody(
            settings.OrchestratorInstructions.Path,
            settings.ApiBaseUrl.TrimEnd('/') + "/api/orchestrator-instructions"));
        body.ShouldContain("GET /api/orchestrator-instructions");
        body.ShouldContain(settings.OrchestratorInstructions.Path);
    }
}
