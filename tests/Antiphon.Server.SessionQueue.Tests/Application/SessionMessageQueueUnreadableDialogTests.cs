using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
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
/// CARD-2488. A failed or slow runner read is neither a modal nor a wedge. A ModalBlocked
/// verdict (including the snapshot-unavailable withhold) requeues with no attempt charge and
/// never kills. A submitting Enter refused for want of an observation leaves the typed body in
/// custody, and a later pass presses Enter only, or settles the message from the transcript.
/// A refusal for any other reason still takes the kill path.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
[Category("Slow")]
public class SessionMessageQueueUnreadableDialogTests
{
    private const string Body = "operator note that reaches the orchestrator after a slow runner read";

    private static Exception LimiterRejection() => new HttpRequestException("The read attempt limit was reached.");

    private static AppDbContext CreateContext() => BridgeQueueHarness.CreateContext();

    // The orchestrator's shape: always-on, one completed turn (an observable transcript), idle.
    private static async Task<BridgeQueueHarness> CreateAsync()
    {
        var h = await ClaudeDialogFixture.CreateBridgeAsync(new() { AlwaysOn = true, TimeProvider = QueueTestClock.SkippingDelays() });
        await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        return h;
    }

    private static async Task<SessionQueuedMessage> MessageAsync(BridgeQueueHarness h)
    {
        await using var db = CreateContext();
        return await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == h.SessionId);
    }

    private static async Task<List<string>> IncidentsAsync(BridgeQueueHarness h)
    {
        await using var db = CreateContext();
        return (await db.AgentIncidents.AsNoTracking()
                .Where(i => i.AgentId == h.AgentId)
                .Select(i => new { i.Kind, i.Message })
                .ToListAsync())
            .Select(i => $"{i.Kind}:{i.Message}")
            .ToList();
    }

    private static async Task<DateTime> GenerationAsync(BridgeQueueHarness h)
    {
        await using var db = CreateContext();
        return SessionGeneration.Normalize(await db.AgentSessions.Where(s => s.Id == h.SessionId)
            .Select(s => s.StartedAt).SingleAsync());
    }

    [Test]
    [Arguments("pre-write-read")]
    [Arguments("runner-read")]
    public async Task Unreadable_dialog_before_the_body_requeues_without_a_charge_or_a_kill(string failedRead)
    {
        await using var h = await CreateAsync();
        await h.SeedPendingMessageAsync(Body);
        if (failedRead == "pre-write-read")
            // The flush gate's read succeeds; the pre-write read after it (and any retry) fails.
            h.Adapter.ObserveDialogFailure = call => call > 1 ? LimiterRejection() : null;
        else
            // The runner's own read behind the guarded body write fails.
            h.Adapter.ConditionalOutcomeOverride = ConditionalInputOutcomes.ObservationUnknown;

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.ShouldBeEmpty("a withheld write types nothing");
        var row = await MessageAsync(h);
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        row.DeliveryAttempts.ShouldBe(0, "a withhold is not a delivery attempt");
        row.LastDeliveryStartedAt.ShouldBeNull();
        row.LastDeliveryGeneration.ShouldBeNull();
        row.DeliveryVerdict.ShouldBeNull();
        h.Adapter.Killed.ShouldBeFalse("an unreadable snapshot is not a wedged session");
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        (await IncidentsAsync(h)).ShouldBeEmpty();

        // The next pass, with reads healthy again, delivers it once.
        h.Adapter.ObserveDialogFailure = null;
        h.Adapter.ConditionalOutcomeOverride = null;
        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe([Body, "\r"]);
        h.Adapter.SubmittedBodies.ShouldBe([Body]);
        row = await MessageAsync(h);
        row.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        row.DeliveryAttempts.ShouldBe(1);
        h.Adapter.Killed.ShouldBeFalse();
    }

    [Test]
    public async Task Send_now_withheld_by_an_unreadable_dialog_restores_the_row_without_a_kill()
    {
        await using var h = await CreateAsync();
        var id = await h.SeedPendingMessageAsync(Body);
        // Send-now's own withhold check reads cleanly; the pre-write read inside delivery fails.
        h.Adapter.ObserveDialogFailure = call => call > 1 ? LimiterRejection() : null;

        var queue = await h.Queue.SendNowAsync(h.SessionId, id, CancellationToken.None);

        queue.ModalBlocked.ShouldBeTrue();
        queue.ModalBlockedReason.ShouldBe(DialogDeliveryAdmission.SnapshotUnavailable,
            "a failed read is named as such, not as an observed modal");
        h.Adapter.Inputs.ShouldBeEmpty();
        var row = await MessageAsync(h);
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        row.DeliveryAttempts.ShouldBe(0);
        row.LastDeliveryStartedAt.ShouldBeNull();
        h.Adapter.Killed.ShouldBeFalse();
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        (await IncidentsAsync(h)).ShouldBeEmpty();
    }

    // No delivery path hands ModalBlocked to the failure handler any more; the kill predicate's
    // exemption and incident text are the backstop if one ever does.
    [Test]
    public async Task ModalBlocked_failure_handoff_never_kills_and_names_the_withhold()
    {
        await using var h = await CreateAsync();
        var id = await h.SeedPendingMessageAsync(Body, deliveryAttempts: 1, status: QueuedMessageStatus.Sent);

        await h.Queue.HandleDeliveryFailureAsync(h.SessionId, [id], DeliveryVerdict.ModalBlocked,
            CancellationToken.None, await GenerationAsync(h));

        h.Adapter.Killed.ShouldBeFalse("ModalBlocked is never a kill");
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        var incident = (await IncidentsAsync(h)).ShouldHaveSingleItem();
        incident.ShouldNotContain("could not be verified: delivered");
        incident.ShouldContain("input was withheld");
        incident.ShouldNotContain("Restarting the session");
        (await MessageAsync(h)).Status.ShouldBe(QueuedMessageStatus.Pending);
    }

    [Test]
    public async Task Refused_submit_with_the_body_typed_keeps_custody_and_a_later_pass_presses_enter_once()
    {
        await using var h = await CreateAsync();
        var failSubmit = true;
        // Once the body is in the composer, every read for the submitting Enter fails.
        h.Adapter.ObserveDialogFailure = _ =>
            failSubmit && h.Adapter.ComposerText.Length > 0 ? LimiterRejection() : null;

        await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe([Body], "the body was typed; the refused Enter wrote nothing");
        h.Adapter.ComposerText.ShouldBe(Body);
        h.Adapter.Killed.ShouldBeFalse("the body sits in the composer: killing would only lose it");
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        var held = await MessageAsync(h);
        held.Status.ShouldBe(QueuedMessageStatus.Sent, "the typed body keeps its custody");
        held.DeliveryVerdict.ShouldBeNull("the attempt awaits transcript or composer evidence");
        held.DeliveryAttempts.ShouldBe(1);
        (await IncidentsAsync(h)).ShouldNotContain(i => i.StartsWith(nameof(AgentIncidentKind.DeliveryVerificationFailed)));

        failSubmit = false;
        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe([Body, "\r"], "Enter only: the body is never typed twice");
        h.Adapter.SubmittedBodies.ShouldBe([Body], "one body in, exactly once");
        var row = await MessageAsync(h);
        row.Status.ShouldBe(QueuedMessageStatus.Sent);
        row.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        row.DeliveryAttempts.ShouldBe(1, "the recovery finished the original attempt");
        h.Adapter.Killed.ShouldBeFalse();
        (await IncidentsAsync(h)).ShouldNotContain(i => i.StartsWith(nameof(AgentIncidentKind.DeliveryVerificationFailed)));
    }

    [Test]
    public async Task A_transcript_record_after_a_refused_submit_settles_the_message_without_another_enter()
    {
        await using var h = await CreateAsync();
        var failSubmit = true;
        h.Adapter.ObserveDialogFailure = _ =>
            failSubmit && h.Adapter.ComposerText.Length > 0 ? LimiterRejection() : null;

        await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.WhenIdle, CancellationToken.None);
        h.Adapter.Inputs.ShouldBe([Body]);

        // Someone else submitted it (an operator's Enter): the composer is empty and the
        // transcript has the prompt.
        failSubmit = false;
        h.Adapter.PrimeComposer("");
        await h.InsertTurnAsync(Body, "an answer to the operator note");

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe([Body], "a transcript-confirmed body is never submitted again");
        var row = await MessageAsync(h);
        row.Status.ShouldBe(QueuedMessageStatus.Sent);
        row.DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
        h.Adapter.Killed.ShouldBeFalse();
    }

    // Positive control: a refusal that is not an observation gap keeps today's verdict and kill.
    [Test]
    public async Task A_submit_refused_for_another_reason_still_kills()
    {
        await using var h = await CreateAsync();
        h.Adapter.BeforeConditionalAdmission = (request, _) =>
        {
            if (request.Input == "\r")
                h.Adapter.ConditionalOutcomeOverride = ConditionalInputOutcomes.Missing;
            return Task.CompletedTask;
        };

        await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.WhenIdle, CancellationToken.None);

        h.Adapter.Inputs.ShouldBe([Body]);
        var incident = (await IncidentsAsync(h)).ShouldHaveSingleItem();
        incident.ShouldContain("required composer evidence was not observed");
        incident.ShouldContain("Restarting the session");
        h.Adapter.KillGenerationCalls.ShouldHaveSingleItem();
        (await MessageAsync(h)).Status.ShouldBe(QueuedMessageStatus.Pending);
    }
}
