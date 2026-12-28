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

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2832. A person's unfinished text holds a message back for ten minutes from the last key (CARD-2822), so a key
/// every few minutes holds it back all day. After an hour the operator gets one page about the session.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
[Category("Slow")]
public class C2832HeldMessagePageTests
{
    private const string Body = "the message that the queue delivers to the agent";
    private const string Draft = " and half a sentence of a person";
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2832_An_hour_of_typing_pages_once(bool restarts)
    {
        await using var h = await CreateAsync();
        var write = await HoldAsync(h);

        await TypeUntilAsync(h, write.AddMinutes(55));
        (await PagesAsync(h)).ShouldBeEmpty();
        await TypeUntilAsync(h, write.AddMinutes(65));
        var page = (await PagesAsync(h)).ShouldHaveSingleItem();
        await TypeUntilAsync(h, write.AddMinutes(200),
            restarts ? ActivatorUtilities.CreateInstance<SessionMessageQueueService>(h.Provider) : null);

        (await PagesAsync(h)).Count.ShouldBe(1);
        page.Title.ShouldContain($"BridgeQueue: a message on session {h.SessionId.ToString("N")[..8]} has waited for 6");
        page.Severity.ShouldBe(AlertSeverity.Error);
        foreach (var secret in new[] { Body, "the message that", Draft.Trim(), "half a sentence" })
            (page.Title + page.Detail).ShouldNotContain(secret);
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
    }

    /// <summary>The person clears the box, so the message is typed again and held again. The hour runs from the first time.</summary>
    [Test]
    public async Task C2832_The_hour_runs_on_when_the_message_is_typed_again()
    {
        await using var h = await CreateAsync();
        var write = await HoldAsync(h);
        await TypeUntilAsync(h, write.AddMinutes(40));
        await TypeAsync(h, "\u0015");
        h.Adapter.PrimeComposer(string.Empty);
        h.Adapter.SwallowSubmits = 1;
        AfterEnter(h, 2, () => TypeAsync(h, Draft));
        await SweepAtAsync(h, write.AddMinutes(42));
        h.Adapter.Inputs.Count(i => i == Body).ShouldBe(2);

        await TypeUntilAsync(h, write.AddMinutes(55));
        (await PagesAsync(h)).ShouldBeEmpty();
        await TypeUntilAsync(h, write.AddMinutes(65));

        (await PagesAsync(h)).Count.ShouldBe(1);
    }

    /// <summary>A message that waited behind the first one when the page went out is covered by it. A later one is not.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C2832_One_page_covers_the_messages_behind_the_first(bool wasThere)
    {
        await using var h = await CreateAsync();
        var write = await HoldAsync(h);
        if (wasThere)
            await h.SeedPendingMessageAsync("a second message for the agent", createdAtUtc: h.Now);
        await TypeUntilAsync(h, write.AddMinutes(65));
        (await PagesAsync(h)).Count.ShouldBe(1);
        if (!wasThere)
            await h.SeedPendingMessageAsync("a second message for the agent", createdAtUtc: h.Now);

        await TypeAsync(h, "\r");
        await h.MarkIdleAsync(stopReason: "end_turn");
        h.Adapter.SwallowSubmits = 1;
        AfterEnter(h, h.Adapter.Inputs.Count(i => i == "\r") + 1, () => TypeAsync(h, Draft));
        await SweepAtAsync(h, write.AddMinutes(68));
        await SweepAtAsync(h, write.AddMinutes(70));
        h.Adapter.ComposerText.ShouldBe("a second message for the agent" + Draft);
        await TypeUntilAsync(h, write.AddMinutes(120));
        (await PagesAsync(h)).Count.ShouldBe(1);
        await TypeUntilAsync(h, write.AddMinutes(140));

        (await PagesAsync(h)).Count.ShouldBe(wasThere ? 1 : 2);
    }

    /// <summary>Keys in a dialog over the box hold the message back in the same way.</summary>
    [Test]
    public async Task C2832_An_hour_of_keys_in_a_dialog_pages_too()
    {
        await using var h = await CreateAsync();
        var write = await HoldAsync(h);
        foreach (var _ in Draft)
            await TypeAsync(h, "\u007f");
        h.Runtime.PersonsTextAge(h.SessionId).ShouldBeNull();
        h.Adapter.BeforeRenderedSnapshot = null;
        h.Adapter.RenderedScreenIncludesComposer = true;
        h.Adapter.RenderedScreenOverride = "  Allow the command?\n\n\u203a 1. Yes\n  2. No\n\n  Press enter to confirm";

        await TypeUntilAsync(h, write.AddMinutes(55), keys: "\u001b[B");
        (await PagesAsync(h)).ShouldBeEmpty();
        await TypeUntilAsync(h, write.AddMinutes(75), keys: "\u001b[B");

        (await PagesAsync(h)).ShouldHaveSingleItem().DedupKey.ShouldStartWith("supervisor:HeldByDraft:");
    }

