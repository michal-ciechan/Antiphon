using System.Collections.Concurrent;
using System.Diagnostics;
using Antiphon.Server.Application.Dtos;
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

    /// <summary>These are never typed again, so nobody asks the terminal.</summary>
    [Test]
    [Arguments(DeliveryVerdict.Truncated, "Only a part of it arrived. Delete it, and send what is missing as a new message.")]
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

    /// <summary>Twelve parked messages on runners that never answer: one short wait, few questions, and none at the next read.</summary>
    [Test]
    public async Task C2837_Runners_that_are_away_do_not_hold_the_list_up()
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        var asked = new ConcurrentBag<Guid>();
        h.Runner.SnapshotPull = async (id, ct) =>
        {
            asked.Add(id);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("never");
        };
        var lost = new List<Guid>();
        for (var i = 0; i < 20; i++) // Nobody asks the first eight, whose sessions are over.
            lost.Add(await h.SeedPendingMessageAsync("lost " + i,
                await AddSessionAsync(i, i < 8 ? SessionStatus.Stopped : SessionStatus.Running), deliveryAttempts: 3,
                deliveryVerdict: DeliveryVerdict.NoTranscriptRecord));
        await AttentionAsync(h, look: false, [.. lost]); // The first read of the process is slow for other reasons.

        var clock = Stopwatch.StartNew();
        var rows = await AttentionAsync(h, look: true, [.. lost]);
        var first = clock.Elapsed;

        rows.Count(r => r.Headline == NoAdvice).ShouldBe(12);
        rows.Count(r => r.Headline.Contains("The session is not running")).ShouldBe(8);
        asked.Count.ShouldBe(SessionMessageQueueService.ParkedLooksPerRead);
        first.ShouldBeLessThan(SessionMessageQueueService.ParkedLookLimit + TimeSpan.FromSeconds(3));

        await AttentionAsync(h, look: true, [.. lost]);
        asked.Count.ShouldBe(12, "the first eight are not asked again within a minute");
        clock.Restart();
        await AttentionAsync(h, look: true, [.. lost]);
        asked.Count.ShouldBe(12);
        Console.WriteLine($"C2837 attention list, 20 parked rows, 12 with a runner that is away: first read {first.TotalMilliseconds:0} ms, "
            + $"later {clock.ElapsedMilliseconds} ms");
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
