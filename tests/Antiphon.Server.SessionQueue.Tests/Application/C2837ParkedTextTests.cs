using System.Collections.Concurrent;
using System.Diagnostics;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.C2837ParkedPageTests;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2837. The queue and the attention list say why a message is parked, in one sentence that the server writes from what
/// "Send now" would answer. So each case here also presses "Send now" and looks whether anything was typed.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
[Category("Slow")]
public class C2837ParkedTextTests
{
    private const string NotAgain = "Typed, but nothing shows that the agent got it. It will not be sent again by itself. ";
    private const string Accepted = NotAgain + "Send it now, or delete it.";
    private const string NoAdvice = NotAgain + "Look at the session first.";
    private const string EmptyCodex = "\n\u203a \n\n  GPT-6.1-Sol medium \u00b7 /test/cwd";
    private static readonly int Run = Random.Shared.Next();
    private static readonly CancellationToken Ct = CancellationToken.None;

    public enum Terminal { EmptyBox, Dialog, GrokInTurn, Draft, Starting, Away, ClaudeDialog, Compact }

    [Test]
    [Arguments(Terminal.EmptyBox, AgentKind.Codex, Accepted)]
    [Arguments(Terminal.Dialog, AgentKind.Codex,
        "Held back: no input box in the terminal. Send it when the box is back, or delete it if it already arrived.")]
    [Arguments(Terminal.GrokInTurn, AgentKind.Grok,
        "Typed, but nothing shows that Grok got it. Grok is busy: wait, then send it, or delete it if it arrived.")]
    [Arguments(Terminal.Draft, AgentKind.Codex,
        "Held back: other text stands in the terminal. Send it when the box is empty, or delete it if it already arrived.")]
    [Arguments(Terminal.Starting, AgentKind.Codex, "Typed, but nothing shows that the agent got it. The session is not running: "
        + "send it when it runs again, or delete it if it arrived.")]
    [Arguments(Terminal.Away, AgentKind.Codex, NoAdvice)]
    [Arguments(Terminal.ClaudeDialog, AgentKind.ClaudeCode,
        "Held back: a menu or a dialog is open in the terminal. Send it when that is closed, or delete it if it already arrived.")]
    [Arguments(Terminal.Compact, AgentKind.ClaudeCode, "Typed, but nothing shows that the agent got it. It cannot be sent twice: "
        + "look at the session, then delete it.")]
    public async Task C2837_The_text_agrees_with_Send_now(Terminal terminal, AgentKind kind, string text)
    {
        await using var h = await CreateAsync(kind);
        var id = await SeedAsync(h, attempts: 3, DeliveryVerdict.NoTranscriptRecord, TimeSpan.FromMinutes(6),
            terminal == Terminal.Compact ? "/compact" : "the message that the queue delivers to the agent");
        await ShowAsync(h, terminal);
        var before = h.Adapter.Inputs.Count;

        var (queued, row) = await ReadAsync(h, id);

        queued.ParkedText.ShouldBe(text);
        row.Headline.ShouldBe(text);
        row.Actions.ShouldBe([text == Accepted ? AttentionAction.SendNow : AttentionAction.OpenAgent, AttentionAction.CancelMessage]);
        h.Adapter.Inputs.Count.ShouldBe(before, "a look types nothing");

        try { await h.Queue.SendNowAsync(h.SessionId, id, Ct); }
        catch (Antiphon.Server.Application.Exceptions.ConflictException) { }
        (h.Adapter.Inputs.Count > before).ShouldBe(text == Accepted, "the text and the refusal agree");
    }

    public enum Quiet { ResumeNotConfirmed, OldResumeNote, CorrectionInTheBox, CorrectionAndDialog, OldProcessNoTerminal, SupervisionNoteInTurn }