    /// <summary>
    /// Somebody's text held the message back over an hour ago. Now a dialog covers the box and nobody types, so typing is
    /// not what it waits for.
    /// </summary>
    [Test]
    public async Task C2832_A_dialog_without_keys_does_not_page_about_typing()
    {
        await using var h = await CreateAsync(alwaysOn: false);
        h.Adapter.SwallowSubmits = 1;
        AfterEnter(h, 1, () => TypeAsync(h, Draft));
        var write = h.Now;
        await h.SeedPendingMessageAsync(Body, origin: QueuedMessageOrigin.Delegation, createdAtUtc: write);
        await SweepAtAsync(h, write.AddMinutes(2));
        h.Adapter.ComposerText.ShouldBe(Body + Draft);
        var second = await h.SeedPendingMessageAsync("a second message for the agent",
            origin: QueuedMessageOrigin.Delegation, createdAtUtc: write);
        await TypeAsync(h, "\r");
        await h.MarkWorkingAsync();
        await SweepAtAsync(h, write.AddMinutes(75));
        await h.MarkIdleAsync(stopReason: "end_turn");
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;
        AfterEnter(h, h.Adapter.Inputs.Count(i => i == "\r") + 1, () =>
        {
            h.Adapter.RenderedScreenIncludesComposer = true;
            h.Adapter.RenderedScreenOverride = "  Allow the command?\n\n\u203a 1. Yes\n  2. No\n\n  Press enter to confirm";
            return Task.CompletedTask;
        });

        await SweepAtAsync(h, write.AddMinutes(76));
        await SweepAtAsync(h, write.AddMinutes(79));
        await SweepAtAsync(h, write.AddMinutes(82));

        await using var db = BridgeQueueHarness.CreateContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.Id == second)).DeliveryAttempts.ShouldBe(1, "it was typed and waits");
        (await PagesAsync(h)).ShouldBeEmpty();
    }

    /// <summary>Nothing types this message again by itself, so its first miss paged already. That page is the one it gets.</summary>
    [Test]
    public async Task C2832_A_message_that_paged_before_does_not_page_again()
    {
        await using var h = await CreateAsync(alwaysOn: false);
        var write = await HoldAsync(h);
        (await PagesAsync(h)).ShouldHaveSingleItem().DedupKey.ShouldStartWith("supervisor:DeliveryLost:");
        await TypeUntilAsync(h, write.AddMinutes(70));

        await h.Queue.FlushSessionAsync(h.SessionId, Ct);

        h.Adapter.ComposerText.ShouldStartWith(Body + Draft);
        (await PagesAsync(h)).Count.ShouldBe(1);
    }

    /// <summary>Control. The age of the message does not count, only the time since somebody's text first held it back.</summary>
    [Test]
    public async Task C2832_A_message_that_waited_for_another_reason_does_not_page()
    {
        await using var h = await CreateAsync();
        await h.MarkWorkingAsync();
        await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.WhenIdle, Ct);
        var write = h.Now;
        await SweepAtAsync(h, write.AddMinutes(180));
        await h.MarkIdleAsync(stopReason: "end_turn");
        h.Adapter.SwallowSubmits = 1;
        AfterEnter(h, 1, () => TypeAsync(h, Draft));

        await SweepAtAsync(h, write.AddMinutes(181));
        await TypeUntilAsync(h, write.AddMinutes(200));

        h.Adapter.ComposerText.ShouldStartWith(Body + Draft);
        (await PagesAsync(h)).ShouldBeEmpty();
    }

    // The terminal swallows the Enter, and the person's text stands behind the message.
    private static async Task<DateTime> HoldAsync(BridgeQueueHarness h)
    {
        h.Adapter.SwallowSubmits = 1;
        AfterEnter(h, 1, () => TypeAsync(h, Draft));
        var write = h.Now;
        await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.WhenIdle, Ct);
        h.Adapter.ComposerText.ShouldBe(Body + Draft);
        return write;
    }

    private static async Task TypeUntilAsync(BridgeQueueHarness h, DateTime end,
        SessionMessageQueueService? queue = null, string keys = "x")
    {
        while (h.Now.AddMinutes(5) < end)
        {
            await TypeAsync(h, keys);
            await SweepAtAsync(h, h.Now.AddMinutes(5), queue);
        }
        await TypeAsync(h, keys);
        await SweepAtAsync(h, end, queue);
    }

    private static Task TypeAsync(BridgeQueueHarness h, string keys) =>
        h.Runtime.SendInteractiveInputAsync(h.SessionId, keys, Ct, trackManualTurn: false);

    // The first look of the queue at the screen after its Enter number n.
    private static void AfterEnter(BridgeQueueHarness h, int n, Func<Task> then)
    {
        var done = false;
        h.Adapter.BeforeRenderedSnapshot = () =>
        {
            if (done || h.Adapter.Inputs.Count(i => i == "\r") < n) return;
            done = true;
            then().GetAwaiter().GetResult();
        };
    }

    private static async Task SweepAtAsync(BridgeQueueHarness h, DateTime at, SessionMessageQueueService? queue = null)
    {
        if (at > h.Now)
            ((ScaledTimeProvider)h.Clock).Advance(at - h.Now);
        await (queue ?? h.Queue).FlushStrandedQueuesAsync(Ct);
    }

    private static async Task<List<Alert>> PagesAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.Alerts.AsNoTracking().Where(a => a.SessionId == h.SessionId).ToListAsync();
    }

    private static async Task<BridgeQueueHarness> CreateAsync(bool alwaysOn = true)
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
        h.Adapter.DialogGuardEnabled = h.Adapter.ClaudeComposerChrome = false;
        h.Adapter.CodexComposerChrome = true;
        await using var db = BridgeQueueHarness.CreateContext();
        await db.AgentSessions.Where(s => s.Id == h.SessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.AgentKind, AgentKind.Codex));
        await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        return h;
    }
}
