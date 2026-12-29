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
/// CARD-2837. The page of a parked message said "after 3 tries. Send it now or delete it" whatever had happened. It names
/// a count only if every try was one, otherwise the reason, and it does not advise what the queue refuses at that time.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
[Category("Slow")]
public class C2837ParkedPageTests
{
    private const string Body = "the message that the queue delivers to the agent";
    private const string Unconfirmed = "was typed, but nothing confirms that it arrived. It is parked. ";
    private const string LookFirst = "Look at the session first: delete the message in the session queue if it is there, otherwise send it now.";
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static string Refused(string why) => $"Send now was refused when this page was sent ({why}). Look at the session first: "
        + "delete the message in the session queue if it is there, otherwise send it once that is over.";

    /// <summary>One try, and the queue would refuse "Send now" while this screen stands.</summary>
    [Test]
    [Arguments(AgentKind.Codex, "the terminal shows no readable input box")]
    [Arguments(AgentKind.Grok, "the terminal shows no readable input box")]
    public async Task C2837_One_try_and_a_dialog(AgentKind kind, string why)
    {
        await using var h = await CreateAsync(kind);
        Show(h, Dialog);
        var id = await SeedAsync(h, attempts: 1, DeliveryVerdict.NoTranscriptRecord, typedAgo: TimeSpan.FromMinutes(1));
        ((ScaledTimeProvider)h.Clock).Advance(TimeSpan.FromMinutes(11));

        await h.Queue.FlushStrandedQueuesAsync(Ct);

        var (title, detail) = await PageAsync(h);
        title.ShouldEndWith(Unconfirmed + Refused(why));
        detail.ShouldNotContain("tries");
        await AssertSendNowIsRefusedAsync(h, id);
    }

    [Test]
    public async Task C2837_One_try_and_a_Grok_in_its_turn()
    {
        await using var h = await CreateAsync(AgentKind.Grok);
        Show(h, Dialog);
        await h.MarkWorkingAsync();
        var id = await SeedAsync(h, attempts: 3, DeliveryVerdict.NoTranscriptRecord, TimeSpan.FromMinutes(1));

        await h.Queue.FlushStrandedQueuesAsync(Ct);

        (await PageAsync(h)).Title.ShouldEndWith(Unconfirmed + Refused("Grok is in a turn"));
        await AssertSendNowIsRefusedAsync(h, id);
    }

    [Test]
    public async Task C2837_A_dialog_of_Claude()
    {
        await using var h = await CreateAsync(AgentKind.ClaudeCode);
        h.Adapter.RenderedScreenOverride = ClaudeDialogFixture.CapturedPermissionFrame;
        var id = await SeedAsync(h, attempts: 3, DeliveryVerdict.NoComposerEvidence, TimeSpan.FromMinutes(1));

        await h.Queue.FlushStrandedQueuesAsync(Ct);

        var (title, detail) = await PageAsync(h);
        title.ShouldEndWith("parked after 3 tries. " + Refused(DialogDeliveryAdmission.BlocksInput));
        detail.ShouldContain("3 of 3 tries");
        h.Adapter.Inputs.ShouldBeEmpty();
        await h.Queue.SendNowAsync(h.SessionId, id, Ct);
        h.Adapter.Inputs.ShouldBeEmpty("the queue withholds it");
    }

    [Test]
    public async Task C2837_A_persons_text()
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        Show(h, "\n\u203a half a sen\n\n  GPT-6.1-Sol medium \u00b7 /test/cwd");
        await h.Runtime.SendInteractiveInputAsync(h.SessionId, "half a sen", Ct, trackManualTurn: false);
        var id = await SeedAsync(h, attempts: 3, DeliveryVerdict.NoComposerEvidence, TimeSpan.FromMinutes(1));

        await h.Queue.FlushStrandedQueuesAsync(Ct);

