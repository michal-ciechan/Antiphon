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
/// CARD-2742 S0. A post-body NoComposerEvidence is refunded (CARD-0103), which sets
/// DeliveryAttempts back to 0 while the body may still stand in Claude's composer. The retry
/// must read the composer before any re-type, exactly as a charged retry does (CARD-1505), so a
/// text is never typed twice. V-3 and V-4 are controls: a clear box still retypes, and a row that
/// was never typed is not held by an occupied box.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
[Category("Slow")]
public class C2742RefundedTypingTests
{
    private const string Body = "[antiphon-task:c2742aaa] role=Code tier=High workspace=Worktree brief";
    private const string CollapsedPlaceholder = "[Pasted text #1 +69 lines]";

    private static AppDbContext CreateContext() => BridgeQueueHarness.CreateContext();

    private static async Task<DateTime> GenerationAsync(BridgeQueueHarness h)
    {
        await using var db = CreateContext();
        return SessionGeneration.Normalize(await db.AgentSessions.Where(s => s.Id == h.SessionId)
            .Select(s => s.StartedAt).SingleAsync());
    }

    private static async Task<SessionQueuedMessage> MessageAsync(BridgeQueueHarness h)
    {
        await using var db = CreateContext();
        return await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == h.SessionId);
    }

    private static async Task<List<string?>> UserPromptsAsync(BridgeQueueHarness h)
    {
        await using var db = CreateContext();
        return await db.TranscriptEntries.AsNoTracking()
            .Where(e => e.AgentSessionId == h.SessionId && e.Kind == TranscriptKinds.UserPrompt)
            .OrderBy(e => e.Sequence)
            .Select(e => e.Text)
            .ToListAsync();
    }

    // A refunded typed row: Pending, zero attempts, typed a minute ago in this generation, no baseline.
    private static async Task SeedRefundedTypedRowAsync(BridgeQueueHarness h) =>
        await h.SeedPendingMessageAsync(Body, deliveryAttempts: 0,
            createdAtUtc: h.Now - TimeSpan.FromMinutes(2),
            lastDeliveryStartedAt: h.Now - TimeSpan.FromMinutes(1),
            lastDeliveryGeneration: await GenerationAsync(h));

    private static async Task<BridgeQueueHarness> ObservableAsync()
    {
        var h = await ClaudeDialogFixture.CreateBridgeAsync(new() { AlwaysOn = false, TimeProvider = QueueTestClock.SkippingDelays() });
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        return h;
    }

    [Test]
    public async Task C2742_Refused_first_enter_on_a_fresh_session_is_finished_by_enter_only()
    {
        // Non-always-on and pre-first-turn: no transcript rows, so the post-body failure is refunded.
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new() { AlwaysOn = false, TimeProvider = QueueTestClock.SkippingDelays() });
        var refusedEnters = 0;
        h.Adapter.BeforeConditionalAdmission = (request, _) =>
        {
            // The output sequence moves between the observation and the first Enter: stale-observation.
            if (request.Input == "\r" && ++refusedEnters == 1)
                h.Adapter.SnapshotSequence++;
            return Task.CompletedTask;
        };

        await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.WhenIdle, CancellationToken.None);
        var refunded = await MessageAsync(h);
        refunded.Status.ShouldBe(QueuedMessageStatus.Pending, "precondition: the refused Enter failed the attempt");
        refunded.DeliveryAttempts.ShouldBe(0, "precondition: CARD-0103 refunded it");
        refunded.LastDeliveryStartedAt.ShouldNotBeNull();
        h.Adapter.ComposerText.ShouldBe(Body, "precondition: the body stands in the composer");

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe([Body, "\r"], "a refunded attempt was still typed: Enter only, never a second body");
        h.Adapter.ConditionalInputs.ShouldBe([Body, "\r"]);
        h.Adapter.SubmittedBodies.ShouldBe([Body]);
        (await UserPromptsAsync(h)).ShouldBe([Body]);
        (await MessageAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        h.Adapter.Killed.ShouldBeFalse();
    }

    [Test]
    public async Task C2742_Refunded_collapsed_paste_presses_enter_without_retyping()
    {
        await using var h = await ObservableAsync();
        await SeedRefundedTypedRowAsync(h);
        h.Adapter.PrimeComposer(Body);
        h.Adapter.RenderedScreenOverride = ClaudeDialogFixture.ComposerScreen(draft: CollapsedPlaceholder);

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe(["\r"], "the collapsed paste still stands: Enter only, the body is not retyped");
        h.Adapter.SubmittedBodies.ShouldBe([Body]);
        (await UserPromptsAsync(h)).ShouldBe([Body]);
        (await MessageAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
    }

    // Control: the hold is "the box still holds it", not "any prior attempt".
    [Test]
    public async Task C2742_Refunded_attempt_with_a_clear_composer_still_retypes()
    {
        await using var h = await ObservableAsync();
        await SeedRefundedTypedRowAsync(h);
        h.Adapter.PrimeComposer("");

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe([Body, "\r"]);
        h.Adapter.SubmittedBodies.ShouldBe([Body]);
        (await MessageAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
    }

    // Control: S0 holds only rows that were typed. A never-typed row is typed as today.
    [Test]
    public async Task C2742_Never_typed_row_is_not_held_by_an_occupied_composer()
    {
        await using var h = await ObservableAsync();
        await h.SeedPendingMessageAsync(Body, deliveryAttempts: 0, createdAtUtc: h.Now - TimeSpan.FromMinutes(2));
        h.Adapter.RenderedScreenOverride = ClaudeDialogFixture.ComposerScreen(draft: CollapsedPlaceholder);

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.ShouldNotBeEmpty("a never-typed row is not held");
        h.Adapter.Inputs[0].ShouldBe(Body);
    }
}
