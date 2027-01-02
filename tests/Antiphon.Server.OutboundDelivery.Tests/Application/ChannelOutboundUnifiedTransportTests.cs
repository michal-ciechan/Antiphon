using Antiphon.Server.Infrastructure.Data;
using System.Diagnostics;
using System.Text.Json;
using System.Data.Common;
using System.Text.RegularExpressions;
using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.Agents;
using Confluent.Kafka;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Shouldly;
using TUnit.Core;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Antiphon.Tests.Application;

[Category("Integration"), Category("Slow")]
[ParallelLimiter<OutboundDeliveryProcessLimit>]
public sealed class ChannelOutboundUnifiedTransportTests
{
    // Twelve in-process worlds per test. One of these tests at a time, so that fan-out stays the cap.
    [Test, NotInParallel("C519QueueToAdapter"), Arguments("main"), Arguments("trailing"), Arguments("machine")]
    public Task C519_Queue_to_adapter(string kind) => QueueToAdapterAsync(kind, busy: false);

    [Test, NotInParallel("C519QueueToAdapter"), Arguments("main"), Arguments("trailing"), Arguments("machine")]
    public Task C519_Queue_to_busy_adapter(string kind) => QueueToAdapterAsync(kind, busy: true);

    // One Redpanda broker shared by the C519 classes (SharedRedpandaBroker.C519: isolation, the reuse probe,
    // replacement, fail-fast, bounds and the CARD-1934 timed start).
    private static Task<SharedRedpandaBroker.SharedBrokerLease> SharedBrokerAsync() =>
        SharedRedpandaBroker.C519.GetAsync();

    // World teardowns run in the background (UnifiedOutboundTransport.DisposeAsync); none outlives its test.
    [After(Test)]
    public Task DrainWorldDisposalsAsync() => UnifiedOutboundTransport.DrainDisposalsAsync();

    // Check the verified stage before any scenario can start a probe.
    [Before(Class)]
    public static Task ProbeModelAsync() => ProbeGeneratedModel.RequireSelectedStagedArtifactAsync();

    // Disposed once both C519 classes have finished (else after the assembly), never by one class alone.
    [After(Class)]
    public static async Task SharedBrokerClassFinishedAsync()
    {
        // Every world teardown still listed ends before the shared broker can go.
        try { await UnifiedOutboundTransport.DrainAllDisposalsAsync(); }
        finally { await SharedRedpandaBroker.C519.ClassFinishedAsync(nameof(ChannelOutboundUnifiedTransportTests)); }
    }

