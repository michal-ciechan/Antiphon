using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class StandingResumeReceiptReadinessTests
{
    private const string NoteBody = "Restart obligation for this launch: resume the standing work and retain its delivery identity.";
    private static string NoteKey(DateTime generation) => $"standing-resume-note:{SessionGeneration.Normalize(generation).Ticks}";

    [Test]
    public async Task Real_resume_receipts_one_attempt_across_paged_replay_after_an_enqueue_ack_is_lost()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var enqueue = new ResumeEnqueueAckCut();
        await using var h = await AgentSystemPromptLaunchTests.CreateHarnessAsync(true, new()
        {
            ConnectionString = schema.ConnectionString,
            ConfigureServices = ConfigureReceiptRuntime(),
            ConfigureDbContext = options => options.AddInterceptors(enqueue),
            ConfigureDeliveryVerification = v =>
            {
                v.TranscriptConfirmTimeoutSeconds = 1;
                v.PostFailureConfirmGraceSeconds = 0;
            }
        });
        await AgentSystemPromptLaunchTests.SetPreambleAsync(h, "Standing agent {agentName}");
        var taskId = Guid.NewGuid();
        await using (var db = h.CreateObserverContext())
        {
            await db.AgentSessions.Where(s => s.Id == h.SessionId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped));
            db.AgentTasks.Add(new AgentTask { Id = taskId, RootTaskId = taskId, AgentSessionId = h.SessionId,
                Status = AgentTaskStatus.Succeeded, Title = "Standing recipient's earlier work", CreatedAt = h.Now });
            await db.SaveChangesAsync();
        }
        await h.Runtime.DisposeSessionAsync(h.SessionId);
        var stream = "before-runner-restart";
        var entries = new List<SessionRunnerTranscriptEvent>();
        var requests = new List<(long Since, string? Stream)>();
        var ready = false;
        var entered = Signal();
        var release = Signal();
        var hold = false;
        h.Runner.ReceiptTranscriptPull = async (id, since, requestedStream, ct) =>
        {
            requests.Add((since, requestedStream));
            await using var db = h.CreateObserverContext();
            var generation = await db.AgentSessions.Where(s => s.Id == id).Select(s => s.StartedAt).SingleAsync(ct);
            var start = requestedStream == stream ? since : 0;
            var snapshot = new SessionRunnerTranscriptDto(id, entries.Skip((int)start).Take(1).ToArray(),
                entries.Count, AcceptedStartedAt: generation, Stream: stream, PageStart: start,
                Readiness: ready ? new("Ready", "binding", 100, 100) : new("Behind", "binding", 50, 100));
            if (hold && start == 2)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            return snapshot;
        };

        (await AgentSystemPromptLaunchTests.StartAsync(h, false)).PersistentSessionId.ShouldBe(h.SessionId.ToString("D"));
        var adapter = AgentSystemPromptLaunchTests.Factory(h).Created.ShouldHaveSingleItem();
        adapter.Inputs.ShouldBeEmpty("the launch completes while the receipt stream is behind");
        enqueue.Hits.ShouldBe(1);
        var note = await RowAsync(h, enqueue.RowId);
        note.DeliveryAttempts.ShouldBe(0);
        await using (var db = h.CreateObserverContext())
            (await db.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == h.SessionId
                && m.RuntimeActionKey == note.RuntimeActionKey)).ShouldBe(1);
        var generation = await OwnAsync(h);
        var oldBody = ChannelPreamble.WithSessionTag(ChannelPreamble.RestartResumeBody, h.SessionId);
        void Add(string kind, string uuid, string body, DateTime timestamp) =>
            entries.Add(new(h.SessionId, entries.Count + 1, kind, uuid, null, new DateTimeOffset(timestamp),
                "user", body, null, null, null, null, null));
        adapter.OnSubmitted = submitted =>
        {
            ready = false;
            Add(TranscriptKinds.QueuedUserPrompt, "native-queued", submitted, generation);
            Add(TranscriptKinds.UserPrompt, "previously-unseen-old-prompt", oldBody, generation.AddMinutes(-1));
            return Task.CompletedTask;
        };
        ready = true;
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        adapter.SubmittedBodies.ShouldBe([note.Body]);
        note = await RowAsync(h, note.Id);
        note.DeliveryAttempts.ShouldBe(1);
        await using (var db = h.CreateObserverContext())
        {
            var old = await db.TranscriptEntries.SingleAsync(t => t.AgentSessionId == h.SessionId
                && t.Uuid == "previously-unseen-old-prompt");
            old.Sequence.ShouldBeGreaterThan(note.LastDeliveryBaselineSequence!.Value);
        }
        (note.DeliveryVerdict is DeliveryVerdict.Delivered or DeliveryVerdict.LateConfirmed)
            .ShouldBeFalse("the older identical restart instructions have no identity for this attempt");

        var beforeRestart = stream;
        stream = "after-runner-restart";
        Add(TranscriptKinds.UserPrompt, "complete-current-prompt", note.Body, generation);
        ready = true;
        requests.Clear();
        hold = true;
        var stale = h.Runtime.ObserveReceiptReadinessAsync(h.SessionId, generation, h.AgentId, default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using var db = h.CreateObserverContext();
            var otherSession = Guid.NewGuid().ToString("D");
            await db.Agents.Where(a => a.Id == h.AgentId).ExecuteUpdateAsync(u =>
                u.SetProperty(a => a.PersistentSessionId, otherSession));
        }
        finally { hold = false; release.TrySetResult(); }
        (await stale).Reason.ShouldBe("ownership_changed");
        await using (var db = h.CreateObserverContext())
        {
            (await db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == h.SessionId
                && t.Uuid == "complete-current-prompt")).ShouldBeFalse();
            await db.Agents.Where(a => a.Id == h.AgentId).ExecuteUpdateAsync(u =>
                u.SetProperty(a => a.PersistentSessionId, h.SessionId.ToString("D")));
        }

        await h.Queue.FlushSessionAsync(h.SessionId, default);
        requests.ShouldContain((2L, beforeRestart), "the restarted runner receives the previous committed cursor");
        requests.ShouldContain((1L, stream), "the queued row is replayed on page zero");
        requests.Count(r => r == (2L, stream)).ShouldBe(2,
            "the complete prompt's page is retried after the stale ownership response");
        note = await RowAsync(h, note.Id);
        note.DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
        note.DeliveryAttempts.ShouldBe(1);
        adapter.SubmittedBodies.ShouldBe([note.Body]);
        await using var verify = h.CreateObserverContext();
        (await verify.TranscriptEntries.Where(t => t.AgentSessionId == h.SessionId
            && t.Kind == TranscriptKinds.UserPrompt && t.Text == note.Body)
            .Select(t => t.Uuid).ToListAsync()).ShouldBe(["complete-current-prompt"]);
        (await verify.TranscriptEntries.CountAsync(t => t.AgentSessionId == h.SessionId
            && t.Uuid == "native-queued")).ShouldBe(1);
        (await verify.AgentTasks.SingleAsync(t => t.Id == taskId)).AgentSessionId.ShouldBe(h.SessionId);
    }

    private sealed class ResumeEnqueueAckCut : SaveChangesInterceptor
    {
        public int Hits { get; private set; }
        public Guid RowId { get; private set; }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken ct = default)
        {
            if (Hits == 0 && eventData.Context!.ChangeTracker.Entries<SessionQueuedMessage>()
                .Select(e => e.Entity).FirstOrDefault(StandingResumeNote.IsNote) is { } note)
            {
                Hits++;
                RowId = note.Id;
                throw new InvalidOperationException("fixture lost the enqueue acknowledgement after commit");
            }
            return ValueTask.FromResult(result);
        }
    }

    [Test]
    public async Task C1574_Resume_note_waits_then_receipts_once()
    {
        foreach (var variant in new[] { "eligible", "channel", "timeout" })
        {
            await using var h = await AgentSystemPromptLaunchTests.CreateHarnessAsync(true);
            await AgentSystemPromptLaunchTests.SetPreambleAsync(h, "Standing agent {agentName}");
            await using (var db = h.CreateObserverContext())
                await db.AgentSessions.Where(s => s.Id == h.SessionId)
                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped));
            await h.Runtime.DisposeSessionAsync(h.SessionId);
            string? channelBody = null;
            if (variant == "channel")
            {
                await h.Queue.EnqueueAsync(h.SessionId, "An owed channel message stays ahead of the restart note.",
                    MessageSendMode.WhenIdle, default, origin: QueuedMessageOrigin.Channel, deliverIfIdle: false);
                await using var db = h.CreateObserverContext();
                channelBody = (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId)).Body;
            }
            h.Runner.TranscriptPull = async (id, ct) =>
            {
                if (variant == "timeout") await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                await using var db = h.CreateObserverContext();
                var generation = (await db.AgentSessions.SingleAsync(s => s.Id == id)).StartedAt;
                return new(id, [], 0, AcceptedStartedAt: generation,
                    Readiness: new("Behind", "launch-binding", 0, 100));
            };
            var started = await AgentSystemPromptLaunchTests.StartAsync(h, false);
            started.PersistentSessionId.ShouldBe(h.SessionId.ToString("D"));
            var adapter = AgentSystemPromptLaunchTests.Factory(h).Created.ShouldHaveSingleItem();
            adapter.Inputs.ShouldBeEmpty(variant + ": launch completes without typing into unread history");
            await using var verify = h.CreateObserverContext();
            var session = await verify.AgentSessions.SingleAsync(s => s.Id == h.SessionId);
            session.Status.ShouldBe(SessionStatus.Running, variant);
            var row = (await verify.SessionQueuedMessages.Where(m => m.AgentSessionId == h.SessionId
                    && m.RuntimeActionKey != null).ToListAsync()).ShouldHaveSingleItem();
            row.RuntimeActionKey.ShouldBe(NoteKey(session.StartedAt));
            row.Origin.ShouldBe(QueuedMessageOrigin.System);
            row.DeliveryAttempts.ShouldBe(0);
            await BridgeQueueHarness.InsertEntryAsync(h.SessionId, TranscriptKinds.UserPrompt, row.Body,
                timestamp: session.StartedAt.AddMinutes(-10));
            await BridgeQueueHarness.InsertEntryAsync(h.SessionId, TranscriptKinds.TurnEnd);
            h.Runner.TranscriptPull = (id, _) => Task.FromResult(new SessionRunnerTranscriptDto(id, [], 0,
                AcceptedStartedAt: session.StartedAt, Readiness: new("Ready", "launch-binding", 100, 100)));
            await h.Queue.FlushSessionAsync(h.SessionId, default);
            if (channelBody is not null)
            {
                adapter.SubmittedBodies.ShouldBe([channelBody], "owed channel receives its normal first turn");
                await h.Queue.FlushSessionAsync(h.SessionId, default);
            }
            adapter.SubmittedBodies.ShouldBe(channelBody is null ? [row.Body] : [channelBody, row.Body], variant);
            await verify.Entry(row).ReloadAsync();
            row.DeliveryAttempts.ShouldBe(1);
            row.Status.ShouldBe(QueuedMessageStatus.Sent);
            row.DeliveryVerdict.ShouldBeOneOf(DeliveryVerdict.Delivered, DeliveryVerdict.LateConfirmed);
            adapter.KillGenerationCalls.ShouldBeEmpty();
            (await verify.TranscriptEntries.CountAsync(t => t.AgentSessionId == h.SessionId
                && t.Kind == TranscriptKinds.UserPrompt && t.Text == row.Body
                && t.Sequence > row.LastDeliveryBaselineSequence)).ShouldBe(1);
            Console.WriteLine($"C1574 launch variant={variant} attempts={row.DeliveryAttempts}");
        }
        await using var fresh = await AgentSystemPromptLaunchTests.CreateHarnessAsync(true);
        await AgentSystemPromptLaunchTests.SetPreambleAsync(fresh, "Standing agent {agentName}");
        await using (var db = fresh.CreateObserverContext())
            await db.AgentSessions.Where(s => s.Id == fresh.SessionId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Failed));
        var created = await AgentSystemPromptLaunchTests.StartAsync(fresh, true);
        var freshId = Guid.Parse(created.PersistentSessionId!);
        AgentSystemPromptLaunchTests.Factory(fresh).Created.ShouldHaveSingleItem().SubmittedBodies.ShouldBe(
            [ChannelPreamble.WithSessionTag(ChannelPreamble.BootstrapBody, freshId)]);
        await using var freshDb = fresh.CreateObserverContext();
        (await freshDb.SessionQueuedMessages.AnyAsync(m => m.AgentSessionId == freshId
            && m.RuntimeActionKey != null && !m.RuntimeActionKey.StartsWith("launch-note:"))).ShouldBeFalse();
    }

    [Test]
    public async Task C1574_Accepted_note_outlives_grace_without_retyping()
    {
        foreach (var path in new[] { "action", "forced" })
        {
            await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
            {
                ConnectionString = schema.ConnectionString, TimeProvider = new ScaledTimeProvider(1),
                ConfigureDeliveryVerification = v => { v.TranscriptConfirmTimeoutSeconds = 1; v.PostFailureConfirmGraceSeconds = 1; }
            });
            var generation = await OwnAsync(h);
            var progress = new SessionRunnerTranscriptReadiness("Ready", "binding", 100, 100);
            var entries = new List<SessionRunnerTranscriptEvent>();
            var legacy = false;
            h.Runner.TranscriptPull = (id, _) => Task.FromResult(new SessionRunnerTranscriptDto(id, entries.ToArray(),
                entries.Count, AcceptedStartedAt: generation, Readiness: legacy ? null : progress));
            h.Adapter.OnSubmitted = _ => { progress = progress with { Status = "Behind", ParsedThrough = 50 }; return Task.CompletedTask; };
            var id = await EnqueueNoteAsync(h, generation);
            if (path == "forced")
                await h.Queue.SendNowAsync(h.SessionId, id, default);
            else
            {
                var action = new SessionRuntimeAction { Id = Guid.NewGuid(), AgentSessionId = h.SessionId,
                    AcceptedGeneration = generation, Sequence = 0, Phase = SessionRuntimeActionCoordinator.QueuePhase,
                    TriggerKind = "c1574-resume-test", CreatedAt = h.Now, DueAt = h.Now };
                await using (var db = h.CreateObserverContext())
                {
                    db.SessionRuntimeActions.Add(action);
                    await db.SaveChangesAsync();
                }
                (await h.Queue.OnRuntimeActionAsync(action, false, default)).Deferred.ShouldBeTrue(
                    "the deferred action must retain its queue retry obligation after an uncertain submit");
            }
            h.Adapter.SubmittedBodies.ShouldBe([NoteBody]);
            h.Adapter.KillGenerationCalls.ShouldBeEmpty("absence during replay cannot kill");
            var original = await RowAsync(h, id);
            original.DeliveryAttempts.ShouldBe(1);
            original.Status.ShouldBe(QueuedMessageStatus.Pending);
            var inputCount = h.Adapter.Inputs.Count;
            ((ScaledTimeProvider)h.Clock).Advance(TimeSpan.FromMinutes(24));
            foreach (var status in new[] { "Behind", "Unknown", "Legacy" })
            {
                legacy = status == "Legacy";
                progress = progress with { Status = status };
                await h.Queue.FlushSessionAsync(h.SessionId, default);
                try { await h.Queue.EnqueueAsync(h.SessionId, "Automated input must wait for readiness", MessageSendMode.Now,
                    default, origin: QueuedMessageOrigin.System); } catch (ConflictException) { }
                await h.Queue.SendNowAsync(h.SessionId, id, default);
                var expectationClaimed = false;
                await h.Queue.SendExpectationNowAsync(h.SessionId, generation, h.AgentId,
                    "A watchdog direct send must also wait for receipt readiness.",
                    (_, _) => { expectationClaimed = true; return Task.FromResult(true); }, default);
                expectationClaimed.ShouldBeFalse(status);
                h.Adapter.Inputs.Count.ShouldBe(inputCount, status);
                var current = await RowAsync(h, id);
                current.DeliveryAttempts.ShouldBe(original.DeliveryAttempts);
                current.LastDeliveryStartedAt.ShouldBe(original.LastDeliveryStartedAt);
                current.LastDeliveryGeneration.ShouldBe(original.LastDeliveryGeneration);
                current.DeliveryVerdictAt.ShouldBeNull();
                current.LastDeliveryBaselineSequence.ShouldBe(original.LastDeliveryBaselineSequence);
                h.Adapter.KillGenerationCalls.ShouldBeEmpty(status);
                Console.WriteLine($"C1574 accepted path={path} readiness={status} attempts={current.DeliveryAttempts}");
            }
            entries.Add(new(h.SessionId, 1, TranscriptKinds.UserPrompt, "late-receipt", null,
                new DateTimeOffset(generation), "user", NoteBody, null, null, null, null, null));
            await h.Queue.FlushSessionAsync(h.SessionId, default);
            var final = await RowAsync(h, id);
            final.DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
            final.DeliveryAttempts.ShouldBe(1);
            h.Adapter.Inputs.Count.ShouldBe(inputCount);
        }
    }

    [Test]
    public async Task C1574_Recreated_services_recover_the_original_note()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        Guid sessionId, agentId, id; DateTime generation; SessionQueuedMessage original;
        await using (var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        { ConnectionString = schema.ConnectionString, PreserveDatabaseOnDispose = true }))
        {
            generation = await OwnAsync(h); sessionId = h.SessionId; agentId = h.AgentId;
            id = Guid.Empty;
            try
            {
                await h.Queue.EnqueueAsync(h.SessionId, NoteBody, MessageSendMode.WhenIdle, default,
                    origin: QueuedMessageOrigin.System, deliverIfIdle: false, runtimeActionKey: NoteKey(generation),
                    onCreated: created => { id = created; throw new InvalidOperationException("accepted-ack-lost"); });
            }
            catch (InvalidOperationException ex) when (ex.Message == "accepted-ack-lost") { }
            id.ShouldNotBe(Guid.Empty);
            await h.Queue.EnqueueAsync(h.SessionId, "A replay cannot replace the original accepted body.",
                MessageSendMode.WhenIdle, default, origin: QueuedMessageOrigin.System,
                deliverIfIdle: false, runtimeActionKey: NoteKey(generation));
            (await RowAsync(h, id)).Body.ShouldBe(NoteBody);
            await using var db = h.CreateObserverContext();
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
            row.Status = QueuedMessageStatus.Sent; row.SentAt = row.LastDeliveryStartedAt = h.Now;
            row.LastDeliveryGeneration = generation; row.LastDeliveryBaselineSequence = 0; row.DeliveryAttempts = 1;
            await db.SaveChangesAsync(); original = await RowAsync(h, id);
        }
        await using var rebuilt = await ClaudeDialogFixture.CreateBridgeAsync(new()
        { ConnectionString = schema.ConnectionString, AttachSessionId = sessionId, AttachAgentId = agentId,
            TimeProvider = new ScaledTimeProvider(1, DateTimeOffset.UtcNow.AddMinutes(124)) });
        rebuilt.Runner.TranscriptPull = (sid, _) => Task.FromResult(new SessionRunnerTranscriptDto(sid, [], 0,
            AcceptedStartedAt: generation, Readiness: new("Behind", "binding", 0, 100)));
        await rebuilt.Queue.TryPollLocalCommandAsync(sessionId,
            new LocalCommandPoll(AgentKind.ClaudeCode, "/usage", [], OpensOverlay: true,
                OverlaySettleMs: 0, PanelTimeoutSeconds: 1), default);
        rebuilt.Adapter.Inputs.ShouldBeEmpty("local-command Esc is automatic input too");
        await rebuilt.Queue.FlushSessionAsync(sessionId, default);
        rebuilt.Adapter.Inputs.ShouldBeEmpty("interrupted claims cannot re-Enter or retype while Behind");
        var after = await RowAsync(rebuilt, id);
        after.Status.ShouldBe(original.Status); after.DeliveryAttempts.ShouldBe(1);
        after.LastDeliveryStartedAt.ShouldBe(original.LastDeliveryStartedAt);
        after.LastDeliveryGeneration.ShouldBe(original.LastDeliveryGeneration);
        after.LastDeliveryBaselineSequence.ShouldBe(0);
        await EnqueueNoteAsync(rebuilt, generation);
        await using (var db = rebuilt.CreateObserverContext())
            (await db.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == sessionId)).ShouldBe(1);
        rebuilt.Runner.TranscriptPull = (sid, _) => Task.FromResult(new SessionRunnerTranscriptDto(sid,
            [new(sid, 1, TranscriptKinds.UserPrompt, "reconstructed-receipt", null, new DateTimeOffset(generation),
                "user", NoteBody, null, null, null, null, null)], 1, AcceptedStartedAt: generation,
            Readiness: new("Behind", "binding", 50, 100)));
        await rebuilt.Queue.FlushStrandedQueuesAsync(default);
        (await RowAsync(rebuilt, id)).DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
        rebuilt.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    public async Task C1574_Ready_absence_keeps_existing_recovery_rules()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        foreach (var variant in new[] { "idle", "working", "interactive", "generation", "final-receipt" })
        {
            await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
            { ConnectionString = schema.ConnectionString, AlwaysOn = variant != "interactive",
                ConfigureDeliveryVerification = v => v.PostFailureConfirmGraceSeconds = 1 });
            var generation = await OwnAsync(h);
            var id = await EnqueueNoteAsync(h, generation);
            await using (var db = h.CreateObserverContext())
            {
                var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
                row.Status = QueuedMessageStatus.Sent; row.SentAt = row.LastDeliveryStartedAt = h.Now;
                row.DeliveryAttempts = 1; row.LastDeliveryGeneration = generation; row.LastDeliveryBaselineSequence = 0;
                if (variant == "generation")
                    await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u.SetProperty(s => s.StartedAt, generation.AddSeconds(1)));
                await db.SaveChangesAsync();
            }
            if (variant == "working") await h.MarkWorkingAsync();
            h.Runner.TranscriptPull = (sid, _) => Task.FromResult(new SessionRunnerTranscriptDto(sid,
                variant == "final-receipt" ? [new(sid, 1, TranscriptKinds.UserPrompt, "final", null,
                    new DateTimeOffset(generation), "user", NoteBody, null, null, null, null, null)] : [],
                variant == "final-receipt" ? 1 : 0, AcceptedStartedAt: generation,
                Readiness: new("Ready", "binding", 100, 100)));
            await h.Queue.HandleDeliveryFailureAsync(h.SessionId, [id], DeliveryVerdict.NoTranscriptRecord,
                default, generation);
            h.Adapter.KillGenerationCalls.Count.ShouldBe(variant == "idle" ? 1 : 0, variant);
            if (variant == "generation") h.Adapter.Killed.ShouldBeFalse();
            Console.WriteLine($"C1574 genuine-absence variant={variant} conditionalCalls={h.Adapter.KillGenerationCalls.Count}");
        }
    }

    [Test]
    public async Task C1574_Ordinary_repeated_note_body_keeps_direct_send_contract()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = schema.ConnectionString, AlwaysOn = false,
            ConfigureDeliveryVerification = v => { v.TranscriptConfirmEnabled = false; v.TranscriptConfirmTimeoutSeconds = 1; }
        });
        var generation = await OwnAsync(h);
        var id = await EnqueueNoteAsync(h, generation);
        await using (var db = h.CreateObserverContext())
        {
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
            row.Status = QueuedMessageStatus.Sent;
            row.DeliveryAttempts = 1;
            row.LastDeliveryStartedAt = row.DeliveryVerdictAt = row.SentAt = h.Now;
            row.LastDeliveryGeneration = generation; row.LastDeliveryBaselineSequence = 0;
            row.DeliveryVerdict = DeliveryVerdict.Delivered;
            await db.SaveChangesAsync();
        }
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;
        // Identical text is an ordinary unkeyed Now send after the original obligation settled.
        // It retains the explicit generic-confirmation setting and does not become a resume note.
        var result = await h.Queue.EnqueueAsync(h.SessionId, NoteBody, MessageSendMode.Now, default);
        result.LastDelivery!.Verdict.ShouldBe(nameof(DeliveryVerdict.Delivered));
        h.Adapter.SubmittedBodies.ShouldBe([NoteBody]);
    }

    private static async Task<DateTime> OwnAsync(BridgeQueueHarness h)
    {
        await using var db = h.CreateObserverContext();
        await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u.SetProperty(s => s.StandingAgentId, h.AgentId));
        return (await db.AgentSessions.SingleAsync(s => s.Id == h.SessionId)).StartedAt;
    }
    private static async Task<Guid> EnqueueNoteAsync(BridgeQueueHarness h, DateTime generation)
    {
        await h.Queue.EnqueueAsync(h.SessionId, NoteBody, MessageSendMode.WhenIdle, default,
            origin: QueuedMessageOrigin.System, deliverIfIdle: false, runtimeActionKey: NoteKey(generation));
        await using var db = h.CreateObserverContext();
        return (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId && m.RuntimeActionKey == NoteKey(generation))).Id;
    }
    private static async Task<SessionQueuedMessage> RowAsync(BridgeQueueHarness h, Guid id)
    {
        await using var db = h.CreateObserverContext();
        return await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == id);
    }
}
