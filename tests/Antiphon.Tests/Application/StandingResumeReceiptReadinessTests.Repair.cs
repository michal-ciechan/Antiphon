using System.Net.WebSockets;
using System.Text;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class StandingResumeReceiptReadinessTests
{
    [Test]
    public async Task Replacement_page_replay_proves_the_rebased_uuidless_rows_after_a_lost_commit_ack()
    {
        var commit = new CommitControl();
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = schema.ConnectionString,
            ConfigureDbContext = options => options.AddInterceptors(commit)
        });
        var generation = await OwnAsync(h);
        var stream = "original";
        SessionRunnerTranscriptEvent Prompt(long sequence, string body, string? uuid = null) =>
            new(h.SessionId, sequence, TranscriptKinds.UserPrompt, uuid, null,
                new DateTimeOffset(generation), "user", body, null, null, null, null, null);
        var original = new[] { Prompt(1, "older prompt"), Prompt(2, "older UUID prompt", "old-uuid") };
        var replacement = new[] { Prompt(1, "replacement prompt 1"), Prompt(2, "replacement prompt 2"),
            Prompt(3, "replacement UUID prompt", "new-uuid") };
        var visible = original;
        h.Runner.ReceiptTranscriptPull = (id, since, knownStream, _) =>
        {
            var start = knownStream == stream ? since : 0;
            return Task.FromResult(new SessionRunnerTranscriptDto(id,
                visible.Where(e => e.Sequence > start).ToArray(), visible.Length,
                AcceptedStartedAt: generation, Readiness: new("Ready", "binding", 100, 100),
                Stream: stream, PageStart: start));
        };
        Task<ReceiptReadinessObservation> Observe() =>
            h.Runtime.ObserveReceiptReadinessAsync(h.SessionId, generation, h.AgentId, default);

        (await Observe()).Status.ShouldBe(ReceiptReadinessStatus.Ready);
        stream = "replacement";
        visible = replacement;
        commit.LoseAcknowledgement = true;
        (await Observe()).Status.ShouldBe(ReceiptReadinessStatus.Unknown);
        commit.LoseAcknowledgement = false;

        (await Observe()).Status.ShouldBe(ReceiptReadinessStatus.Ready,
            "the lost acknowledgment left the replacement rows durably committed beyond the old sequences");
        await using var db = h.CreateObserverContext();
        (await db.TranscriptEntries.Where(t => t.AgentSessionId == h.SessionId)
            .OrderBy(t => t.Sequence).Select(t => t.Text).ToListAsync())
            .ShouldBe(original.Concat(replacement).Select(e => e.Text).ToArray());
    }

    [Test]
    public async Task Post_submit_refusal_holds_the_queue_when_the_reader_recovers_before_reenter()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var time = new ScaledTimeProvider(1);
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = schema.ConnectionString, TimeProvider = time,
            ConfigureDeliveryVerification = v =>
            {
                v.TranscriptConfirmTimeoutSeconds = 10;
                v.ReEnterIntervalSeconds = 7;
                v.PostFailureConfirmGraceSeconds = 0;
            }
        });
        var generation = await OwnAsync(h);
        var noteId = await EnqueueNoteAsync(h, generation);
        DateTimeOffset? submitted = null;
        DateTimeOffset? recovered = null;
        var refused = false;
        h.Adapter.OnSubmitted = _ => { submitted ??= time.GetUtcNow(); return Task.CompletedTask; };
        h.Runner.ReceiptTranscriptPull = (id, _, _, _) =>
        {
            if (submitted is not null && !refused)
            {
                refused = true;
                return Task.FromResult(new SessionRunnerTranscriptDto(id, [], 0, PageRefusal: TranscriptPage.TooLarge));
            }
            if (refused)
                recovered ??= time.GetUtcNow();
            return Task.FromResult(new SessionRunnerTranscriptDto(id, [], 0,
                AcceptedStartedAt: generation, Readiness: new("Ready", "binding", 100, 100),
                Stream: "submit", PageStart: 0));
        };

        await h.Queue.FlushSessionAsync(h.SessionId, default);

        recovered.ShouldNotBeNull("the first refusal's backoff must expire during confirmation");
        (recovered - submitted)!.Value.ShouldBeLessThan(TimeSpan.FromSeconds(7));
        h.Adapter.Inputs.Count(input => input == "\r").ShouldBe(1, "a healthy reader cannot clear the durable hold");
        var note = await RowAsync(h, noteId);
        note.DeliveryAttempts.ShouldBe(1);
        note.DeliveryVerdictAt.ShouldBeNull();
        await using var db = h.CreateObserverContext();
        (await db.AgentIncidents.CountAsync(i => i.SessionId == h.SessionId
            && i.FailureReason == "resume-receipt-unavailable")).ShouldBe(1);
    }

    [Test]
    public async Task Backward_clock_step_keeps_attention_and_retention_on_the_exact_resume_note()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = schema.ConnectionString, TimeProvider = time
        });
        var generation = await OwnAsync(h);
        var oldNote = await EnqueueNoteAsync(h, generation);
        h.Runner.ReceiptTranscriptPull = (id, _, _, _) =>
            Task.FromResult(new SessionRunnerTranscriptDto(id, [], 0, PageRefusal: TranscriptPage.TooLarge));
        await h.Queue.FlushSessionAsync(h.SessionId, default);

        generation = SessionGeneration.Next(generation, h.Now);
        await using var db = h.CreateObserverContext();
        await db.AgentSessions.Where(s => s.Id == h.SessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.StartedAt, generation));
        time.AdjustTime(time.GetUtcNow().AddDays(-2));
        var note = await EnqueueNoteAsync(h, generation);
        (await RowAsync(h, note)).CreatedAt.ShouldBeLessThan(generation);
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        var incident = (await db.AgentIncidents.Where(i => i.SessionId == h.SessionId
            && i.FailureReason == "resume-receipt-unavailable").ToListAsync())
            .SingleOrDefault(i => i.Message.Contains(note.ToString("D")));
        incident.ShouldNotBeNull("an old incident cannot consume the current note's refusal");

        var discoveryClosed = h.Now;
        await db.SessionQueuedMessages.Where(m => m.Id == note).ExecuteUpdateAsync(u => u
            .SetProperty(m => m.Status, QueuedMessageStatus.Sent)
            .SetProperty(m => m.SentAt, discoveryClosed)
            .SetProperty(m => m.ChannelReplyDiscoveryClosedAt, discoveryClosed));
        time.Advance(TimeSpan.FromDays(45));
        await using (var scope = h.Provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AgentSupervisorService>().PruneIncidentsAsync(default);
        var audit = Options.Create(new AuditSettings());
        var retention = new DataRetentionService(db, Options.Create(new RetentionSettings()), audit, time,
            NullLogger<DataRetentionService>.Instance, new AuditService(db, audit),
            h.Provider.GetRequiredService<SessionStateStore>());
        await retention.PruneQueuedMessagesAsync(default);

        (await db.SessionQueuedMessages.AnyAsync(m => m.Id == note)).ShouldBeTrue();
        (await db.AgentIncidents.Where(i => i.SessionId == h.SessionId
            && i.FailureReason == "resume-receipt-unavailable").Select(i => i.Id).ToListAsync())
            .ShouldBe([incident.Id]);
        var attention = new AttentionService(db, h.Runner, Options.Create(new SupervisionSettings()),
            Options.Create(new DelegationSettings()), time, NullLogger<AttentionService>.Instance);
        var items = (await attention.GetAsync(default, includeProgressProbe: false)).Items;
        items.ShouldContain(i => i.Evidence.Contains(note.ToString("D")));
        items.ShouldNotContain(i => i.Evidence.Contains(oldNote.ToString("D")));
    }

    [Test]
    public async Task Expired_legacy_reply_is_drained_before_decoding_and_health_still_works()
    {
        await using var host = await PhoneHomeTestHost.StartAsync();
        await using var peer = await host.ConnectPeerAsync();
        var connection = await host.WaitLiveAsync();
        host.Directory.MarkRecovered(connection);
        peer.SilentFor(PhoneHomeOperation.Transcript);
        using var cancel = new CancellationTokenSource();
        var pending = connection.RequestReceiptTranscriptAsync(new { sessionId = Guid.NewGuid() }, cancel.Token);
        var request = await peer.WaitForAsync(PhoneHomeOperation.Transcript);
        cancel.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(async () => await pending);

        // A valid JSON trailer with a type mismatch makes generic frame decoding observable.
        // The expired body should be drained without inspecting either payload or trailer.
        using var delivery = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var prefix = Encoding.UTF8.GetBytes(
            $"{{\"kind\":{(int)PhoneHomeFrameKind.Result},\"epoch\":{request.Epoch},\"requestId\":\"{request.RequestId:D}\","
            + $"\"operation\":{(int)PhoneHomeOperation.Transcript},\"payload\":{{\"text\":\"");
        await peer.Socket.SendAsync(prefix.AsMemory(), WebSocketMessageType.Text, false, delivery.Token);
        var chunk = Encoding.UTF8.GetBytes(new string('x', 64 * 1024));
        for (var i = 0; i < 80; i++)
            await peer.Socket.SendAsync(chunk.AsMemory(), WebSocketMessageType.Text, false, delivery.Token);
        await peer.Socket.SendAsync("\"},\"statusCode\":\"decode canary\"}"u8.ToArray().AsMemory(),
            WebSocketMessageType.Text, true, delivery.Token);

        (await connection.RequestAsync(PhoneHomeOperation.Health, null, delivery.Token))
            .Kind.ShouldBe(PhoneHomeFrameKind.Result);
    }
}