    private static async Task QueueToAdapterAsync(string kind, bool busy)
    {
        await using var brokerLease = await SharedBrokerAsync();
        var broker = brokerLease.Container;
        string[] cuts = ["queue-insert", "queue-committed", "confirm-save", "capture", "definite-refusal", "refusal-save"];
        var scenarios = from lateGateway in new[] { false, true }
                        from cut in cuts
                        select (LateGateway: lateGateway, Cut: cut);
        bool StartsWorker(string cut) => kind == "main" && cut == "refusal-save";

        // Every scenario has its own schema, topic, consumer group and fake gateway.
        // Overlap the in-process worlds inside this test's seat. Join them before
        // running scenarios that start a recovery child, one child at a time.
        await Parallel.ForEachAsync(scenarios.Where(scenario => !StartsWorker(scenario.Cut)),
            new ParallelOptions { MaxDegreeOfParallelism = 12 },
            (scenario, _) => new ValueTask(RunScenarioAsync(scenario.LateGateway, scenario.Cut)));
        foreach (var scenario in scenarios.Where(scenario => StartsWorker(scenario.Cut)))
            await RunScenarioAsync(scenario.LateGateway, scenario.Cut);

        async Task RunScenarioAsync(bool lateGateway, string cut)
        {
            using var timing = TestTrace.ChunkSpan("C519 queue-to-adapter scenario");
            timing?.SetTag("c519.kind", kind);
            timing?.SetTag("c519.cut", cut);
            timing?.SetTag("c519.busy", busy);
            timing?.SetTag("c519.late-gateway", lateGateway);
            var defaultSettle = kind == "trailing" && !busy && !lateGateway;
            var watchRedraw = defaultSettle && cut == "confirm-save";
            timing?.SetTag("c519.default-settle", defaultSettle);
            var fault = new HandoffFault(cut);
            var refusalSave = new RefusalSaveFault(fault);
            var producer = new RefusalProducer();
            var clock = new ScaledTimeProvider(1);
            await using var w = await UnifiedOutboundTransport.CreateAsync(broker, !lateGateway,
                services =>
                {
                    services.AddSingleton<IAntiphonMessagingProducer>(producer);
                    services.AddScoped<IChannelOutboundStore, ChannelOutboundStore>();
                    services.AddScoped<IChatChannelStore, ChatChannelStore>();
                    services.AddScoped<IUnitOfWork, EfUnitOfWork>();
                    services.AddScoped<ChannelOutboundService>(sp =>
                    {
                        var service = ActivatorUtilities.CreateInstance<ChannelOutboundService>(sp);
                        service.ProbeBarrierAsync = (point, _, _) =>
                        {
                            if (cut == "capture" && point == "capture-before-commit" && fault.Armed)
                            { fault.Fire(); throw new IOException("Injected capture commit refusal"); }
                            return Task.CompletedTask;
                        };
                        return service;
                    });
                }, options => options.AddInterceptors(fault, new CommittedQueueFault(fault), refusalSave),
                // Keep the default settle on one intact delivery path through every injected cut.
                clock: clock, postEvidenceSettleMs: defaultSettle ? null : 0);
            producer.Inner = w.Producer;
            if (watchRedraw)
                WatchComposerRedraw(w.H.Adapter);
            // Give the handoff its full budget after clone and gateway setup.
            using var scenario = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            using (TestTrace.ChunkSpan("C519 receive source"))
                await ReceiveSourceAsync(w, kind, busy, fault, scenario.Token);
            if (watchRedraw)
            {
                await using var db = w.Db();
                var source = await db.SessionQueuedMessages.SingleAsync(m => m.Id == w.MemberId, scenario.Token);
                source.LastDeliveryBaselineSequence.ShouldBeNull("the first delivery has no observable transcript floor");
                w.H.Adapter.Inputs.Count(input => input == "\r").ShouldBe(2,
                    "a redraw before Enter supplies no submit evidence, so the swallowed Enter must be retried");
            }
            if (cut == "capture") fault.Armed = true;
            using (TestTrace.ChunkSpan("C519 capture turn"))
                await w.H.Dispatcher.OnTurnEndAsync(w.H.SessionId, scenario.Token);
            if (cut == "capture")
            {
                fault.Fired.ShouldBe(1);
                (await w.DeliveryAsync(kind)).ShouldBeNull();
                await w.H.Provider.GetRequiredService<ChannelOutboundDiscoveryService>().TickAsync(scenario.Token);
            }
            (await w.DeliveryAsync(kind))!.State.ShouldBe(ChannelOutboundDeliveryState.Captured);
            if (cut is "definite-refusal" or "refusal-save")
            { producer.RefuseNext = true; fault.Armed = cut == "refusal-save"; }
            using (TestTrace.ChunkSpan("C519 publish ticks"))
            {
                await w.H.TickOutboundAsync();
                await w.H.TickOutboundAsync();
            }
            if (cut is "definite-refusal" or "refusal-save")
            {
                producer.Refusals.ShouldBe(1);
                var row = (await w.DeliveryAsync(kind))!;
                row.PublicationAttempts.ShouldBe(1);
                row.State.ShouldBe(cut == "refusal-save" ? ChannelOutboundDeliveryState.Publishing : ChannelOutboundDeliveryState.Ready);
                if (cut == "refusal-save")
                {
                    fault.Fired.ShouldBe(1);
                    refusalSave.CommandText.ShouldNotBeNull();
                    refusalSave.CommandText.ShouldContain("UPDATE \"ChannelOutboundDeliveries\"");
                    foreach (var column in new[] { "State", "FailureReason", "NextAttemptAt", "Version" })
                        refusalSave.CommandText.ShouldContain("\"" + column + "\" =");
                    refusalSave.StateParameter.ShouldBe((int)ChannelOutboundDeliveryState.Ready);
                    row.LeaseOwner.ShouldNotBeNull();
                    row.LeaseUntil.ShouldNotBeNull();
                    row.LeaseUntil.Value.ShouldBeGreaterThan(w.H.Now);
                    await w.H.TickOutboundAsync();
                    var stillPublishing = (await w.DeliveryAsync(kind))!;
                    stillPublishing.State.ShouldBe(ChannelOutboundDeliveryState.Publishing);
                    stillPublishing.PublicationAttempts.ShouldBe(1);
                    stillPublishing.LeaseOwner.ShouldBe(row.LeaseOwner);
                    stillPublishing.LeaseUntil.ShouldBe(row.LeaseUntil);
                    producer.Refusals.ShouldBe(1);
                }
                await w.RecoverAsync();
                if (cut == "refusal-save")
                {
                    fault.Fired.ShouldBe(1);
                    (await w.DeliveryAsync(kind))!.State.ShouldBe(ChannelOutboundDeliveryState.PublishUncertain);
                    await using var scope = w.H.Provider.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<ChannelOutboundService>().RetryUncertainAsync(row.Id, true, scenario.Token);
                    // The republish after the operator's retry (a fresh child's for the main kind; the trailing and
                    // machine rows start no child here: the attempt-death test runs their retry republish in a fresh one).
                    await w.FirstRecoveryAsync(kind);
                }
            }
            if (lateGateway) await w.StartGatewayAsync();
            await w.AssertReceiptAsync();
            var published = (await w.DeliveryAsync(kind))!;
            published.State.ShouldBe(ChannelOutboundDeliveryState.Published);
            published.SourceSessionId.ShouldBe(w.H.SessionId);
            published.RootDeliveryId.ShouldBe(w.RootId);
            if (cut is "queue-insert" or "queue-committed" or "confirm-save") fault.Fired.ShouldBe(1);
            await w.RecoverAsync();
            await w.AssertReceiptAsync();
            scenario.Token.ThrowIfCancellationRequested();
        }
    }