    /// <summary>Here "Send now" does nothing or fails, for a reason that has nothing to do with an ordinary message.</summary>
    [Test]
    [Arguments(Quiet.ResumeNotConfirmed, AgentKind.ClaudeCode, NoAdvice)]
    [Arguments(Quiet.OldResumeNote, AgentKind.ClaudeCode, NoAdvice)]
    [Arguments(Quiet.CorrectionInTheBox, AgentKind.Codex,
        "Held back: other text stands in the terminal. Send it when the box is empty, or delete it if it already arrived.")]
    [Arguments(Quiet.CorrectionAndDialog, AgentKind.Codex,
        "Held back: no input box in the terminal. Send it when the box is back, or delete it if it already arrived.")]
    [Arguments(Quiet.CorrectionAndDialog, AgentKind.Grok,
        "Held back: no input box in the terminal. Send it when the box is back, or delete it if it already arrived.")]
    [Arguments(Quiet.OldProcessNoTerminal, AgentKind.Codex, NoAdvice)]
    [Arguments(Quiet.OldProcessNoTerminal, AgentKind.Grok, NoAdvice)]
    [Arguments(Quiet.SupervisionNoteInTurn, AgentKind.Codex, NoAdvice)]
    public async Task C2837_No_advice_that_does_nothing(Quiet why, AgentKind kind, string text)
    {
        await using var h = await CreateAsync(kind);
        const string body = "the message that the queue delivers to the agent";
        if (kind != AgentKind.ClaudeCode)
            Show(h, why switch
            {
                Quiet.CorrectionInTheBox => EmptyCodex.Replace("\u203a ", "\u203a " + body),
                Quiet.CorrectionAndDialog => Dialog,
                _ => EmptyCodex,
            });
        var correction = why is Quiet.CorrectionInTheBox or Quiet.CorrectionAndDialog;
        var id = await h.SeedPendingMessageAsync(body, deliveryAttempts: 3, baselineSequence: 2,
            deliveryVerdict: DeliveryVerdict.NoTranscriptRecord, lastDeliveryStartedAt: h.Now - TimeSpan.FromMinutes(6),
            origin: correction ? QueuedMessageOrigin.Delegation : QueuedMessageOrigin.Ui,
            conversationKey: correction ? MidTurnInterruptPolicy.ConversationKeyPrefix + Guid.NewGuid().ToString("N") : null,
            lastDeliveryGeneration: why == Quiet.OldProcessNoTerminal ? h.Now - TimeSpan.FromDays(1) : null);
        await using (var db = BridgeQueueHarness.CreateContext())
        {
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
            var session = await db.AgentSessions.SingleAsync(s => s.Id == h.SessionId);
            if (why == Quiet.ResumeNotConfirmed)
            {
                session.StandingAgentId = h.AgentId;
                var note = await h.SeedPendingMessageAsync("resume note", origin: QueuedMessageOrigin.System);
                (await db.SessionQueuedMessages.SingleAsync(m => m.Id == note)).RuntimeActionKey = ResumeKey(session.StartedAt);
            }
            if (why == Quiet.OldResumeNote)
                (row.Origin, row.RuntimeActionKey) = (QueuedMessageOrigin.System, ResumeKey(session.StartedAt.AddHours(-1)));
            if (why == Quiet.SupervisionNoteInTurn)
                row.SourceTaskSupervisionNoticeId = Guid.NewGuid();
            await db.SaveChangesAsync();
        }
        if (why == Quiet.OldProcessNoTerminal)
            h.Adapter.BeforeRenderedSnapshot = () => throw new InvalidOperationException("the runner is away");
        if (why == Quiet.SupervisionNoteInTurn)
            await h.MarkWorkingAsync();

        (await h.Queue.GetQueueAsync(h.SessionId, 0, 50, Ct)).Messages.Single(m => m.Id == id).ParkedText.ShouldBe(text);

        if (why == Quiet.OldProcessNoTerminal)
            return; // The runner is away, and what "Send now" would do then is not for this test.
        try { await h.Queue.SendNowAsync(h.SessionId, id, Ct); }
        catch (Antiphon.Server.Application.Exceptions.ConflictException) { }
        h.Adapter.Inputs.ShouldBeEmpty("the advice would have been wrong");
    }

