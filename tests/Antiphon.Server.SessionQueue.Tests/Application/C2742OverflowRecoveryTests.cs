using Antiphon.Agents.Pty;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;
using static Antiphon.Agents.Pty.Tests.C2742OverflowedComposerFixtures;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2742 S1 (V-18). A typed Claude draft taller than the screen (the d88c021e final frame) used
/// to read Unknown on the server and the runner alike, so interrupted recovery never pressed Enter.
/// Both now read an occupied box: recovery presses Enter only and the transcript confirms it.
/// S1 reaches production only with a runner rollout, so the two mixed versions are pinned too:
/// <list type="bullet">
/// <item>a new server with an old runner: the runner still reads Unknown, so the dialog withhold
/// holds, nothing is typed and the S2 Error speaks (CARD-2488 custody, as before S1);</item>
/// <item>an old server with a new runner: the old server reads the box with
/// <see cref="ClaudeScreen.TryReadComposer"/> only, which is false on this frame
/// (<c>C2742OverflowedComposerTests</c> V-13), and an unreadable box leaves the row untouched
/// however Clear the runner reads.</item>
/// </list>
/// An old server with an old runner is today's held state (<c>C2742UnconfirmedTypingAlarmTests</c>).
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
[Category("Slow")]
public class C2742OverflowRecoveryTests
{
    private const string Body = "[antiphon-task:ffffffff] role=Review tier=High workspace=Worktree brief";

    private static AppDbContext CreateContext() => BridgeQueueHarness.CreateContext();

    // The runner build before S1: its Observe is unchanged except for the overflow arm, which it lacks.
    private static ClaudeDialogObservation PreS1Runner(string screen) =>
        ClaudeScreen.TryReadComposer(screen, out _)
            ? ClaudeDialogObservation.Observe(screen)
            : new(ClaudeDialogState.Unknown);

