using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;
using Mode = Antiphon.Tests.TestHelpers.LandReceiptScanHarness.ScriptedTranscriptRunner.Mode;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-1121 S2: the reconciler's negative receipt-scan cache over the real store, runtime ingest
/// and queue. A proof may omit only the receipt SELECT for a terminal destination whose committed
/// state is unchanged; every committed change, attempt or payload change, and every unknown keeps
/// today's scan, and transcript-confirmed prompts stay the only receipt.
/// </summary>
[Category("Integration")]
public sealed class AgentTaskLandReceiptWatermarkTests
{
    private const long Floor = LandReceiptScanHarness.Floor;

    private sealed record Pass(int Commands, int ReceiptSelects, int ReceiptRows, IReadOnlyList<long?> Floors,
        IReadOnlyList<Guid?> Sessions, int Pulls, IReadOnlyList<string> Sql, string Roster, int SessionProjections);

    private static async Task<Pass> PassAsync(LandReceiptScanHarness h, Guid noteId)
    {
        h.ResetCounters();
        await h.Service.ReconcileAsync(noteId, CancellationToken.None);
        var scans = h.Receipts.Scans;
        return new(h.Commands.Total, scans.Count, scans.Sum(s => s.Rows), scans.Select(s => s.Floor).ToList(),
            scans.Select(s => s.Session).ToList(), h.Runner.TotalPulls, scans.Select(s => s.Sql).ToList(), string.Join("\n---\n", h.Commands.Commands),
            h.SessionProjections);
    }

    private static async Task<IReadOnlyList<Pass>> PassesAsync(LandReceiptScanHarness h, Guid noteId, int count)
    {
        var passes = new List<Pass>();
        for (var i = 0; i < count; i++) passes.Add(await PassAsync(h, noteId));
        return passes;
    }

    /// <summary>
    /// The quiet cohort: 49 committed rows plus a TurnEnd ingested through the runtime before the
    /// enqueue pass, the keyed row typed once above <see cref="Floor"/>, the destination Stopped.
    /// </summary>
    private static async Task<(AgentTaskLandNotification Note, SessionQueuedMessage Row, IReadOnlyList<SessionRunnerTranscriptEvent> Events)>
        ArrangeAsync(LandReceiptScanHarness h, bool bodyAtFloor = false, Func<string, Func<long, (string, string)>?>? candidates = null,
            string? detail = null, Action<SessionQueuedMessage>? row = null, SessionStatus destination = SessionStatus.Stopped)
    {
        IReadOnlyList<SessionRunnerTranscriptEvent> events = [];
        var note = await h.SeedLinkedNoteAsync(detail, async seeded =>
            events = await h.SeedTranscriptAsync(h.SessionId, bodyAtFloor ? seeded.Body : "below the floor",
                candidate: candidates?.Invoke(seeded.Body)));
        var sent = await h.MarkSentAsync(note, row);
        await h.SetStatusAsync(h.SessionId, destination);
        await h.AssertCoherentAsync(h.SessionId);
        return (note, sent, events);
    }

    private static void ShouldNotHaveTyped(LandReceiptScanHarness h)
    {
        h.Bridge.Adapter.Inputs.ShouldBeEmpty("receipt reconciliation must never type");
        h.Runner.KillCalls.ShouldBe(0);
        h.Runner.GenerationStopCalls.ShouldBe(0);
    }

    private static async Task ShouldBeConfirmedAtAsync(LandReceiptScanHarness h, AgentTaskLandNotification note, long expected,
        long floor = Floor, bool? legacy = null, LandNotificationKind? kind = null, Guid? session = null)
    {
        var saved = await h.NoteAsync(note.Id);
        var oracle = await h.InMemoryFirstReceiptAsync(session ?? saved.ParentSessionId!.Value, floor, legacy ?? saved.IsLegacy, kind ?? saved.Kind, saved.Body);
        oracle.ShouldBe(expected, "the in-memory CARD-0641 rule over the committed rows");
        saved.State.ShouldBe(LandNotificationState.Confirmed);
        saved.ConfirmedAt.ShouldNotBeNull();
        saved.ConfirmingPromptSequence.ShouldBe(expected);
    }

    private static async Task ShouldStayOpenAsync(LandReceiptScanHarness h, AgentTaskLandNotification note,
        LandNotificationState state = LandNotificationState.AwaitingReceipt)
    {
        var saved = await h.NoteAsync(note.Id);
        saved.State.ShouldBe(state);
        saved.ConfirmedAt.ShouldBeNull();
        saved.ConfirmingPromptSequence.ShouldBeNull();
    }

