using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public sealed partial class ChannelInputWithheldIncidentTests
{
    [Test]
    [Timeout(120_000)]
    public async Task SendNowCannotAppendToOrSubmitAnOpaqueChannelDraft(CancellationToken ct)
    {
        const string opaqueToken = "[Pasted text #1 +3 lines]";
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await OpenProducerAsync(schema.ConnectionString, new OutageQueueClock());
        await h.InsertStoreVisibleTurnAsync("fixture prompt", "fixture idle");
        var floor = await h.CurrentTranscriptMaxSequenceAsync();
        var chat = await h.BindChannelAsync();
        using var bridge = Bridge(h);
        h.Adapter.BeforeConditionalInput = () =>
        {
            if (h.Adapter.Inputs.Count == 1)
                h.Adapter.RenderedScreenOverride = ClaudeDialogFixture.ComposerScreen(
                    draft: opaqueToken);
        };
        await bridge.HandleInboundAsync(Message(chat, "opaque-held", "one\ntwo\nthree\nfour"), ct);
        var opaque = h.Adapter.Inputs.ShouldHaveSingleItem();
        opaque.ShouldStartWith("\u001b[200~");
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        await using var db = Db(schema.ConnectionString);
        var held = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == h.SessionId, ct);
        held.DeliveryVerdict.ShouldBeNull();
        (await HasUnconfirmedAttentionAsync(h, held.Id, ct)).ShouldBeTrue();

        const string other = "different queued UI message";
        var otherId = await h.SeedPendingMessageAsync(other);
        var writeProbes = 0;
        h.Adapter.BeforeConditionalInput = () => writeProbes++;
        h.Adapter.BeforeInput = (input, _) =>
        {
            if (input == other)
                h.Adapter.RenderedScreenOverride = ClaudeDialogFixture.ComposerScreen(
                    draft: opaqueToken + " " + other);
            return Task.CompletedTask;
        };
        h.Adapter.OnSubmitted = body => h.InsertStoreVisibleTurnAsync(body, "fixture answer");
        ConflictException? failure = null;
        try { await h.Queue.SendNowAsync(h.SessionId, otherId, ct); }
        catch (ConflictException ex) { failure = ex; }

        h.Adapter.Inputs.ShouldBe([opaque], "the unrelated Send now must write zero additional bytes");
        writeProbes.ShouldBe(0, "the persisted attempt blocks before the runner's independent composer fence");
        failure.ShouldBeNull();
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        (await db.TranscriptEntries.CountAsync(t => t.AgentSessionId == h.SessionId
            && t.Sequence > floor && t.Kind == TranscriptKinds.UserPrompt, ct)).ShouldBe(0);
        (await db.SessionQueuedMessages.SingleAsync(m => m.Id == otherId, ct)).DeliveryAttempts.ShouldBe(0);

        await Should.ThrowAsync<UnconfirmedChannelInputException>(
            () => h.Queue.EnqueueAsync(h.SessionId, other, MessageSendMode.Now, ct));
        await Should.ThrowAsync<UnconfirmedChannelInputException>(
            () => h.Queue.EnqueueDeliveringNowAsync(h.SessionId, other, ct, QueuedMessageOrigin.Delegation));
        await Should.ThrowAsync<UnconfirmedChannelInputException>(
            () => h.Runtime.SendInputAsync(h.SessionId, "\r", ct));
        await h.Queue.FlushSessionAsync(h.SessionId, ct);
        h.Adapter.Inputs.ShouldBe([opaque]);
        writeProbes.ShouldBe(0);
        (await HasUnconfirmedAttentionAsync(h, held.Id, ct)).ShouldBeTrue();
    }

    [Test]
    [Timeout(120_000)]
    public async Task UntrackedQuoteCannotConfirmChannelDeliveryOrRouteItsAnswer(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await OpenProducerAsync(schema.ConnectionString, new OutageQueueClock());
        await h.InsertStoreVisibleTurnAsync("fixture prompt", "fixture idle");
        var chat = await h.BindChannelAsync();
        var inbound = Message(chat, "untracked-quote", "fixture inbound");
        // Native transcript from an interactive turn. No machine queue row owns the outer text.
        h.Adapter.OnSubmitted = body =>
            h.InsertStoreVisibleTurnAsync($"What does this quote mean?\n{body}\nEnd of quote.", "unrelated answer");
        using var bridge = Bridge(h);
        await bridge.HandleInboundAsync(inbound, ct);
        var wire = h.Adapter.SubmittedBodies.ShouldHaveSingleItem();
        await using var db = Db(schema.ConnectionString);
        var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == h.SessionId, ct);
        row.DeliveryVerdict.ShouldBeNull("the live poll must reject an untracked quote");
        (await HasUnconfirmedAttentionAsync(h, row.Id, ct)).ShouldBeTrue();

        await h.Queue.FlushSessionAsync(h.SessionId, ct);
        await h.Dispatcher.OnTurnEndAsync(h.SessionId, ct);
        await h.DrainOutboundAsync();
        (await HasUnconfirmedAttentionAsync(h, row.Id, ct)).ShouldBeTrue();
        h.Messaging.SentReplies.ShouldBeEmpty();

        await h.InsertStoreVisibleTurnAsync(wire, "owning answer");
        await h.Queue.FlushSessionAsync(h.SessionId, ct);
        await h.Dispatcher.OnTurnEndAsync(h.SessionId, ct);
        await h.DrainOutboundAsync();
        (await HasUnconfirmedAttentionAsync(h, row.Id, ct)).ShouldBeFalse();
        var reply = h.Messaging.SentReplies.ShouldHaveSingleItem();
        reply.Text.ShouldBe("owning answer");
        reply.AnsweredMessageIds.ShouldBe([inbound.ChannelMessageId]);
    }

    [Test]
    [Timeout(120_000)]
    public async Task RecreatedQueueCannotConfirmFirstMemberOfClippedChannelBatch(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var clock = new OutageQueueClock();
        Guid sessionId;
        Guid agentId;
        await using (var original = await OpenProducerAsync(schema.ConnectionString, clock))
        {
            sessionId = original.SessionId;
            agentId = original.AgentId;
            await original.InsertStoreVisibleTurnAsync("fixture prompt", "fixture idle");
            await original.MarkWorkingAsync();
            var chat = await original.BindChannelAsync();
            using var bridge = Bridge(original);
            await bridge.HandleInboundAsync(Message(chat, "batch-first", "first complete member"), ct);
            await bridge.HandleInboundAsync(Message(chat, "batch-current", "current member with a missing tail"), ct);
            await original.MarkIdleAsync(stopReason: "end_turn");
            original.Adapter.OnSubmitted = async wire =>
            {
                wire.ShouldStartWith(ChannelPromptFormat.BatchContextMarker);
                wire.ShouldContain("first complete member");
                wire.ShouldEndWith("current member with a missing tail");
                await original.InsertStoreVisibleTurnAsync(wire[..^12], "clipped answer");
                throw new InputDeliveryUncertainException(sessionId);
            };
            await original.Queue.FlushSessionAsync(sessionId, ct);
            original.Adapter.SubmittedBodies.ShouldHaveSingleItem();
        }

        await using var db = Db(schema.ConnectionString);
        var batch = db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == sessionId);
        var before = await batch.OrderBy(m => m.Sequence).ToListAsync(ct);
        before.Count.ShouldBe(2);
        before.ShouldAllBe(m => m.Status == QueuedMessageStatus.Sent && m.DeliveryVerdict == null);
        await using var recovered = await OpenProducerAsync(schema.ConnectionString, clock, sessionId, agentId);
        await recovered.Queue.FlushSessionAsync(sessionId, ct);
        await recovered.Dispatcher.OnTurnEndAsync(sessionId, ct);
        await recovered.DrainOutboundAsync();

        (await batch.OrderBy(m => m.Sequence).ToListAsync(ct)).ShouldAllBe(
            m => m.DeliveryVerdict != DeliveryVerdict.Delivered && m.DeliveryVerdict != DeliveryVerdict.LateConfirmed,
            "no member can claim an incomplete original batch");
        recovered.Adapter.Inputs.ShouldBeEmpty();
        recovered.Messaging.SentReplies.ShouldBeEmpty();
    }

    [Test]
    [Arguments(60, false)]
    [Arguments(-60, false)]
    [Arguments(-600, true)]
    [Timeout(120_000)]
    public async Task WakeWorkerDeliversOwnedDirectMessagesInOrderAcrossClockJumps(
        int wallJumpSeconds, bool restart, CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var clock = new ChannelHoldClock(useSystemTimers: true);
        await using var db = Db(schema.ConnectionString);
        Guid sessionId;
        Guid agentId;
        async Task HoldAsync(BridgeQueueHarness h)
        {
            await db.Agents.Where(a => a.Id == h.AgentId).ExecuteUpdateAsync(
                s => s.SetProperty(a => a.AlwaysOn, false), ct);
            await h.InsertStoreVisibleTurnAsync("fixture prompt", "fixture idle");
            var chat = await h.BindChannelAsync();
            h.Adapter.DialogAdopted = true;
            using var bridge = Bridge(h);
            foreach (var (id, body) in new[] { ("wake-first", "first inbound"), ("wake-second", "second inbound") })
            {
                var inbound = Message(chat, id, body) with
                {
                    Conversation = new() { Id = chat, Kind = Antiphon.Messaging.ConversationKind.Direct },
                    Timestamp = clock.GetUtcNow(),
                };
                await bridge.HandleInboundAsync(inbound, ct);
            }
            var owned = await db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == h.SessionId)
                .OrderBy(m => m.Sequence).ToListAsync(ct);
            owned.Count.ShouldBe(2);
            owned.ShouldAllBe(m => m.Status == QueuedMessageStatus.Pending
                && m.HoldUntil == clock.GetUtcNow().UtcDateTime.AddSeconds(10));
            h.Adapter.Inputs.ShouldBeEmpty();
        }

        async Task WakeAsync(BridgeQueueHarness h)
        {
            using var bridge = Bridge(h);
            h.Adapter.AdoptedHistoryVerified = true;
            h.Adapter.OnSubmitted = body => h.InsertStoreVisibleTurnAsync(body, "fixture answer");
            var delay = restart ? 120 : 10;
            if (restart)
                await bridge.DrainPendingAsync(ct);
            clock.Advance(TimeSpan.FromSeconds(delay - 1));
            await bridge.DrainPendingAsync(ct);
            h.Adapter.Inputs.ShouldBeEmpty("the worker must honor the elapsed retry deadline");
            clock.Advance(TimeSpan.FromSeconds(1));
            await bridge.DrainPendingAsync(ct);
            await bridge.DrainPendingAsync(ct);
            var wire = h.Adapter.SubmittedBodies.ShouldHaveSingleItem("the due owned batch wakes once");
            wire.IndexOf("first inbound", StringComparison.Ordinal)
                .ShouldBeLessThan(wire.IndexOf("second inbound", StringComparison.Ordinal));
            (await db.TranscriptEntries.CountAsync(t => t.AgentSessionId == h.SessionId
                && t.Kind == TranscriptKinds.UserPrompt && t.Text == wire, ct)).ShouldBe(1);
        }

        await using (var original = await OpenProducerAsync(schema.ConnectionString, clock))
        {
            sessionId = original.SessionId;
            agentId = original.AgentId;
            await HoldAsync(original);
            clock.UtcAdjustment = TimeSpan.FromSeconds(wallJumpSeconds);
            if (!restart)
                await WakeAsync(original);
        }
        if (restart)
        {
            await using var recovered = await OpenProducerAsync(schema.ConnectionString, clock, sessionId, agentId);
            await WakeAsync(recovered);
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task AgedWithholdAttentionUsesElapsedTimeAcrossWallClockRewind(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var clock = new ChannelHoldClock();
        await using var h = await OpenProducerAsync(schema.ConnectionString, clock);
        await h.InsertStoreVisibleTurnAsync("fixture prompt", "fixture idle");
        await ProduceWithholdAsync(h, clock, "fixture inbound");
        using var bridge = Bridge(h);
        await using var db = Db(schema.ConnectionString);

        clock.UtcAdjustment = TimeSpan.FromHours(-1);
        clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        await bridge.ScanWithheldChannelIncidentsAsync(ct);
        (await WithheldIncidentsAsync(db, h.AgentId)).ShouldBe(0);
        clock.Advance(TimeSpan.FromSeconds(1));
        await bridge.ScanWithheldChannelIncidentsAsync(ct);
        (await WithheldIncidentsAsync(db, h.AgentId)).ShouldBe(1, "elapsed hold age survived the wall-clock rewind");
    }

    private static async Task<bool> HasUnconfirmedAttentionAsync(BridgeQueueHarness h, Guid id, CancellationToken ct)
    {
        await using var db = Db(h.ConnectionString);
        var attention = new AttentionService(db, h.Runner,
            h.Provider.GetRequiredService<IOptions<SupervisionSettings>>(),
            h.Provider.GetRequiredService<IOptions<DelegationSettings>>(),
            h.Clock, NullLogger<AttentionService>.Instance);
        return (await attention.GetAsync(ct, includeProgressProbe: false)).Items
            .Any(i => i.MessageId == id && i.Actions.Contains(AttentionAction.AbandonMessage));
    }
}