    private static void WatchComposerRedraw(FakeAgentProtocolAdapter adapter)
    {
        // A silent first Enter leaves the draft in place. If the earlier redraw
        // is mistaken for submit evidence, the queue never retries that Enter.
        adapter.SwallowSubmits = 1;
        adapter.SubmitAck = "";
        var samples = 0;
        var bodyWritten = false;
        long? redraw = null;
        adapter.BeforeRenderedSnapshot = () =>
        {
            // Composer evidence, initial settle sample, then a redraw on the next poll.
            if (bodyWritten && ++samples == 3)
            {
                adapter.Emit("\nComposer redraw\n");
                redraw = Stopwatch.GetTimestamp();
            }
        };
        adapter.BeforeInput = (input, _) =>
        {
            if (input.Contains("whole source HEAD ", StringComparison.Ordinal))
                bodyWritten = true;
            if (input == "\r" && bodyWritten)
            {
                redraw.ShouldNotBeNull("the composer must be sampled again before Enter");
                Stopwatch.GetElapsedTime(redraw.Value).ShouldBeGreaterThanOrEqualTo(
                    TimeSpan.FromMilliseconds(new DeliveryVerificationSettings().PostEvidenceSettleMs),
                    "the redraw must be inside the settle window, before Enter supplies submit evidence");
                adapter.BeforeRenderedSnapshot = null;
                adapter.BeforeInput = null;
            }
            return Task.CompletedTask;
        };
    }