    // V-3 -------------------------------------------------------------------------------------------

    [Test]
    [Timeout(180_000)]
    [Arguments("two-kind-outcome-404")]
    [Arguments("two-kind-outcome-cold-store")]
    [Arguments("one-kind-legacy-outcome-null-verdict-404")]
    [Arguments("dispatch-base-canceled-row")]
    [Arguments("task-completion-unprofiled-404")]
    [Arguments("two-kind-outcome-live-committed-row")]
    public async Task C1121_UnchangedTranscriptSkipsOnlyReceiptSelect(string shape, CancellationToken ct)
    {
        await using var h = await LandReceiptScanHarness.CreateAsync();
        var (note, row, events) = await ArrangeAsync(h, row: shape == "dispatch-base-canceled-row"
            ? r => r.Status = QueuedMessageStatus.Canceled : null);
        // CARD-1759 reloads an already-tracked note once, so each pass is one command under the old Single-plus-Reload budget.
        var expected = new[] { 5, 4, 4 };
        switch (shape)
        {
            case "two-kind-outcome-cold-store":
                // A restart: the store is first touched by the reconciler's own observation.
                await h.RestartAsync();
                expected = [6, 4, 4];
                break;
            case "one-kind-legacy-outcome-null-verdict-404":
                await h.UpdateNoteAsync(note.Id, n => n.IsLegacy = true);
                break;
            case "dispatch-base-canceled-row":
                await h.UpdateNoteAsync(note.Id, n => n.Kind = LandNotificationKind.DispatchBase);
                // CARD-1773: Canceled is terminal. Pass 1 loads the note, session and row, saves Canceled and
                // returns before the pull and receipt scan; passes 2 and 3 load the Canceled note and stop.
                // C1773_CanceledNoteDoesNotLateConfirm pins the no-late-confirm intent.
                expected = [4, 1, 1];
                break;
            case "task-completion-unprofiled-404":
                await h.UpdateNoteAsync(note.Id, n => n.Kind = LandNotificationKind.TaskCompletion);
                expected = [6, 5, 5]; // its existing delivery-generation SELECT, minus the CARD-1759 note reload
                break;
            case "two-kind-outcome-live-committed-row":
                // The runner still holds the session and answers one row the store already committed.
                // CARD-1549: durable admission adds the active AgentTasks Id/Attempt SELECT
                // and TurnEnd ApiCallId dedup SELECT. CARD-1403 folds session, identity and
                // MAX(sequence) reads into one prelude, offsetting those two commands on master.
                // RC 5a126f6fc instead takes d87adc576's exact [11,10,10] expectation.
                h.Runner.Transcript = Mode.Entries;
                h.Runner.NextEntries = _ => [events[5]];
                expected = [8, 7, 7];
                break;
        }

        var passes = await PassesAsync(h, note.Id, 3);

        if (shape == "two-kind-outcome-live-committed-row")
            Console.WriteLine(string.Join("\n----\n", passes.Select(p => p.Roster)));

        passes.Select(p => p.Commands).ShouldBe(expected, string.Join("\n----\n", passes.Select(p => p.Roster)));
        var metrics = h.Cache!.GetMetrics();
        if (shape == "dispatch-base-canceled-row")
        {
            // CARD-1773: a terminal Canceled note neither pulls nor scans, so the cache holds no proof.
            passes.Select(p => p.ReceiptSelects).ShouldBe([0, 0, 0]);
            passes.ShouldAllBe(p => p.Pulls == 0, "a Canceled note is terminal before the catch-up pull");
            metrics.Proofs.ShouldBe(0);
            metrics.Publishes.ShouldBe(0);
            metrics.Hits.ShouldBe(0);
        }
        else
        {
            passes.Select(p => p.ReceiptSelects).ShouldBe([1, 0, 0]);
            passes.Select(p => p.ReceiptRows).ShouldBe([48, 0, 0]);
            passes.ShouldAllBe(p => p.Pulls == 1, "the catch-up pull runs on every pass, hit or miss");
            passes[0].Floors.ShouldBe([Floor]);
            passes[0].Sessions.ShouldBe([h.SessionId]);
            if (shape == "one-kind-legacy-outcome-null-verdict-404")
                passes[0].Sql.Single().ShouldContain("t.\"Kind\" = 'UserPrompt'");
            else if (shape != "task-completion-unprofiled-404")
                passes[0].Sql.Single().ShouldContain("t.\"Kind\" IN ('UserPrompt', 'QueuedUserPrompt')");
            metrics.Proofs.ShouldBe(1);
            metrics.Publishes.ShouldBe(1);
            metrics.Hits.ShouldBe(2);
        }
        if (shape == "dispatch-base-canceled-row")
        {
            await ShouldStayOpenAsync(h, note, LandNotificationState.Canceled);
            (await h.NoteAsync(note.Id)).LastErrorCode.ShouldBe("queue_canceled_unconfirmed");
        }
        else
            await ShouldStayOpenAsync(h, note);
        var after = await h.RowAsync(row.Id);
        after.Status.ShouldBe(row.Status);
        after.SentAt.ShouldBe(row.SentAt);
        after.DeliveryAttempts.ShouldBe(row.DeliveryAttempts);
        ShouldNotHaveTyped(h);
    }

