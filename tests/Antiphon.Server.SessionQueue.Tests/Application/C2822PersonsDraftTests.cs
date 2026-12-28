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
/// CARD-2822. Without a transcript record the queue presses Enter again after 7 s and 14 s. A person who types into the
/// terminal meanwhile must not have a half sentence sent off, the message must still arrive once, and their text is no
/// reason to end the session. The server knows what a person types through it, for every provider; Claude's box shows
/// it also when it was typed past the server, in a herdr pane.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
[Category("Slow")]
public class C2822PersonsDraftTests
{
    private const string Body = "the message that the queue delivers to the agent";
    private const string Draft = " and half a sentence of a person";
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>The terminal swallowed the first Enter, so the draft stands behind the message.</summary>
    [Test]
    [Arguments(AgentKind.ClaudeCode, MessageSendMode.WhenIdle)]
    [Arguments(AgentKind.Codex, MessageSendMode.WhenIdle)]
    [Arguments(AgentKind.Grok, MessageSendMode.WhenIdle)]
    [Arguments(AgentKind.ClaudeCode, MessageSendMode.Now)]
    [Arguments(AgentKind.Codex, MessageSendMode.Now)]
    [Arguments(AgentKind.Grok, MessageSendMode.Now)]
    public async Task C2822_No_Enter_sends_a_draft_and_the_message_waits_for_it(AgentKind kind, MessageSendMode mode)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.SwallowSubmits = 1;
        AfterFirstEnter(h, () => TypeAsync(h, Draft));
        var write = h.Now;

        await SendAsync(h, mode);