    private static async Task ReceiveSourceAsync(UnifiedOutboundTransport w, string kind, bool busy,
        HandoffFault fault, CancellationToken ct)
    {
        var h = w.H;
        var bridge = new ChannelBridgeService(h.Messaging, h.Queue,
            h.Provider.GetRequiredService<ChannelInboundDebouncer>(), h.EventBus,
            h.Provider.GetRequiredService<IServiceScopeFactory>(), h.Provider.GetRequiredService<IOptions<ChannelBridgeSettings>>(),
            h.Clock, NullLogger<ChannelBridgeService>.Instance, h.Provider.GetRequiredService<ChannelInboundWakeSignal>());
        var body = "whole source HEAD " + Guid.NewGuid().ToString("N") + new string('x', 180)
            + "\nunique MIDDLE\ncomplete TAIL";
        var recordComplete = h.Adapter.OnSubmitted!;
        if (kind == "machine")
            h.Adapter.OnSubmitted = async submitted =>
            {
                await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, submitted, timestamp: h.Now);
                await h.InsertTranscriptEntryAsync(TranscriptKinds.AssistantText, "NO_REPLY");
                await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
            };
        if (fault.Cut == "partial-prompt")
            h.Adapter.OnSubmitted = submitted => recordComplete(submitted[..200]);
        fault.BeforeConfirmFailure = async source =>
        {
            h.Adapter.SubmittedBodies.ShouldBe([source.Body]);
            await using var db = w.Db();
            var stored = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == source.Id, ct);
            stored.Status.ShouldBe(QueuedMessageStatus.Sent);
            stored.DeliveryVerdict.ShouldBeNull();
            stored.DeliveryAttempts.ShouldBe(1);
            (await db.TranscriptEntries.CountAsync(t => t.AgentSessionId == h.SessionId
                && t.Kind == TranscriptKinds.UserPrompt && t.Text == source.Body
                && t.Sequence > (source.LastDeliveryBaselineSequence ?? 0), ct)).ShouldBe(1);
        };
        if (busy) await h.MarkWorkingAsync();
        fault.Armed = fault.Cut is "queue-insert" or "queue-committed" or "confirm-save";
        var inbound = new ChannelMessage
        {
            Id = Guid.NewGuid().ToString("N"), Channel = "slack", ChannelMessageId = Guid.NewGuid().ToString("N"),
            Conversation = new Conversation { Id = w.Conversation, Kind = ConversationKind.Group },
            Author = new Participant { Id = "source", DisplayName = "source" }, Timestamp = DateTimeOffset.UtcNow,
            Text = body, ReplyHandle = w.Conversation + "|" + w.Thread,
            Raw = JsonSerializer.SerializeToElement(new { fixture = "C519", complete = body }),
        };
        try { await bridge.HandleInboundAsync(inbound, ct); }
        catch (IOException) when (fault.Fired == 1) { }
        await using (var db = w.Db())
        {
            var retained = await db.ChannelInbounds.AsNoTracking().SingleAsync(i => i.NativeMessageId == inbound.ChannelMessageId);
            retained.EnvelopeJson.ShouldContain("complete TAIL");
            if (fault.Cut == "queue-insert")
            {
                retained.QueueMessageId.ShouldBeNull();
                (await db.SessionQueuedMessages.CountAsync()).ShouldBe(0);
            }
        }
        await bridge.DrainPendingAsync(ct);
        if (busy)
        {
            h.Adapter.SubmittedBodies.ShouldBeEmpty();
            await h.MarkIdleAsync(stopReason: "end_turn");
        }
        try { await h.Queue.FlushSessionAsync(h.SessionId, ct); }
        catch (IOException) when (fault.Fired == 1) { }
        if (fault.Cut == "confirm-save")
        {
            fault.Fired.ShouldBe(1);
            fault.ConfirmationWitnesses.ShouldBe(1);
            ((ScaledTimeProvider)h.Clock).Advance(TimeSpan.FromSeconds(40));
            await h.Queue.FlushStrandedQueuesAsync(ct);
        }
        if (fault.Cut == "partial-prompt")
        {
            await using var db = w.Db();
            var source = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Origin == QueuedMessageOrigin.Channel, ct);
            source.Status.ShouldBe(QueuedMessageStatus.Pending);
            source.DeliveryVerdict.ShouldNotBe(DeliveryVerdict.Delivered);
            source.DeliveryVerdict.ShouldNotBe(DeliveryVerdict.LateConfirmed);
            source.ChannelReplySettledAt.ShouldBeNull();
            await h.InsertTranscriptEntryAsync(TranscriptKinds.AssistantText, "answer to an incomplete prompt");
            await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
            await h.Dispatcher.OnTurnEndAsync(h.SessionId, ct);
            await h.Provider.GetRequiredService<ChannelOutboundDiscoveryService>().TickAsync(ct);
            (await db.ChannelOutboundDeliveries.CountAsync(ct)).ShouldBe(0);
            w.Slack.SentMessages.ShouldBeEmpty();
            var submissions = h.Adapter.SubmittedBodies.Count;
            await recordComplete(source.Body);
            await h.Queue.OnTurnEndAsync(h.SessionId, ct);
            h.Adapter.SubmittedBodies.Count.ShouldBe(submissions, "full native receipt confirms without another submit");
            h.Adapter.OnSubmitted = recordComplete;
        }
        await h.Queue.FlushSessionAsync(h.SessionId, ct);
        await using (var db = w.Db())
        {
            var source = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Origin == QueuedMessageOrigin.Channel);
            source.Status.ShouldBe(QueuedMessageStatus.Sent);
            if (fault.Cut != "partial-prompt") source.DeliveryAttempts.ShouldBe(1);
            source.DeliveryVerdict.ShouldBe(fault.Cut is "confirm-save" or "partial-prompt"
                ? DeliveryVerdict.LateConfirmed : DeliveryVerdict.Delivered);
            var receipt = (await db.TranscriptEntries.AsNoTracking().Where(t => t.AgentSessionId == h.SessionId
                && t.Kind == TranscriptKinds.UserPrompt && t.Text == source.Body).ToListAsync()).ShouldHaveSingleItem();
            receipt.Sequence.ShouldBeGreaterThan(source.LastDeliveryBaselineSequence ?? 0);
            source.LastDeliveryGeneration.ShouldNotBeNull();
            source.Body.ShouldContain("unique MIDDLE"); source.Body.ShouldContain("complete TAIL");
            w.MemberId = source.Id;
        }
        if (kind == "machine")
        {
            await h.Dispatcher.OnTurnEndAsync(h.SessionId, ct);
            await using (var idleDb = w.Db())
                (await SessionMessageQueueStore.IsWorkingAsync(idleDb, h.SessionId, ct)).ShouldBeFalse();
            h.Adapter.OnSubmitted = recordComplete;
            var submissions = h.Adapter.SubmittedBodies.Count;
            await h.Queue.EnqueueAsync(h.SessionId, "[Check] machine complete HEAD\nMIDDLE\nTAIL", MessageSendMode.WhenIdle,
                ct, origin: QueuedMessageOrigin.Check);
            await using var db = w.Db();
            var source = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Origin == QueuedMessageOrigin.Check);
            source.Status.ShouldBe(QueuedMessageStatus.Sent);
            (await db.TranscriptEntries.CountAsync(t => t.AgentSessionId == h.SessionId
                && t.Kind == TranscriptKinds.UserPrompt && t.Text == source.Body)).ShouldBe(1);
            h.Adapter.SubmittedBodies.Count.ShouldBe(submissions + 1);
            h.Adapter.SubmittedBodies.Last().ShouldBe(source.Body);
            w.MemberId = source.Id;
        }
        else if (kind == "trailing")
        {
            await h.InsertTranscriptEntryAsync(TranscriptKinds.AssistantText, "initial reply");
            await h.Dispatcher.OnTurnEndAsync(h.SessionId, ct); await h.DrainOutboundAsync();
            await using var db = w.Db();
            w.RootId = (await db.ChannelOutboundDeliveries.SingleAsync()).Id;
            w.BaselineReceipts = 1;
        }
        await h.InsertTranscriptEntryAsync(TranscriptKinds.AssistantText, w.Answer + "\n[[attach: " + w.SourcePath + "]]");
        // The submission callback already emitted this turn's end. Late assistant
        // text belongs to that prompt; a second end would create a prompt-less turn.
    }

    [Test]
    public async Task C519_Partial_prompt_requires_complete_receipt()
    {
        await using var brokerLease = await SharedBrokerAsync();
        var broker = brokerLease.Container;
        await using var w = await UnifiedOutboundTransport.CreateAsync(broker);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await ReceiveSourceAsync(w, "main", false, new HandoffFault("partial-prompt"), deadline.Token);
        await w.H.Dispatcher.OnTurnEndAsync(w.H.SessionId, deadline.Token);
        await w.H.DrainOutboundAsync();
        await w.AssertReceiptAsync();
        await w.RecoverAsync();
        await w.AssertReceiptAsync();
    }

    [Test]
    public async Task C519_Enabled_loss_notice_reaches_adapter()
    {
        await using var brokerLease = await SharedBrokerAsync();
        var broker = brokerLease.Container;
        await using var w = await UnifiedOutboundTransport.CreateAsync(broker, gatewayStarted: false);
        var source = await w.H.SeedChannelCorrelationAsync("lost complete source prompt", w.Key,
            sentAtUtc: w.H.Now.AddHours(-2));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await w.H.Dispatcher.SweepStaleCorrelationsAsync(deadline.Token);
        await using (var db = w.Db())
        {
            (await db.SessionQueuedMessages.SingleAsync(m => m.Id == source)).ChannelReplySettledAt.ShouldNotBeNull();
            (await db.AgentIncidents.CountAsync(i => i.Kind == AgentIncidentKind.ChannelReplyLost)).ShouldBe(1);
            (await db.Alerts.CountAsync()).ShouldBe(1);
            (await db.ChannelOutboundDeliveries.CountAsync()).ShouldBe(0, "control notices do not become agent obligations");
        }
        await w.StartGatewayAsync();
        await UnifiedOutboundTransport.WaitForAsync(() => w.Slack.SentMessages.Count == 1);
        var notice = w.Slack.SentMessages.ShouldHaveSingleItem();
        notice.Channel.ShouldBe(w.Conversation);
        notice.ThreadTs.ShouldBe(w.Thread);
        notice.Text.ShouldStartWith(ChannelReplyDispatcher.LostReplyNoticePrefix);
        w.Slack.UploadedFiles.ShouldBeEmpty();
        await w.RecoverAsync();
        w.Slack.SentMessages.Count.ShouldBe(1);
    }

    [Test]
    public async Task C519_Size_refusal()
    {
        await using var brokerLease = await SharedBrokerAsync();
        var broker = brokerLease.Container;
        await using var w = await UnifiedOutboundTransport.CreateAsync(broker, maxMessageBytes: 4096);
        await w.SeedCrashSourceAsync("main");
        // Incompressible bytes cross the client cap and reach the broker's smaller topic cap.
        var bytes = new byte[32 * 1024]; Random.Shared.NextBytes(bytes);
        await File.WriteAllBytesAsync(w.SourcePath, bytes);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await w.H.Dispatcher.OnTurnEndAsync(w.H.SessionId, deadline.Token);
        await w.H.DrainOutboundAsync();
        var failed = (await w.DeliveryAsync("main"))!;
        failed.State.ShouldBe(ChannelOutboundDeliveryState.Failed);
        failed.FailureReason.ShouldContain("Broker size limit definitely refused");
        failed.PublicationAttempts.ShouldBe(1); failed.PublishedAt.ShouldBeNull();
        await using (var db = w.Db())
        {
            (await db.AgentIncidents.CountAsync(i => i.Kind == AgentIncidentKind.ChannelReplyLost)).ShouldBe(1);
            (await db.Alerts.CountAsync()).ShouldBe(1);
        }
        await w.RecoverAsync();
        (await w.DeliveryAsync("main"))!.PublicationAttempts.ShouldBe(1);
        w.Slack.SentMessages.ShouldBeEmpty();
        // A distinct valid obligation on the same topic proves consumer eligibility and lane release.
        await File.WriteAllBytesAsync(w.SourcePath, w.OriginalBytes);
        await w.H.SeedChannelCorrelationAsync("valid companion prompt", w.Key);
        await w.H.InsertTurnAsync("valid companion prompt", w.Answer + "\n[[attach: " + w.SourcePath + "]]");
        await w.H.Dispatcher.OnTurnEndAsync(w.H.SessionId, deadline.Token); await w.H.DrainOutboundAsync();
        await w.AssertReceiptAsync();
    }

    private sealed class HandoffFault(string cut) : SaveChangesInterceptor
    {
        public string Cut => cut;
        public bool Armed { get; set; }
        public int Fired { get; private set; }
        public int ConfirmationWitnesses { get; private set; }
        public Func<SessionQueuedMessage, Task>? BeforeConfirmFailure { get; set; }
        public void Fire() { Armed = false; Fired++; }
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Armed) return result;
            var queue = eventData.Context!.ChangeTracker.Entries<SessionQueuedMessage>().ToList();
            if (cut == "confirm-save" && queue.FirstOrDefault(e => e.State == EntityState.Modified
                && e.Entity.DeliveryVerdict is DeliveryVerdict.Delivered or DeliveryVerdict.LateConfirmed) is { } confirmed)
            {
                await BeforeConfirmFailure!(confirmed.Entity);
                ConfirmationWitnesses++;
                Fire();
                throw new IOException("Injected complete-receipt confirmation save refusal");
            }
            if (cut == "queue-insert" && queue.Any(e => e.State == EntityState.Added))
            { Fire(); throw new IOException("Injected " + cut); }
            return result;
        }
    }

    private sealed class RefusalSaveFault(HandoffFault fault) : DbCommandInterceptor
    {
        public string? CommandText { get; private set; }
        public int? StateParameter { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!fault.Armed || fault.Cut != "refusal-save"
                || !command.CommandText.StartsWith("UPDATE \"ChannelOutboundDeliveries\"", StringComparison.Ordinal)
                || !new[] { "State", "FailureReason", "NextAttemptAt", "Version" }
                    .All(column => command.CommandText.Contains("\"" + column + "\" =", StringComparison.Ordinal)))
                return ValueTask.FromResult(result);

            var state = Regex.Match(command.CommandText, "\"State\" = (@[A-Za-z0-9_]+)");
            if (!state.Success) return ValueTask.FromResult(result);
            var parameter = command.Parameters.Cast<DbParameter>().Single(p =>
                p.ParameterName.TrimStart('@') == state.Groups[1].Value.TrimStart('@'));
            if (Convert.ToInt32(parameter.Value) != (int)ChannelOutboundDeliveryState.Ready)
                return ValueTask.FromResult(result);

            CommandText = command.CommandText;
            StateParameter = Convert.ToInt32(parameter.Value);
            fault.Fire();
            throw new IOException("Injected ExecuteUpdateAsync refusal-save failure");
        }
    }

    private sealed class CommittedQueueFault(HandoffFault fault) : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (fault.Armed && fault.Cut == "queue-committed" && eventData.Context!.ChangeTracker.Entries<SessionQueuedMessage>().Any())
            { fault.Fire(); throw new IOException("Injected committed queue handoff"); }
            return Task.CompletedTask;
        }
    }

    [Test]
    [Arguments(false, "conversion-task-committed"), Arguments(true, "conversion-task-committed")]
    [Arguments(false, "conversion-dispatched"), Arguments(true, "conversion-dispatched")]
    [Arguments(false, "enqueue-refused"), Arguments(true, "enqueue-refused")]
    [Arguments(false, "result-committed"), Arguments(true, "result-committed")]
    public async Task C519_Converter_handoff(bool busy, string cut)
    {
        await using var brokerLease = await SharedBrokerAsync();
        var broker = brokerLease.Container;
        {
            var worker = new FakeAgentProtocolAdapter { DialogGuardEnabled = true, ClaudeComposerChrome = true };
            if (busy) worker.ReadyHold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var workerEvents = new WorkerTurnBus();
            var delegation = new DelegationSettings { MaxConcurrentTasks = 16 };
            // Probe children: conversion-task-committed's, the dispatch probe's, before-conversion-claim's and the first
            // recovery's.
            await using var w = await UnifiedOutboundTransport.CreateAsync(broker,
                warmProbes: 2 + (cut is "conversion-dispatched" or "enqueue-refused" ? 1 : 0) + (cut == "result-committed" ? 1 : 0),
                postEvidenceSettleMs: 0,
                configure: services =>
            {
                services.AddSingleton(Options.Create(delegation));
                services.AddSingleton<IEventBus>(workerEvents);
                services.AddSingleton<IAgentProtocolAdapterFactory>(new WorkerFactory(worker));
                services.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
                services.AddSingleton<DelegationWorkspaceResolver>();
                services.AddDelegationWorktreeGraph();
                services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
                services.AddScoped<AgentTaskService>();
                services.AddPhase9DispatcherStore();
                services.AddScoped<AgentTaskDispatcher>();
                services.AddSingleton<IOptionsMonitor<AgentRegistrySettings>>(
                    new BridgeQueueHarness.OptionsMonitorStub<AgentRegistrySettings>(new AgentRegistrySettings
                    {
                        DefaultDefinition = "claude",
                        Definitions = { ["claude"] = new AgentDefinition
                            { Kind = "ClaudeCode", Exe = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh" } },
                    }));
            });
            await w.H.Adapter.EnableClaudeDialogObservationAsync(w.Schema.ConnectionString, w.H.SessionId);
            w.H.Runtime.SetTestAcceptedStartedAt(w.H.SessionId, w.H.Adapter.AcceptedStartedAt!.Value);
            workerEvents.OnStarted = async () =>
            {
                var session = worker.StartedSessionId!.Value;
                await worker.EnableClaudeDialogObservationAsync(w.Schema.ConnectionString, session);
                w.H.Runtime.SetTestAcceptedStartedAt(session, worker.AcceptedStartedAt!.Value);
                if (busy)
                    await StoreAwareTranscript.WriteAsync(w.H.Provider, session, () => BridgeQueueHarness.InsertEntryAsync(
                        session, TranscriptKinds.UserPrompt, "converter is already working after its interrupted launch",
                        connectionString: w.Schema.ConnectionString, createdAtUtc: w.H.Now));
            };
            delegation.AllowedRoots = [w.H.TempRoot];
            var workerRoot = Directory.CreateDirectory(Path.Combine(w.H.TempRoot, "converter")).FullName;
            await File.WriteAllTextAsync(Path.Combine(workerRoot, "convert.md"), "Preserve every source; emit the exact converted receipt.");
            w.ConverterId = Guid.NewGuid();
            await using (var db = w.Db())
            {
                var agent = await db.Agents.Include(a => a.Board).SingleAsync(a => a.Id == w.H.AgentId);
                w.ProjectId = agent.Board!.ProjectId;
                db.Agents.Add(new Agent { Id = w.ConverterId, BoardId = agent.BoardId, Name = "converter",
                    Slug = "converter-" + w.ConverterId.ToString("N"), Kind = AgentKind.ClaudeCode,
                    WorkingDirectory = workerRoot, AlwaysOn = false });
                await db.SaveChangesAsync();
                await db.ChatChannels.Where(c => c.Id == w.ChannelId)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.OutboundAgentProfile, "crash-pdf"));
            }
            w.H.Provider.GetRequiredService<IOptions<ChannelOutboundSettings>>().Value.Profiles["crash-pdf"] = new()
            {
                ProjectId = w.ProjectId, AgentId = w.ConverterId, PromptFile = "convert.md",
                Trigger = ChannelOutboundTrigger.EveryAgentReply, TimeoutSeconds = 300,
            };
            worker.RegisterOnStart = w.H.Runtime;
            Guid? deliveryTraceId = null;
            long? workerPreSubmitBoundary = null;
            async Task TraceAsync(string step, string? submitted = null)
            {
                await using var traceDb = w.Db();
                var tasks = await traceDb.AgentTasks.AsNoTracking()
                    .Where(t => t.OutboundDeliveryId == deliveryTraceId)
                    .Select(t => new { t.Id, t.Status, t.Attempt, t.AgentSessionId }).ToListAsync();
                var taskIds = tasks.Select(t => t.Id).ToArray();
                var queue = await traceDb.SessionQueuedMessages.AsNoTracking()
                    .Where(m => taskIds.Contains(m.ExecutionTaskId ?? Guid.Empty))
                    .Select(m => new { m.Id, m.Body, m.Status, m.LastDeliveryBaselineSequence, m.LastDeliveryGeneration, m.DeliveryVerdict }).ToListAsync();
                var sessions = tasks.Select(t => t.AgentSessionId).ToArray();
                var prompts = await traceDb.TranscriptEntries.AsNoTracking()
                    .Where(t => sessions.Contains(t.AgentSessionId) && t.Kind == TranscriptKinds.UserPrompt)
                    .Select(t => new { t.AgentSessionId, t.Sequence, t.Text }).ToListAsync();
                Console.WriteLine("C1565_IDENTITY " + JsonSerializer.Serialize(new
                    { busy, cut, step, submitted, workerPreSubmitBoundary, tasks, queue, prompts }));
            }
            worker.OnSubmitted = async submitted =>
            {
                var session = worker.StartedSessionId!.Value;
                // Capture the recipient's transcript before the first submission, independently
                // of queue bookkeeping (an initially empty transcript has no queue baseline).
                await using var beforeSubmit = w.Db();
                workerPreSubmitBoundary ??= await beforeSubmit.TranscriptEntries
                    .Where(t => t.AgentSessionId == session)
                    .MaxAsync(t => (long?)t.Sequence) ?? 0;
                await TraceAsync("before-submit", submitted);
                await StoreAwareTranscript.WriteAsync(w.H.Provider, session, async () =>
                {
                    await BridgeQueueHarness.InsertEntryAsync(session, TranscriptKinds.UserPrompt, submitted,
                        timestamp: w.H.Now, connectionString: w.Schema.ConnectionString, createdAtUtc: w.H.Now);
                    await BridgeQueueHarness.InsertEntryAsync(session, TranscriptKinds.TurnEnd, stopReason: "end_turn",
                        connectionString: w.Schema.ConnectionString, createdAtUtc: w.H.Now);
                });
            };
            using var scenario = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            await ReceiveSourceAsync(w, "main", false, new HandoffFault("none"), scenario.Token);
            // The source prompt is setup here. Use the default for the actual converter handoff
            // on the idle representative of each cut.
            if (!busy)
                w.H.Provider.GetRequiredService<IOptions<SupervisionSettings>>().Value.DeliveryVerification
                    .PostEvidenceSettleMs = new DeliveryVerificationSettings().PostEvidenceSettleMs;
            await w.H.Dispatcher.OnTurnEndAsync(w.H.SessionId, scenario.Token);
            await w.H.TickOutboundAsync();
            var delivery = (await w.DeliveryAsync("main"))!;
            deliveryTraceId = delivery.Id;
            delivery.State.ShouldBe(ChannelOutboundDeliveryState.Pending);
            await using (var child = await w.StartProbeAsync("conversion-task-committed", deliveryId: delivery.Id))
            {
                await child.ReachAsync("conversion-task-committed");
                await child.KillAsync();
            }
            Guid taskId;
            await using (var db = w.Db())
            {
                var task = await db.AgentTasks.SingleAsync(t => t.OutboundDeliveryId == delivery.Id);
                taskId = task.Id; task.Status.ShouldBe(AgentTaskStatus.Queued);
                // Exercise Windows newlines on every host, while retaining the exact receipt oracle.
                task.Title += "\r\nconverter receipt identity";
                await db.SaveChangesAsync(scenario.Token);
            }
            await TraceAsync("task-committed");
            if (cut is "conversion-dispatched" or "enqueue-refused")
            {
                await using var child = await w.StartProbeAsync(cut == "conversion-dispatched" ? cut : null,
                    mode: "dispatch", deliveryId: delivery.Id);
                if (cut == "conversion-dispatched") { await child.ReachAsync(cut); await child.KillAsync(); }
                else { await child.CompleteAsync(); await child.AssertMarkerAsync("enqueue-refused"); }
                await using var db = w.Db();
                var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
                task.Status.ShouldBe(AgentTaskStatus.Dispatched); task.AgentSessionId.ShouldNotBeNull();
                // This is the real interrupted-launch recovery entry used by reconciliation.
                w.H.Provider.GetRequiredService<AgentSessionLaunchQueue>().ResumeInterrupted(task.AgentSessionId.Value, w.ConverterId);
            }
            else
            {
                await using var scope = w.H.Provider.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().TickAsync(scenario.Token);
            }
            await TraceAsync("dispatch-or-resume-enqueued");
            if (busy)
            {
                await UnifiedOutboundTransport.WaitForAsync(() => worker.StartedSessionId is not null);
                worker.ReadyHold!.SetResult(true);
            }
            await w.H.Provider.GetRequiredService<AgentSessionLaunchQueue>().WaitForIdleAsync(TimeSpan.FromSeconds(30), scenario.Token);
            Guid workerSession;
            AgentTask dispatchedTask;
            await using (var db = w.Db())
            {
                var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
                task.AgentSessionId.ShouldNotBeNull(); workerSession = task.AgentSessionId.Value; dispatchedTask = task;
                (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == workerSession)).Status.ShouldBe(SessionStatus.Running);
            }
            if (busy)
            {
                worker.SubmittedBodies.ShouldBeEmpty("a busy converter cannot receive the brief yet");
                await using var db = w.Db();
                var queued = (await db.SessionQueuedMessages.Where(m => m.AgentSessionId == workerSession
                    && m.ExecutionTaskId == taskId).ToListAsync()).ShouldHaveSingleItem();
                queued.Status.ShouldBe(QueuedMessageStatus.Pending);
                queued.DeliveryAttempts.ShouldBe(0);
                await StoreAwareTranscript.WriteAsync(w.H.Provider, workerSession, () => BridgeQueueHarness.InsertEntryAsync(
                    workerSession, TranscriptKinds.TurnEnd, stopReason: "end_turn",
                    connectionString: w.Schema.ConnectionString, createdAtUtc: w.H.Now));
            }
            await TraceAsync("launch-idle");
            await w.H.Queue.FlushSessionAsync(workerSession, scenario.Token);
            await TraceAsync("flushed");
            await using (var db = w.Db())
            {
                var brief = (await db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == workerSession
                    && m.Origin == QueuedMessageOrigin.Delegation && m.ExecutionTaskId == taskId).ToListAsync()).ShouldHaveSingleItem();
                brief.Status.ShouldBe(QueuedMessageStatus.Sent);
                var spillPath = Path.Combine(dispatchedTask.WorkingDirectory, ".antiphon",
                    $"task-{DelegationReportFormatter.Short(taskId)}-brief.md");
                var spilledBrief = await File.ReadAllTextAsync(spillPath, scenario.Token);
                brief.Body.ShouldBe(DelegationReportFormatter.BuildBriefPointer(dispatchedTask, delegation,
                    spillPath, spilledBrief.Length, dispatchedTask.AgentKind));
                brief.Body.ShouldContain(DelegationReportFormatter.TaskMarker(taskId));
                brief.Body.ShouldContain(spillPath);
                spilledBrief.ShouldContain(dispatchedTask.Goal);
                spilledBrief.ShouldContain(delivery.Id.ToString("D"));
                spilledBrief.ShouldContain("request.json");
                workerPreSubmitBoundary.ShouldNotBeNull();
                (await db.TranscriptEntries.CountAsync(t => t.AgentSessionId == workerSession
                    && t.Kind == TranscriptKinds.UserPrompt && t.Text == brief.Body
                    && t.Sequence > workerPreSubmitBoundary.Value)).ShouldBe(1);
                (await db.AgentTasks.CountAsync(t => t.OutboundDeliveryId == delivery.Id)).ShouldBe(1);
            }
            var prepared = (await w.DeliveryAsync("main"))!;
            var output = Path.Combine(Path.GetDirectoryName(prepared.InputPath)!, "output");
            var convertedText = w.Answer + " converted by the linked worker";
            await File.WriteAllTextAsync(Path.Combine(output, "manifest.json"), JsonSerializer.Serialize(new
                { version = 1, deliveryId = delivery.Id, disposition = "converted", replacementText = convertedText, files = Array.Empty<object>() }));
            await OutboundConversionScenarios.SettleExistingConversionTaskAsync(w.Schema.ConnectionString, taskId, workerSession);
            if (cut == "result-committed")
            {
                await using var child = await w.StartProbeAsync("before-conversion-claim", offset: 120, deliveryId: delivery.Id);
                await child.ReachAsync("before-conversion-claim");
                await using var db = w.Db();
                (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId)).Status.ShouldBe(AgentTaskStatus.Succeeded);
                (await w.DeliveryAsync("main"))!.State.ShouldBe(ChannelOutboundDeliveryState.Converting);
                await child.KillAsync();
            }
            // After the children's deaths, the first recovery is a fresh child; the repeat runs in process.
            await w.ChildRecoverAsync();
            await w.AssertReceiptAsync(expectedText: convertedText);
            var published = (await w.DeliveryAsync("main"))!;
            published.ConversionTaskId.ShouldBe(taskId);
            published.ConversionOutcome.ShouldBe("Converted");
            published.State.ShouldBe(ChannelOutboundDeliveryState.Published);
            published.PublicationAttempts.ShouldBe(1);
            await w.RecoverAsync(); await w.AssertReceiptAsync(expectedText: convertedText);
        }
    }

    private sealed class WorkerFactory(FakeAgentProtocolAdapter worker) : IAgentProtocolAdapterFactory
    {
        public IAgentProtocolAdapter Create(AgentKind kind) => worker;
    }

    private sealed class WorkerTurnBus : IEventBus
    {
        public Func<Task>? OnStarted { get; set; }
        public Task PublishToGroupAsync(string group, string eventName, object payload, CancellationToken ct = default) =>
            eventName == "SessionStarted" && OnStarted is not null ? OnStarted() : Task.CompletedTask;
        public Task PublishToAllAsync(string eventName, object payload, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class RefusalProducer : IAntiphonMessagingProducer
    {
        public IAntiphonMessagingProducer Inner { get; set; } = null!;
        public bool RefuseNext { get; set; }
        public int Refusals { get; private set; }
        public Task SendAsync(ChannelReply reply, CancellationToken cancellationToken = default)
        {
            if (RefuseNext)
            {
                RefuseNext = false; Refusals++;
                throw new MessagingQueueFullException("Queue full");
            }
            return Inner.SendAsync(reply, cancellationToken);
        }
    }
}