    // V-4 -------------------------------------------------------------------------------------------

    [Test]
    [Timeout(180_000)]
    [Arguments("matching-user-prompt")]
    [Arguments("matching-queued-user-prompt")]
    [Arguments("rebased-low-sequence-old-timestamp")]
    [Arguments("unrelated-assistant-text")]
    [Arguments("fence-prune-reseed")]
    [Arguments("ingest-lower-runner-sequence-after-reseed")]
    public async Task C1121_AnyCommittedChangeReopensFullScan(string change, CancellationToken ct)
    {
        await using var h = await LandReceiptScanHarness.CreateAsync();
        var (note, _, events) = await ArrangeAsync(h);
        var cached = await PassesAsync(h, note.Id, 2);
        cached.Select(p => p.ReceiptSelects).ShouldBe([1, 0], "a cached miss before the change");
        var store = h.Store!;
        var before = await store.ReadAsync(h.SessionId, ct);

        long? stored = null;
        switch (change)
        {
            case "matching-user-prompt":
                stored = (await h.IngestAsync(h.SessionId, (TranscriptKinds.UserPrompt, note.Body))).Single();
                break;
            case "matching-queued-user-prompt":
                stored = (await h.IngestAsync(h.SessionId, (TranscriptKinds.QueuedUserPrompt, note.Body))).Single();
                break;
            case "rebased-low-sequence-old-timestamp":
                stored = (await h.IngestEventsAsync(h.SessionId,
                    [h.Event(h.SessionId, 1, TranscriptKinds.UserPrompt, note.Body, DateTimeOffset.UtcNow.AddHours(-1))])).Single();
                stored.ShouldBe(before.LastSequence + 1, "a low runner sequence is rebased above the committed maximum");
                break;
            case "unrelated-assistant-text":
                await h.IngestAsync(h.SessionId, (TranscriptKinds.AssistantText, "unrelated assistant text"));
                break;
            case "fence-prune-reseed":
            case "ingest-lower-runner-sequence-after-reseed":
                await using (var mutation = await store.BeginMutationAsync([h.SessionId], ct))
                {
                    await using var db = h.Fixture();
                    // This synthetic reset discards only the action owning the removed row.
                    // No hosted action worker runs in this harness; keep all other custody.
                    var removed = db.TranscriptEntries.Where(t => t.AgentSessionId == h.SessionId && t.Sequence == Floor + 1);
                    (await db.SessionRuntimeActions.Where(a => a.AgentSessionId == h.SessionId
                            && removed.Any(t => t.Id == a.TranscriptEntryId))
                        .ExecuteDeleteAsync(ct)).ShouldBe(1);
                    (await db.TranscriptEntries.Where(t => t.AgentSessionId == h.SessionId && t.Sequence == Floor + 1)
                        .ExecuteDeleteAsync(ct)).ShouldBe(1);
                    await mutation.PublishCommittedAsync(ct);
                }
                var reseeded = await store.ReadAsync(h.SessionId, ct);
                reseeded.ResetEpoch.ShouldBe(before.ResetEpoch + 1);
                if (change == "ingest-lower-runner-sequence-after-reseed")
                    stored = (await h.IngestEventsAsync(h.SessionId,
                        [h.Event(h.SessionId, 3, TranscriptKinds.UserPrompt, note.Body)])).Single();
                break;
        }
        (await store.ReadAsync(h.SessionId, ct)).Revision.ShouldBeGreaterThan(before.Revision);

        var next = await PassAsync(h, note.Id);
        next.ReceiptSelects.ShouldBe(1, "a committed change reopens the full scan");
        next.Floors.ShouldBe([Floor], "the scan floor stays the keyed row's original baseline");
        var metrics = h.Cache!.GetMetrics();
        metrics.Hits.ShouldBe(1, "the pre-change proof is never reused");
        if (stored is long sequence)
        {
            sequence.ShouldBeGreaterThan(Floor);
            await ShouldBeConfirmedAtAsync(h, note, sequence);
            metrics.Proofs.ShouldBe(0, "confirmation removes the note's proof");
        }
        else
        {
            next.ReceiptRows.ShouldBe(change == "fence-prune-reseed" ? 47 : 48);
            await ShouldStayOpenAsync(h, note);
            metrics.Publishes.ShouldBe(2, "the new miss is certified against the new state");
            (await PassAsync(h, note.Id)).ReceiptSelects.ShouldBe(0, "and reused while that state holds");
        }
        ShouldNotHaveTyped(h);
    }

