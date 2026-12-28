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
/// it also when it was typed past the server, in a herdr pane. Ten minutes after the last key the draft is abandoned and
/// the queue goes on as without it, so a forgotten letter neither shuts an agent off nor protects a hung terminal.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
[Category("Slow")]
public class C2822PersonsDraftTests
{
    private const string Body = "the message that the queue delivers to the agent";
    private const string Draft = " and half a sentence of a person";
    private const string Lines = "line one of the message\nline two\nline three";
    private const string Limit = "10 minutes after the last key";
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
        await SweepAtAsync(h, write.AddMinutes(3));
        AssertHeld(h, Body + Draft);
        (await IncidentsAsync(h)).ShouldHaveSingleItem().ShouldContain(Limit);

        await SweepAtAsync(h, write.AddMinutes(12));

        h.Adapter.SubmittedBodies.ShouldBe([Body + Draft]);
        (await RowAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        (await IncidentsAsync(h)).Count.ShouldBe(1);
    }

    /// <summary>The limit runs from the last key. Moving the mouse over the terminal is no key.</summary>
    [Test]
    [Arguments("x", true)]
    [Arguments("\u001b[D", true)]
    [Arguments("\u001b[<35;10;5M", false)]
    [Arguments("\u001b[I", false)]
    public async Task C2822_A_later_key_extends_the_wait(string keys, bool extends)
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        h.Adapter.SwallowSubmits = 1;
        AfterFirstEnter(h, () => TypeAsync(h, Draft));
        await SendAsync(h, MessageSendMode.WhenIdle);
        await SweepAtAsync(h, h.Now.AddMinutes(8));
        await TypeAsync(h, keys);
        var later = h.Now;
        h.Adapter.PrimeComposer(Body + Draft);

        await SweepAtAsync(h, later.AddMinutes(4));

