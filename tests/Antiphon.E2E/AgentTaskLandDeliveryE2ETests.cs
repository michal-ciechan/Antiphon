using System.Text.Json;
using Antiphon.E2E.Fixtures;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Server.Application.Dtos;

namespace Antiphon.E2E;

[ParallelLimiter<ProcessSpawnLimit>]
[NotInParallel("C467LandDelivery")]
[Category("OptIn")]
public class AgentTaskLandDeliveryE2ETests
{
    [Test]
    public async Task C467_V22_AlreadyIdleGetsOutcomeWithoutNewInput()
    {
        await using var f = new LandDeliveryFixture();
        await f.InitializeAsync();
        await f.RequestAsync();
        await f.ReleaseExecutionAsync();
        var note = await f.ReceiptAsync();
        await f.AssertRemoteAsync();
        await f.AssertOnePromptAsync(note);
    }

    [Test]
    public async Task C467_V23_BusyCallerDoesNotBlockAnotherLand()
    {
        await using var busy = new LandDeliveryFixture();
        await busy.InitializeAsync(busy: true);
        await busy.RequestAsync();
        await busy.ReleaseExecutionAsync();
        await busy.UntilProtocolAsync(async () => {
            await using var db = busy.CreateContext();
            return await db.AgentTaskLandNotifications.AnyAsync(n => n.TaskId == busy.TaskId && n.Kind == LandNotificationKind.Outcome && n.QueueMessageId != null);
        }, "busy caller has queued outcome");
        await using var idle = new LandDeliveryFixture(busy);
        await idle.InitializeAsync();
        await idle.RequestAsync(initial: false); await idle.ReleaseExecutionAsync();
        await idle.ReceiptAsync(); await idle.AssertRemoteAsync();
        await using (var db = busy.CreateContext())
        {
            var note = await db.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == busy.TaskId && n.Kind == LandNotificationKind.Outcome);
            note.ConfirmedAt.ShouldBeNull();
            (await db.SessionQueuedMessages.SingleAsync(m => m.Id == note.QueueMessageId)).DeliveryAttempts.ShouldBe(0);
        }
        await busy.ReleaseBusyAsync();
        var received = await busy.ReceiptAsync(); await busy.AssertRemoteAsync();
        await busy.AssertOnePromptAsync(received);
    }

    [Test]
    public async Task C467_V24_BlockedWriterThenReleaseDeliversBothNotes()
    {
        await using var f = new LandDeliveryFixture(); await f.InitializeAsync(); await f.UseChildAsync("none");
        var writer = Guid.NewGuid();
        await using (var db = f.CreateContext())
        {
            db.AgentTasks.Add(new AgentTask { Id = writer, RootTaskId = writer, Title = "owned blocked writer", Goal = "guard",
                Status = AgentTaskStatus.Blocked, Workspace = WorkspaceMode.Shared, WorkingDirectory = f.Repository,
                RepoPath = f.Repository, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        await f.RequestAsync(); await f.ReleaseExecutionAsync();
        var held = await f.ReceiptAsync(LandNotificationKind.Held);
        f.PublicationMutationCount().ShouldBe(0);
        (await f.AttentionAsync()).Items.ShouldContain(i => i.Kind == AttentionKind.LandHeld && i.TaskId == f.TaskId && i.HoldingTaskId == writer);
        await f.AdvanceLandClockAsync(901);
        await LandDeliveryFixture.UntilAsync(async () => {
            await using var db = f.CreateContext();
            return await db.AgentTaskLandNotifications.CountAsync(n => n.TaskId == f.TaskId && n.Kind == LandNotificationKind.Aged && n.ConfirmedAt != null) == 2;
        }, "both hold age receipts");
        await f.SnapshotAsync(); await f.KillChildAsync(); await f.UseChildAsync("none");
        var heldAttention = (await f.AttentionAsync()).Items.Single(i => i.LandRequestId == held.RequestId && i.LandNotificationId == null);
        heldAttention.Kind.ShouldBe(AttentionKind.LandHeld); heldAttention.HoldingTaskId.ShouldBe(writer);
        await using (var db = f.CreateContext())
        {
            var request = await db.AgentTaskLandRequests.SingleAsync(r => r.TaskId == f.TaskId);
            request.Attempt.ShouldBe(0); request.HoldingTaskId.ShouldBe(writer);
            (await db.AgentTaskLandings.CountAsync(o => o.TaskId == f.TaskId)).ShouldBe(0);
            await db.AgentTasks.Where(t => t.Id == writer).ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Succeeded));
        }
        var outcome = await f.ReceiptAsync(); await f.AssertRemoteAsync();
        await using (var db = f.CreateContext())
        {
            (await db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == f.TaskId && e.Type == AgentTaskEventType.HeldReleased)).ShouldBeTrue();
            (await db.AgentTaskLandRequests.SingleAsync(r => r.TaskId == f.TaskId)).HoldReasonCode.ShouldBeNull();
        }
        await f.AssertOnePromptAsync(held); await f.AssertOnePromptAsync(outcome);
        (await f.AttentionAsync()).Items.ShouldNotContain(i => i.TaskId == f.TaskId && (i.Kind == AttentionKind.LandHeld || i.LandNotificationId == outcome.Id));
    }

    [Test]
    public async Task C467_V25_HardCrashAfterOutcomeCommitRecoversReceipt()
    {
        await using var f = new LandDeliveryFixture(); await f.InitializeAsync(); await f.UseChildAsync("terminal");
        await f.RequestAsync(); await f.ReleaseExecutionAsync();
        await f.WaitForBoundaryAsync("terminal-committed");
        await using (var db = f.CreateContext())
        {
            var request = await db.AgentTaskLandRequests.SingleAsync(r => r.TaskId == f.TaskId);
            request.IsPending.ShouldBeFalse(); request.TerminalEventId.ShouldNotBeNull();
            var note = await db.AgentTaskLandNotifications.SingleAsync(n => n.SourceEventId == request.TerminalEventId);
            note.QueueMessageId.ShouldBeNull();
            (await db.SessionQueuedMessages.CountAsync(m => m.SourceLandNotificationId == note.Id)).ShouldBe(0);
        }
        var mutations = f.PublicationMutationCount();
        await f.AssertRemoteAsync(); await f.SnapshotAsync(); await f.KillChildAsync(); await f.UseChildAsync("none");
        var received = await f.ReceiptAsync(); await f.AssertOnePromptAsync(received);
        f.PublicationMutationCount().ShouldBe(mutations, "recovery must not repeat push or cleanup");
    }

    [Test]
    public async Task C467_V26_HardCrashAfterQueueInsertReusesRow()
    {
        await using var f = new LandDeliveryFixture(); await f.InitializeAsync(busy: true); await f.UseChildAsync("queue");
        await f.RequestAsync(); await f.ReleaseExecutionAsync();
        await f.WaitForBoundaryAsync("queue-inserted");
        Guid queueId;
        await using (var db = f.CreateContext())
        {
            var note = await db.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == f.TaskId && n.Kind == LandNotificationKind.Outcome);
            note.QueueMessageId.ShouldBeNull();
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.SourceLandNotificationId == note.Id);
            queueId = row.Id; row.DeliveryAttempts.ShouldBe(0);
        }
        await f.SnapshotAsync(); await f.KillChildAsync(); await f.UseChildAsync("none"); await f.ReleaseBusyAsync();
        var received = await f.ReceiptAsync(); received.QueueMessageId.ShouldBe(queueId);
        Directory.GetFiles(f.Root, "queue-existing-key-*.observation.json").ShouldNotBeEmpty();
        await f.AssertRemoteAsync(); await f.AssertOnePromptAsync(received);
    }

    [Test]
    public async Task C467_V27_LostRequestWakeupRecoversAtBoot()
    {
        await using var f = new LandDeliveryFixture(); await f.InitializeAsync(); await f.UseChildAsync("lost-request");
        var id = await f.RequestAsync();
        await using var before = f.CreateContext(); var age = (await before.AgentTaskLandRequests.SingleAsync(r => r.Id == id)).RequestedAt;
        await f.KillChildAsync(); await f.ReleaseExecutionAsync(); await f.UseChildAsync("none");
        var note = await f.ReceiptAsync(); note.RequestId.ShouldBe(id);
        await using var after = f.CreateContext(); (await after.AgentTaskLandRequests.SingleAsync(r => r.Id == id)).RequestedAt.ShouldBe(age);
        await f.AssertRemoteAsync(); await f.AssertOnePromptAsync(note);
    }

    [Test]
    public async Task C467_V28_LostFlushWakeupRecoversOnIdleCaller()
    {
        await using var f = new LandDeliveryFixture(); await f.InitializeAsync(cut: "lost-flush");
        await f.RequestAsync(); await f.ReleaseExecutionAsync();
        var note = await f.ReceiptAsync(); await f.AssertRemoteAsync(); await f.AssertOnePromptAsync(note);
        // CARD-1305: the lost-flush cut drops the direct enqueue-time and scan-time completion
        // wakeups. Delivery proves the remaining recovery sources (the queue-side scheduled flush
        // and the stranded-queue sweep) keep an idle caller's outcome live; the 15-minute durable
        // sweep is not exercised here (F-1). The cut itself is witnessed by its drop record.
        var dropped = Directory.GetFiles(f.Root, "wakeup-dropped-completion-*.observation.json");
        dropped.ShouldNotBeEmpty("the lost-flush cut must record the dropped completion wakeup");
        dropped.Select(path => JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("identity").GetGuid())
            .ShouldContain(note.Id, "a dropped completion wakeup must carry the delivered note's identity");
    }

    [Test]
    [Arguments("receipt")]
    [Arguments("verdict")]
    public async Task C467_V30_ReceiptSaveFailureNeverRetypes(string cut)
    {
        await using var f = new LandDeliveryFixture(); await f.InitializeAsync(); await f.UseChildAsync(cut);
        await f.RequestAsync(); await f.ReleaseExecutionAsync();
        var barrier = cut == "receipt" ? "receipt-before-save" : "queue-before-verdict";
        await f.WaitForBoundaryAsync(barrier);
        await using (var db = f.CreateContext())
        {
            var note = await db.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == f.TaskId && n.Kind == LandNotificationKind.Outcome);
            if (cut == "receipt") note.ConfirmedAt.ShouldBeNull();
            (await db.TranscriptEntries.AnyAsync(p => p.AgentSessionId == f.CallerId && p.Kind == TranscriptKinds.UserPrompt && p.Text!.Contains(note.Id.ToString("N")))) .ShouldBeTrue();
        }
        await f.SnapshotAsync(); await f.KillChildAsync(); await f.UseChildAsync("none");
        var received = await f.ReceiptAsync(); await f.AssertOnePromptAsync(received);
    }

    // CARD-1584: each method selects at most two expanded cases (2 x 600 s).
    [Test]
    [Arguments("landed")]
    [Arguments("already-present")]
    public Task C467_V29_RealOutcomeProducerMatrix_Batch1(string outcome) =>
        C467_V29_RealOutcomeProducerMatrix(outcome);

    [Test]
    [Arguments("residue-cleanup")]
    [Arguments("preoperation-refusal")]
    public Task C467_V29_RealOutcomeProducerMatrix_Batch2(string outcome) =>
        C467_V29_RealOutcomeProducerMatrix(outcome);

    [Test]
    [Arguments("operation-refusal")]
    [Arguments("conflict")]
    public Task C467_V29_RealOutcomeProducerMatrix_Batch3(string outcome) =>
        C467_V29_RealOutcomeProducerMatrix(outcome);

    [Test]
    public Task C467_RetainedEvidenceCompletesCleanup() => C467_V29_RealOutcomeProducerMatrix("retained-evidence");

    private static async Task StartOutcomeFixtureAsync(Func<Task> initialize)
    {
        // The isolated runner inherits this at startup. Keep its lease and CPU cap for
        // Owned.csproj, but don't make the outcome depend on free desktop memory.
        const string floor = "SessionRunner__BuildSlots__MinAvailableMemoryMb";
        var previous = Environment.GetEnvironmentVariable(floor);
        try
        {
            Environment.SetEnvironmentVariable(floor, "0");
            await initialize();
        }
        finally
        {
            Environment.SetEnvironmentVariable(floor, previous);
        }
    }

    private async Task C467_V29_RealOutcomeProducerMatrix(string outcome)
    {
        await using var f = new LandDeliveryFixture();
        await StartOutcomeFixtureAsync(() => f.InitializeAsync());
        await f.ArrangeOutcomeAsync(outcome);
        var request = await f.RequestAsync(); await f.ReleaseExecutionAsync();
        var note = await f.ReceiptAsync(outcome == "conflict" ? LandNotificationKind.Conflict : LandNotificationKind.Outcome,
            requestId: request);
        await using (var db = f.CreateContext())
        {
            var terminal = await db.AgentTaskEvents.SingleAsync(e => e.Id == note.SourceEventId);
            terminal.Type.ShouldBe(outcome switch {
                "already-present" => AgentTaskEventType.AlreadyPresent,
                "residue-cleanup" => AgentTaskEventType.LandedWithResidue,
                "preoperation-refusal" or "operation-refusal" => AgentTaskEventType.LandRefused,
                "conflict" => AgentTaskEventType.Conflicted,
                _ => AgentTaskEventType.Landed });
            if (outcome == "conflict")
            {
                (await db.AgentTaskLandRequests.SingleAsync(r => r.Id == note.RequestId)).State.ShouldBe(LandRequestState.NeedsResolution);
                (await db.AgentTasks.SingleAsync(t => t.Id == f.TaskId)).Status.ShouldBe(AgentTaskStatus.Blocked);
            }
        }
        if (outcome is "landed" or "already-present" or "residue-cleanup" or "retained-evidence") await f.AssertRemoteAsync();
        if (outcome == "retained-evidence")
        {
            Directory.Exists(f.Source).ShouldBeFalse();
            var retained = Directory.GetFiles(Path.Combine(f.Root, "trees", ".retained", f.TaskId.ToString("N")),
                "valuable.txt", SearchOption.AllDirectories);
            retained.ShouldHaveSingleItem();
            (await File.ReadAllTextAsync(retained[0])).ShouldBe("owned user residue");
            note.Body.ShouldContain("cleanup=Complete");
            note.Body.ShouldContain("retained=1 files");
        }
        if (outcome == "residue-cleanup")
        {
            File.Delete(Path.Combine(f.Source, ".antiphon", "deliverables", "valuable.txt"));
            var retry = await f.RequestAsync(initial: false);
            var cleanup = await f.ReceiptAsync(requestId: retry);
            cleanup.Id.ShouldNotBe(note.Id); cleanup.ContentDigest.ShouldNotBe(note.ContentDigest);
            cleanup.LandingOperationId.ShouldBe(note.LandingOperationId);
            await f.AssertOnePromptAsync(cleanup);
        }
        await f.AssertOnePromptAsync(note);
    }

    [Test]
    public async Task C467_V31_EnqueueFailureRecoversAutomatically()
    {
        await using var f = new LandDeliveryFixture(); await f.InitializeAsync(cut: "enqueue-errors");
        await f.RequestAsync(); await f.ReleaseExecutionAsync();
        Guid original = default;
        await f.UntilProtocolAsync(async () => {
            await using var db = f.CreateContext();
            var note = await db.AgentTaskLandNotifications.FirstOrDefaultAsync(n => n.TaskId == f.TaskId && n.State == LandNotificationState.RetryPending && n.EnqueueAttempts == 2);
            if (note is null) return false;
            note.LastErrorCode.ShouldContain("IOException"); note.ConfirmedAt.ShouldBeNull(); note.QueueMessageId.ShouldBeNull();
            note.NextAttemptAt.ShouldBe(note.LastErrorAt!.Value.AddSeconds(10)); original = note.Id; return true;
        }, "two persisted enqueue failures");
        await f.AssertRemoteAsync();
        var received = await f.ReceiptAsync(); received.Id.ShouldBe(original); await f.AssertOnePromptAsync(received);
    }

    [Test]
    [Arguments("busy")]
    [Arguments("attempt")]
    public async Task C467_V32_StatusPollingCannotDischargeUnreceivedOutcome(string state)
    {
        await using var f = new LandDeliveryFixture(); await f.InitializeAsync(busy: state == "busy", cut: state == "attempt" ? "attempt" : "none");
        var requestId = await f.RequestAsync(); await f.ReleaseExecutionAsync();
        await f.UntilProtocolAsync(async () => {
            await using var db = f.CreateContext();
            return await db.AgentTaskLandNotifications.AnyAsync(n => n.TaskId == f.TaskId && n.Kind == LandNotificationKind.Outcome && n.QueueMessageId != null)
                && (state == "busy" || File.Exists(Path.Combine(f.Root, "queue-before-typing.barrier.json")));
        }, "unreceived outcome held at actual queue");
        // Wait for a separate Warning sweep so that it is old enough to compete with the
        // Outcome at 901 s. A first sweep at 901 s would create both escalations together.
        await f.AdvanceLandClockAsync(301);
        await LandDeliveryFixture.UntilAsync(async () => {
            await using var db = f.CreateContext();
            return await db.AgentTaskLandNotifications.CountAsync(n => n.TaskId == f.TaskId && n.Kind == LandNotificationKind.Aged) == 1;
        }, "outcome warning obligation");
        await f.StatusAsync();
        await f.AdvanceLandClockAsync(901); await f.StatusAsync();
        await LandDeliveryFixture.UntilAsync(async () => {
            await using var db = f.CreateContext();
            return await db.AgentTaskLandNotifications.CountAsync(n => n.TaskId == f.TaskId && n.Kind == LandNotificationKind.Aged) == 2;
        }, "outcome warning and error obligations");
        // The hosted scan enqueues the Warning on a later pass. Exercise both a queued
        // Warning and one still waiting for the attempted Outcome's queue lock (CARD-1705).
        if (state == "busy")
            await LandDeliveryFixture.UntilAsync(async () => {
                await using var db = f.CreateContext();
                return await db.AgentTaskLandNotifications.Where(n => n.TaskId == f.TaskId && n.Kind == LandNotificationKind.Aged)
                    .OrderBy(n => n.CreatedAt).Select(n => n.QueueMessageId).FirstAsync() != null;
            }, "busy caller warning enqueued");
        var attention = await f.AttentionAsync();
        var owed = await f.PollingAttentionAsync(attention, requestId);
        owed.Severity.ShouldBe(AlertSeverity.Error);
        // CARD-2833: the request has ended, so its unattempted Aged notices leave the feed.
        // The caller still owes a receipt for the original Outcome.
        owed.Headline.ShouldBe(state == "busy"
            ? "Land Outcome notification: AwaitingReceipt; queued; caller busy"
            : "Land Outcome notification: AwaitingReceipt; attempted; receipt unconfirmed");
        await using (var db = f.CreateContext())
        {
            var note = await db.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == f.TaskId && n.Kind == LandNotificationKind.Outcome);
            note.RequestId.ShouldBe(requestId);
            owed.LandNotificationId.ShouldBe(note.Id);
            note.ConfirmedAt.ShouldBeNull();
            var outcomeRow = await db.SessionQueuedMessages.SingleAsync(m => m.Id == note.QueueMessageId);
            outcomeRow.DeliveryAttempts.ShouldBe(state == "busy" ? 0 : 1);
            var aged = await db.AgentTaskLandNotifications.Where(n => n.TaskId == f.TaskId && n.Kind == LandNotificationKind.Aged).ToListAsync();
            aged.Count.ShouldBe(2);
            if (state == "attempt") aged.ShouldAllBe(n => n.State == LandNotificationState.Queued && n.QueueMessageId == null);
            foreach (var warning in aged)
            {
                warning.Body.ShouldContain("\npublication=Landed; cleanup=Complete\n");
                warning.LandingOperationId.ShouldBe(note.LandingOperationId);
            }
            (await db.TranscriptEntries.AnyAsync(p => p.AgentSessionId == f.CallerId && p.Kind == TranscriptKinds.UserPrompt && p.Text!.Contains("[land " + note.Id.ToString("N")))).ShouldBeFalse();
        }
        if (state == "busy") await f.ReleaseBusyAsync(); else await f.ReleaseBoundaryAsync("queue-before-typing");
        var received = await f.ReceiptAsync(notificationId: owed.LandNotificationId);
        await f.AssertOnePromptAsync(received);
        await f.UseChildAsync("none");
        (await f.AttentionAsync()).Items.ShouldNotContain(i => i.LandNotificationId == received.Id);
    }

    [Test]
    [Arguments("stale-A")]
    public async Task C488_ApprovalOutcomeReceiptMatrix(string arm)
    {
        arm.ShouldBe("stale-A");
        await using var f = new LandDeliveryFixture();
        await f.InitializeAsync();
        await f.StartReviewDelegateAsync("raw");
        await f.ReleaseReviewReportAsync();
        var receipt = await f.WaitForReviewReceiptAsync();
        await f.RefuseStaleReviewAsync(receipt);
    }

    // CARD-1584: each method selects at most two expanded cases (2 x 600 s).
    [Test]
    [Arguments("idle", "raw")]
    [Arguments("idle", "Apply")]
    public Task C488_ReviewToLandReceiptMatrix_Batch1(string recipient, string form) =>
        C488_ReviewToLandReceiptMatrix(recipient, form);

    [Test]
    [Arguments("idle", "spill")]
    [Arguments("busy", "raw")]
    public Task C488_ReviewToLandReceiptMatrix_Batch2(string recipient, string form) =>
        C488_ReviewToLandReceiptMatrix(recipient, form);

    [Test]
    [Arguments("busy", "Apply")]
    [Arguments("busy", "spill")]
    public Task C488_ReviewToLandReceiptMatrix_Batch3(string recipient, string form) =>
        C488_ReviewToLandReceiptMatrix(recipient, form);

    private async Task C488_ReviewToLandReceiptMatrix(string recipient, string form)
    {
        await using var f = new LandDeliveryFixture();
        await f.InitializeAsync(busy: recipient == "busy", completionForm: form);
        await f.StartReviewDelegateAsync(form);
        await f.ReleaseReviewReportAsync();
        if (recipient == "busy")
        {
            await f.WaitForUnattemptedReviewQueueAsync();
            if (form == "raw")
            {
                await using var idle = new LandDeliveryFixture(f);
                await idle.InitializeAsync();
                await idle.RequestAsync(initial: false);
                await idle.ReleaseExecutionAsync();
                await idle.ReceiptAsync(seconds: 180);
                await idle.AssertRemoteAsync();
            }
            await f.WaitForUnattemptedReviewQueueAsync();
            await f.ReleaseBusyAsync();
        }
        var receipt = await f.WaitForReviewReceiptAsync(form);
        await f.LandReviewedAsync(receipt);
    }

    // CARD-1584: each method selects at most two expanded cases (2 x 600 s).
    [Test]
    [Arguments("settlement-before-save")]
    [Arguments("settlement-before-commit")]
    public Task C488_ReviewDeliveryCrashMatrix_Batch1(string cut) =>
        C488_ReviewDeliveryCrashMatrix(cut);

    [Test]
    [Arguments("enqueue-exception")]
    [Arguments("queue-before-commit")]
    public Task C488_ReviewDeliveryCrashMatrix_Batch2(string cut) =>
        C488_ReviewDeliveryCrashMatrix(cut);

    [Test]
    [Arguments("queue-inserted-before-outbox-link")]
    [Arguments("queue-committed-before-wakeup")]
    public Task C488_ReviewDeliveryCrashMatrix_Batch3(string cut) =>
        C488_ReviewDeliveryCrashMatrix(cut);

    [Test]
    [Arguments("idle-lost-wakeup")]
    [Arguments("before-typing")]
    public Task C488_ReviewDeliveryCrashMatrix_Batch4(string cut) =>
        C488_ReviewDeliveryCrashMatrix(cut);

    [Test]
    [Arguments("prompt-before-verdict")]
    public Task C488_ReviewDeliveryCrashMatrix_Batch5(string cut) =>
        C488_ReviewDeliveryCrashMatrix(cut);

    private async Task C488_ReviewDeliveryCrashMatrix(string cut)
    {
        await using var f = new LandDeliveryFixture();
        await f.InitializeAsync(useShortInterruptedAttemptGuard: cut == "before-typing");
        // Settlement and queue workers must be owned by a killable process at the cut.
        // The child reconciles every due note. Hold the two enqueue throws for the review,
        // or an earlier note consumes them and the review never sits at two failures.
        if (cut == "enqueue-exception")
            await File.WriteAllTextAsync(Path.Combine(f.Root, "enqueue-errors-task.txt"), Guid.NewGuid().ToString("N"));
        await f.UseChildAsync(ReviewCut(cut));
        await f.StartReviewDelegateAsync("raw");
        if (cut == "enqueue-exception")
            await File.WriteAllTextAsync(Path.Combine(f.Root, "enqueue-errors-task.txt"), f.ReviewTaskId.ToString("N"));
        await f.ReleaseReviewReportAsync();
        if (cut == "enqueue-exception")
        {
            try
            {
                await LandDeliveryFixture.UntilAsync(async () =>
                {
                    await using var db = f.CreateContext();
                    return await db.AgentTaskLandNotifications.AnyAsync(n => n.TaskId == f.ReviewTaskId
                        && n.Kind == LandNotificationKind.TaskCompletion && n.EnqueueAttempts == 2 && n.QueueMessageId == null);
                }, "two persisted review enqueue failures", 180);
            }
            catch (TimeoutException ex)
            {
                throw await f.ReviewDeliveryTimeoutAsync(ex);
            }
        }
        else if (cut != "idle-lost-wakeup")
        {
            await f.AssertReviewHeldAsync(cut);
            await f.KillChildAsync();
            if (cut is "settlement-before-save" or "settlement-before-commit")
                await f.AssertReviewSettlementRolledBackAsync();
            if (cut == "before-typing")
            {
                // CARD-1892: the Grok caller has no composer reader, so a crash after the attempt
                // claim is an unknown delivery the restarted host holds for an orchestrator
                // decision; it is never retyped, so no receipt is owed.
                await f.RestartBeforeInterruptedDispatchEligibilityAsync(f.ReviewTaskId);
                await f.AssertUnknownPreTypingAttemptHeldAsync(f.ReviewTaskId, "review-evidence=");
                await f.AssertReviewSettledOnceHeldAsync();
                return;
            }
            await f.UseChildAsync("none");
        }
        var receipt = await f.WaitForReviewReceiptAsync();
        await f.AssertReviewSettledOnceAfterScansAsync(receipt);
        if (cut == "queue-inserted-before-outbox-link")
        {
            receipt.Note.QueueMessageId.ShouldBe(f.HeldReviewQueueId);
            await using var db = f.CreateContext();
            (await db.SessionQueuedMessages.CountAsync(m => m.SourceLandNotificationId == receipt.Note.Id)).ShouldBe(1);
        }
        if (cut == "prompt-before-verdict")
            receipt.WireText.ShouldContain(receipt.EvidenceId.ToString("N"));
        if (cut == "idle-lost-wakeup")
            Directory.GetFiles(f.Root, "notification-scan-*.observation.json").ShouldNotBeEmpty();
    }

    [Test]
    public async Task C488_ApprovalDeliveryCrashMatrix() => await C467_V26_HardCrashAfterQueueInsertReusesRow();

    [Test]
    public async Task C488_ApprovalEnqueueFailureRecovers() => await C467_V31_EnqueueFailureRecoversAutomatically();

    [Test]
    public async Task C488_ApprovalLostFlushRecovers() => await C467_V28_LostFlushWakeupRecoversOnIdleCaller();

    [Test]
    public async Task C488_ApprovalBusyCallerDoesNotBlock() => await C467_V23_BusyCallerDoesNotBlockAnotherLand();

    [Test]
    public async Task C488_ReviewEvidenceCrashRecovers()
    {
        await using var f = new LandDeliveryFixture();
        await f.InitializeAsync();
        await f.UseChildAsync("review-committed");
        await f.StartReviewDelegateAsync("raw");
        await f.ReleaseReviewReportAsync();
        await f.AssertReviewHeldAsync("settlement-committed-before-enqueue");
        await f.KillChildAsync();
        await f.UseChildAsync("none");
        var receipt = await f.WaitForReviewReceiptAsync();
        var again = await f.WaitForReviewReceiptAsync();
        again.EvidenceId.ShouldBe(receipt.EvidenceId);
        await f.AssertReviewSettledOnceAfterScansAsync(receipt);
    }

    // CARD-1584: each method selects at most two expanded cases (2 x 600 s).
    [Test]
    [Arguments("Sent-only")]
    [Arguments("QueuedUserPrompt")]
    public Task C494_ReviewReceiptRejectsFalseEvidence_Batch1(string arm) =>
        C494_ReviewReceiptRejectsFalseEvidence(arm);

    [Test]
    [Arguments("wrong-session")]
    [Arguments("wrong-id")]
    public Task C494_ReviewReceiptRejectsFalseEvidence_Batch2(string arm) =>
        C494_ReviewReceiptRejectsFalseEvidence(arm);

    [Test]
    [Arguments("wrong-sha")]
    [Arguments("partial-middle")]
    public Task C494_ReviewReceiptRejectsFalseEvidence_Batch3(string arm) =>
        C494_ReviewReceiptRejectsFalseEvidence(arm);

    [Test]
    [Arguments("old-sequence")]
    [Arguments("old-time")]
    public Task C494_ReviewReceiptRejectsFalseEvidence_Batch4(string arm) =>
        C494_ReviewReceiptRejectsFalseEvidence(arm);

    private async Task C494_ReviewReceiptRejectsFalseEvidence(string arm)
    {
        await using var f = new LandDeliveryFixture();
        await f.InitializeAsync(cut: "attempt");
        await f.StartReviewDelegateAsync("raw");
        await f.ReleaseReviewReportAsync();
        await f.SeedFalseReviewCandidateAsync(arm);
        await f.ReleaseBoundaryAsync("queue-before-typing");
        var receipt = await f.WaitForReviewReceiptAsync();
        receipt.ReviewedSha.ShouldBe(f.SourceSha);
        await using var db = f.CreateContext();
        var prompts = await db.TranscriptEntries.AsNoTracking().Where(p => p.AgentSessionId == f.CallerId
            && p.Kind == TranscriptKinds.UserPrompt && p.Text != null).ToListAsync();
        prompts.Count(p => PromptSubmissionMatch.IsCompleteIn(receipt.WireText, p.Text!)).ShouldBe(1);
    }

    private static string ReviewCut(string cut) => cut switch
    {
        "settlement-before-save" => "review-before-save",
        "settlement-before-commit" => "review-before-commit",
        "enqueue-exception" => "enqueue-errors",
        "queue-before-commit" => "review-queue-before-commit",
        "queue-inserted-before-outbox-link" => "review-queue-inserted",
        "queue-committed-before-wakeup" => "review-before-wakeup",
        "idle-lost-wakeup" => "idle-lost-wakeup",
        "before-typing" => "attempt",
        "prompt-before-verdict" => "verdict",
        _ => throw new ArgumentOutOfRangeException(nameof(cut)),
    };

    [Test]
    public async Task C488_ApprovalQueueInsertCrashReusesRow() => await C467_V26_HardCrashAfterQueueInsertReusesRow();

    [Test]
    public async Task C488_ApprovalReceiptSaveFailureNeverRetypes()
    {
        await C467_V30_ReceiptSaveFailureNeverRetypes("receipt");
        await C467_V30_ReceiptSaveFailureNeverRetypes("verdict");
    }

    [Test]
    public async Task C488_ApprovalPollingCannotConfirm() => await C467_V32_StatusPollingCannotDischargeUnreceivedOutcome("busy");

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C498_FailureOutcomeReachesCaller(bool busy)
    {
        await using var f = new LandDeliveryFixture();
        await f.InitializeAsync(busy);
        await f.ArrangeOutcomeAsync("execution-exception");
        await f.RequestAsync();
        await f.ReleaseExecutionAsync();
        if (busy)
        {
            await f.UntilProtocolAsync(async () =>
            {
                await using var db = f.CreateContext();
                var note = await db.AgentTaskLandNotifications.SingleOrDefaultAsync(n => n.TaskId == f.TaskId && n.Kind == LandNotificationKind.Outcome);
                return note is { QueueMessageId: not null, ConfirmedAt: null };
            }, "busy outcome queued");
            await f.ReleaseBusyAsync();
        }
        var note = await f.ReceiptAsync();
        await using (var db = f.CreateContext())
        {
            var terminal = await db.AgentTaskEvents.SingleAsync(e => e.Id == note.SourceEventId);
            terminal.Type.ShouldBe(AgentTaskEventType.LandRefused);
            var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == note.RequestId);
            request.TerminalFailureCode.ShouldBe("landing_io_error");
            request.FailureExceptionType.ShouldBe("LandingGitCommandException");
            request.FailureDiagnosticId.ShouldNotBeNull();
            (await db.AgentTaskLandings.CountAsync(o => o.TaskId == f.TaskId)).ShouldBe(0);
            note.Body.ShouldContain("landing_io_error; diagnostic=" + request.FailureDiagnosticId!.Value.ToString("N") + "; exception=LandingGitCommandException");
        }
        await f.AssertOnePromptAsync(note);
        (await f.StatusAsync()).ShouldContain("Land execution failure: landing_io_error; diagnostic ");
        (await f.StatusAsync()).ShouldContain("exception LandingGitCommandException");
    }
}