    // V-5 -------------------------------------------------------------------------------------------

    [Test]
    [Timeout(180_000)]
    [Arguments("lower-baseline-includes-existing-match")]
    [Arguments("attempts-increment")]
    [Arguments("expected-body-changed-to-existing-prompt")]
    [Arguments("queue-identity-changed")]
    [Arguments("legacy-flag-flip-widens-acceptance")]
    [Arguments("kind-flip")]
    public async Task C1121_AttemptAndPayloadChangesReopenOriginalFloor(string change, CancellationToken ct)
    {
        const long QueuedMatch = 30;
        await using var h = await LandReceiptScanHarness.CreateAsync();
        // The body is already committed AT the floor; the two acceptance arms also hold it as a
        // QueuedUserPrompt at 30. A suffix cursor at the previous LastSequence would hide both.
        var widening = change is "legacy-flag-flip-widens-acceptance" or "kind-flip";
        var (note, row, _) = await ArrangeAsync(h, bodyAtFloor: true, candidates: widening
            ? body => seq => seq == QueuedMatch ? (TranscriptKinds.QueuedUserPrompt, body) : (TranscriptKinds.UserPrompt, LandReceiptScanHarness.Filler(seq))
            : null);
        if (change == "legacy-flag-flip-widens-acceptance")
            await h.UpdateNoteAsync(note.Id, n => n.IsLegacy = true);
        if (change == "kind-flip")
            await h.UpdateNoteAsync(note.Id, n => n.Kind = LandNotificationKind.DispatchBase);
        var cached = await PassesAsync(h, note.Id, 2);
        cached.Select(p => p.ReceiptSelects).ShouldBe([1, 0], "a cached miss before the change");
        await ShouldStayOpenAsync(h, note);

        long? confirmAt = null;
        var floor = Floor;
        switch (change)
        {
            case "lower-baseline-includes-existing-match":
                floor = Floor - 1;
                await h.UpdateRowAsync(row.Id, r => r.LastDeliveryBaselineSequence = Floor - 1);
                confirmAt = Floor;
                break;
            case "attempts-increment":
                await h.UpdateRowAsync(row.Id, r => r.DeliveryAttempts = 2);
                break;
            case "expected-body-changed-to-existing-prompt":
                var text = LandReceiptScanHarness.Filler(20);
                await h.UpdateNoteAsync(note.Id, n => n.Body = text);
                await h.UpdateRowAsync(row.Id, r => r.Body = text);
                confirmAt = 20;
                break;
            case "queue-identity-changed":
            {
                var second = await h.Bridge.SeedPendingMessageAsync(note.Body, h.SessionId, deliveryAttempts: 1,
                    baselineSequence: Floor, origin: QueuedMessageOrigin.Delegation, status: QueuedMessageStatus.Sent);
                await h.UpdateNoteAsync(note.Id, n => n.QueueMessageId = second);
                break;
            }
            case "legacy-flag-flip-widens-acceptance":
                await h.UpdateNoteAsync(note.Id, n => n.IsLegacy = false);
                confirmAt = QueuedMatch;
                break;
            case "kind-flip":
                await h.UpdateNoteAsync(note.Id, n => n.Kind = LandNotificationKind.Outcome);
                confirmAt = QueuedMatch;
                break;
        }

        var next = await PassAsync(h, note.Id);
        next.ReceiptSelects.ShouldBe(1, "an attempt or payload change reopens the full scan");
        next.Floors.ShouldBe([floor], "the floor is the keyed row's current baseline, never a cached cursor");
        var metrics = h.Cache!.GetMetrics();
        metrics.Hits.ShouldBe(1);
        if (confirmAt is long sequence)
        {
            await ShouldBeConfirmedAtAsync(h, note, sequence, floor);
            metrics.Proofs.ShouldBe(0);
        }
        else
        {
            await ShouldStayOpenAsync(h, note);
            metrics.Publishes.ShouldBe(2, "the new miss is bound to the changed attempt or row");
            (await PassAsync(h, note.Id)).ReceiptSelects.ShouldBe(0);
            if (change == "queue-identity-changed")
            {
                // The new proof names the new row: re-keying back is a different context again.
                await h.UpdateNoteAsync(note.Id, n => n.QueueMessageId = row.Id);
                (await PassAsync(h, note.Id)).ReceiptSelects.ShouldBe(1);
            }
        }
        ShouldNotHaveTyped(h);
    }