    private const string Arrived = "It arrived after all. You can delete it here.";
    private const string Body = "the message that the queue delivers to the agent";

    /// <summary>The transcript has the whole text, as a prompt after the attempt. That is asked once for the prompts there are.</summary>
    [Test]
    [Arguments(DeliveryVerdict.NoTranscriptRecord)]
    [Arguments(DeliveryVerdict.Truncated)]
    public async Task C2837_A_message_that_arrived_after_all(DeliveryVerdict verdict)
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        await StartedAnHourAgoAsync(h);
        Show(h, EmptyCodex);
        var id = await SeedAsync(h, attempts: 3, verdict, TimeSpan.FromMinutes(6), Body);
        var other = await SeedAsync(h, attempts: 3, verdict, TimeSpan.FromMinutes(6), "the message that nobody has seen since");
        await PromptAsync(h, Body + ", and what somebody typed behind it", TimeSpan.FromMinutes(5));
        (await ReadAsync(h, id)).Queued.ParkedText.ShouldNotBe(Arrived, "that prompt is not this message");

        await PromptAsync(h, Body, TimeSpan.FromMinutes(4));
        ((ScaledTimeProvider)h.Clock).Advance(SessionMessageQueueService.ParkedLookShared);
        h.Adapter.BeforeRenderedSnapshot = () => throw new InvalidOperationException("the runner is away");