        AssertHeld(h, Body + Draft);
        var row = await RowAsync(h);
        (row.Status, row.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Pending, 1));
        if (mode == MessageSendMode.WhenIdle)
            (await IncidentsAsync(h)).ShouldHaveSingleItem().ShouldContain("Unfinished text of a person is in the terminal");

        // The person is away for longer than the hour in which the queue looks at interrupted attempts.
        await SweepAtAsync(h, write.AddMinutes(3));
        await SweepAtAsync(h, write.AddMinutes(90));
        AssertHeld(h, Body + Draft);

        await ClearAsync(h);
        await SweepAtAsync(h, write.AddMinutes(92));

        h.Adapter.SubmittedBodies.ShouldBe([Body]);
        (await RowAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
    }

    /// <summary>The first Enter did send the message; only its record is late. The draft stands alone in the box.</summary>
    [Test]
    [Arguments(AgentKind.ClaudeCode, false)]
    [Arguments(AgentKind.Codex, false)]
    [Arguments(AgentKind.ClaudeCode, true)]
    public async Task C2822_A_message_that_had_arrived_is_not_typed_again(AgentKind kind, bool pastTheServer)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;
        AfterFirstEnter(h, () =>
        {
            if (!pastTheServer) return TypeAsync(h, Draft);
            h.Adapter.PrimeComposer(Draft);
            return Task.CompletedTask;
        });
        var write = h.Now;

        await SendAsync(h, MessageSendMode.WhenIdle);

        AssertHeld(h, Draft, submitted: Body);
        await h.InsertTurnAsync(Body, "the answer to it");
        await SweepAtAsync(h, write.AddMinutes(3));

        (await RowAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
        h.Adapter.Inputs.Count(i => i.Contains(Body)).ShouldBe(1);
        AssertHeld(h, Draft, submitted: Body);
    }

    /// <summary>The person finishes the sentence: their Enter sends the message with it, so it is not sent again.</summary>
    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Codex)]
    public async Task C2822_The_Enter_of_the_person_delivers_the_message_too(AgentKind kind)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.SwallowSubmits = 1;
        AfterFirstEnter(h, () => TypeAsync(h, Draft));
        var write = h.Now;
        await SendAsync(h, MessageSendMode.WhenIdle);
        AssertHeld(h, Body + Draft);

        await TypeAsync(h, "\r");
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        await SweepAtAsync(h, write.AddMinutes(3));

        h.Adapter.SubmittedBodies.ShouldBe([Body + Draft]);
        (await RowAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
    }

    /// <summary>A key that arrives just before the first Enter makes the guarded write refuse it.</summary>
    [Test]
    public async Task C2822_A_key_just_before_the_first_Enter_keeps_the_session()
    {
        await using var h = await CreateAsync(AgentKind.ClaudeCode);
        var typed = false;
        h.Adapter.BeforeConditionalAdmission = async (request, _) =>
        {
            if (request.Input != "\r" || typed) return;
            typed = true;
            await TypeAsync(h, Draft);
        };
        var write = h.Now;

        await SendAsync(h, MessageSendMode.WhenIdle);
        AssertHeld(h, Body + Draft);
        await SweepAtAsync(h, write.AddMinutes(3));
        AssertHeld(h, Body + Draft);

        await ClearAsync(h);
        await SweepAtAsync(h, write.AddMinutes(5));
        h.Adapter.SubmittedBodies.ShouldBe([Body]);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
    }

    /// <summary>A later pass finds only the message in the box, and the person begins before its Enter.</summary>
    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Codex)]
    public async Task C2822_Text_typed_just_before_a_later_Enter_holds_it_back(AgentKind kind)
    {
        await using var h = await CreateAsync(kind);
        await h.SeedPendingMessageAsync(Body, deliveryAttempts: 1, createdAtUtc: h.Now.AddMinutes(-3),
            lastDeliveryStartedAt: h.Now.AddMinutes(-3));
        h.Adapter.PrimeComposer(Body);
        var looks = 0;
        h.Adapter.BeforeRenderedSnapshot = () =>
        {
            if (++looks == 3) TypeAsync(h, Draft).GetAwaiter().GetResult();
        };

        await h.Queue.FlushStrandedQueuesAsync(Ct);

        AssertHeld(h, Body + Draft);
    }

    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Codex)]
    public async Task C2822_Send_now_of_the_waiting_message_does_not_send_the_draft(AgentKind kind)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.SwallowSubmits = 1;
        AfterFirstEnter(h, () => TypeAsync(h, Draft));
        await SendAsync(h, MessageSendMode.WhenIdle);

        var answer = await Should.ThrowAsync<ConflictException>(async () =>
            await h.Queue.RequireSendNowAsync(h.SessionId, (await RowAsync(h)).Id, Ct));

        answer.Message.ShouldContain("unfinished text");
        AssertHeld(h, Body + Draft);
    }

    /// <summary>Esc empties Claude's box, and no key that the server knows says so. Then the screen does.</summary>
    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Codex)]
    public async Task C2822_A_box_that_reads_empty_ends_the_wait(AgentKind kind)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.SwallowSubmits = 1;
        AfterFirstEnter(h, () => TypeAsync(h, Draft));
        var write = h.Now;
        await SendAsync(h, MessageSendMode.WhenIdle);
        AssertHeld(h, Body + Draft);

        h.Adapter.PrimeComposer(string.Empty);
        await SweepAtAsync(h, write.AddMinutes(3));

        h.Adapter.SubmittedBodies.ShouldBe([Body]);
    }

    /// <summary>
    /// Text typed past the server (a herdr pane), or before a restart of the server, behind a message that is stuck.
    /// Claude's box shows it, behind the whole message and behind the placeholder of a longer one.
    /// </summary>
    [Test]
    [Arguments(Body, Body)]
    [Arguments("line one of the message\nline two\nline three", "[Pasted text #1 +2 lines]")]
    public async Task C2822_Claudes_box_shows_a_draft_that_the_server_does_not_know(string body, string shown)
    {
        await using var h = await CreateAsync(AgentKind.ClaudeCode);
        h.Adapter.SwallowSubmits = 1;
        AfterFirstEnter(h, () =>
        {
            h.Adapter.PrimeComposer(shown + Draft);
            return Task.CompletedTask;
        });
        var write = h.Now;
        await SendAsync(h, MessageSendMode.WhenIdle, body);
        AssertHeld(h, shown + Draft);
        await SweepAtAsync(h, write.AddMinutes(3));
        AssertHeld(h, shown + Draft);

        h.Adapter.PrimeComposer(shown);
        await SweepAtAsync(h, write.AddMinutes(5));
        h.Adapter.SubmittedBodies.ShouldBe([shown]);
    }

    /// <summary>The person deleted the draft with a key that the server does not count, such as Ctrl-W.</summary>
    [Test]
    public async Task C2822_A_box_with_only_the_message_ends_the_wait()
    {
        await using var h = await CreateAsync(AgentKind.ClaudeCode);
        h.Adapter.SwallowSubmits = 1;
        AfterFirstEnter(h, () => TypeAsync(h, Draft));
        var write = h.Now;
        await SendAsync(h, MessageSendMode.WhenIdle);
        AssertHeld(h, Body + Draft);

        h.Adapter.PrimeComposer(Body);
        await SweepAtAsync(h, write.AddMinutes(3));

        h.Adapter.SubmittedBodies.ShouldBe([Body]);
        h.Adapter.Inputs.Count(i => i == Body).ShouldBe(1);
    }

    /// <summary>A /compact that still runs keeps its own rule (CARD-2809): Sent, until its boundary or five minutes.</summary>
    [Test]
    [Arguments(MessageSendMode.WhenIdle)]
    [Arguments(MessageSendMode.Now)]
    public async Task C2822_A_draft_during_a_compact_leaves_its_attempt_as_it_is(MessageSendMode mode)
    {
        await using var h = await CreateAsync(AgentKind.ClaudeCode);
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;
        AfterFirstEnter(h, () => TypeAsync(h, Draft));

        await SendAsync(h, mode, "/compact");

        AssertHeld(h, Draft, submitted: "/compact");
        var row = await RowAsync(h);
        (row.Status, row.DeliveryVerdict).ShouldBe((QueuedMessageStatus.Sent, null));
    }

    /// <summary>Control. Text that is gone again, and keys that are no text, hold nothing up.</summary>
    [Test]
    [Arguments(AgentKind.ClaudeCode, "x\b")]
    [Arguments(AgentKind.Codex, "x\b")]
    [Arguments(AgentKind.Codex, "\u001b[A")]
    public async Task C2822_Without_a_draft_the_Enter_is_pressed_again(AgentKind kind, string keys)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.SwallowSubmits = 1;
        AfterFirstEnter(h, async () =>
        {
            await TypeAsync(h, keys);
            h.Adapter.PrimeComposer(Body);
        });

        await SendAsync(h, MessageSendMode.WhenIdle);

        h.Adapter.Inputs.Count(i => i == "\r").ShouldBe(2);
        h.Adapter.SubmittedBodies.ShouldBe([Body]);
        (await RowAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
    }

    private static void AssertHeld(BridgeQueueHarness h, string box, string? submitted = null)
    {
        h.Adapter.ComposerText.ShouldBe(box, "nobody presses Enter on a person's text");
        h.Adapter.SubmittedBodies.ShouldBe(submitted is null ? [] : [submitted]);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty("a person's text is no fault of the session");
    }

    private static async Task SendAsync(BridgeQueueHarness h, MessageSendMode mode, string body = Body)
    {
        if (mode == MessageSendMode.WhenIdle)
            await h.Queue.EnqueueAsync(h.SessionId, body, mode, Ct);
        else
            await Should.ThrowAsync<InputDeliveryUncertainException>(() =>
                h.Queue.EnqueueAsync(h.SessionId, body, mode, Ct));
    }

    private static Task TypeAsync(BridgeQueueHarness h, string keys) =>
        h.Runtime.SendInteractiveInputAsync(h.SessionId, keys, Ct, trackManualTurn: false);

    private static async Task ClearAsync(BridgeQueueHarness h)
    {
        await TypeAsync(h, "\u0015");
        h.Adapter.PrimeComposer(string.Empty);
    }

    // The first moment after the queue's first Enter at which the harness lets a person type.
    private static void AfterFirstEnter(BridgeQueueHarness h, Func<Task> then)
    {
        var done = false;
        h.Adapter.ConditionalInputWritten = _ => Type();
        h.Adapter.BeforeRenderedSnapshot = () =>
        {
            if (!h.Adapter.DialogGuardEnabled) Type();
        };

        void Type()
        {
            if (done || !h.Adapter.Inputs.Contains("\r")) return;
            done = true;
            then().GetAwaiter().GetResult();
        }
    }

    private static async Task<BridgeQueueHarness> CreateAsync(AgentKind kind)
    {
        var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            AlwaysOn = true,
            TimeProvider = QueueTestClock.Advancing(20),
            ConfigureDeliveryVerification = v =>
            {
                v.PollIntervalMs = 500;
                v.TranscriptConfirmTimeoutSeconds = 30;
                v.ReEnterIntervalSeconds = 7;
                v.PostFailureConfirmGraceSeconds = 20;
            },
        });
        if (kind != AgentKind.ClaudeCode)
        {
            h.Adapter.DialogGuardEnabled = h.Adapter.ClaudeComposerChrome = false;
            h.Adapter.CodexComposerChrome = kind == AgentKind.Codex;
            await using var db = BridgeQueueHarness.CreateContext();
            await db.AgentSessions.Where(s => s.Id == h.SessionId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.AgentKind, kind));
        }
        await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        return h;
    }

    private static async Task SweepAtAsync(BridgeQueueHarness h, DateTime at)
    {
        if (at > h.Now)
            ((ScaledTimeProvider)h.Clock).Advance(at - h.Now);
        await h.Queue.FlushStrandedQueuesAsync(Ct);
    }

    private static async Task<List<string>> IncidentsAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.AgentIncidents.AsNoTracking().Where(i => i.AgentId == h.AgentId
            && i.Kind == AgentIncidentKind.DeliveryVerificationFailed).Select(i => i.Message).ToListAsync();
    }

    private static async Task<SessionQueuedMessage> RowAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == h.SessionId);
    }
}