    // V-6 -------------------------------------------------------------------------------------------

    [Test]
    [Timeout(180_000)]
    [Arguments("store-absent")]
    [Arguments("store-disabled")]
    [Arguments("destination-running")]
    [Arguments("destination-starting")]
    [Arguments("runner-404-with-retained-persist-failure")]
    [Arguments("runner-pull-persist-fails")]
    [Arguments("timestamp-only-baseline")]
    [Arguments("profiled-completion")]
    [Arguments("pointer-headline-row")]
    [Arguments("legacy-check-note")]
    [Arguments("oversized-body")]
    [Arguments("cache-clock-fault")]
    [Arguments("fallback-confirms-with-unavailable-runner")]
    public async Task C1121_UnknownEvidenceUsesExistingScan(string evidence, CancellationToken ct)
    {
        // CARD-1163: a proof has to exist before the clock faults, or TryReuse never reads it.
        var clock = evidence == "cache-clock-fault" ? new FaultAfterPublishClock() : null;
        await using var h = await LandReceiptScanHarness.CreateAsync(new()
        {
            StoreEnabled = evidence != "store-disabled",
            CacheClock = clock,
        });
        var (note, row, _) = await ArrangeAsync(h,
            candidates: evidence == "fallback-confirms-with-unavailable-runner"
                ? body => seq => seq == Floor + 1 ? (TranscriptKinds.UserPrompt, body) : (TranscriptKinds.UserPrompt, LandReceiptScanHarness.Filler(seq))
                : null,
            row: evidence == "timestamp-only-baseline" ? r => r.LastDeliveryBaselineSequence = null : null,
            destination: evidence switch
            {
                "destination-running" => SessionStatus.Running,
                "destination-starting" => SessionStatus.Starting,
                _ => SessionStatus.Stopped,
            });
        if (evidence == "store-absent")
        {
            // Production ingestion needs its real store. Remove it only from the restarted
            // observer, after setup committed the transcript, before any measured pass.
            await h.RestartAsync(store: false);
            h.Store.ShouldBeNull("the optional dependency must actually be absent");
        }
        int[]? commands = null;
        switch (evidence)
        {
            case "runner-404-with-retained-persist-failure":
                h.SaveFault.Armed = true;
                await h.IngestAsync(h.SessionId, (TranscriptKinds.AssistantText, "a write that never commits"));
                h.SaveFault.Armed = false;
                h.Runtime.TryGetTranscriptPersistFailure(h.SessionId, out _).ShouldBeTrue();
                break;
            case "runner-pull-persist-fails":
                // The runner holds a new row on every pull; its insert (and its stub) is refused.
                h.Runner.Transcript = Mode.Entries;
                h.Runner.NextEntries = session => [h.Event(session, 0, TranscriptKinds.AssistantText, "refused",
                    uuid: LandReceiptScanHarness.RejectTranscriptUuid.Prefix + Guid.NewGuid().ToString("N"))];
                break;
            case "profiled-completion":
            {
                var wire = note.Body;
                await h.UpdateNoteAsync(note.Id, n =>
                {
                    n.Kind = LandNotificationKind.TaskCompletion;
                    n.CompletionSnapshotJson = "{}";
                    n.CompletionDeliveryJson = TaskCompletionNotification.SerializeDelivery(new TaskCompletionNotification.Delivery(
                        TaskCompletionNotification.SnapshotVersion, "raw", wire, wire, TaskCompletionNotification.Sha256(wire),
                        [row.Id], null, null, DateTime.UtcNow));
                });
                commands = [6, 6, 6]; // delivery-generation SELECT every pass, minus the CARD-1759 note reload
                break;
            }
            case "pointer-headline-row":
                await h.UpdateRowAsync(row.Id, r =>
                {
                    r.RemoteSpillBody = note.Body;
                    r.Body = TypedBodySpill.PointerHeadline + "\nRead " + TypedBodySpill.InboxRelativePath(r.Id.ToString("D"));
                });
                break;
            case "legacy-check-note":
                await h.UpdateNoteAsync(note.Id, n => n.Kind = LandNotificationKind.LegacyCheckNote);
                break;
            case "oversized-body":
                // An ordinary body, equal on note and row, refused only for its size.
                var oversized = note.Body + "\n" + new string('d', LandReceiptScanCache.MaxExpectedTextChars);
                oversized.Length.ShouldBeGreaterThan(LandReceiptScanCache.MaxExpectedTextChars);
                await h.UpdateNoteAsync(note.Id, n => n.Body = oversized);
                await h.UpdateRowAsync(row.Id, r => r.Body = oversized);
                break;
        }

        if (evidence == "cache-clock-fault")
        {
            var published = await PassAsync(h, note.Id);
            published.ReceiptSelects.ShouldBe(1);
            published.Pulls.ShouldBe(1);
            var beforeFault = h.Cache!.GetMetrics();
            beforeFault.Publishes.ShouldBe(1);
            beforeFault.Proofs.ShouldBe(1);
            beforeFault.Hits.ShouldBe(0);
            clock!.Fault = true;

            var refused = await PassAsync(h, note.Id);
            var savedFault = await h.NoteAsync(note.Id);
            // PC-13 witness: removing TryReuse's catch records notification_reconcile_failed here.
            savedFault.LastErrorCode.ShouldBeNull();
            savedFault.EnqueueAttempts.ShouldBe(note.EnqueueAttempts, "a refusal is never a failed reconcile");
            savedFault.State.ShouldBe(LandNotificationState.AwaitingReceipt);
            savedFault.ConfirmedAt.ShouldBeNull();
            refused.ReceiptSelects.ShouldBe(1, "a clock fault after a published proof refuses reuse and rescans");
            refused.Pulls.ShouldBe(1);
            var afterFault = h.Cache.GetMetrics();
            afterFault.Hits.ShouldBe(0);
            afterFault.Publishes.ShouldBe(1);
            afterFault.Proofs.ShouldBe(1);
            afterFault.Refusals.GetValueOrDefault("cache-fault").ShouldBe(1);
            ShouldNotHaveTyped(h);
            return;
        }

        var passes = await PassesAsync(h, note.Id, 3);

        if (evidence == "fallback-confirms-with-unavailable-runner")
        {
            passes[0].ReceiptSelects.ShouldBe(1);
            passes[0].Pulls.ShouldBe(1);
            await ShouldBeConfirmedAtAsync(h, note, Floor + 1);
        }
        else
        {
            passes.Select(p => p.ReceiptSelects).ShouldBe([1, 1, 1], "unknown evidence keeps today's scan every pass");
            passes.ShouldAllBe(p => p.Pulls == 1);
            if (commands is not null)
                passes.Select(p => p.Commands).ShouldBe(commands, string.Join("\n----\n", passes.Select(p => p.Roster)));
            var saved = await h.NoteAsync(note.Id);
            saved.State.ShouldBe(LandNotificationState.AwaitingReceipt);
            saved.ConfirmedAt.ShouldBeNull();
            saved.EnqueueAttempts.ShouldBe(note.EnqueueAttempts, "a refusal is never a failed reconcile");
            saved.LastErrorCode?.ShouldNotStartWith("notification_reconcile_failed");
            if (evidence is "store-absent" or "store-disabled" or "destination-running")
                saved.LastErrorCode.ShouldBeNull();
        }
        var metrics = h.Cache!.GetMetrics();
        metrics.Proofs.ShouldBe(0);
        metrics.Publishes.ShouldBe(0);
        metrics.Hits.ShouldBe(0);
        ShouldNotHaveTyped(h);
    }