        h.Adapter.SubmittedBodies.Count.ShouldBe(extends ? 0 : 1);
        await SweepAtAsync(h, later.AddMinutes(11));
        h.Adapter.SubmittedBodies.ShouldBe([Body + Draft]);
    }

    /// <summary>A "y" that answered a dialog, or a letter removed with Ctrl-W, stays in the record of the keys.</summary>
    [Test]
    [Arguments(AgentKind.Codex, Body, Body)]
    [Arguments(AgentKind.Grok, Body, Body)]
    [Arguments(AgentKind.ClaudeCode, Lines, "[Pasted text #1 +2 lines]")]
    public async Task C2822_A_forgotten_key_does_not_protect_a_hung_terminal(AgentKind kind, string body, string shown)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.SwallowSubmits = int.MaxValue;
        AfterFirstEnter(h, async () =>
        {
            await TypeAsync(h, "y");
            h.Adapter.PrimeComposer(shown);
        });
        var write = h.Now;
        await SendAsync(h, MessageSendMode.WhenIdle, body);
        await SweepAtAsync(h, write.AddMinutes(3));
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();

        await SweepAtAsync(h, write.AddMinutes(12));

        h.Adapter.KillGenerationCalls.Count.ShouldBe(1);
        h.Adapter.Inputs.Count(i => i.Contains("message")).ShouldBe(1);
    }

    /// <summary>Not always-on: nothing sends a person's message by itself, but "Send now" does after the limit.</summary>
    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Codex)]
    [Arguments(AgentKind.Grok)]
    public async Task C2822_Send_now_works_after_the_limit(AgentKind kind)
    {
        await using var h = await CreateAsync(kind, alwaysOn: false);
        h.Adapter.SwallowSubmits = 1;
        AfterFirstEnter(h, () => TypeAsync(h, "x"));
        await SendAsync(h, MessageSendMode.WhenIdle);
        (await PagesAsync(h)).ShouldBe(1);
        Clock(h).Advance(TimeSpan.FromMinutes(11));

        await h.Queue.RequireSendNowAsync(h.SessionId, (await RowAsync(h)).Id, Ct);

        h.Adapter.SubmittedBodies.ShouldBe([Body + "x"]);
        h.Adapter.Inputs.Count(i => i == Body).ShouldBe(1);
    }

    [Test]
    public async Task C2822_The_next_message_gets_through_after_the_limit()
    {
        await using var h = await CreateAsync(AgentKind.ClaudeCode);
        h.Adapter.SwallowSubmits = 1;
        AfterFirstEnter(h, () => TypeAsync(h, "x"));
        var write = h.Now;
        await SendAsync(h, MessageSendMode.WhenIdle);
        await h.SeedPendingMessageAsync("a second message for the agent", createdAtUtc: h.Now);

        await SweepAtAsync(h, write.AddMinutes(12));
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        await SweepAtAsync(h, write.AddMinutes(14));

        h.Adapter.SubmittedBodies.ShouldBe([Body + "x", "a second message for the agent"]);
    }

    /// <summary>
    /// The first Enter did send the message and its record never comes. Only the draft stands in the box, so after the
    /// limit the queue sends that off, and never the message a second time, not even into a new process.
    /// </summary>
    [Test, MatrixDataSource]
    public async Task C2822_A_message_that_may_have_arrived_is_parked_and_not_typed_again(
        [Matrix(AgentKind.ClaudeCode, AgentKind.Codex, AgentKind.Grok)] AgentKind kind, [Matrix(false, true)] bool hung)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;
        AfterFirstEnter(h, () =>
        {
            if (hung) h.Adapter.SwallowSubmits = int.MaxValue;
            return TypeAsync(h, Draft);
        });
        var write = h.Now;
        await SendAsync(h, MessageSendMode.WhenIdle);
        await SweepAtAsync(h, write.AddMinutes(3));
        AssertHeld(h, Draft, submitted: Body);

        await SweepAtAsync(h, write.AddMinutes(12));
        await SweepAtAsync(h, write.AddMinutes(16));

        h.Adapter.SubmittedBodies.ShouldBe(hung ? [Body] : [Body, Draft]);
        h.Adapter.KillGenerationCalls.Count.ShouldBe(hung ? 1 : 0, "only a terminal that takes no Enter is restarted");
        h.Adapter.Inputs.Count(i => i.Contains(Body)).ShouldBe(1);
        var row = await RowAsync(h);
        (row.Status, row.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Pending, 3), "nothing retries it");
        (await PagesAsync(h)).ShouldBe(1);
        (await IncidentsAsync(h)).ShouldContain(i => i.Contains("may have arrived"));
    }

    /// <summary>
    /// The terminal swallowed the Enter, and the person took the own text back. Codex and Grok show no more of the
    /// message than a placeholder, and that is no reason to type the message behind itself.
    /// </summary>
    [Test]
    [Arguments(AgentKind.Codex, false)]
    [Arguments(AgentKind.Grok, false)]
    [Arguments(AgentKind.Codex, true)]
    [Arguments(AgentKind.Grok, true)]
    public async Task C2822_A_message_is_typed_again_only_into_an_empty_box(AgentKind kind, bool sendNow)
    {
        await using var h = await CreateAsync(kind);
        const string shown = "[Pasted Content 1200 chars]";
        h.Adapter.SwallowSubmits = 1;
        h.Adapter.OnSubmitted = text => h.InsertTranscriptEntryAsync(
            TranscriptKinds.UserPrompt, text.Replace(shown, Lines, StringComparison.Ordinal));
        AfterFirstEnter(h, async () =>
        {
            await TypeAsync(h, "xy");
            h.Adapter.PrimeComposer(shown + "xy");
        });
        var write = h.Now;
        await SendAsync(h, MessageSendMode.WhenIdle, Lines);
        await TypeAsync(h, "\u007f\u007f");
        h.Adapter.PrimeComposer(shown);

        if (sendNow)
            await h.Queue.RequireSendNowAsync(h.SessionId, (await RowAsync(h)).Id, Ct);
        else
            await SweepAtAsync(h, write.AddMinutes(3));

        h.Adapter.SubmittedBodies.ShouldBe([shown]);
        h.Adapter.Inputs.Count(i => i.Contains("line two")).ShouldBe(1);
        (await RowAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
    }

    /// <summary>
    /// An approval or a menu covers the box. An Enter would choose there, and the message may still stand behind it, so
    /// the queue does nothing, and tells somebody when it stays like that.
    /// </summary>
    [Test]
    [Arguments(AgentKind.Codex)]
    [Arguments(AgentKind.Grok)]
    public async Task C2822_No_Enter_goes_into_a_screen_without_a_readable_box(AgentKind kind)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.SwallowSubmits = 1;
        AfterFirstEnter(h, () => TypeAsync(h, "x"));
        var write = h.Now;
        await SendAsync(h, MessageSendMode.WhenIdle, Lines);
        await TypeAsync(h, "\u007f");
        ShowDialog(h, kind);
        var before = h.Adapter.Inputs.Count;

        await SweepAtAsync(h, write.AddMinutes(3));
        (await PagesAsync(h)).ShouldBe(0);
        await Should.ThrowAsync<ConflictException>(async () =>
            await h.Queue.RequireSendNowAsync(h.SessionId, (await RowAsync(h)).Id, Ct));
        await SweepAtAsync(h, write.AddMinutes(12));
        await SweepAtAsync(h, write.AddMinutes(14));

        h.Adapter.Inputs.Count.ShouldBe(before, "neither an Enter nor the message");
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        var row = await RowAsync(h);
        (row.Status, row.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Pending, 3));
        (await PagesAsync(h)).ShouldBe(1);
    }

    /// <summary>A person who is still busy with the dialog has ten minutes from the last key there too.</summary>
    [Test]
    [Arguments(AgentKind.Codex, "\u001b[B")]
    [Arguments(AgentKind.Grok, "\u001b[B")]
    [Arguments(AgentKind.Codex, "x")]
    public async Task C2822_A_key_in_a_dialog_extends_the_wait(AgentKind kind, string key)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.SwallowSubmits = 1;
        AfterFirstEnter(h, () => TypeAsync(h, "x"));
        var write = h.Now;
        await SendAsync(h, MessageSendMode.WhenIdle, Lines);
        await TypeAsync(h, "\u007f");
        ShowDialog(h, kind);
        await SweepAtAsync(h, write.AddMinutes(8));
        await TypeAsync(h, key);

        await SweepAtAsync(h, write.AddMinutes(12));

        (await RowAsync(h)).DeliveryAttempts.ShouldBe(1);
        (await PagesAsync(h)).ShouldBe(0);
        await SweepAtAsync(h, write.AddMinutes(19));
        (await RowAsync(h)).DeliveryAttempts.ShouldBe(3);
        (await PagesAsync(h)).ShouldBe(1);
        h.Adapter.Inputs.Count(i => i == "\r").ShouldBe(1);
    }

    /// <summary>
    /// The Enter after the limit sent the draft alone, and its turn opened a dialog. Another Enter would choose there, and
    /// a terminal that shows a dialog does not hang.
    /// </summary>
    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Codex)]
    [Arguments(AgentKind.Grok)]
    public async Task C2822_The_Enter_after_the_limit_is_not_repeated_into_a_dialog(AgentKind kind)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.OnSubmitted = text =>
        {
            if (text == Draft) ShowDialog(h, kind);
            return Task.CompletedTask;
        };
        AfterFirstEnter(h, () => TypeAsync(h, Draft));
        var write = h.Now;
        await SendAsync(h, MessageSendMode.WhenIdle);

        await SweepAtAsync(h, write.AddMinutes(12));

        h.Adapter.Inputs.Count(i => i == "\r").ShouldBe(2, "one for the message and one for the draft");
        await AssertParkedAsync(h);
    }

    /// <summary>The Enter after the limit sent the draft. The person comes back before the queue has given up waiting.</summary>
    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Codex)]
    [Arguments(AgentKind.Grok)]
    public async Task C2822_A_person_who_comes_back_after_the_limit_loses_no_session(AgentKind kind)
    {
        await using var h = await CreateAsync(kind);
        DateTime? sent = null;
        h.Adapter.OnSubmitted = text =>
        {
            if (text == Draft) sent = h.Now;
            return Task.CompletedTask;
        };
        AfterFirstEnter(h, () => TypeAsync(h, Draft));
        var write = h.Now;
        await SendAsync(h, MessageSendMode.WhenIdle);
        var draw = h.Adapter.BeforeRenderedSnapshot;
        h.Adapter.BeforeRenderedSnapshot = () =>
        {
            if (sent is { } at && h.Now >= at.AddSeconds(16))
            {
                sent = null;
                TypeAsync(h, "a new thought").GetAwaiter().GetResult();
            }
            draw?.Invoke();
        };

        await SweepAtAsync(h, write.AddMinutes(12));

        h.Adapter.ComposerText.ShouldBe("a new thought");
        h.Adapter.Inputs.Count(i => i == "\r").ShouldBe(2, "an empty box needs no other Enter");
        await AssertParkedAsync(h);
    }

    /// <summary>Control. A terminal that swallows the Enter after the limit still shows the draft, and gets another one.</summary>
    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Codex)]
    [Arguments(AgentKind.Grok)]
    public async Task C2822_The_Enter_after_the_limit_is_repeated_while_the_draft_stands(AgentKind kind)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;
        AfterFirstEnter(h, () => TypeAsync(h, Draft));
        var write = h.Now;
        await SendAsync(h, MessageSendMode.WhenIdle);
        h.Adapter.SwallowSubmits = 1;

        await SweepAtAsync(h, write.AddMinutes(12));

        h.Adapter.SubmittedBodies.ShouldBe([Body, Draft]);
        await AssertParkedAsync(h);
    }

    /// <summary>A key is shown a moment after it was sent. Until then an empty box says nothing.</summary>
    [Test]
    public async Task C2822_A_box_that_does_not_show_the_key_yet_is_not_empty()
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;
        DateTime? enter = null, key = null, next = null;
        h.Adapter.BeforeInput = (input, _) =>
        {
            if (input == "\r") { if (enter is null) enter = h.Now; else next ??= h.Now; }
            return Task.CompletedTask;
        };
        h.Adapter.BeforeRenderedSnapshot = () =>
        {
            if (key is not null || enter is not { } at || h.Now < at.AddSeconds(6)) return;
            key = h.Now;
            TypeAsync(h, "x").GetAwaiter().GetResult();
            h.Adapter.PrimeComposer(string.Empty);
        };

        await SendAsync(h, MessageSendMode.WhenIdle);

        key.ShouldNotBeNull();
        if (next is { } pressed)
            (pressed - key.Value).TotalSeconds.ShouldBeGreaterThanOrEqualTo(3);
    }

    /// <summary>
    /// The terminal swallowed the Enter. At the next pass its box is empty at the first look and shows the person's text at
    /// the second, so the message is not typed again.
    /// </summary>
    [Test]
    [Arguments(AgentKind.Codex)]
    [Arguments(AgentKind.Grok)]
    public async Task C2822_A_text_that_the_box_shows_only_at_the_second_look_holds_the_message(AgentKind kind)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.SwallowSubmits = 1;
        AfterFirstEnter(h, () => TypeAsync(h, Draft));
        var write = h.Now;
        await SendAsync(h, MessageSendMode.WhenIdle);
        h.Adapter.PrimeComposer(string.Empty);
        var drawn = Clock(h).At(write.AddMinutes(3), () =>
        {
            h.Adapter.PrimeComposer(Draft);
            return Task.CompletedTask;
        });

        await SweepAtAsync(h, write.AddMinutes(3));

        h.Adapter.Inputs.Count(i => i.Contains(Body)).ShouldBe(1);
        drawn.IsCompletedSuccessfully.ShouldBeTrue("the queue waits between its two looks");
        AssertHeld(h, Draft);
        h.Adapter.PrimeComposer(string.Empty);
        await SweepAtAsync(h, write.AddMinutes(4));
        h.Adapter.SubmittedBodies.ShouldBe([Body], "nothing else held the message");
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

    /// <summary>
    /// A key that arrives just before the first Enter makes the guarded write refuse it. The caller heard "ok", so the
    /// message waits visibly. On a session that is not always-on nothing sends it before the next turn end: a page says so.
    /// </summary>
    [Test, MatrixDataSource]
    public async Task C2822_A_key_just_before_the_first_Enter_loses_nothing(
        [Matrix(MessageSendMode.WhenIdle, MessageSendMode.Now)] MessageSendMode mode, [Matrix(true, false)] bool alwaysOn,
        [Matrix(Draft, "\u001b[A")] string keys)
    {
        await using var h = await CreateAsync(AgentKind.ClaudeCode, alwaysOn);
        var typed = false;
        h.Adapter.BeforeConditionalAdmission = async (request, _) =>
        {
            if (request.Input != "\r" || typed) return;
            typed = true;
            await TypeAsync(h, keys);
            if (keys != Draft) h.Adapter.PrimeComposer(Body);
        };
        var write = h.Now;

        await SendAsync(h, mode);
        AssertHeld(h, keys == Draft ? Body + Draft : Body);
        var row = await RowAsync(h);
        (row.Status, row.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Pending, 1));
        (await IncidentsAsync(h)).ShouldHaveSingleItem().ShouldContain(Limit);
        if (keys == Draft)
        {
            await SweepAtAsync(h, write.AddMinutes(3));
            AssertHeld(h, Body + Draft);
            (await PagesAsync(h)).ShouldBe(alwaysOn ? 0 : 1);
            await ClearAsync(h);
        }

        await SweepAtAsync(h, write.AddMinutes(5));
        await h.Queue.FlushIfIdleAsync(h.SessionId, Ct);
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

        answer.Message.ShouldContain("The message is in the queue");
        answer.Message.ShouldContain("unfinished text");
        answer.Message.ShouldContain(Limit);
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
    [Arguments(Body, Body, false)]
    [Arguments(Body, Body, true)]
    [Arguments(Lines, "[Pasted text #1 +2 lines]", false)]
    [Arguments(Lines, "[Pasted text #1 +2 lines]", true)]
    public async Task C2822_Claudes_box_shows_a_draft_that_the_server_does_not_know(string body, string shown, bool abandoned)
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

        if (abandoned)
        {
            await SweepAtAsync(h, write.AddMinutes(9));
            h.Adapter.PrimeComposer(shown + Draft + " that goes on");
            await SweepAtAsync(h, write.AddMinutes(12));
            AssertHeld(h, shown + Draft + " that goes on");
        }
        else
            h.Adapter.PrimeComposer(shown);
        await SweepAtAsync(h, write.AddMinutes(23));
        h.Adapter.SubmittedBodies.ShouldBe([abandoned ? shown + Draft + " that goes on" : shown]);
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

    /// <summary>
    /// Text that is gone again, and keys that are no text, hold nothing up for long. In Codex and Grok such a key can
    /// have opened a dialog a moment ago, so the Enter waits for the next pass (CARD-2849). Claude's runner refuses it itself.
    /// </summary>
    [Test]
    [Arguments(AgentKind.ClaudeCode, "x\b", 2)]
    [Arguments(AgentKind.Codex, "x\b", 1)]
    [Arguments(AgentKind.Codex, "\u001b[A", 1)]
    [Arguments(AgentKind.Grok, "\u001b[A", 1)]
    public async Task C2822_Without_a_draft_the_Enter_is_pressed_again(AgentKind kind, string keys, int first)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.SwallowSubmits = 1;
        AfterFirstEnter(h, async () =>
        {
            await TypeAsync(h, keys);
            h.Adapter.PrimeComposer(Body);
        });

        var write = h.Now;
        await SendAsync(h, MessageSendMode.WhenIdle);
        h.Adapter.Inputs.Count(i => i == "\r").ShouldBe(first);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        if (first == 1) await SweepAtAsync(h, write.AddMinutes(3));

        h.Adapter.Inputs.Count(i => i == "\r").ShouldBe(2);
        h.Adapter.SubmittedBodies.ShouldBe([Body]);
        (await RowAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
    }

    /// <summary>
    /// The terminal swallows all three Enters, at 0, 7 and 14 s. The queue gives up at 30 s and waits 20 s more for the
    /// record. Whenever the person begins, the session and their text stay. After ten minutes the hung terminal is found.
    /// </summary>
    [Test, MatrixDataSource]
    public async Task C2849_Text_typed_after_the_last_Enter_keeps_the_session(
        [Matrix(AgentKind.ClaudeCode, AgentKind.Codex, AgentKind.Grok)] AgentKind kind,
        [Matrix(MessageSendMode.WhenIdle, MessageSendMode.Now)] MessageSendMode mode, [Matrix(17, 25, 36)] int second)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.SwallowSubmits = int.MaxValue;
        var write = await TypeAtAsync(h, second, () => SendAsync(h, mode, limit: false));

        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        h.Adapter.ComposerText.ShouldBe(Body + Draft);
        await SweepAtAsync(h, write.AddMinutes(3));
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        (await IncidentsAsync(h)).ShouldHaveSingleItem().ShouldContain(Limit);

        await SweepAtAsync(h, write.AddMinutes(13));
        h.Adapter.KillGenerationCalls.Count.ShouldBe(1);
    }

    /// <summary>Text typed in herdr is no key for the server, but Claude's box shows it.</summary>
    [Test]
    public async Task C2849_Text_that_only_the_box_shows_keeps_the_session()
    {
        await using var h = await CreateAsync(AgentKind.ClaudeCode);
        h.Adapter.SwallowSubmits = int.MaxValue;
        await TypeAtAsync(h, 17, () => SendAsync(h, MessageSendMode.WhenIdle), () =>
        {
            h.Adapter.PrimeComposer(Body + Draft);
            return Task.CompletedTask;
        });

        AssertHeld(h, Body + Draft);
    }

    /// <summary>The test host stands still, so the time for the record is over before the queue has pressed Enter again.</summary>
    [Test, MatrixDataSource]
    public async Task C2849_A_stall_does_not_end_the_session([Matrix(1, 2, 3, 4, 5, 6, 8)] int look, [Matrix(35, 70)] int seconds)
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        h.Adapter.SwallowSubmits = 1;
        AfterFirstEnter(h, () => TypeAsync(h, Draft));
        var looks = 0;
        var draw = h.Adapter.BeforeRenderedSnapshot;
        h.Adapter.BeforeRenderedSnapshot = () =>
        {
            if (h.Adapter.Inputs.Contains("\r") && ++looks == look)
                Clock(h).Advance(TimeSpan.FromSeconds(seconds));
            draw?.Invoke();
        };

        await SendAsync(h, MessageSendMode.WhenIdle);

        AssertHeld(h, Body + Draft);
    }

    /// <summary>Codex asks "Quit and stop running sessions?" after a key, and draws it a moment later.</summary>
    [Test]
    [Arguments(AgentKind.Codex)]
    [Arguments(AgentKind.Grok)]
    public async Task C2849_No_Enter_confirms_a_dialog_that_a_key_has_just_opened(AgentKind kind)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.SwallowSubmits = 1;
        AfterFirstEnter(h, () => TypeAsync(h, "\u0003"));

        await SendAsync(h, MessageSendMode.WhenIdle);

        h.Adapter.Inputs.Count(i => i == "\r").ShouldBe(1);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
    }

    /// <summary>Control. Claude's runner refuses an Enter into a dialog, so there a key delays nothing.</summary>
    [Test]
    public async Task C2849_In_Claude_a_key_without_text_does_not_delay_the_Enter()
    {
        await using var h = await CreateAsync(AgentKind.ClaudeCode);
        h.Adapter.SwallowSubmits = 1;

        await TypeAtAsync(h, 3, () => SendAsync(h, MessageSendMode.WhenIdle), async () =>
        {
            await TypeAsync(h, "\u001b[A");
            h.Adapter.PrimeComposer(Body);
        });

        h.Adapter.Inputs.Count(i => i == "\r").ShouldBe(2);
        h.Adapter.SubmittedBodies.ShouldBe([Body]);
    }

    /// <summary>
    /// Three seconds after each Enter of the queue somebody presses a key. That holds the message back and is no failure of
    /// the terminal, so a terminal that hangs is not restarted. After an hour the operator hears of it.
    /// </summary>
    [Test]
    [Arguments("\r")]
    [Arguments("\u001b")]
    [Arguments("\u001b[A")]
    public async Task C2849_Keys_after_each_Enter_page_after_an_hour(string key)
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        h.Adapter.SwallowSubmits = int.MaxValue;
        var write = await PassAsync(() => SendAsync(h, MessageSendMode.WhenIdle));

        foreach (var minute in new[] { 2, 12, 24, 36, 48, 58 })
            await PassAsync(() => SweepAtAsync(h, write.AddMinutes(minute)));
        (await TitlesAsync(h)).ShouldBeEmpty();
        foreach (var minute in new[] { 62, 66 })
            await PassAsync(() => SweepAtAsync(h, write.AddMinutes(minute)));

        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        var page = (await TitlesAsync(h)).ShouldHaveSingleItem();
        page.ShouldContain("Somebody is using its terminal");
        page.ShouldContain("restart the session");

        // The key goes in while the queue still waits for the record. A pass that presses no Enter gets none.
        async Task<DateTime> PassAsync(Func<Task> pass)
        {
            Task? typing = null;
            var over = false;
            h.Adapter.BeforeInput = (input, _) =>
            {
                if (input == "\r") typing ??= Clock(h).At(h.Now.AddSeconds(3), async () =>
                {
                    if (over) return;
                    await TypeAsync(h, key);
                    h.Adapter.PrimeComposer(Body);
                });
                return Task.CompletedTask;
            };
            var start = h.Now;
            await pass();
            over = true;
            if (typing is { IsCompleted: true }) await typing;
            return start;
        }
    }

    /// <summary>
    /// A "yes" cannot be found in the transcript, so no later look can tell that it arrived. It must not go out twice.
    /// </summary>
    [Test, MatrixDataSource]
    public async Task C2849_A_short_message_with_Now_is_parked(
        [Matrix(AgentKind.ClaudeCode, AgentKind.Codex)] AgentKind kind, [Matrix(3, 36)] int second)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;
        ConflictException? answer = null;

        var write = await TypeAtAsync(h, second, async () => answer = await Should.ThrowAsync<ConflictException>(() =>
            ImmediateDeliveryAnswer.ForAsync(ImmediateDeliveryAnswer.NoRow,
                () => h.Queue.EnqueueAsync(h.SessionId, "yes", MessageSendMode.Now, Ct))));

        answer!.Code.ShouldBe(ImmediateDeliveryAnswer.UnknownCode);
        answer.Message.ShouldContain("Check the session first");
        (await TitlesAsync(h)).ShouldHaveSingleItem().ShouldContain("It is parked. ");
        await h.InsertTurnAsync("yes", "done");
        await ClearAsync(h);
        await SweepAtAsync(h, write.AddMinutes(3));
        await SweepAtAsync(h, write.AddMinutes(14));
        h.Adapter.SubmittedBodies.ShouldBe(["yes"]);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        (await TitlesAsync(h)).Count.ShouldBe(1);
    }

    /// <summary>
    /// The terminal took the first Enter, and a key of the person overtook the second. A later pass
    /// must not type the message again. A /compact is short as well, but its boundary in the transcript proves it, so it waits.
    /// </summary>
    [Test]
    [Arguments("yes", true)]
    [Arguments("/compact", false)]
    public async Task C2849_A_short_message_whose_repeated_Enter_was_overtaken_is_parked(string body, bool parked)
    {
        await using var h = await CreateAsync(AgentKind.ClaudeCode);
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;
        var enters = 0;
        h.Adapter.BeforeConditionalAdmission = async (request, _) =>
        {
            var second = request.Input == "\r" && ++enters == (body == "yes" ? 2 : 1);
            if (second) await TypeAsync(h, Draft);
            h.Adapter.ConditionalOutcomeOverride = second ? ConditionalInputOutcomes.StaleObservation : null;
        };

        await Should.ThrowAsync<ConflictException>(() => ImmediateDeliveryAnswer.ForAsync(ImmediateDeliveryAnswer.NoRow,
            () => h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.Now, Ct)));

        (await RowAsync(h)).DeliveryAttempts.ShouldBe(parked ? 3 : 1);
        (await TitlesAsync(h)).Count.ShouldBe(parked ? 1 : 0);
    }

    // The person types this many seconds after the queue's first Enter, whether or not the queue looks at the screen then.
    private static async Task<DateTime> TypeAtAsync(BridgeQueueHarness h, int second, Func<Task> send, Func<Task>? type = null)
    {
        var enter = default(DateTime);
        Task? typing = null;
        h.Adapter.BeforeInput = (input, _) =>
        {
            if (input == "\r" && typing is null)
            {
                enter = h.Now;
                typing = Clock(h).At(enter.AddSeconds(second), () => type?.Invoke() ?? TypeAsync(h, Draft));
            }
            return Task.CompletedTask;
        };
        await send();
        typing.ShouldNotBeNull().IsCompleted.ShouldBeTrue("the queue still waited for the record");
        await typing;
        return enter;
    }

    private static async Task AssertParkedAsync(BridgeQueueHarness h)
    {
        h.Adapter.KillGenerationCalls.ShouldBeEmpty("the terminal took the Enter");
        h.Adapter.Inputs.Count(i => i.Contains(Body)).ShouldBe(1);
        var row = await RowAsync(h);
        (row.Status, row.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Pending, 3));
        (await PagesAsync(h)).ShouldBe(1);
        (await IncidentsAsync(h)).ShouldContain(i => i.Contains("may have arrived"));
    }

    private static void ShowDialog(BridgeQueueHarness h, AgentKind kind)
    {
        h.Adapter.BeforeRenderedSnapshot = null;
        h.Adapter.RenderedScreenIncludesComposer = true;
        h.Adapter.RenderedScreenOverride = kind == AgentKind.ClaudeCode ? ClaudeDialogFixture.CapturedPermissionFrame
            : "  Allow the command?\n\n› 1. Yes\n  2. No\n\n  Press enter to confirm";
    }

    private static void AssertHeld(BridgeQueueHarness h, string box, string? submitted = null)
    {
        h.Adapter.ComposerText.ShouldBe(box, "nobody presses Enter on a person's text");
        h.Adapter.SubmittedBodies.ShouldBe(submitted is null ? [] : [submitted]);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty("a person's text is no fault of the session");
    }

    private static async Task SendAsync(BridgeQueueHarness h, MessageSendMode mode, string body = Body, bool limit = true)
    {
        if (mode == MessageSendMode.WhenIdle)
            await h.Queue.EnqueueAsync(h.SessionId, body, mode, Ct);
        else
        {
            var answer = await Should.ThrowAsync<ConflictException>(() => ImmediateDeliveryAnswer.ForAsync(
                ImmediateDeliveryAnswer.NoRow, () => h.Queue.EnqueueAsync(h.SessionId, body, mode, Ct)));
            answer.Code.ShouldBe(ImmediateDeliveryAnswer.UnknownCode);
            answer.Message.ShouldContain("Do not send it again");
            if (limit && !body.StartsWith('/'))
                answer.Message.ShouldContain(Limit);
        }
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
        var draw = h.Adapter.BeforeRenderedSnapshot;
        h.Adapter.BeforeRenderedSnapshot = () =>
        {
            if (!h.Adapter.DialogGuardEnabled) Type();
            draw?.Invoke();
        };

        void Type()
        {
            if (done || !h.Adapter.Inputs.Contains("\r")) return;
            done = true;
            then().GetAwaiter().GetResult();
        }
    }

    private static SkippingTimeProvider Clock(BridgeQueueHarness h) => (SkippingTimeProvider)h.Clock;

    private static async Task<BridgeQueueHarness> CreateAsync(AgentKind kind, bool alwaysOn = true)
    {
        var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            AlwaysOn = alwaysOn,
            TimeProvider = QueueTestClock.SkippingDelays(),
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
            if (kind == AgentKind.Grok)
            {
                // The box of the captured frames (grok-empty-composer.txt), whose reader knows it as empty.
                h.Adapter.RenderedScreenIncludesComposer = true;
                h.Adapter.BeforeRenderedSnapshot = () => h.Adapter.RenderedScreenOverride =
                    $"  ╭────╮\n  │ > {h.Adapter.ComposerText.ReplaceLineEndings(" │\n  │ ")} │\n  ╰────╯\n\n  Shift+Tab:mode  │  Ctrl+x:shortcuts";
            }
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
            Clock(h).Advance(at - h.Now);
        await h.Queue.FlushStrandedQueuesAsync(Ct);
    }

    private static async Task<List<string>> IncidentsAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.AgentIncidents.AsNoTracking().Where(i => i.AgentId == h.AgentId
            && i.Kind == AgentIncidentKind.DeliveryVerificationFailed).Select(i => i.Message).ToListAsync();
    }

    private static async Task<List<string>> TitlesAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.Alerts.AsNoTracking().Where(a => a.SessionId == h.SessionId).Select(a => a.Title).ToListAsync();
    }

    private static async Task<int> PagesAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.Alerts.AsNoTracking().CountAsync(a => a.SessionId == h.SessionId);
    }

    private static async Task<SessionQueuedMessage> RowAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == h.SessionId);
    }
}