        (await PageAsync(h)).Title.ShouldEndWith(Refused("somebody's text stands in the terminal"));
        await AssertSendNowIsRefusedAsync(h, id, "half a sen");
    }

    /// <summary>After a restart of the agent its draft is not the message, and "Send now" does not submit it.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2837_A_draft_in_the_box_of_Claude(bool newProcess)
    {
        await using var h = await CreateAsync(AgentKind.ClaudeCode);
        h.Adapter.PrimeComposer(Body);
        await SeedAsync(h, attempts: 3, DeliveryVerdict.NoSubmitOutput, TimeSpan.FromMinutes(1),
            generation: newProcess ? h.Now.AddHours(-9) : null);

        await h.Queue.PageLostDeliveriesAsync(null, Ct);

        (await PageAsync(h)).Title.ShouldEndWith(newProcess ? Refused("the terminal shows no empty input box") : LookFirst);
    }

    /// <summary>The message was typed into the process before this one, so an unreadable box says nothing about it.</summary>
    [Test]
    public async Task C2837_A_message_of_an_earlier_process()
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        Show(h, "a program that starts");
        await SeedAsync(h, attempts: 3, DeliveryVerdict.NoTranscriptRecord, TimeSpan.FromMinutes(1), generation: h.Now.AddHours(-9));

        await h.Queue.PageLostDeliveriesAsync(null, Ct);

        (await PageAsync(h)).Title.ShouldEndWith(Unconfirmed + LookFirst);
    }

    /// <summary>The supervisor starts the agent again, and until then nothing can be sent. A runner that is away hides no page.</summary>
    [Test]
    [Arguments(true, "the session is not running")]
    [Arguments(false, "the terminal shows no readable input box")]
    public async Task C2837_No_terminal(bool starting, string why)
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        await SeedAsync(h, attempts: 3, DeliveryVerdict.NoTranscriptRecord, TimeSpan.FromMinutes(1));
        await using (var db = BridgeQueueHarness.CreateContext())
            if (starting)
                await db.AgentSessions.Where(s => s.Id == h.SessionId)
                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Starting));
        if (!starting)
            h.Adapter.BeforeRenderedSnapshot = () => throw new InvalidOperationException("the runner is away");

        await h.Queue.PageLostDeliveriesAsync(null, Ct);

        (await PageAsync(h)).Title.ShouldEndWith(Unconfirmed + Refused(why));
    }

    /// <summary>The box holds the message, whose empty row hides it from the ordinary reader. "Send now" submits it.</summary>
    [Test]
    public async Task C2837_A_message_with_paragraphs_in_the_box()
    {
        const string body = "the first paragraph\n\nthe second one";
        await using var h = await CreateAsync(AgentKind.Codex);
        Show(h, "\n\u203a the first paragraph\n\n  the second one\n\n  GPT-6.1-Sol medium \u00b7 /test/cwd");
        await SeedAsync(h, attempts: 3, DeliveryVerdict.NoSubmitOutput, TimeSpan.FromMinutes(1), body);

        await h.Queue.PageLostDeliveriesAsync(null, Ct);

        (await PageAsync(h)).Title.ShouldEndWith(LookFirst);
    }

    /// <summary>A person's message on an agent that is not always on has one try, and the dialog can be open then too.</summary>
    [Test]
    public async Task C2837_A_message_that_nothing_retries()
    {
        await using var h = await CreateAsync(AgentKind.Codex, alwaysOn: false);
        Show(h, Dialog);
        await SeedAsync(h, attempts: 1, DeliveryVerdict.NoTranscriptRecord, TimeSpan.FromMinutes(1));

        await h.Queue.FlushStrandedQueuesAsync(Ct);

        var (title, detail) = await PageAsync(h);
        title.ShouldEndWith("nothing retries it before the next turn end. " + Refused("the terminal shows no readable input box"));
        detail.ShouldContain("1 of 3 tries");
    }

    /// <summary>The try was refunded, so nothing of the message can stand in the terminal, and "Send now" types it.</summary>
    [Test]
    public async Task C2837_A_message_that_was_not_typed()
    {
        await using var h = await CreateAsync(AgentKind.Codex, alwaysOn: false);
        Show(h, Dialog);
        await SeedAsync(h, attempts: 0, DeliveryVerdict.NoComposerEvidence, TimeSpan.FromMinutes(1));

        await h.Queue.PageLostDeliveriesAsync(null, Ct);

        (await PageAsync(h)).Title.ShouldEndWith("the next turn end. Send it now or delete it in the session queue.");
    }

    [Test]
    public async Task C2837_An_ended_session()
    {
        await using var h = await CreateAsync(AgentKind.Codex, alwaysOn: false);
        await SeedAsync(h, attempts: 1, DeliveryVerdict.NoTranscriptRecord, TimeSpan.FromMinutes(1));
        await using (var db = BridgeQueueHarness.CreateContext())
            await db.AgentSessions.Where(s => s.Id == h.SessionId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped));

        await h.Queue.PageLostDeliveriesAsync(null, Ct);

        (await PageAsync(h)).Detail.ShouldNotContain("Send now");
    }

    /// <summary>These are never typed again, even by "Send now".</summary>
    [Test]
    [Arguments(DeliveryVerdict.Mismatched,
        "arrived with extra or different text and is parked. Check the session before deleting it in the queue.")]
    [Arguments(DeliveryVerdict.Truncated,
        "arrived only in part and is parked. Delete it in the session queue and send what is missing as a new message.")]
    [Arguments(DeliveryVerdict.ForbiddenBody,
        "is parked, because the queue does not type it into this agent. Delete it in the session queue.")]
    public async Task C2837_A_body_that_is_never_typed_again(DeliveryVerdict verdict, string text)
    {
        await using var h = await CreateAsync(AgentKind.ClaudeCode);
        await SeedAsync(h, attempts: 3, verdict, TimeSpan.FromMinutes(1));

        await h.Queue.FlushStrandedQueuesAsync(Ct);

        var (title, detail) = await PageAsync(h);
        title.ShouldEndWith(text);
        detail.ShouldNotContain("Send now");
        detail.ShouldNotContain("tries");
        detail.ShouldContain("Delete: DELETE");
    }

    /// <summary>A second /compact in the same process is refused, so the page does not advise it.</summary>
    [Test]
    public async Task C2837_A_compact_without_an_end()
    {
        await using var h = await CreateAsync(AgentKind.ClaudeCode);
        var id = await SeedAsync(h, attempts: 1, null, TimeSpan.FromMinutes(6), "/compact", QueuedMessageStatus.Sent);

        await h.Queue.FlushStrandedQueuesAsync(Ct);

        var (title, detail) = await PageAsync(h);
        title.ShouldEndWith(Unconfirmed + "Look at the session, then delete it in the session queue.");
        detail.ShouldNotContain("Send now");
        await AssertSendNowIsRefusedAsync(h, id);
    }

    /// <summary>With the box back the advice is the short one. The incident says nothing that the queue would refuse.</summary>
    [Test]
    public async Task C2837_One_try_and_a_box_that_is_back()
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        Show(h, "\n\u203a \n\n  GPT-6.1-Sol medium \u00b7 /test/cwd");
        await SeedAsync(h, attempts: 3, DeliveryVerdict.NoTranscriptRecord, TimeSpan.FromMinutes(1));

        await h.Queue.FlushStrandedQueuesAsync(Ct);

        var (title, detail) = await PageAsync(h);
        title.ShouldEndWith(Unconfirmed + LookFirst);
        detail.ShouldContain("Send now: POST");
    }

    [Test]
    public async Task C2837_The_incident_advises_what_works()
    {
        await using var h = await CreateAsync(AgentKind.Codex);
        Show(h, Dialog);
        await SeedAsync(h, attempts: 1, DeliveryVerdict.NoTranscriptRecord, typedAgo: TimeSpan.FromMinutes(1));
        ((ScaledTimeProvider)h.Clock).Advance(TimeSpan.FromMinutes(11));

        await h.Queue.FlushStrandedQueuesAsync(Ct);

        await using var db = BridgeQueueHarness.CreateContext();
        (await db.AgentIncidents.AsNoTracking().Where(i => i.AgentId == h.AgentId).Select(i => i.Message).ToListAsync())
            .ShouldHaveSingleItem().ShouldEndWith("It is PARKED in the queue and is not typed again. Look at the session: "
                + "if the message is there, delete it in the queue, otherwise send it once the terminal shows its input box.");
    }

    internal const string Dialog = "\n\n\u203a " + Body + "\n\n  Run git push?\n  1. Yes\n  2. No\n\n  Press enter to confirm";

    internal static void Show(BridgeQueueHarness h, string screen)
    {
        h.Adapter.RenderedScreenIncludesComposer = true;
        h.Adapter.RenderedScreenOverride = screen;
    }

    private static async Task AssertSendNowIsRefusedAsync(BridgeQueueHarness h, Guid id, params string[] before)
    {
        await Should.ThrowAsync<Antiphon.Server.Application.Exceptions.ConflictException>(
            () => h.Queue.SendNowAsync(h.SessionId, id, Ct));
        h.Adapter.Inputs.ShouldBe(before);
    }

    internal static async Task<Guid> SeedAsync(BridgeQueueHarness h, int attempts, DeliveryVerdict? verdict, TimeSpan typedAgo,
        string body = Body, QueuedMessageStatus status = QueuedMessageStatus.Pending, DateTime? generation = null) =>
        await h.SeedPendingMessageAsync(body, deliveryAttempts: attempts, baselineSequence: 2, status: status,
            lastDeliveryStartedAt: h.Now - typedAgo, deliveryVerdict: verdict,
            lastDeliveryGeneration: generation);

    private static async Task<(string Title, string Detail)> PageAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        var page = (await db.Alerts.AsNoTracking().Where(a => a.SessionId == h.SessionId).ToListAsync()).ShouldHaveSingleItem();
        return (page.Title, page.Detail!);
    }

    internal static async Task<BridgeQueueHarness> CreateAsync(AgentKind kind, bool alwaysOn = true, bool realTime = false)
    {
        var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            AlwaysOn = alwaysOn,
            TimeProvider = realTime ? null : QueueTestClock.SkippingDelays(),
            ConfigureDeliveryVerification = v =>
            {
                v.PollIntervalMs = 500;
                if (realTime)
                    v.PostEvidenceSettleMs = 0;
                v.TranscriptConfirmTimeoutSeconds = 30;
                v.ReEnterIntervalSeconds = 7;
                v.PostFailureConfirmGraceSeconds = 20;
            },
        });
        if (kind != AgentKind.ClaudeCode)
        {
            h.Adapter.DialogGuardEnabled = h.Adapter.ClaudeComposerChrome = false;
            h.Adapter.RenderedScreenIncludesComposer = true;
            await using var db = BridgeQueueHarness.CreateContext();
            await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.AgentKind, kind)
                .SetProperty(s => s.GrokRulesState, GrokRulesState.Ready));
        }
        await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        return h;
    }
}