    // V-10, rewritten by CARD-1157 D-5 -------------------------------------------------------------

    /// <summary>
    /// CARD-1157 D-5. B holds the complete body at 15 as a runtime-ingested <c>UserPrompt</c>. When the
    /// keyed row was sent to B and D-2 holds, the scan reads B and confirms from that prompt. Equal ids
    /// or a row still on the parent scan the parent as CARD-1121 did. The arms replace the CARD-1121
    /// <c>cached-stays-open</c>, <c>parent-rehomed-to-row-destination</c> and <c>row-destination-changed</c> arms.
    /// </summary>
    [Test]
    [Timeout(180_000)]
    [Arguments("row-destination-confirms")]
    [Arguments("parent-equals-row-destination")]
    [Arguments("row-equals-parent-miss")]
    public async Task C1121_ForeignDestinationFollowsKeyedRow(string arm, CancellationToken ct)
    {
        await using var h = await LandReceiptScanHarness.CreateAsync();
        var parent = h.SessionId;
        var (note, row, _) = await ArrangeAsync(h);
        // B's generation is one hour before A's, so a stamp built from A's StartedAt cannot vouch for B.
        var parentStartedAt = await h.StartedAtAsync(parent);
        var other = await h.AddSessionAsync(SessionStatus.Stopped, parentStartedAt.AddHours(-1));
        var atOther = (await h.IngestEventsAsync(other, [h.Event(other, Floor + 5, TranscriptKinds.UserPrompt, note.Body)])).Single();
        atOther.ShouldBe(Floor + 5);
        if (arm != "row-equals-parent-miss")
            row = await h.MarkSentAsync(note, destination: other);
        if (arm == "parent-equals-row-destination")
            await h.UpdateNoteAsync(note.Id, n => n.ParentSessionId = other);
        row.AgentSessionId.ShouldBe(arm == "row-equals-parent-miss" ? parent : other);
        await h.AssertCoherentAsync(parent);
        await h.AssertCoherentAsync(other);
        h.Runner.Transcript.ShouldBe(Mode.NotFound);

        var passes = await PassesAsync(h, note.Id, 3);

        var rosters = string.Join("\n----\n", passes.Select(p => p.Roster));
        var metrics = h.Cache!.GetMetrics();
        switch (arm)
        {
            case "row-destination-confirms":
            {
                passes[0].Sessions.ShouldBe([other], "the scan follows the keyed row to B");
                passes[0].Floors.ShouldBe([Floor]);
                passes.Select(p => p.Commands).ShouldBe([6, 1, 1], rosters);
                passes.Select(p => p.ReceiptSelects).ShouldBe([1, 0, 0]);
                passes.Select(p => p.SessionProjections).ShouldBe([2, 0, 0], "the parent projection and the D-3 projection of B");
                await ShouldBeConfirmedAtAsync(h, note, atOther, session: other);
                metrics.Publishes.ShouldBe(0);
                metrics.Proofs.ShouldBe(0);
                // A second note arranged the same way, reconciled with no cache registered: the
                // cache is not what confirms.
                await h.SetStatusAsync(parent, SessionStatus.Running);
                var control = await h.SeedLinkedNoteAsync();
                await h.SetStatusAsync(parent, SessionStatus.Stopped);
                var controlDestination = await h.AddSessionAsync(SessionStatus.Stopped, parentStartedAt.AddHours(-1));
                (await h.IngestEventsAsync(controlDestination,
                    [h.Event(controlDestination, Floor + 5, TranscriptKinds.UserPrompt, control.Body)])).Single().ShouldBe(atOther);
                var controlRow = await h.MarkSentAsync(control, destination: controlDestination);
                await using var db = h.Fixture();
                var today = new AgentTaskLandNotificationService(
                    new LandNotificationStore(db), new EfUnitOfWork(db), h.Bridge.Queue, new CompletionNoteFlushQueue(),
                    h.Runtime, TimeProvider.System);
                for (var i = 0; i < 3; i++) await today.ReconcileAsync(control.Id, ct);
                var a = await h.NoteAsync(note.Id);
                var b = await h.NoteAsync(control.Id);
                (a.State, a.ConfirmingPromptSequence, a.LastErrorCode, a.EnqueueAttempts, a.ParentSessionId, a.QueueMessageId is null)
                    .ShouldBe((b.State, b.ConfirmingPromptSequence, b.LastErrorCode, b.EnqueueAttempts, b.ParentSessionId, b.QueueMessageId is null));
                b.ConfirmedAt.ShouldNotBeNull();
                (await h.RowAsync(controlRow.Id)).AgentSessionId.ShouldBe(controlDestination);
                break;
            }
            case "parent-equals-row-destination":
            {
                // D-2 is false on equal ids: the parent scan is already B, with no second SELECT.
                passes[0].Sessions.ShouldBe([other]);
                passes[0].Floors.ShouldBe([Floor]);
                passes.Select(p => p.Commands).ShouldBe([5, 1, 1], rosters);
                passes.Select(p => p.ReceiptSelects).ShouldBe([1, 0, 0]);
                passes.Select(p => p.SessionProjections).ShouldBe([1, 0, 0]);
                await ShouldBeConfirmedAtAsync(h, note, atOther);
                break;
            }
            case "row-equals-parent-miss":
            {
                // The row stayed on A: today's parent scan and parent proof, although B holds the body.
                passes.Select(p => p.Commands).ShouldBe([5, 4, 4], rosters);
                passes.Select(p => p.ReceiptSelects).ShouldBe([1, 0, 0]);
                passes.Select(p => p.SessionProjections).ShouldBe([1, 1, 1]);
                passes[0].ReceiptRows.ShouldBe(48);
                passes[0].Sessions.ShouldBe([parent]);
                await ShouldStayOpenAsync(h, note);
                metrics.Publishes.ShouldBe(1);
                (await h.InMemoryFirstReceiptAsync(other, Floor, false, LandNotificationKind.Outcome, note.Body))
                    .ShouldBe(atOther, "a receipt exists on B and is not this row's delivery");
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(arm), arm, null);
        }
        var after = await h.RowAsync(row.Id);
        after.Status.ShouldBe(row.Status);
        after.SentAt.ShouldBe(row.SentAt);
        after.DeliveryAttempts.ShouldBe(row.DeliveryAttempts);
        after.AgentSessionId.ShouldBe(row.AgentSessionId);
        (await h.StatusAsync(parent)).ShouldBe(SessionStatus.Stopped);
        (await h.StatusAsync(other)).ShouldBe(SessionStatus.Stopped);
        ShouldNotHaveTyped(h);
    }

