using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2742 S3 (the card's acceptance). A Claude session with no transcript rows took any output
/// advance after Enter as a positive submit: a swallowed Enter redraws, so the re-press never ran
/// and the screen-only verdict certified a draft that was still standing in the box. A readable
/// box that still holds the draft is not a submit signal. V-10 and V-12 are controls: an empty box
/// is not re-pressed, and an unreadable box keeps the advance rule.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
[Category("Slow")]
public class C2742SwallowedEnterTests
{
    private const string Body = "[antiphon-task:c2742ccc] role=Code tier=High workspace=Worktree brief";

    private static AppDbContext CreateContext() => BridgeQueueHarness.CreateContext();

    // Pre-first-turn (no transcript rows), not always-on, the shared fast clock with the
    // re-press margin SessionMessageQueueDeliveryVerificationTests uses (1 s re-Enter, 15 s deadline).
    private static Task<BridgeQueueHarness> CreateAsync() =>
        ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            AlwaysOn = false,
            TimeProvider = QueueTestClock.SkippingDelays(),
            ConfigureDeliveryVerification = v => v.TranscriptConfirmTimeoutSeconds = 15,
        });

    private static async Task<List<string>> UnverifiedAsync(BridgeQueueHarness h)
    {
        await using var db = CreateContext();
        return await db.AgentIncidents.AsNoTracking()
            .Where(i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryUnverified)
            .Select(i => i.Message)
            .ToListAsync();
    }

    private static async Task<List<string?>> UserPromptsAsync(BridgeQueueHarness h)
    {
        await using var db = CreateContext();
        return await db.TranscriptEntries.AsNoTracking()
            .Where(e => e.AgentSessionId == h.SessionId && e.Kind == TranscriptKinds.UserPrompt)
            .Select(e => e.Text)
            .ToListAsync();
    }

    [Test]
    public async Task C2742_Claude_without_transcript_resubmits_a_swallowed_enter_once()
    {
        await using var h = await CreateAsync();
        h.Adapter.SwallowSubmits = 1;

        var receipt = await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.Now, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe([Body, "\r", "\r"], "the draft still stood after a redraw, so Enter is pressed again");
        h.Adapter.SubmittedBodies.ShouldBe([Body]);
        (await UserPromptsAsync(h)).ShouldBe([Body]);
        receipt.LastDelivery!.ConfirmedBy.ShouldBe(DeliveryConfirmedBy.Transcript);
        (await UnverifiedAsync(h)).ShouldBeEmpty();
    }

    // Control: the first Enter submitted and the box emptied, so no re-press (screen verdict as today).
    [Test]
    public async Task C2742_Claude_without_transcript_empty_box_after_enter_is_not_re_pressed()
    {
        await using var h = await CreateAsync();
        h.Adapter.OnSubmitted = _ => Task.CompletedTask; // no transcript row: only the screen can judge

        var receipt = await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.Now, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe([Body, "\r"]);
        h.Adapter.SubmittedBodies.ShouldBe([Body]);
        receipt.LastDelivery!.ConfirmedBy.ShouldBe(DeliveryConfirmedBy.Screen);
    }

    [Test]
    public async Task C2742_Claude_without_transcript_draft_still_standing_is_NoSubmitOutput()
    {
        await using var h = await CreateAsync();
        h.Adapter.SwallowSubmits = 99;

        await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe([Body, "\r", "\r", "\r"], "three Enters, the body never retyped");
        await using var db = CreateContext();
        var message = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.DeliveryVerdict.ShouldBe(DeliveryVerdict.NoSubmitOutput, "a standing draft is not a screen Delivered");
        message.Status.ShouldBe(QueuedMessageStatus.Pending);
        (await UnverifiedAsync(h)).ShouldBeEmpty();
    }

    // Control: after Enter the screen has no readable box, so today's advance rule still decides.
    [Test]
    public async Task C2742_Claude_without_transcript_unreadable_box_keeps_the_advance_rule()
    {
        await using var h = await CreateAsync();
        h.Adapter.SwallowSubmits = 99;
        h.Adapter.ConditionalInputWritten = request =>
        {
            if (request.Input == "\r")
                h.Adapter.RenderedScreenOverride = "a Claude redraw with no composer box on screen";
        };

        var receipt = await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.Now, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe([Body, "\r"]);
        receipt.LastDelivery!.ConfirmedBy.ShouldBe(DeliveryConfirmedBy.Screen);
    }
}
