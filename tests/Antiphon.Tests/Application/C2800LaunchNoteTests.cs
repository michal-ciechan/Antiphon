using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.AgentSystemPromptLaunchTests;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2800. The note of a launch was typed at once and, after any failure, queued a second time. When the first
/// delivery had an unknown result, the agent got the note twice.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
public class C2800LaunchNoteTests
{
    [Test]
    [Arguments("answer-lost")]
    [Arguments("answer-canceled")]
    [Arguments("connection-lost")]
    public async Task C2800_A_note_with_an_unknown_result_is_not_sent_again_and_warns(string cause)
    {
        var (h, sessionId, adapter) = await LaunchAsync(a => a.OnSubmitted = _ => Task.FromException(cause switch
        {
            "answer-lost" => new TimeoutException("no answer to Input"),
            "answer-canceled" => new TaskCanceledException("no answer to Input"),
            _ => new PhoneHomeTransportException(PhoneHomeProblemTypes.ConnectionClosedInFlight, "closed while Input was in flight"),
        }));
        await using var _ = h;

        var note = Note(sessionId);
        adapter.Inputs.Count(i => i.Contains(ChannelPreamble.BootstrapBody.Trim()[..20])).ShouldBe(1);
        adapter.SubmittedBodies.ShouldBe([note]);
        await using var db = h.CreateObserverContext();
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == sessionId);
        (row.Body, row.Status, row.DeliveryVerdict, row.DeliveryAttempts).ShouldBe((note, QueuedMessageStatus.Sent, null, 1));
        var incident = (await IncidentsAsync(h, sessionId)).ShouldHaveSingleItem();
        incident.Severity.ShouldBe(AlertSeverity.Warning);
        incident.Message.ShouldContain(sessionId.ToString("D"));
        incident.Message.ShouldContain("may be missing");
        await ShouldHaveFinishedAsync(h, sessionId);
    }

    /// <summary>The Enter was refused without a byte, but the note stands in the composer. Only an Enter may follow.</summary>
    [Test]
    public async Task C2800_A_note_whose_Enter_was_refused_is_not_typed_again()
    {
        var refusals = 1;
        var (h, sessionId, adapter) = await LaunchAsync(a => a.BeforeInput = (input, _) => input == "\r" && refusals-- > 0
            ? Task.FromException(new ServiceUnavailableException("Nothing was sent.", HerdrProblemTypes.Unreachable))
            : Task.CompletedTask);
        await using var _ = h;

        adapter.Inputs.Count(i => i != "\r").ShouldBe(1);
        await using var db = h.CreateObserverContext();
        (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == sessionId)).Body.ShouldBe(Note(sessionId));
        await ShouldHaveFinishedAsync(h, sessionId);
    }

    /// <summary>Control. Nothing of the note was written, whatever the failure looks like: it stays queued and goes out once.</summary>
    [Test]
    [Arguments("refused")]
    [Arguments("timeout-before-typing")]
    public async Task C2800_A_note_that_was_not_typed_goes_out_later_without_a_warning(string cause)
    {
        var failures = cause == "refused" ? int.MaxValue : 1;
        var (h, sessionId, adapter) = await LaunchAsync(a =>
        {
            if (cause == "refused")
                a.BeforeInput = (_, _) => failures-- > 0
                    ? Task.FromException(new PhoneHomeTransportException(PhoneHomeProblemTypes.ConnectionClosedBeforeSend, "closed before Input"))
                    : Task.CompletedTask;
            else
                a.ObserveDialogFailure = _ => failures-- > 0 ? new TimeoutException("no answer to the dialog read") : null;
        });
        await using var _ = h;
        if (cause == "refused")
        {
            adapter.SubmittedBodies.ShouldBeEmpty();
            await using var db = h.CreateObserverContext();
            (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == sessionId)).Status
                .ShouldBe(QueuedMessageStatus.Pending);
        }

        failures = 0;
        await h.Queue.FlushSessionAsync(sessionId, CancellationToken.None);

        adapter.SubmittedBodies.ShouldBe([Note(sessionId)]);
        (await IncidentsAsync(h, sessionId)).ShouldBeEmpty();
        await ShouldHaveFinishedAsync(h, sessionId);
    }

    /// <summary>
    /// The queue lists no delivered row, so only the row itself says that the note arrived: by a flush that came between,
    /// or by a transcript record that came late.
    /// </summary>
    [Test]
    [Arguments(DeliveryVerdict.Delivered)]
    [Arguments(DeliveryVerdict.LateConfirmed)]
    public async Task C2800_A_note_that_arrived_by_another_way_does_not_warn(DeliveryVerdict verdict)
    {
        var bus = new BetweenBus(async (services, queue) =>
        {
            if (verdict == DeliveryVerdict.Delivered)
            {
                await services.GetRequiredService<SessionMessageQueueService>().FlushSessionAsync(queue.SessionId, default);
                return;
            }
            await using var db = BridgeQueueHarness.CreateContext();
            await db.SessionQueuedMessages.Where(m => m.AgentSessionId == queue.SessionId).ExecuteUpdateAsync(u => u
                .SetProperty(m => m.Status, QueuedMessageStatus.Sent).SetProperty(m => m.DeliveryVerdict, verdict));
        });
        var (h, sessionId, adapter) = await LaunchAsync(_ => { }, new()
        {
            ConfigureServices = s => s.AddSingleton<IEventBus>(sp => { bus.Services = sp; return bus; }),
        });
        await using var _ = h;

        adapter.SubmittedBodies.Count.ShouldBe(verdict == DeliveryVerdict.Delivered ? 1 : 0);
        var row = await RowAsync(h, sessionId);
        (row.Status, row.DeliveryVerdict).ShouldBe((QueuedMessageStatus.Sent, verdict));
        (await IncidentsAsync(h, sessionId)).ShouldBeEmpty();
        await ShouldHaveFinishedAsync(h, sessionId);
    }

    /// <summary>
    /// The new conversation writes its own note. The old one must not stop it, must not come along, and must not stay open.
    /// </summary>
    [Test]
    [Arguments("unknown")]
    [Arguments("pending")]
    [Arguments("delivered")] // Control. A note that arrived is history and stays as it is.
    public async Task C2800_An_open_note_neither_blocks_a_fresh_start_nor_comes_along(string state)
    {
        var (h, oldId) = await StoppedWithOpenNoteAsync(state);
        await using var _ = h;
        var open = await RowAsync(h, oldId);
        open.Status.ShouldBe(state == "pending" ? QueuedMessageStatus.Pending : QueuedMessageStatus.Sent);

        var newId = Guid.Parse((await StartAsync(h, fresh: true)).PersistentSessionId!);

        newId.ShouldNotBe(oldId);
        Factory(h).Created[^1].SubmittedBodies.ShouldBe([Note(newId)]);
        (await RowAsync(h, newId)).DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        var old = await RowAsync(h, oldId);
        var expected = state == "delivered" ? QueuedMessageStatus.Sent : QueuedMessageStatus.Canceled;
        (old.Id, old.Status, old.DeliveryVerdict).ShouldBe((open.Id, expected, open.DeliveryVerdict));
        (old.CanceledAt is not null).ShouldBe(state != "delivered");
    }

    /// <summary>Control. Input of somebody else with an unknown result still blocks, and then the note stays as it was.</summary>
    [Test]
    public async Task C2800_Another_unknown_message_still_blocks_a_fresh_start()
    {
        var (h, oldId) = await StoppedWithOpenNoteAsync("unknown");
        await using var _ = h;
        var note = await RowAsync(h, oldId);
        var other = new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = oldId, Body = "Input of another producer", Sequence = 7, Origin = QueuedMessageOrigin.System,
            Status = QueuedMessageStatus.Sent, DeliveryAttempts = 1, LastDeliveryStartedAt = DateTime.UtcNow,
            SentAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow,
        };
        await using (var db = h.CreateObserverContext())
        {
            db.SessionQueuedMessages.Add(other);
            await db.SaveChangesAsync();
        }

        var refusal = await Should.ThrowAsync<ConflictException>(() => StartAsync(h, fresh: true));

        refusal.Code.ShouldBe("standing_resume_delivery_pending");
        refusal.Message.ShouldContain(other.Id.ToString());
        refusal.Message.ShouldNotContain(note.Id.ToString());
        await using var verify = h.CreateObserverContext();
        (await verify.SessionQueuedMessages.Where(m => m.AgentSessionId == oldId).ToListAsync())
            .ShouldAllBe(m => m.Status == QueuedMessageStatus.Sent && m.CanceledAt == null);
    }

    private static async Task<(BridgeQueueHarness, Guid)> StoppedWithOpenNoteAsync(string state)
    {
        var (h, sessionId, _) = await LaunchAsync(a =>
        {
            if (state == "unknown")
                a.OnSubmitted = _ => Task.FromException(new TimeoutException("no answer to Input"));
            else if (state == "pending")
                a.BeforeInput = (_, _) => Task.FromException(new PhoneHomeTransportException(
                    PhoneHomeProblemTypes.ConnectionClosedBeforeSend, "closed before Input"));
        });
        h.Runtime.TryRemove(sessionId, out _);
        await using var db = h.CreateObserverContext();
        await db.AgentSessions.Where(s => s.Id == sessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped));
        return (h, sessionId);
    }

    /// <summary>Acts once, when the queue tells of its first row: between the enqueue and the send.</summary>
    private sealed class BetweenBus(Func<IServiceProvider, SessionQueueDto, Task> act) : IEventBus
    {
        private int _acted;
        public IServiceProvider Services { get; set; } = null!;

        public async Task PublishToGroupAsync(string group, string eventName, object payload, CancellationToken ct = default)
        {
            if (payload is SessionQueueDto { Messages.Count: > 0 } queue && Interlocked.Exchange(ref _acted, 1) == 0)
                await act(Services, queue);
        }

        public Task PublishToAllAsync(string eventName, object payload, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static async Task<SessionQueuedMessage> RowAsync(BridgeQueueHarness h, Guid sessionId)
    {
        await using var db = h.CreateObserverContext();
        return await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == sessionId);
    }

    private static string Note(Guid sessionId) => ChannelPreamble.WithSessionTag(ChannelPreamble.BootstrapBody, sessionId);

    private static async Task<(BridgeQueueHarness, Guid, FakeAgentProtocolAdapter)> LaunchAsync(
        Action<FakeAgentProtocolAdapter> configure, BridgeQueueHarness.HarnessOptions? options = null)
    {
        var h = await CreateHarnessAsync(alwaysOn: true, options);
        await SetPreambleAsync(h, "You are {agentName}. Channels: {channels}.");
        await using (var db = h.CreateObserverContext())
            await db.AgentSessions.Where(s => s.Id == h.SessionId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Failed));
        Factory(h).ConfigureNext.Enqueue(configure);
        var started = await StartAsync(h, fresh: true);
        return (h, Guid.Parse(started.PersistentSessionId!), Factory(h).Created.ShouldHaveSingleItem());
    }

    private static async Task<List<AgentIncident>> IncidentsAsync(BridgeQueueHarness h, Guid sessionId)
    {
        await using var db = h.CreateObserverContext();
        return await db.AgentIncidents.Where(i => i.SessionId == sessionId
            && i.FailureReason == "launch-note-unconfirmed").ToListAsync();
    }

    private static async Task ShouldHaveFinishedAsync(BridgeQueueHarness h, Guid sessionId)
    {
        await using var db = h.CreateObserverContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == sessionId);
        session.Status.ShouldBe(SessionStatus.Running);
        session.InteractiveLaunchCompletedAt.ShouldNotBeNull("the note must not end the launch early");
    }
}
