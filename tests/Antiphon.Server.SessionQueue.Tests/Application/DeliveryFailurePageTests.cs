using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2746: a delivery failure pages only when the message is still undelivered after the last
/// try, or the session has ended with it. A first miss goes back on the queue quietly. A supervision
/// compact typed at a session that is stopping is canceled and does not page. The incident is
/// recorded even when the agent row is already gone.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
public class DeliveryFailurePageTests
{
    private const string ParkedTitle =
        "BridgeQueue Delegation: parked after the last try. Resend it or drop it.";

    private const string SessionEndedTitle =
        "BridgeQueue Delegation: the session ended with this message undelivered. Resend it.";

    private static readonly Guid LostBriefTaskId = Guid.Parse("6233c92f-0000-0000-0000-000000000000");

    private const string UnclaimedSessionEndedTitle =
        "task 6233c92f Delegation: the session ended with this message undelivered. Resend it.";

    private static Task<BridgeQueueHarness> OpenAsync() =>
        ClaudeDialogFixture.CreateBridgeAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = false,
            ConfigureDeliveryVerification = v => v.PostFailureConfirmGraceSeconds = 0,
        });

    [Test]
    public async Task A_first_miss_is_requeued_quietly_and_the_last_try_pages_once()
    {
        await using var h = await OpenAsync();
        var id = await SeedSentDelegationAsync(h);

        await h.Queue.HandleDeliveryFailureAsync(
            h.SessionId, [id], DeliveryVerdict.NoTranscriptRecord, CancellationToken.None);

        await using (var db = h.CreateObserverContext())
        {
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
            row.Status.ShouldBe(QueuedMessageStatus.Pending);
            (await db.AgentIncidents.AnyAsync(i =>
                i.SessionId == h.SessionId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed))
                .ShouldBeTrue();
            (await db.Alerts.CountAsync(a => a.SessionId == h.SessionId)).ShouldBe(0);
            await db.SessionQueuedMessages.Where(m => m.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.DeliveryAttempts, 3));
            await db.AgentSessions.Where(s => s.Id == h.SessionId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, SessionStatus.Stopped));
        }

        await h.Queue.HandleDeliveryFailureAsync(
            h.SessionId, [id], DeliveryVerdict.NoTranscriptRecord, CancellationToken.None);

        await using var verify = h.CreateObserverContext();
        var alerts = await verify.Alerts.Where(a => a.SessionId == h.SessionId).ToListAsync();
        alerts.Count.ShouldBe(1);
        alerts[0].Title.ShouldBe(ParkedTitle);
    }

    [Test]
    public async Task A_stopped_session_pages_the_lost_brief_on_the_first_miss()
    {
        await using var h = await OpenAsync();
        var id = await SeedSentDelegationAsync(h, LostBriefTaskId);
        await SetStatusAsync(h, SessionStatus.Stopped);

        await h.Queue.HandleDeliveryFailureAsync(
            h.SessionId, [id], DeliveryVerdict.NoTranscriptRecord, CancellationToken.None);

        await using var db = h.CreateObserverContext();
        var incident = await db.AgentIncidents.SingleAsync(i =>
            i.SessionId == h.SessionId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed);
        incident.AgentId.ShouldBe(h.AgentId);
        var alerts = await db.Alerts.Where(a => a.SessionId == h.SessionId).ToListAsync();
        alerts.Count.ShouldBe(1);
        alerts[0].Title.ShouldBe(SessionEndedTitle);
    }

    [Test]
    public async Task A_compact_on_a_stopping_session_is_canceled_and_silent()
    {
        await using var h = await OpenAsync();
        await SetStatusAsync(h, SessionStatus.Stopping);

        await h.Queue.EnqueueAsync(
            h.SessionId, ContextCompactionService.CompactTriggerBody,
            MessageSendMode.WhenIdle, CancellationToken.None, QueuedMessageOrigin.Supervision);

        await using var db = h.CreateObserverContext();
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        row.Status.ShouldBe(QueuedMessageStatus.Canceled);
        row.CanceledAt.ShouldNotBeNull();
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        (await db.Alerts.AnyAsync(a => a.SessionId == h.SessionId)).ShouldBeFalse();
        (await db.AgentIncidents.AnyAsync(i => i.SessionId == h.SessionId)).ShouldBeFalse();
    }

    [Test]
    public async Task An_incident_without_its_agent_row_is_recorded_without_an_exception()
    {
        await using var h = await OpenAsync();
        var id = await SeedSentDelegationAsync(h, LostBriefTaskId);
        await SetStatusAsync(h, SessionStatus.Stopped);
        await using (var db = h.CreateObserverContext())
        {
            await db.AgentSupervisionStates.Where(s => s.AgentId == h.AgentId).ExecuteDeleteAsync();
            await db.Agents.Where(a => a.Id == h.AgentId).ExecuteDeleteAsync();
        }

        await h.Queue.HandleDeliveryFailureAsync(
            h.SessionId, [id], DeliveryVerdict.NoTranscriptRecord, CancellationToken.None);

        try
        {
            await using var db = h.CreateObserverContext();
            var incident = await db.AgentIncidents.SingleAsync(i =>
                i.SessionId == h.SessionId && i.Kind == AgentIncidentKind.DeliveryVerificationFailed);
            incident.AgentId.ShouldBeNull();
            var alerts = await db.Alerts.Where(a => a.SessionId == h.SessionId).ToListAsync();
            alerts.Count.ShouldBe(1);
            alerts[0].Title.ShouldBe(UnclaimedSessionEndedTitle);
        }
        finally
        {
            await using var cleanup = h.CreateObserverContext();
            await cleanup.Alerts.Where(a => a.SessionId == h.SessionId).ExecuteDeleteAsync();
            await cleanup.AgentIncidents.Where(i => i.SessionId == h.SessionId && i.AgentId == null)
                .ExecuteDeleteAsync();
        }
    }

    private static async Task<Guid> SeedSentDelegationAsync(BridgeQueueHarness h, Guid? sourceTaskId = null)
    {
        var id = await h.SeedPendingMessageAsync(
            "opening brief",
            deliveryAttempts: 1,
            status: QueuedMessageStatus.Sent,
            origin: QueuedMessageOrigin.Delegation);
        if (sourceTaskId is Guid taskId)
        {
            await using var db = h.CreateObserverContext();
            await db.SessionQueuedMessages.Where(m => m.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.SourceTaskId, taskId));
        }

        return id;
    }

    private static async Task SetStatusAsync(BridgeQueueHarness h, SessionStatus status)
    {
        await using var db = h.CreateObserverContext();
        await db.AgentSessions.Where(s => s.Id == h.SessionId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, status));
    }
}
