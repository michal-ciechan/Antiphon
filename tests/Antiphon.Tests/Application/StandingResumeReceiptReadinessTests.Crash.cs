using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class StandingResumeReceiptReadinessTests
{
    [Test]
    public async Task C1574_Crash_after_launch_enqueue_ack_loss_recovers_before_any_claim()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var cut = new ResumeEnqueueAckCut();
        SessionQueuedMessage original;
        Guid owner;
        DateTime generation;
        await using (var h = await AgentSystemPromptLaunchTests.CreateHarnessAsync(true, new()
        {
            ConnectionString = schema.ConnectionString, PreserveDatabaseOnDispose = true,
            ConfigureDbContext = options => options.AddInterceptors(cut)
        }))
        {
            owner = h.AgentId;
            await AgentSystemPromptLaunchTests.SetPreambleAsync(h, "Standing agent {agentName}");
            await using var db = h.CreateObserverContext();
            await db.AgentSessions.Where(s => s.Id == h.SessionId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped));
            await h.Runtime.DisposeSessionAsync(h.SessionId);
            h.Runner.TranscriptPull = async (id, ct) =>
            {
                await using var read = h.CreateObserverContext();
                var start = await read.AgentSessions.Where(s => s.Id == id).Select(s => s.StartedAt).SingleAsync(ct);
                return Snapshot(id, start, "Behind", []);
            };
            (await AgentSystemPromptLaunchTests.StartAsync(h, false)).PersistentSessionId.ShouldBe(h.SessionId.ToString("D"));
            cut.Hits.ShouldBe(1);
            var adapter = AgentSystemPromptLaunchTests.Factory(h).Created.ShouldHaveSingleItem();
            adapter.Inputs.ShouldBeEmpty();
            adapter.KillGenerationCalls.ShouldBeEmpty();
            var session = await db.AgentSessions.SingleAsync(s => s.Id == h.SessionId);
            session.Status.ShouldBe(SessionStatus.Running);
            generation = session.StartedAt;
            original = await RowAsync(h, cut.RowId);
            original.RuntimeActionKey.ShouldBe(NoteKey(generation));
            original.Body.ShouldContain("[resume-receipt:");
            original.Body.ShouldContain(ChannelPreamble.RestartResumeBody);
            original.Status.ShouldBe(QueuedMessageStatus.Pending);
            original.DeliveryAttempts.ShouldBe(0);
            original.LastDeliveryStartedAt.ShouldBeNull();
            original.LastDeliveryBaselineSequence.ShouldBeNull();
        }

        await using var rebuilt = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = schema.ConnectionString, AttachSessionId = original.AgentSessionId, AttachAgentId = owner
        });
        // Even a different payload replayed against this generation must find the producer's nonce.
        (await EnqueueNoteAsync(rebuilt, generation)).ShouldBe(original.Id);
        var native = new List<SessionRunnerTranscriptEvent>();
        rebuilt.Runner.TranscriptPull = (id, _) => Task.FromResult(Snapshot(id, generation, "Ready", native));
        rebuilt.Adapter.OnSubmitted = body =>
        {
            native.Add(Prompt(rebuilt.SessionId, generation, body));
            return Task.CompletedTask;
        };
        await rebuilt.Queue.FlushStrandedQueuesAsync(default);
        rebuilt.Adapter.SubmittedBodies.ShouldBe([original.Body]);
        await AssertSingleReceiptAsync(rebuilt, original, generation);
    }

    [Test]
    public async Task C1574_Crash_after_native_acceptance_precedes_receipt_persistence()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        SessionQueuedMessage original;
        Guid owner;
        DateTime generation;
        var native = new List<SessionRunnerTranscriptEvent>();
        await using (var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = schema.ConnectionString, PreserveDatabaseOnDispose = true
        }))
        {
            owner = h.AgentId;
            generation = await OwnAsync(h);
            var id = await EnqueueNoteAsync(h, generation);
            h.Runner.TranscriptPull = (sid, _) => Task.FromResult(Snapshot(sid, generation, "Ready", []));
            h.Adapter.OnSubmitted = body =>
            {
                native.Add(Prompt(h.SessionId, generation, body));
                throw new InputDeliveryUncertainException(h.SessionId);
            };
            await h.Queue.FlushSessionAsync(h.SessionId, default);
            h.Adapter.SubmittedBodies.ShouldBe([NoteBody]);
            h.Adapter.KillGenerationCalls.ShouldBeEmpty();
            original = await RowAsync(h, id);
            original.Status.ShouldBe(QueuedMessageStatus.Sent);
            original.DeliveryVerdict.ShouldBeNull();
            original.DeliveryAttempts.ShouldBe(1);
            original.LastDeliveryGeneration.ShouldBe(generation);
            original.LastDeliveryStartedAt.ShouldNotBeNull();
            original.LastDeliveryBaselineSequence.ShouldBe(0);
            await using var db = h.CreateObserverContext();
            (await db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == h.SessionId)).ShouldBeFalse();
        }

        await using var rebuilt = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = schema.ConnectionString, AttachSessionId = original.AgentSessionId, AttachAgentId = owner,
            TimeProvider = new ScaledTimeProvider(1, new DateTimeOffset(original.LastDeliveryStartedAt!.Value).AddHours(2))
        });
        rebuilt.Runner.TranscriptPull = (sid, _) => Task.FromResult(Snapshot(sid, generation, "Behind", []));
        await rebuilt.Queue.FlushStrandedQueuesAsync(default);
        rebuilt.Runner.TranscriptGets.ShouldBeGreaterThan(0, "the sweep must discover the interrupted attempt");
        var held = await RowAsync(rebuilt, original.Id);
        held.Status.ShouldBe(original.Status);
        held.DeliveryVerdict.ShouldBeNull();
        held.LastDeliveryStartedAt.ShouldBe(original.LastDeliveryStartedAt);
        held.LastDeliveryGeneration.ShouldBe(original.LastDeliveryGeneration);
        held.LastDeliveryBaselineSequence.ShouldBe(original.LastDeliveryBaselineSequence);
        held.DeliveryAttempts.ShouldBe(original.DeliveryAttempts);
        rebuilt.Adapter.KillGenerationCalls.ShouldBeEmpty();
        rebuilt.Runner.TranscriptPull = (sid, _) => Task.FromResult(Snapshot(sid, generation, "Behind", native));
        await rebuilt.Queue.FlushStrandedQueuesAsync(default);
        rebuilt.Adapter.Inputs.ShouldBeEmpty("the accepted body and Enter both belong to the old graph");
        var settled = await AssertSingleReceiptAsync(rebuilt, original, generation);
        settled.DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
        settled.LastDeliveryStartedAt.ShouldBe(original.LastDeliveryStartedAt);
        settled.LastDeliveryBaselineSequence.ShouldBe(original.LastDeliveryBaselineSequence);
    }

    private static async Task<SessionQueuedMessage> AssertSingleReceiptAsync(
        BridgeQueueHarness h, SessionQueuedMessage original, DateTime generation)
    {
        await using var db = h.CreateObserverContext();
        var note = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        note.Id.ShouldBe(original.Id);
        note.RuntimeActionKey.ShouldBe(original.RuntimeActionKey);
        note.Body.ShouldBe(original.Body);
        note.LastDeliveryGeneration.ShouldBe(generation);
        note.DeliveryAttempts.ShouldBe(1);
        note.Status.ShouldBe(QueuedMessageStatus.Sent);
        note.DeliveryVerdict.ShouldBeOneOf(DeliveryVerdict.Delivered, DeliveryVerdict.LateConfirmed);
        var receipt = await db.TranscriptEntries.SingleAsync(t => t.AgentSessionId == h.SessionId
            && t.Kind == TranscriptKinds.UserPrompt);
        receipt.Text.ShouldBe(original.Body);
        receipt.Sequence.ShouldBeGreaterThan(note.LastDeliveryBaselineSequence!.Value);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        (await db.AgentIncidents.AnyAsync(i => i.SessionId == h.SessionId
            && i.Kind == AgentIncidentKind.DeliveryVerificationFailed)).ShouldBeFalse();
        return note;
    }

    [Test]
    public async Task C1574_Composer_missing_evidence_withholds_Enter_and_keeps_wedge_recovery()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new() { ConnectionString = schema.ConnectionString });
        var generation = await OwnAsync(h);
        var id = await EnqueueNoteAsync(h, generation);
        h.Runner.TranscriptPull = (sid, _) => Task.FromResult(Snapshot(sid, generation, "Ready", []));
        h.Adapter.EchoTypedInputToScreen = false;
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        h.Adapter.Inputs.ShouldContain(NoteBody);
        h.Adapter.Inputs.ShouldNotContain("\r");
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        var note = await RowAsync(h, id);
        note.Status.ShouldBe(QueuedMessageStatus.Pending);
        note.DeliveryVerdict.ShouldBe(DeliveryVerdict.NoComposerEvidence);
        note.DeliveryAttempts.ShouldBe(1);
        note.LastDeliveryBaselineSequence.ShouldBe(0);
        h.Adapter.KillGenerationCalls.ShouldBe([generation]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C1574_Composer_redraw_and_queued_command_cannot_confirm(bool queued)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = schema.ConnectionString,
            ConfigureDeliveryVerification = v =>
            {
                v.TranscriptConfirmEnabled = false;
                v.TranscriptConfirmTimeoutSeconds = 1;
                v.PostFailureConfirmGraceSeconds = 1;
            }
        });
        var generation = await OwnAsync(h);
        var id = await EnqueueNoteAsync(h, generation);
        var native = new List<SessionRunnerTranscriptEvent>();
        h.Runner.TranscriptPull = (sid, _) => Task.FromResult(Snapshot(sid, generation,
            h.Adapter.SubmittedBodies.Count == 0 ? "Ready" : "Behind", native));
        h.Adapter.SubmitAck = "The terminal redrew";
        h.Adapter.OnSubmitted = body =>
        {
            if (queued) native.Add(Prompt(h.SessionId, generation, body) with { Kind = TranscriptKinds.QueuedUserPrompt });
            return Task.CompletedTask;
        };
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        h.Adapter.SnapshotRawOutput().ShouldContain(h.Adapter.SubmitAck);
        h.Adapter.ComposerText.ShouldBeEmpty();
        var held = await RowAsync(h, id);
        held.Status.ShouldBe(QueuedMessageStatus.Pending);
        held.DeliveryVerdict.ShouldBe(DeliveryVerdict.NoTranscriptRecord);
        held.DeliveryVerdictAt.ShouldBeNull();
        await using var db = h.CreateObserverContext();
        (await db.TranscriptEntries.CountAsync(t => t.AgentSessionId == h.SessionId
            && t.Kind == TranscriptKinds.QueuedUserPrompt && t.Text == NoteBody)).ShouldBe(queued ? 1 : 0);
        native.Add(Prompt(h.SessionId, generation, NoteBody, native.Count + 1));
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        (await AssertSingleReceiptAsync(h, held, generation)).DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
        h.Adapter.Inputs.ShouldBe([NoteBody, "\r"]);
    }

    [Test]
    public async Task C1574_Final_pull_confirms_the_complete_prompt_after_grace()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var clock = new ScaledTimeProvider(1);
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = schema.ConnectionString, TimeProvider = clock,
            ConfigureDeliveryVerification = v => v.PostFailureConfirmGraceSeconds = 1
        });
        var generation = await OwnAsync(h);
        var id = await EnqueueNoteAsync(h, generation);
        h.Runner.TranscriptPull = (sid, _) => Task.FromResult(Snapshot(sid, generation, "Ready", []));
        h.Adapter.OnSubmitted = _ => throw new InputDeliveryUncertainException(h.SessionId);
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        var original = await RowAsync(h, id);
        original.Status.ShouldBe(QueuedMessageStatus.Sent);
        original.DeliveryVerdict.ShouldBeNull();
        original.LastDeliveryBaselineSequence.ShouldBe(0);

        SupplyPromptAfterGrace(h, clock, generation, "Ready", h.Adapter.SubmittedBodies.ShouldHaveSingleItem());
        await h.Queue.HandleDeliveryFailureAsync(h.SessionId, [id], DeliveryVerdict.NoTranscriptRecord, default, generation);

        var settled = await AssertSingleReceiptAsync(h, original, generation);
        settled.DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
        settled.LastDeliveryStartedAt.ShouldBe(original.LastDeliveryStartedAt);
        settled.LastDeliveryBaselineSequence.ShouldBe(original.LastDeliveryBaselineSequence);
        h.Adapter.Inputs.ShouldBe([NoteBody, "\r"]);
    }

    [Test]
    [Arguments("Ready")]
    [Arguments("Behind")]
    public async Task C1574_Composer_clipped_prompt_on_final_pull_stays_parked(string readiness)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var clock = new ScaledTimeProvider(1);
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = schema.ConnectionString, TimeProvider = clock,
            ConfigureDeliveryVerification = v => v.PostFailureConfirmGraceSeconds = 1
        });
        var generation = await OwnAsync(h);
        var body = NoteBody + new string('x', PromptSubmissionMatch.MatchWindowChars) + " required tail";
        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, default,
            origin: QueuedMessageOrigin.System, deliverIfIdle: false, runtimeActionKey: NoteKey(generation));
        h.Runner.TranscriptPull = (sid, _) => Task.FromResult(Snapshot(sid, generation, "Ready", []));
        h.Adapter.OnSubmitted = _ => throw new InputDeliveryUncertainException(h.SessionId);
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        var submitted = h.Adapter.SubmittedBodies.ShouldHaveSingleItem();
        submitted.ShouldBe(body);
        await using var db = h.CreateObserverContext();
        var id = await db.SessionQueuedMessages.Where(m => m.AgentSessionId == h.SessionId).Select(m => m.Id).SingleAsync();
        SupplyPromptAfterGrace(h, clock, generation, readiness, submitted[..PromptSubmissionMatch.MatchWindowChars]);
        await h.Queue.HandleDeliveryFailureAsync(h.SessionId, [id], DeliveryVerdict.NoTranscriptRecord, default, generation);
        var parked = await RowAsync(h, id);
        parked.DeliveryVerdict.ShouldBe(DeliveryVerdict.Truncated, readiness);
        parked.DeliveryVerdictAt.ShouldNotBeNull();
        parked.Status.ShouldBe(QueuedMessageStatus.Pending);
        (await db.TranscriptEntries.SingleAsync(t => t.AgentSessionId == h.SessionId
            && t.Kind == TranscriptKinds.UserPrompt)).Text.ShouldBe(submitted[..PromptSubmissionMatch.MatchWindowChars]);
        (await h.Queue.GetQueueAsync(h.SessionId, default)).Messages.ShouldHaveSingleItem().Parked.ShouldBeTrue();
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        h.Adapter.Inputs.ShouldBe([body, "\r"]);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        (await db.AgentIncidents.CountAsync(i => i.SessionId == h.SessionId
            && i.Kind == AgentIncidentKind.TruncatedTerminalDelivery)).ShouldBe(1);
        (await db.AgentIncidents.AnyAsync(i => i.SessionId == h.SessionId
            && i.Kind == AgentIncidentKind.DeliveryVerificationFailed)).ShouldBeFalse();
    }

    private static void SupplyPromptAfterGrace(BridgeQueueHarness h, ScaledTimeProvider clock,
        DateTime generation, string readiness, string prompt)
    {
        // Expire grace with no record. The final pull includes TurnEnd so Working cannot mask a kill.
        var grace = true;
        h.Runner.TranscriptPull = (sid, _) =>
        {
            if (grace)
            {
                grace = false;
                clock.Advance(TimeSpan.FromSeconds(2));
                return Task.FromResult(Snapshot(sid, generation, "Behind", []));
            }
            return Task.FromResult(Snapshot(sid, generation, readiness,
            [
                Prompt(sid, generation, prompt),
                new(sid, 2, TranscriptKinds.TurnEnd, "turn-end", null, new DateTimeOffset(generation),
                    "assistant", null, null, null, null, null, null)
            ]));
        };
    }

    private static SessionRunnerTranscriptEvent Prompt(Guid sessionId, DateTime generation, string body, int sequence = 1) =>
        new(sessionId, sequence, TranscriptKinds.UserPrompt, $"prompt-{sequence}", null,
            new DateTimeOffset(generation), "user", body, null, null, null, null, null);

    private static SessionRunnerTranscriptDto Snapshot(Guid sessionId, DateTime generation, string status,
        IReadOnlyList<SessionRunnerTranscriptEvent> entries) =>
        new(sessionId, entries.ToArray(), entries.Count, AcceptedStartedAt: generation,
            Readiness: new(status, "binding", status == "Ready" ? 100 : 50, 100));
}
