using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2785. The body and its first Enter were accepted, the transcript does not show the prompt yet, and the
/// runner has lost its pipe to the terminal host when the confirm loop presses Enter again. The runner says that it
/// wrote nothing. That is about this Enter only, so the prompt must not be typed again.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
[Category("Slow")]
public class C2785RefusedReEnterTests
{
    private const string Body = "the prompt that was typed once";

    [Test]
    [Arguments(AgentKind.Grok)]
    [Arguments(AgentKind.Codex)]
    public async Task C2785_A_refused_repeat_goes_on_waiting_for_the_record(AgentKind kind)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.SwallowSubmits = 1; // The box still shows the text when the record comes.
        var refused = RefuseEnters(h, enter => enter == 2, async () =>
        {
            await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, Body, timestamp: h.Now);
            await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        });

        await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.WhenIdle, CancellationToken.None);

        refused().ShouldBe(1);
        h.Adapter.Inputs.ShouldBe([Body, "\r"]);
        var row = await RowAsync(h);
        (row.Status, row.DeliveryVerdict, row.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Sent, DeliveryVerdict.Delivered, 1));
        h.Adapter.Killed.ShouldBeFalse();
    }

    [Test]
    [Arguments(AgentKind.Grok)]
    [Arguments(AgentKind.Codex)]
    public async Task C2785_A_first_Enter_that_was_lost_still_gets_its_repeat(AgentKind kind)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.SwallowSubmits = 1;
        var refused = RefuseEnters(h, enter => enter == 2);

        await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.WhenIdle, CancellationToken.None);

        refused().ShouldBe(1);
        h.Adapter.Inputs.ShouldBe([Body, "\r", "\r"]);
        h.Adapter.SubmittedBodies.ShouldBe([Body]);
        (await RowAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
    }

    [Test]
    [Arguments(AgentKind.Grok)]
    [Arguments(AgentKind.Codex)]
    public async Task C2785_Without_a_record_the_wait_ends_and_the_prompt_stays_an_attempt(AgentKind kind)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.SwallowSubmits = int.MaxValue;
        var refused = RefuseEnters(h, enter => enter > 1);

        var started = h.Now;
        await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.WhenIdle, CancellationToken.None);

        (h.Now - started).ShouldBeLessThan(TimeSpan.FromSeconds(40), "the wait has the limit it always had, 15 s");
        refused().ShouldBeGreaterThan(1);
        var row = await RowAsync(h);
        (row.Status, row.DeliveryVerdict, row.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Sent, null, 1));
        row.LastDeliveryStartedAt.ShouldNotBeNull();
        h.Adapter.Killed.ShouldBeFalse();

        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, Body, timestamp: h.Now);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        await h.Queue.FlushIfIdleAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe([Body, "\r"], "the next flush asks the transcript and types nothing");
        (await RowAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
    }

    /// <summary>More refusals than there are repeats: none of them is spent, or the lost Enter would never be made good.</summary>
    [Test]
    public async Task C2785_Refused_repeats_are_not_spent()
    {
        await using var h = await CreateAsync(AgentKind.Grok);
        h.Adapter.SwallowSubmits = 1;
        var refused = RefuseEnters(h, enter => enter is > 1 and < 6);

        await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.WhenIdle, CancellationToken.None);

        refused().ShouldBe(4);
        h.Adapter.Inputs.ShouldBe([Body, "\r", "\r"]);
        (await RowAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
    }

    /// <summary>Once a repeat gets through, a missing record speaks against the prompt again, as without the refusal.</summary>
    [Test]
    public async Task C2785_A_repeat_that_gets_through_ends_the_doubt()
    {
        await using var h = await CreateAsync(AgentKind.Grok);
        h.Adapter.SwallowSubmits = int.MaxValue;
        var refused = RefuseEnters(h, enter => enter == 2);

        await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.WhenIdle, CancellationToken.None);

        refused().ShouldBe(1);
        h.Adapter.Inputs.Count(i => i == "\r").ShouldBeGreaterThan(1);
        (await RowAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.NoTranscriptRecord);
    }

    /// <summary>A send now has no row to keep. Its caller hears that the result is unknown, not that nothing was sent.</summary>
    [Test]
    public async Task C2785_A_send_now_without_a_record_ends_as_unknown_and_keeps_the_session()
    {
        await using var h = await CreateAsync(AgentKind.Grok);
        h.Adapter.SwallowSubmits = int.MaxValue;
        RefuseEnters(h, enter => enter > 1);

        await Should.ThrowAsync<InputDeliveryUncertainException>(() =>
            h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.Now, CancellationToken.None));

        h.Adapter.Inputs.ShouldBe([Body, "\r"]);
        h.Adapter.Killed.ShouldBeFalse();
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
    }

    /// <summary>Control. Claude hears of the lost pipe as an outcome, and has kept the attempt since CARD-2488.</summary>
    [Test]
    public async Task C2785_A_refused_repeat_for_Claude_keeps_the_attempt()
    {
        await using var h = await CreateAsync(AgentKind.ClaudeCode);
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;
        var enters = 0;
        h.Adapter.BeforeConditionalAdmission = (request, _) =>
        {
            h.Adapter.ConditionalOutcomeOverride = request.Input == "\r" && ++enters == 2
                ? ConditionalInputOutcomes.ObservationUnknown : null;
            return Task.CompletedTask;
        };

        await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.WhenIdle, CancellationToken.None);

        enters.ShouldBe(2);
        h.Adapter.Inputs.ShouldBe([Body, "\r"]);
        var row = await RowAsync(h);
        (row.Status, row.DeliveryVerdict, row.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Sent, null, 1));
        h.Adapter.Killed.ShouldBeFalse();
    }

    /// <summary>
    /// Control. Herdr gives the same answer when it closes the connection after the request was sent, so there it
    /// proves nothing and the delivery ends at once, as before.
    /// </summary>
    [Test]
    public async Task C2785_The_same_answer_from_a_Herdr_pane_ends_the_wait_as_before()
    {
        await using var h = await CreateAsync(AgentKind.Grok);
        await using (var db = BridgeQueueHarness.CreateContext())
            await db.AgentSessions.Where(s => s.Id == h.SessionId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.SessionBackend, SessionBackend.Herdr));
        h.Adapter.SwallowSubmits = int.MaxValue;
        var refused = RefuseEnters(h, enter => enter > 1);

        await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.WhenIdle, CancellationToken.None);

        refused().ShouldBe(1, "no second repeat");
        h.Adapter.Inputs.ShouldBe([Body, "\r"]);
        var row = await RowAsync(h);
        (row.Status, row.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Pending, 1));
        h.Adapter.Killed.ShouldBeFalse();
    }

    /// <summary>Control. An error that leaves open whether the Enter was written ends the wait as before.</summary>
    [Test]
    public async Task C2785_A_repeat_with_an_unknown_result_ends_the_wait_as_before()
    {
        await using var h = await CreateAsync(AgentKind.Grok);
        h.Adapter.SwallowSubmits = int.MaxValue;
        var refused = RefuseEnters(h, enter => enter > 1, failure: new HttpRequestException("reply lost"));

        await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.WhenIdle, CancellationToken.None);

        refused().ShouldBe(1);
        var row = await RowAsync(h);
        (row.Status, row.DeliveryVerdict, row.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Sent, null, 1));
    }

    // One finished turn, so that the transcript is live and confirms. Enter again after 1 s, give up after 15 s.
    private static async Task<BridgeQueueHarness> CreateAsync(AgentKind kind)
    {
        var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            TimeProvider = QueueTestClock.SkippingDelays(),
            ConfigureDeliveryVerification = v => v.TranscriptConfirmTimeoutSeconds = 15,
        });
        await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        if (kind == AgentKind.ClaudeCode)
            return h;
        await using var db = BridgeQueueHarness.CreateContext();
        await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u.SetProperty(s => s.AgentKind, kind));
        h.Adapter.DialogGuardEnabled = h.Adapter.ClaudeComposerChrome = false;
        return h;
    }

    private static Func<int> RefuseEnters(BridgeQueueHarness h, Func<int, bool> refuses, Func<Task>? then = null, Exception? failure = null)
    {
        var (enters, refused) = (0, 0);
        h.Adapter.BeforeInput = async (input, _) =>
        {
            if (input != "\r" || !refuses(++enters))
                return;
            refused++;
            if (then is not null)
                await then();
            throw failure ?? new ServiceUnavailableException(
                "The runner has lost its connection to the terminal host. Nothing was sent.", HerdrProblemTypes.Unreachable);
        };
        return () => refused;
    }

    private static async Task<SessionQueuedMessage> RowAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == h.SessionId);
    }
}
