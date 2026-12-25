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
/// CARD-2742 S2. A typed, unconfirmed Claude row held behind a dialog withhold used to wait in
/// silence until the dispatcher's 10-minute watchdog. Past the 80 s transcript deadline the queue
/// now records one input-delivery-unknown Error naming the withhold, and still types nothing.
/// V-19 (Review 673aab6e D-1): a held row the transcript confirms is late-confirmed, no Error.
/// V-7 and V-8 are controls: a young typed row and a withhold with no typed row stay silent.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
[Category("Slow")]
public class C2742UnconfirmedTypingAlarmTests
{
    private const string Body = "[antiphon-task:c2742bbb] role=Review tier=High workspace=Worktree brief";

    // No rule rows and no dialog: ClaudeDialogObservation reads Unknown, so the withhold holds.
    private const string UnknownScreen =
        "  the tail of a long brief that pushed the composer's top rule off screen\n"
        + "  [antiphon-report:ffffffff done]\n";

    private static AppDbContext CreateContext() => BridgeQueueHarness.CreateContext();

    private static async Task<BridgeQueueHarness> CreateAsync()
    {
        var h = await ClaudeDialogFixture.CreateBridgeAsync(new() { AlwaysOn = true });
        await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        h.Adapter.RenderedScreenOverride = UnknownScreen;
        return h;
    }

    private static Task SeedTypedRowAsync(BridgeQueueHarness h, TimeSpan age) =>
        h.SeedPendingMessageAsync(Body, deliveryAttempts: 1, status: QueuedMessageStatus.Sent,
            createdAtUtc: h.Now - age - TimeSpan.FromSeconds(1), lastDeliveryStartedAt: h.Now - age);

    private static async Task<List<AgentIncident>> AlarmsAsync(BridgeQueueHarness h)
    {
        await using var db = CreateContext();
        return await db.AgentIncidents.AsNoTracking()
            .Where(i => i.AgentId == h.AgentId && i.Kind == AgentIncidentKind.DeliveryTransportFailed)
            .ToListAsync();
    }

    [Test]
    public async Task C2742_Typed_row_held_by_a_withhold_records_one_error()
    {
        await using var h = await CreateAsync();
        await SeedTypedRowAsync(h, TimeSpan.FromSeconds(81));

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);

        var alarm = (await AlarmsAsync(h)).ShouldHaveSingleItem("one Error while the typed row is held");
        alarm.Severity.ShouldBe(AlertSeverity.Error);
        alarm.FailureReason.ShouldBe("input-delivery-unknown");
        alarm.Message.ShouldContain("Claude dialog screen unknown");
        alarm.Message.ShouldContain("never retypes");
        h.Adapter.Inputs.ShouldBeEmpty("the withhold still types nothing");
        h.Adapter.Killed.ShouldBeFalse();
    }

    [Test]
    public async Task C2742_A_second_held_pass_does_not_repeat_the_error()
    {
        await using var h = await CreateAsync();
        await SeedTypedRowAsync(h, TimeSpan.FromSeconds(81));

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);

        (await AlarmsAsync(h)).Count.ShouldBe(1, "one Error per typed attempt, not one per pass");
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    // Review 673aab6e D-1: the transcript already proves the held row went in (its turn has ended,
    // so the flush is not gated as Working), so the withhold late-confirms it and records no Error.
    [Test]
    public async Task C2742_A_held_row_the_transcript_confirms_records_nothing()
    {
        await using var h = await CreateAsync();
        await SeedTypedRowAsync(h, TimeSpan.FromSeconds(81));
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, Body, timestamp: h.Now);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);

        (await AlarmsAsync(h)).ShouldBeEmpty("a delivered row is not stuck");
        await using var db = CreateContext();
        (await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == h.SessionId))
            .DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    // Control: inside the transcript deadline the hold is still ordinary.
    [Test]
    public async Task C2742_A_young_typed_row_records_nothing()
    {
        await using var h = await CreateAsync();
        await SeedTypedRowAsync(h, TimeSpan.FromSeconds(10));

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);

        (await AlarmsAsync(h)).ShouldBeEmpty();
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    // Control: a withhold over a never-typed note is the existing durable-withhold record, not this alarm.
    [Test]
    public async Task C2742_A_withhold_with_no_typed_row_records_nothing()
    {
        await using var h = await CreateAsync();
        await h.SeedPendingMessageAsync(Body);

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);

        (await AlarmsAsync(h)).ShouldBeEmpty();
        h.Adapter.Inputs.ShouldBeEmpty();
    }
}
