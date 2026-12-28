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

/// <summary>
/// CARD-2809. A refocus types <c>/compact</c> into an always-on session. Claude needs up to about two minutes for it
/// and writes no prompt, while the queue gives up after 30 s plus 20 s (the production values, used here). An
/// unconfirmed delivery ends and restarts an always-on session, so it must not count for a compaction still running.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
[Category("Slow")]
public class C2809RefocusAlwaysOnTests
{
    private const string Brief = "[antiphon-task:12345678] the brief that follows the refocus";
    private const string Draft = "half a sentence of a person";
    private const string Pasted = "[Pasted text #1 +3 lines]";
    private const string LongCompact = "/compact Keep only what the next work needs:\n- the open question\n- the files that changed\n- what is still owed to the caller";
    private static readonly string Compact = DispatchRefocusIdentity.Body("/compact", "the new task");
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Test]
    [Arguments("boundary")]
    [Arguments("working")]
    [Arguments("runner-away")]
    [Arguments("clock-behind")]
    [Arguments("failed")]
    [Arguments("hung")]
    public async Task C2809_A_refocus_of_two_minutes_keeps_the_session(string shape)
    {
        await using var h = await CreateAsync();
        AfterCompact(h, async () =>
        {
            if (shape == "working") await h.MarkWorkingAsync();
            h.Adapter.ThrowOnRenderedSnapshot = shape == "runner-away";
        });

        await RefocusAsync(h);

        h.Adapter.KillGenerationCalls.ShouldBeEmpty("the compaction is still running when the queue stops waiting");
        var row = await RowAsync(h, Compact);
        (row.Status, row.DeliveryVerdict, row.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Sent, null, 1));
        h.Adapter.ThrowOnRenderedSnapshot = false;
        await h.SeedPendingMessageAsync(Brief, origin: QueuedMessageOrigin.Delegation);

        var write = row.LastDeliveryStartedAt!.Value;
        await FlushAtAsync(h, write.AddSeconds(100));
        h.Adapter.SubmittedBodies.ShouldBe([Compact], "the brief waits for the compaction");

        if (shape is "boundary" or "working" or "runner-away" or "clock-behind")
            await BoundaryAsync(h, shape == "clock-behind" ? write.AddSeconds(-1) : write.AddSeconds(111));
        await FlushAtAsync(h, write.AddSeconds(112));
        if (shape is "clock-behind" or "failed" or "hung")
        {
            h.Adapter.SubmittedBodies.ShouldBe([Compact], "no receipt yet");
            if (shape == "hung") h.Adapter.OnSubmitted = _ => Task.CompletedTask;
            await FlushAtAsync(h, write.AddMinutes(5));
        }

        h.Adapter.SubmittedBodies.ShouldBe([Compact, Brief]);
        if (shape == "hung")
            h.Adapter.KillGenerationCalls.Count.ShouldBe(1, "the first ordinary message after the five minutes finds the hang");
        else
            h.Adapter.KillGenerationCalls.ShouldBeEmpty();
    }

    /// <summary>
    /// The person types into the empty box Claude shows while it compacts, after the last Enter of the queue or after
    /// the first. The refocus is one line, which Claude never collapses, so a pasted text there is the person's too.
    /// </summary>
    [Test]
    [Arguments(Draft, 3, false)]
    [Arguments(Draft, 3, true)]
    [Arguments(Draft, 1, false)]
    [Arguments(Pasted, 1, false)]
    public async Task C2809_A_draft_typed_during_the_refocus_keeps_the_session(string draft, int afterEnter, bool finished)
    {
        await using var h = await CreateAsync();
        AfterCompact(h, () => Task.CompletedTask);
        TypeDraft(h, draft, afterEnter);

        await RefocusAsync(h);

        h.Adapter.KillGenerationCalls.ShouldBeEmpty("the draft is not the command, so the command was submitted");
        var row = await RowAsync(h, Compact);
        (row.Status, row.DeliveryVerdict, row.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Sent, null, 1));
        await h.SeedPendingMessageAsync(Brief, origin: QueuedMessageOrigin.Delegation);

        var write = row.LastDeliveryStartedAt!.Value;
        if (finished)
            await BoundaryAsync(h, write.AddSeconds(24));
        await FlushAtAsync(h, write.AddSeconds(100));
        h.Adapter.ComposerText.ShouldBe(draft, "the queue must not press Enter on a person's draft");
        h.Adapter.SubmittedBodies.ShouldBe([Compact]);

        h.Adapter.PrimeComposer(string.Empty);
        if (!finished)
            await BoundaryAsync(h, write.AddSeconds(111));
        await FlushAtAsync(h, write.AddSeconds(112));
        h.Adapter.SubmittedBodies.ShouldBe([Compact, Brief]);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
    }

    /// <summary>"Send now" keeps no queue row, so nothing remembered the command once the wait was over.</summary>
    [Test]
    [Arguments("waited")]
    [Arguments("caller-gone")]
    [Arguments("runner-away")]
    public async Task C2809_A_compact_sent_now_keeps_the_session_and_holds_the_next_message(string shape)
    {
        await using var h = await CreateAsync();
        using var caller = new CancellationTokenSource();
        AfterCompact(h, () => shape == "caller-gone" ? caller.CancelAsync() : Task.CompletedTask);
        var enters = 0;
        h.Adapter.BeforeConditionalAdmission = (request, _) =>
        {
            h.Adapter.ConditionalOutcomeOverride = shape == "runner-away" && request.Input == "\r" && ++enters == 2
                ? ConditionalInputOutcomes.ObservationUnknown : null;
            return Task.CompletedTask;
        };
        var write = h.Now;

        var answer = await Should.ThrowAsync<Exception>(() =>
            h.Queue.EnqueueAsync(h.SessionId, Compact, MessageSendMode.Now, caller.Token));

        h.Adapter.KillGenerationCalls.ShouldBeEmpty("the compaction is still running");
        InputDeliveryUncertainException.Is(answer).ShouldBeTrue("the caller hears that the result is unknown");
        await h.Queue.EnqueueAsync(h.SessionId, Brief, MessageSendMode.WhenIdle, Ct);
        h.Adapter.SubmittedBodies.ShouldBe([Compact], "Claude would not record it in time, and that ends the session too");

        await BoundaryAsync(h, write.AddSeconds(111));
        await FlushAtAsync(h, write.AddSeconds(112));
        h.Adapter.SubmittedBodies.ShouldBe([Compact, Brief]);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
    }

    [Test]
    public async Task C2809_A_compact_sent_now_of_which_nothing_left_is_not_kept()
    {
        await using var h = await CreateAsync();
        using var caller = new CancellationTokenSource();
        h.Adapter.BeforeRenderedSnapshot = caller.Cancel;

        await Should.ThrowAsync<OperationCanceledException>(() =>
            h.Queue.EnqueueAsync(h.SessionId, Compact, MessageSendMode.Now, caller.Token));

        h.Adapter.Inputs.ShouldBeEmpty();
        await using var db = BridgeQueueHarness.CreateContext();
        (await db.SessionQueuedMessages.AnyAsync(m => m.AgentSessionId == h.SessionId)).ShouldBeFalse();
    }

    /// <summary>
    /// Control. A command that never left the box is a wedged terminal, as for every message. Claude shows one of
    /// several lines whole, as a placeholder, or only with its last lines.
    /// </summary>
    [Test]
    [Arguments(MessageSendMode.WhenIdle, "whole")]
    [Arguments(MessageSendMode.WhenIdle, "placeholder")]
    [Arguments(MessageSendMode.WhenIdle, "last-lines")]
    [Arguments(MessageSendMode.Now, "whole")]
    [Arguments(MessageSendMode.Now, "placeholder")]
    [Arguments(MessageSendMode.Now, "last-lines")]
    public async Task C2809_A_compact_that_stays_in_the_box_still_restarts_the_session(MessageSendMode mode, string shown)
    {
        await using var h = await CreateAsync();
        h.Adapter.SwallowSubmits = int.MaxValue;
        h.Adapter.ConditionalInputWritten = request =>
        {
            if (request.Input != "\r" && shown != "whole")
                h.Adapter.PrimeComposer(shown == "placeholder" ? Pasted : LongCompact[LongCompact.IndexOf("- the files")..]);
        };

        var send = () => h.Queue.EnqueueAsync(h.SessionId, shown == "whole" ? Compact : LongCompact, mode, Ct);
        if (mode == MessageSendMode.Now)
            (await Should.ThrowAsync<Exception>(send)).ShouldBeOfType<ConflictException>();
        else await send();

        h.Adapter.KillGenerationCalls.Count.ShouldBe(1);
        h.Adapter.Inputs.Count(i => i == "\r").ShouldBe(3, "a command that stands in the box still gets its Enter again");
    }

    /// <summary>Control. An ordinary message has no receipt of its own, so only a person's draft keeps the session (CARD-2849).</summary>
    [Test]
    [Arguments(false, 1)]
    [Arguments(true, 0)]
    public async Task C2809_An_ordinary_message_without_a_record_still_restarts_the_session(bool draft, int restarts)
    {
        await using var h = await CreateAsync();
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;
        if (draft) TypeDraft(h, Draft, afterEnter: 3);

        await h.Queue.EnqueueAsync(h.SessionId, "an ordinary message", MessageSendMode.WhenIdle, Ct);

        h.Adapter.KillGenerationCalls.Count.ShouldBe(restarts);
    }

    private static async Task<BridgeQueueHarness> CreateAsync()
    {
        var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            AlwaysOn = true,
            TimeProvider = QueueTestClock.SkippingDelays(),
            ConfigureDeliveryVerification = v =>
            {
                v.EvidenceTimeoutSeconds = 20;
                v.PollIntervalMs = 500;
                v.TranscriptConfirmTimeoutSeconds = 30;
                v.ReEnterIntervalSeconds = 7;
                v.PostFailureConfirmGraceSeconds = 20;
            },
        });
        await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        return h;
    }

    // As the dispatcher sends it before unrelated work (AgentTaskDispatcher.DeliverReuseMessagesAsync).
    private static Task RefocusAsync(BridgeQueueHarness h) =>
        h.Queue.EnqueueAsync(h.SessionId, Compact, MessageSendMode.WhenIdle, Ct, origin: QueuedMessageOrigin.Delegation);

    // Claude 2.1.327 and later record no prompt for the command, only the boundary at the end.
    private static void AfterCompact(BridgeQueueHarness h, Func<Task> then)
    {
        var record = h.Adapter.OnSubmitted!;
        h.Adapter.OnSubmitted = body => body == Compact ? then() : record(body);
    }

    private static void TypeDraft(BridgeQueueHarness h, string draft, int afterEnter)
    {
        var enters = 0;
        h.Adapter.ConditionalInputWritten = request =>
        {
            if (request.Input == "\r" && ++enters == afterEnter)
                h.Adapter.PrimeComposer(draft);
        };
    }

    private static Task BoundaryAsync(BridgeQueueHarness h, DateTime at) =>
        StoreAwareTranscript.WriteAsync(h.Provider, h.SessionId, () =>
            h.InsertTranscriptEntryAsync(TranscriptKinds.CompactBoundary, "Context compacted (manual)", timestamp: at));

    private static async Task FlushAtAsync(BridgeQueueHarness h, DateTime at)
    {
        if (at > h.Now)
            ((ScaledTimeProvider)h.Clock).Advance(at - h.Now);
        await h.Queue.FlushIfIdleAsync(h.SessionId, Ct);
    }

    private static async Task<SessionQueuedMessage> RowAsync(BridgeQueueHarness h, string body)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == h.SessionId && m.Body == body);
    }
}