        var (queued, row) = await ReadAsync(h, id);
        queued.ParkedText.ShouldBe(Arrived);
        row.Headline.ShouldBe(Arrived);
        row.Actions.ShouldBe([AttentionAction.OpenAgent, AttentionAction.CancelMessage]);
        (await ReadAsync(h, other)).Queued.ParkedText.ShouldNotBe(Arrived);
    }

    public enum Doubt { StoredLate, NoTime, EarlierProcess, NoteWithoutProcess, PointerOfEarlierProcess }

    /// <summary>A person deletes the message on "It arrived after all", so a prompt that can be another one does not say it.</summary>
    [Test]
    [Arguments(Doubt.StoredLate)]
    [Arguments(Doubt.NoTime)]
    [Arguments(Doubt.EarlierProcess)]
    [Arguments(Doubt.NoteWithoutProcess)]
    [Arguments(Doubt.PointerOfEarlierProcess)]
    public async Task C2837_A_prompt_that_may_not_be_this_message(Doubt doubt)
    {
        await using var h = await CreateAsync(doubt == Doubt.NoteWithoutProcess ? AgentKind.ClaudeCode : AgentKind.Codex);
        await StartedAnHourAgoAsync(h);
        if (doubt != Doubt.NoteWithoutProcess)
            Show(h, EmptyCodex);
        var task = Guid.NewGuid();
        var body = doubt == Doubt.PointerOfEarlierProcess
            ? $"[antiphon-task:{task:N}]\nRead the complete task brief at /briefs/{task:N}.md before doing anything. Follow its reporting contract." : Body;
        var id = await SeedAsync(h, attempts: 3, DeliveryVerdict.NoTranscriptRecord, TimeSpan.FromMinutes(6), body);
        await using (var db = BridgeQueueHarness.CreateContext())
        {
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
            if (doubt == Doubt.PointerOfEarlierProcess)
                row.Origin = QueuedMessageOrigin.Delegation;
            if (doubt is Doubt.EarlierProcess or Doubt.PointerOfEarlierProcess)
                row.LastDeliveryGeneration = h.Now.AddDays(-1);
            if (doubt == Doubt.NoteWithoutProcess)
                (row.Origin, row.RuntimeActionKey, row.LastDeliveryGeneration) = (QueuedMessageOrigin.System,
                    ResumeKey((await db.AgentSessions.SingleAsync(s => s.Id == h.SessionId)).StartedAt), null);
            await db.SaveChangesAsync();
        }

        if (doubt == Doubt.NoTime)
            await h.InsertTurnAsync(body, "done");
        else
            await PromptAsync(h, body, doubt == Doubt.StoredLate ? TimeSpan.FromDays(1) : TimeSpan.FromMinutes(4));

        (await h.Queue.GetQueueAsync(h.SessionId, 0, 50, Ct)).Messages.Single(m => m.Id == id).ParkedText.ShouldNotBe(Arrived);
    }

    /// <summary>One prompt, and another message of the session has the same text: nobody knows which of the two it is.</summary>
    [Test]
    [Arguments(QueuedMessageStatus.Pending, 3, DeliveryVerdict.NoTranscriptRecord)]
    [Arguments(QueuedMessageStatus.Pending, 0, DeliveryVerdict.NoTranscriptRecord)]
    [Arguments(QueuedMessageStatus.Sent, 1, DeliveryVerdict.NoTranscriptRecord)]
    [Arguments(QueuedMessageStatus.Sent, 1, DeliveryVerdict.Truncated)]
    public async Task C2837_Another_message_with_the_same_text(QueuedMessageStatus status, int attempts, DeliveryVerdict verdict)
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        await StartedAnHourAgoAsync(h);
        Show(h, EmptyCodex);
        var id = await SeedAsync(h, attempts: 3, verdict, TimeSpan.FromMinutes(6), Body);
        var twin = await SeedAsync(h, attempts, attempts == 0 ? null : status == QueuedMessageStatus.Sent ? DeliveryVerdict.Delivered : verdict,
            TimeSpan.FromMinutes(5), " " + Body + "\r\n", status);
        await PromptAsync(h, Body, TimeSpan.FromMinutes(4));

        var messages = (await h.Queue.GetQueueAsync(h.SessionId, 0, 50, Ct)).Messages;

        messages.Single(m => m.Id == id).ParkedText.ShouldBe(NoAdvice);
        if (attempts == 3)
            messages.Single(m => m.Id == twin).ParkedText.ShouldBe(NoAdvice);
    }

    /// <summary>These are never typed again, so nobody asks the terminal.</summary>
    [Test]
    [Arguments(DeliveryVerdict.Truncated, "Only a part of it arrived. Delete it, and send what is missing as a new message.")]
    [Arguments(DeliveryVerdict.Mismatched, "It arrived with extra or different text. Check the session before deleting it here.")]
    [Arguments(DeliveryVerdict.ForbiddenBody, "The queue does not type this into the agent. Delete it.")]
    public async Task C2837_A_body_that_is_never_typed_again(DeliveryVerdict verdict, string text)
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        Show(h, EmptyCodex);
        var id = await SeedAsync(h, attempts: 3, verdict, TimeSpan.FromMinutes(1));
        h.Adapter.BeforeRenderedSnapshot = () => throw new InvalidOperationException("nobody may look");

        var (queued, row) = await ReadAsync(h, id);

        queued.ParkedText.ShouldBe(text);
        row.Headline.ShouldBe(text);
        row.Actions.ShouldBe([AttentionAction.OpenAgent, AttentionAction.CancelMessage]);
    }

    /// <summary>Without a verdict maybe nothing was typed, so the text does not claim it. A number is never named.</summary>
    [Test]
    public async Task C2837_An_attempt_without_a_verdict_was_maybe_not_typed()
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        Show(h, EmptyCodex);
        var id = await SeedAsync(h, attempts: 3, null, TimeSpan.FromMinutes(1));

        (await ReadAsync(h, id)).Queued.ParkedText
            .ShouldBe("Nothing shows that the agent got it. It will not be sent again by itself. Send it now, or delete it.");
    }

    [Test]
    public async Task C2837_Only_a_reader_of_parked_rows_looks_at_the_terminal()
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        Show(h, EmptyCodex);
        var looks = 0;
        h.Adapter.BeforeRenderedSnapshot = () => Interlocked.Increment(ref looks);
        var waiting = await SeedAsync(h, attempts: 1, DeliveryVerdict.NoTranscriptRecord, TimeSpan.FromMinutes(1));

        (await h.Queue.GetQueueAsync(h.SessionId, 0, 50, Ct)).Messages.Single(m => m.Id == waiting).ParkedText.ShouldBeNull();
        looks.ShouldBe(0, "nothing is parked");

        var parked = await SeedAsync(h, attempts: 3, DeliveryVerdict.NoTranscriptRecord, TimeSpan.FromMinutes(1));
        (await h.Queue.GetQueueAsync(h.SessionId, Ct)).Messages.Single(m => m.Id == parked).ParkedText.ShouldBe(NoAdvice);
        (await AttentionAsync(h, look: false, parked)).Single().Headline.ShouldBe(NoAdvice);
        looks.ShouldBe(0, "the queue publishes this under its lock, and the notifiers read no headline");
    }

    /// <summary>Twelve silent runners: one short wait per read, eight at once, and no repeat within a minute.</summary>
    [Test]
    public async Task C2837_Runners_that_are_away_do_not_hold_the_list_up()
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        // Warm the look on the harness session. Otherwise cold queries can use up its deadline before the runner call.
        var warm = await h.SeedPendingMessageAsync("warm up", deliveryAttempts: 3, deliveryVerdict: DeliveryVerdict.NoTranscriptRecord);
        await AttentionAsync(h, look: true, warm);

        var asked = new List<(Guid Id, CancellationToken Until)>();
        var most = 0;
        h.Runner.SnapshotPull = async (id, ct) =>
        {
            // A place can reopen before the reader's timer fires. Count overlapping requests at entry,
            // even when the cancelled delay's continuation has yet to run.
            lock (asked)
            {
                asked.Add((id, ct));
                most = Math.Max(most, asked.Count(a => !a.Until.IsCancellationRequested));
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("never");
        };
        var lost = new List<Guid>();
        var running = new List<Guid>();
        for (var i = 0; i < 20; i++) // Nobody asks the first eight, whose sessions are over.
        {
            var status = i < 8 ? SessionStatus.Stopped : SessionStatus.Running;
            var session = await AddSessionAsync(i, status);
            if (status == SessionStatus.Running)
                running.Add(session);
            lost.Add(await h.SeedPendingMessageAsync("lost " + i, session, deliveryAttempts: 3,
                deliveryVerdict: DeliveryVerdict.NoTranscriptRecord));
        }

        var clock = Stopwatch.StartNew();
        var rows = await AttentionAsync(h, look: true, [.. lost]);
        var first = clock.Elapsed;

        rows.Count(r => r.Headline == NoAdvice).ShouldBe(12);
        rows.Count(r => r.Headline.Contains("The session is not running")).ShouldBe(8);
        int firstCount;
        lock (asked)
        {
            firstCount = asked.Count;
            most.ShouldBe(SessionMessageQueueService.ParkedLooksAtOnce);
        }
        first.ShouldBeLessThan(SessionMessageQueueService.ParkedLookLimit + TimeSpan.FromSeconds(3));

        await AttentionAsync(h, look: true, [.. lost]);
        lock (asked)
            asked.Select(a => a.Id).ShouldBe(running, ignoreOrder: true);
        clock.Restart();
        await AttentionAsync(h, look: true, [.. lost]);
        lock (asked)
            asked.Count.ShouldBe(12, "silent runners are not asked again within a minute");
        Console.WriteLine($"C2837 attention list, 20 parked rows, 12 with a runner that is away: first read {first.TotalMilliseconds:0} ms "
            + $"({firstCount} calls), later {clock.ElapsedMilliseconds} ms");
    }

    /// <summary>Every parked message of one session gets its advice from the same two screens.</summary>
    [Test]
    public async Task C2837_Many_messages_of_one_session_share_one_look()
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        Show(h, EmptyCodex);
        for (var i = 0; i < 12; i++)
            await SeedAsync(h, attempts: 3, DeliveryVerdict.NoTranscriptRecord, TimeSpan.FromMinutes(6), $"the parked message number {i}");
        var looks = 0;
        h.Adapter.BeforeRenderedSnapshot = () => Interlocked.Increment(ref looks);

        (await h.Queue.GetQueueAsync(h.SessionId, 0, 50, Ct)).Messages.ShouldAllBe(m => m.ParkedText == Accepted);

        looks.ShouldBe(2);
    }

    /// <summary>Five clients, twelve sessions. The runner sees no more than eight questions at once, and no session is left out.</summary>
    [Test]
    public async Task C2837_All_readers_share_the_looks()
    {
        await using var h = await CreateAsync(AgentKind.Codex, realTime: true);
        var asked = new ConcurrentDictionary<Guid, int>();
        var (now, most) = (0, 0);
        h.Runner.SnapshotPull = async (id, ct) =>
        {
            asked.AddOrUpdate(id, 1, (_, n) => n + 1);
            var running = Interlocked.Increment(ref now);
            lock (asked) most = Math.Max(most, running);
            try { await Task.Delay(450, ct); }
            finally { Interlocked.Decrement(ref now); }
            return new SessionRunnerSnapshotDto(id, "", EmptyCodex, 1, DateTime.UtcNow);
        };
        var parked = new List<Guid>();
        for (var i = 0; i < 12; i++)
            parked.Add(await h.SeedPendingMessageAsync("parked " + i, await AddSessionAsync(100 + i, SessionStatus.Running),
                deliveryAttempts: 3, deliveryVerdict: DeliveryVerdict.NoTranscriptRecord));
        var rows = await ParkedAsync(parked);

        var advised = new HashSet<Guid>();
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => h.Queue.DescribeParkedAsync(rows, look: true, Ct)));
        asked.Count.ShouldBeLessThanOrEqualTo(12);
        asked.Values.ShouldAllBe(n => n <= 2, "one look for all five");
        for (var read = 0; read < 3; read++)
            advised.UnionWith((await h.Queue.DescribeParkedAsync(rows, look: true, Ct)).Where(v => v.Value.CanSend).Select(v => v.Key));

        advised.Count.ShouldBe(12);
        most.ShouldBeLessThanOrEqualTo(SessionMessageQueueService.ParkedLooksAtOnce);
    }

    /// <summary>Other readers have all eight places. Theirs are free again within the time that this reader has.</summary>
    [Test]
    public async Task C2837_A_ninth_session_waits_for_a_free_place()
    {
        await using var h = await CreateAsync(AgentKind.Codex, realTime: true);
        var (asked, answer) = (0, new TaskCompletionSource());
        var allAsked = new TaskCompletionSource();
        h.Runner.SnapshotPull = async (id, ct) =>
        {
            if (Interlocked.Increment(ref asked) == SessionMessageQueueService.ParkedLooksAtOnce)
                allAsked.SetResult();
            await answer.Task.WaitAsync(ct);
            return new SessionRunnerSnapshotDto(id, "", EmptyCodex, 1, DateTime.UtcNow);
        };
        var parked = new List<Guid>();
        for (var i = 0; i < 9; i++)
            parked.Add(await h.SeedPendingMessageAsync("parked " + i, await AddSessionAsync(300 + i, SessionStatus.Running),
                deliveryAttempts: 3, deliveryVerdict: DeliveryVerdict.NoTranscriptRecord));
        var rows = await ParkedAsync(parked);

        var others = h.Queue.DescribeParkedAsync([.. rows.Where(r => r.Id != parked[8])], look: true, Ct);
        await allAsked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var ninth = h.Queue.DescribeParkedAsync([.. rows.Where(r => r.Id == parked[8])], look: true, Ct);
        await Task.Delay(100);
        answer.SetResult();

        (await ninth)[parked[8]].CanSend.ShouldBeTrue();
        await others;
    }

    /// <summary>The terminal stops answering in the middle of a look. The advice it gave before is not kept for the whole minute.</summary>
    [Test]
    public async Task C2837_Advice_of_a_look_that_broke_off_does_not_stand_for_a_minute()
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        var asked = 0;
        h.Runner.SnapshotPull = async (id, ct) =>
        {
            if (Interlocked.Increment(ref asked) > 1)
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new SessionRunnerSnapshotDto(id, "", EmptyCodex, 1, DateTime.UtcNow);
        };
        var session = await AddSessionAsync(400, SessionStatus.Running);
        // One look at the box is enough for a correction. An ordinary message needs the second one.
        var correction = await h.SeedPendingMessageAsync("a correction", session, deliveryAttempts: 3,
            origin: QueuedMessageOrigin.Delegation, conversationKey: MidTurnInterruptPolicy.ConversationKeyPrefix + Guid.NewGuid().ToString("N"),
            deliveryVerdict: DeliveryVerdict.NoTranscriptRecord);
        var ordinary = await h.SeedPendingMessageAsync("parked", session, deliveryAttempts: 3, deliveryVerdict: DeliveryVerdict.NoTranscriptRecord);
        var rows = await ParkedAsync([correction, ordinary]);
        await h.Queue.DescribeParkedAsync(rows, look: true, Ct); // Its time can be over a moment before that of the look.
        var views = await h.Queue.DescribeParkedAsync(rows, look: true, Ct);
        (views[correction].CanSend, views[ordinary].CanSend).ShouldBe((true, false));

        ((ScaledTimeProvider)h.Clock).Advance(SessionMessageQueueService.ParkedLookShared);
        views = await h.Queue.DescribeParkedAsync(rows, look: true, Ct);

        (views[correction].CanSend, views[ordinary].CanSend).ShouldBe((false, false));
        asked.ShouldBe(2, "the terminal is left alone");
    }

    /// <summary>The look belongs to no reader: one that goes away takes it from nobody and blames no terminal.</summary>
    [Test]
    public async Task C2837_A_reader_that_goes_away_does_not_stop_the_look()
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        var begun = new TaskCompletionSource();
        var answer = new TaskCompletionSource();
        var looks = 0;
        h.Runner.SnapshotPull = async (id, ct) =>
        {
            Interlocked.Increment(ref looks);
            begun.TrySetResult();
            await answer.Task.WaitAsync(ct);
            return new SessionRunnerSnapshotDto(id, "", EmptyCodex, 1, DateTime.UtcNow);
        };
        var id = await h.SeedPendingMessageAsync("parked", await AddSessionAsync(200, SessionStatus.Running), deliveryAttempts: 3,
            deliveryVerdict: DeliveryVerdict.NoTranscriptRecord);
        var rows = await ParkedAsync([id]);
        using var gone = new CancellationTokenSource();

        var first = h.Queue.DescribeParkedAsync(rows, look: true, gone.Token);
        await begun.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = h.Queue.DescribeParkedAsync(rows, look: true, Ct);
        gone.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => first);
        answer.SetResult();

        (await second)[id].CanSend.ShouldBeTrue();
        looks.ShouldBe(2, "the two screens of one look");
    }

    /// <summary>An answer stands for a few seconds, but not over a change of the queue, after which every client reads again.</summary>
    [Test]
    public async Task C2837_A_change_of_the_queue_ends_the_answer()
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        Show(h, EmptyCodex);
        var id = await SeedAsync(h, attempts: 3, DeliveryVerdict.NoTranscriptRecord, TimeSpan.FromMinutes(6));
        var other = await SeedAsync(h, attempts: 3, DeliveryVerdict.NoTranscriptRecord, TimeSpan.FromMinutes(6), "another parked message");
        async Task<string?> TextAsync() => (await h.Queue.GetQueueAsync(h.SessionId, 0, 50, Ct)).Messages.Single(m => m.Id == id).ParkedText;
        (await TextAsync()).ShouldBe(Accepted);
        Show(h, Dialog);
        (await TextAsync()).ShouldBe(Accepted, "the same answer for all readers");

        await h.Queue.CancelAsync(h.SessionId, other, Ct);

        (await TextAsync())!.ShouldStartWith("Held back: no input box");
    }

    // The session of the harness starts with the test, which is after the attempts that are seeded here.
    private static async Task StartedAnHourAgoAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        var started = SessionGeneration.Normalize(h.Now.AddHours(-1));
        await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u.SetProperty(s => s.StartedAt, started));
    }

    private static Task PromptAsync(BridgeQueueHarness h, string text, TimeSpan ago) =>
        h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, text, timestamp: (h.Now - ago).ToUniversalTime());

    private static string ResumeKey(DateTime startedAt) => "standing-resume-note:"
        + SessionGeneration.Normalize(startedAt).Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<List<ParkedRow>> ParkedAsync(List<Guid> ids)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await new SessionMessageQueueStore(db).ListParkedRowsAsync(ids, Ct);
    }

    private static async Task ShowAsync(BridgeQueueHarness h, Terminal terminal)
    {
        switch (terminal)
        {
            case Terminal.EmptyBox:
                Show(h, EmptyCodex);
                break;
            case Terminal.Dialog:
                Show(h, Dialog);
                break;
            case Terminal.GrokInTurn:
                Show(h, Dialog);
                await h.MarkWorkingAsync();
                break;
            case Terminal.Draft:
                Show(h, "\n\u203a half a sen\n\n  GPT-6.1-Sol medium \u00b7 /test/cwd");
                await h.Runtime.SendInteractiveInputAsync(h.SessionId, "half a sen", Ct, trackManualTurn: false);
                break;
            case Terminal.Starting:
                await using (var db = BridgeQueueHarness.CreateContext())
                    await db.AgentSessions.Where(s => s.Id == h.SessionId)
                        .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Starting));
                break;
            case Terminal.Away:
                h.Adapter.BeforeRenderedSnapshot = () => throw new InvalidOperationException("the runner is away");
                break;
            case Terminal.ClaudeDialog:
                h.Adapter.RenderedScreenOverride = ClaudeDialogFixture.CapturedPermissionFrame;
                break;
        }
    }

    private static async Task<(QueuedMessageDto Queued, AttentionItemDto Row)> ReadAsync(BridgeQueueHarness h, Guid id) =>
        ((await h.Queue.GetQueueAsync(h.SessionId, 0, 50, Ct)).Messages.Single(m => m.Id == id),
            (await AttentionAsync(h, look: true, id)).Single());

    // The list is of the whole fleet, and other tests leave parked rows behind. So this reads the page with these messages.
    private static async Task<List<AttentionItemDto>> AttentionAsync(BridgeQueueHarness h, bool look, params Guid[] ids)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        var store = new AttentionStore(db);
        var skip = (await store.ListParkedMessagesAsync(3, 0, int.MaxValue, Ct)).Rows.FindIndex(r => r.Id == ids[0]);
        return [.. (await new AttentionService(store, h.Runner, Options.Create(new SupervisionSettings()),
            Options.Create(new DelegationSettings()), h.Clock, NullLogger<AttentionService>.Instance, queue: h.Queue)
            .GetAsync(Ct, parkedSkip: skip, parkedLimit: ids.Length, lookAtParked: look)).Items
            .Where(i => i.MessageId is { } id && ids.Contains(id))];
    }

    private static async Task<Guid> AddSessionAsync(int last, SessionStatus status)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        var now = DateTime.UtcNow;
        var session = new AgentSession
        {
            // The list goes by session id, and these stand together at its end.
            Id = new Guid($"ffffffff-ffff-ffff-ffff-{Run:x8}{last:x4}"), DefinitionName = "fake", AgentKind = AgentKind.Codex, Status = status,
            Cwd = "/test/cwd", Cols = 120, Rows = 30, CreatedAt = now, StartedAt = now, LastSeenAt = now,
        };
        db.AgentSessions.Add(session);
        await db.SaveChangesAsync();
        return session.Id;
    }
}