    // V-11 ------------------------------------------------------------------------------------------

    [Test]
    [Timeout(180_000)]
    [Arguments("running-destination-real-delivery")]
    [Arguments("relaunch-after-cached-miss")]
    public async Task C1121_RealQueueDeliveryIsNeverHiddenByTheCache(string arm, CancellationToken ct)
    {
        await using var h = await LandReceiptScanHarness.CreateAsync();
        if (arm == "running-destination-real-delivery")
        {
            // Master's Claude input guard needs a current, generation-bound clear observation.
            // This is a positive delivery witness; the default fake deliberately has none.
            await h.Bridge.Adapter.EnableClaudeDialogObservationAsync(h.ConnectionString, h.SessionId);
            AgentTaskLandNotification note = null!;
            // A body that fits one write, so the queue types it whole rather than spilling it.
            note = await h.SeedLinkedNoteAsync("C1121 real delivery outcome", beforeEnqueue: async seeded =>
                await h.SeedTranscriptAsync(h.SessionId));
            await h.AssertCoherentAsync(h.SessionId);
            // The real queue types the keyed row; the submission lands through the runtime ingest.
            // CARD-1259: finish routing the seeded actions before asking the queue to type.
            await h.Bridge.Provider.GetRequiredService<SessionRuntimeActionCoordinator>().DrainPageAsync(h.SessionId, ct);
            await h.Bridge.Queue.FlushIfIdleAsync(h.SessionId, ct);
            h.Bridge.Adapter.SubmittedBodies.ShouldNotBeEmpty();
            var row = await h.RowAsync(note.QueueMessageId!.Value);
            row.Status.ShouldBe(QueuedMessageStatus.Sent);
            row.DeliveryAttempts.ShouldBeGreaterThan(0);
            var floor = row.LastDeliveryBaselineSequence.ShouldNotBeNull();

            var pass = await PassAsync(h, note.Id);
            pass.ReceiptSelects.ShouldBe(1);
            row.Body.ShouldBe(note.Body, "typed whole");
            var confirmed = await h.InMemoryFirstReceiptAsync(h.SessionId, floor, false, LandNotificationKind.Outcome, note.Body);
            await ShouldBeConfirmedAtAsync(h, note, confirmed.ShouldNotBeNull(), floor);
            h.Cache!.GetMetrics().Publishes.ShouldBe(0, "a live destination is never certified (A-1)");
            h.Runner.KillCalls.ShouldBe(0);
            h.Runner.GenerationStopCalls.ShouldBe(0);
        }
        else
        {
            var (note, _, _) = await ArrangeAsync(h);
            (await PassesAsync(h, note.Id, 2)).Select(p => p.ReceiptSelects).ShouldBe([1, 0]);
            // The recipient comes back to life and takes the prompt the way the launch path does.
            await h.SetStatusAsync(h.SessionId, SessionStatus.Running);
            await h.Bridge.Adapter.OnSubmitted!(note.Body);
            var next = await PassAsync(h, note.Id);
            next.ReceiptSelects.ShouldBe(1, "a running destination is outside the whitelist");
            var max = (await h.Store!.ReadAsync(h.SessionId, ct)).LastSequence;
            await ShouldBeConfirmedAtAsync(h, note, max - 1); // the prompt, then its TurnEnd
            ShouldNotHaveTyped(h);
        }
    }

    /// <summary>CARD-1163. Live until <see cref="Fault"/> is set, then <see cref="GetTimestamp"/> throws.</summary>
    private sealed class FaultAfterPublishClock : TimeProvider
    {
        private readonly TimeProvider inner = TimeProvider.System;
        public bool Fault { get; set; }
        public override long TimestampFrequency => inner.TimestampFrequency;
        public override long GetTimestamp() => Fault
            ? throw new InvalidOperationException("cache clock fault")
            : inner.GetTimestamp();
    }
}