    private static async Task<(BridgeQueueHarness H, Guid Id)> CreateInterruptedAsync(string screen)
    {
        var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            TimeProvider = QueueTestClock.SkippingDelays(),
            ConfigureDeliveryVerification = v => v.PostFailureConfirmGraceSeconds = 0,
        });
        var baseline = await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        var id = await h.SeedPendingMessageAsync(Body, deliveryAttempts: 1, baselineSequence: baseline,
            status: QueuedMessageStatus.Sent, lastDeliveryStartedAt: h.Now - TimeSpan.FromMinutes(4));
        h.Adapter.PrimeComposer(Body);
        h.Adapter.RenderedScreenOverride = screen;
        return (h, id);
    }

    private static async Task<SessionQueuedMessage> MessageAsync(Guid id)
    {
        await using var db = CreateContext();
        return await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == id);
    }

    private static async Task<List<string?>> UserPromptsAsync(BridgeQueueHarness h)
    {
        await using var db = CreateContext();
        return await db.TranscriptEntries.AsNoTracking()
            .Where(e => e.AgentSessionId == h.SessionId && e.Kind == TranscriptKinds.UserPrompt)
            .OrderBy(e => e.Sequence).Select(e => e.Text).ToListAsync();
    }

    private static async Task<List<AgentIncident>> AlarmsAsync(BridgeQueueHarness h)
    {
        await using var db = CreateContext();
        return await db.AgentIncidents.AsNoTracking()
            .Where(i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryTransportFailed)
            .ToListAsync();
    }

    private static void AssertFreshHold(SessionQueuedMessage message)
    {
        message.Status.ShouldBe(QueuedMessageStatus.Pending);
        message.DeliveryAttempts.ShouldBe(0);
        message.LastDeliveryStartedAt.ShouldBeNull();
        message.LastDeliveryBaselineSequence.ShouldBeNull();
        message.WithholdCount.ShouldBe(1);
        message.FirstWithheldAt.ShouldNotBeNull();
        message.LastWithholdReason.ShouldBe("Claude dialog screen unknown");
    }

    [Test]
    public async Task C2742_Never_typed_row_cannot_append_to_an_overflowed_draft()
    {
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new() { TimeProvider = QueueTestClock.SkippingDelays() });
        var id = await h.SeedPendingMessageAsync("new message");
        h.Adapter.PrimeComposer(Body);
        h.Adapter.RenderedScreenOverride = FinalFrame;
        var writes = 0;
        h.Adapter.BeforeConditionalInput = () => writes++;

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        var first = await MessageAsync(id);
        AssertFreshHold(first);

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        var held = await MessageAsync(id);
        AssertFreshHold(held);
        held.LastWithheldAt.ShouldBe(first.FirstWithheldAt);
        h.Adapter.Inputs.ShouldBeEmpty();
        h.Adapter.ComposerText.ShouldBe(Body);
        h.Adapter.ObserveDialogCalls.ShouldBe(2, "one snapshot per flush");
        writes.ShouldBe(0, "neither pass should attempt a conditional write");
    }

    [Test]
    public async Task C2742_Send_now_reports_an_overflowed_draft_as_screen_unknown()
    {
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new() { TimeProvider = QueueTestClock.SkippingDelays() });
        var id = await h.SeedPendingMessageAsync("new message");
        h.Adapter.PrimeComposer(Body);
        h.Adapter.RenderedScreenOverride = FinalFrame;
        var writes = 0;
        h.Adapter.BeforeConditionalInput = () => writes++;

        var queue = await h.Queue.SendNowAsync(h.SessionId, id, CancellationToken.None);

        queue.ModalBlocked.ShouldBeTrue();
        queue.ModalBlockedReason.ShouldBe("Claude dialog screen unknown");
        AssertFreshHold(await MessageAsync(id));
        h.Adapter.Inputs.ShouldBeEmpty();
        h.Adapter.ComposerText.ShouldBe(Body);
        h.Adapter.ObserveDialogCalls.ShouldBe(1, "the response reuses the admission reason");
        writes.ShouldBe(0, "send-now should withhold before conditional input");
    }

    [Test]
    public async Task C2742_Only_the_typed_draft_is_confirmed_when_a_new_note_waits_in_the_same_batch()
    {
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new() { TimeProvider = QueueTestClock.SkippingDelays() });
        var baseline = await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        var typed = await h.SeedPendingMessageAsync(Body, origin: QueuedMessageOrigin.Delegation,
            conversationKey: "notes", baselineSequence: baseline, lastDeliveryStartedAt: h.Now - TimeSpan.FromMinutes(1),
            lastDeliveryGeneration: h.Adapter.AcceptedStartedAt);
        var waiting = await h.SeedPendingMessageAsync("new message", origin: QueuedMessageOrigin.Delegation,
            conversationKey: "notes");
        h.Adapter.PrimeComposer(Body);
        h.Adapter.RenderedScreenOverride = FinalFrame;

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe(["\r"]);
        (await UserPromptsAsync(h)).ShouldBe([Body]);
        var recovered = await MessageAsync(typed);
        recovered.WithholdCount.ShouldBe(0);
        recovered.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        AssertFreshHold(await MessageAsync(waiting));
    }

    // V-18, new server and new runner. Red before S1: Inputs empty, the withhold held the row.
    [Test]
    public async Task C2742_Interrupted_overflowed_composer_presses_enter_only()
    {
        var (h, id) = await CreateInterruptedAsync(FinalFrame);
        await using var lease = h;

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe(["\r"], "the overflowed draft is finished by Enter, never retyped");
        h.Adapter.SubmittedBodies.ShouldBe([Body]);
        (await UserPromptsAsync(h)).ShouldBe([Body]);
        var message = await MessageAsync(id);
        message.Status.ShouldBe(QueuedMessageStatus.Sent);
        message.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        message.DeliveryAttempts.ShouldBe(1, "Enter-only finishes the original attempt (CARD-0501)");
        h.Adapter.Killed.ShouldBeFalse();
    }

    // Mixed rollout (control), new server and old runner: held exactly as before S1.
    [Test]
    public async Task C2742_New_server_with_an_old_runner_keeps_the_held_custody()
    {
        var (h, id) = await CreateInterruptedAsync(FinalFrame);
        await using var lease = h;
        h.Adapter.RunnerDialogObserver = PreS1Runner;

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.ShouldBeEmpty("the old runner still reads Unknown, so nothing is written");
        h.Adapter.ConditionalInputs.ShouldBeEmpty();
        var message = await MessageAsync(id);
        message.Status.ShouldBe(QueuedMessageStatus.Sent);
        message.DeliveryVerdict.ShouldBeNull("CARD-2488 custody: recovery may still finish it by Enter");
        message.DeliveryAttempts.ShouldBe(1);
        (await AlarmsAsync(h)).ShouldHaveSingleItem().FailureReason.ShouldBe("input-delivery-unknown");
        h.Adapter.Killed.ShouldBeFalse();
    }

    // Mixed rollout (control), old server and new runner: the runner reads Clear, but the server
    // cannot read the box, so it neither presses Enter nor retypes.
    [Test]
    public async Task C2742_Old_server_with_a_new_runner_leaves_an_unreadable_box_untouched()
    {
        var (body, chrome) = SplitFinalFrame();
        // A box neither server build can read: one draft row at column 0.
        var rows = body.ToArray();
        rows[6] = "--- next stage ---";
        var (h, id) = await CreateInterruptedAsync(string.Join('\n', rows.Concat(chrome)));
        await using var lease = h;
        h.Adapter.RunnerDialogObserver = _ => new(ClaudeDialogState.Clear);

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.ShouldBeEmpty("an unreadable box is never typed into or submitted");
        (await AlarmsAsync(h)).ShouldBeEmpty("the runner reports Clear, so the S2 withhold alarm is silent");
        var message = await MessageAsync(id);
        message.Status.ShouldBe(QueuedMessageStatus.Sent);
        message.DeliveryVerdict.ShouldBeNull();
        message.DeliveryAttempts.ShouldBe(1);
        h.Adapter.Killed.ShouldBeFalse();
    }
}
