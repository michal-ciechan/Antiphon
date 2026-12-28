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
/// CARD-2821. "Send now" keeps no queue row, so a screen that could not be read after the typing ended an always-on
/// session that had done nothing wrong. It now keeps the attempt, as the queue does (CARD-2488). The queue itself did
/// the same harm when the screen stayed unreadable between the typing and the first Enter. Production timing.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
[Category("Slow")]
public class C2821SendNowUnreadableScreenTests
{
    private const string Body = "an ordinary message that a person sends now";
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Test]
    [Arguments(MessageSendMode.Now, "first-enter")]
    [Arguments(MessageSendMode.Now, "repeated-enter")]
    [Arguments(MessageSendMode.Now, "dialog")]
    [Arguments(MessageSendMode.Now, "before-enter")]
    [Arguments(MessageSendMode.WhenIdle, "before-enter")]
    public async Task C2821_An_unreadable_screen_keeps_the_session_and_the_message(MessageSendMode mode, string gap)
    {
        await using var h = await CreateAsync();
        Unreadable(h, gap);
        h.Adapter.SwallowSubmits = int.MaxValue;
        var write = h.Now;

        await SendAsync(h, mode);

        h.Adapter.KillGenerationCalls.ShouldBeEmpty("a screen that nobody could read says nothing about the session");
        var row = await RowAsync(h);
        (row.Status, row.DeliveryVerdict, row.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Sent, null, 1));

        Readable(h);
        h.Adapter.SwallowSubmits = 0;
        await SweepAtAsync(h, write.AddSeconds(100));

        h.Adapter.SubmittedBodies.ShouldBe([Body]);
        h.Adapter.Inputs.Count(i => i == Body).ShouldBe(1, "Enter only: the message still stands in the box");
        (await RowAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
    }

    /// <summary>The first Enter did submit the message; only its record came late.</summary>
    [Test]
    public async Task C2821_A_message_that_had_arrived_is_not_typed_again()
    {
        await using var h = await CreateAsync();
        Unreadable(h, "repeated-enter");
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;
        var write = h.Now;

        await SendAsync(h, MessageSendMode.Now);
        Readable(h);
        await h.InsertTurnAsync(Body, "the answer to it");
        await SweepAtAsync(h, write.AddSeconds(100));

        h.Adapter.Inputs.ShouldBe([Body, "\r"]);
        (await RowAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
    }

    /// <summary>Control. The terminal takes no Enter: the first sweep after 80 s finds that out and restarts it.</summary>
    [Test]
    [Arguments(MessageSendMode.Now, "repeated-enter")]
    [Arguments(MessageSendMode.Now, "before-enter")]
    [Arguments(MessageSendMode.WhenIdle, "before-enter")]
    public async Task C2821_A_session_that_hangs_is_still_restarted_in_time(MessageSendMode mode, string gap)
    {
        await using var h = await CreateAsync();
        Unreadable(h, gap);
        h.Adapter.SwallowSubmits = int.MaxValue;
        var write = h.Now;
        await SendAsync(h, mode);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        Readable(h);

        // 80 s until the attempt counts as interrupted, at most 60 s until the next sweep.
        await SweepAtAsync(h, write.AddSeconds(140));

        h.Adapter.KillGenerationCalls.Count.ShouldBe(1);
        // 30 s and 20 s of waiting for the record; the test clock runs 20 times as fast as the test.
        h.Now.ShouldBeLessThan(write.AddSeconds(230));
        (await RowAsync(h)).Status.ShouldBe(QueuedMessageStatus.Pending, "the new session gets the message");
    }

    /// <summary>Control. The screen is readable and shows no message: that is the wedge the restart is for.</summary>
    [Test]
    [Arguments(MessageSendMode.Now, false)]
    [Arguments(MessageSendMode.Now, true)]
    [Arguments(MessageSendMode.WhenIdle, true)]
    public async Task C2821_A_box_that_takes_no_text_still_restarts_the_session(MessageSendMode mode, bool oneGap)
    {
        await using var h = await CreateAsync();
        h.Adapter.EchoTypedInputToScreen = false;
        h.Adapter.ConditionalInputWritten = _ => h.Adapter.ThrowOnRenderedSnapshot = oneGap;
        var reads = 0;
        h.Adapter.BeforeRenderedSnapshot = () =>
        {
            if (h.Adapter.ThrowOnRenderedSnapshot && ++reads > 1)
                h.Adapter.ThrowOnRenderedSnapshot = false;
        };

        await SendAsync(h, mode);

        h.Adapter.KillGenerationCalls.Count.ShouldBe(1);
    }

    private static async Task SendAsync(BridgeQueueHarness h, MessageSendMode mode)
    {
        if (mode == MessageSendMode.WhenIdle)
        {
            await h.Queue.EnqueueAsync(h.SessionId, Body, mode, Ct);
            return;
        }
        var answer = await Should.ThrowAsync<Exception>(() => h.Queue.EnqueueAsync(h.SessionId, Body, mode, Ct));
        if (h.Adapter.KillGenerationCalls.Count == 0)
            answer.ShouldBeOfType<InputDeliveryUncertainException>("the caller hears that the message may have arrived");
    }

    private static void Unreadable(BridgeQueueHarness h, string gap)
    {
        var enters = 0;
        h.Adapter.BeforeConditionalAdmission = (request, _) =>
        {
            var refuse = request.Input == "\r" && ++enters == (gap is "first-enter" ? 1 : 2) && gap != "before-enter";
            h.Adapter.ConditionalOutcomeOverride = !refuse ? null
                : gap == "dialog" ? ConditionalInputOutcomes.ModalBlocked : ConditionalInputOutcomes.ObservationUnknown;
            return Task.CompletedTask;
        };
        if (gap == "before-enter")
            h.Adapter.ConditionalInputWritten = _ => h.Adapter.ThrowOnRenderedSnapshot = true;
    }

    private static void Readable(BridgeQueueHarness h)
    {
        h.Adapter.BeforeConditionalAdmission = null;
        h.Adapter.ConditionalInputWritten = null;
        h.Adapter.ConditionalOutcomeOverride = null;
        h.Adapter.ThrowOnRenderedSnapshot = false;
    }

    private static async Task<BridgeQueueHarness> CreateAsync()
    {
        var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            AlwaysOn = true,
            TimeProvider = QueueTestClock.SkippingDelays(),
            ConfigureDeliveryVerification = v =>
            {
                v.EvidenceTimeoutSeconds = 15;
                v.PollIntervalMs = 500;
                v.TranscriptConfirmTimeoutSeconds = 30;
                v.ReEnterIntervalSeconds = 7;
                v.PostFailureConfirmGraceSeconds = 20;
            },
        });
        await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        return h;
    }

    // The sweep of the health service, which finds the attempt without any new message.
    private static async Task SweepAtAsync(BridgeQueueHarness h, DateTime at)
    {
        if (at > h.Now)
            ((ScaledTimeProvider)h.Clock).Advance(at - h.Now);
        await h.Queue.FlushStrandedQueuesAsync(Ct);
    }

    private static async Task<SessionQueuedMessage> RowAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == h.SessionId);
    }
}
