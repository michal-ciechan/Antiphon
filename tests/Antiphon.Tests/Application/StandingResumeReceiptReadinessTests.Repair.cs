using Antiphon.Server.Infrastructure.Data;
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
    public async Task Upgrade_replay_preserves_the_legacy_prompt_below_the_delivery_floor()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new() { ConnectionString = schema.ConnectionString });
        var generation = await OwnAsync(h);
        var noteId = await EnqueueNoteAsync(h, generation);
        var prompt = new SessionRunnerTranscriptEvent(h.SessionId, 1, TranscriptKinds.UserPrompt, null, null,
            new DateTimeOffset(generation), "user", NoteBody, null, null, null, null, null);
        // The pre-upgrade writer assigned a random ID to this UUID-less row.
        await h.Runtime.ObserveTranscriptAsync(prompt, default);
        await using var db = h.CreateObserverContext();
        var oldRow = await db.TranscriptEntries.AsNoTracking().SingleAsync(t => t.AgentSessionId == h.SessionId);
        oldRow.Id.Version.ShouldBe(4);
        await db.SessionQueuedMessages.Where(m => m.Id == noteId).ExecuteUpdateAsync(u => u
            .SetProperty(m => m.DeliveryAttempts, 1)
            .SetProperty(m => m.LastDeliveryGeneration, generation)
            .SetProperty(m => m.LastDeliveryStartedAt, generation)
            .SetProperty(m => m.LastDeliveryBaselineSequence, oldRow.Sequence));
        h.Runner.ReceiptTranscriptPull = (id, _, _, _) =>
            Task.FromResult(new SessionRunnerTranscriptDto(id, [prompt], 1, AcceptedStartedAt: generation,
                Readiness: new("Behind", "binding", 50, 100), Stream: "upgraded", PageStart: 0));

        await h.Queue.FlushSessionAsync(h.SessionId, default);

        await using var verify = h.CreateObserverContext();
        (await verify.TranscriptEntries.Where(t => t.AgentSessionId == h.SessionId && t.Kind == TranscriptKinds.UserPrompt)
            .Select(t => t.Id).ToListAsync()).ShouldBe([oldRow.Id]);
        var note = await RowAsync(h, noteId);
        note.Status.ShouldBe(QueuedMessageStatus.Pending);
        note.DeliveryVerdictAt.ShouldBeNull();
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    public async Task Same_launch_reader_readoption_after_rollback_delivers_once()
    {
        var commit = new CommitControl();
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = schema.ConnectionString,
            ConfigureServices = ConfigureReceiptRuntime(),
            ConfigureDbContext = options => options.AddInterceptors(commit),
            ConfigureDeliveryVerification = v =>
            {
                v.TranscriptConfirmTimeoutSeconds = 1;
                v.PostFailureConfirmGraceSeconds = 0;
            }
        });
        var generation = await OwnAsync(h);
        var noteId = await EnqueueNoteAsync(h, generation);
        var stream = "reader-a";
        var entries = new List<SessionRunnerTranscriptEvent>
        {
            new(h.SessionId, 1, TranscriptKinds.UserPrompt, null, null,
                new DateTimeOffset(generation), "user", "Earlier prompt in the same file", null, null, null, null, null),
            new(h.SessionId, 2, TranscriptKinds.TurnEnd, "earlier-turn-end", null,
                new DateTimeOffset(generation), "assistant", null, null, null, null, null, null)
        };
        h.Runner.ReceiptTranscriptPull = (id, since, knownStream, _) =>
        {
            var start = knownStream == stream ? since : 0;
            return Task.FromResult(new SessionRunnerTranscriptDto(id, entries.Where(e => e.Sequence > start).ToArray(),
                entries.Count, AcceptedStartedAt: generation, Readiness: new("Ready", stream, 100, 100),
                Stream: stream, PageStart: start));
        };
        h.Adapter.OnSubmitted = body =>
        {
            entries.Add(new(h.SessionId, entries.Count + 1, TranscriptKinds.UserPrompt, "submitted-receipt", null,
                h.Now, "user", body, null, null, null, null, null));
            return Task.CompletedTask;
        };

        commit.Fail = true;
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        commit.Fail = false;
        commit.Hits.ShouldBeGreaterThan(0);
        (await RowAsync(h, noteId)).DeliveryAttempts.ShouldBe(0);
        h.Adapter.Inputs.ShouldBeEmpty();
        await using (var db = h.CreateObserverContext())
            (await db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == h.SessionId)).ShouldBeFalse();

        stream = "reader-b";
        var readopted = await h.Runtime.ObserveReceiptReadinessAsync(h.SessionId, generation, h.AgentId, default);
        readopted.Status.ShouldBe(ReceiptReadinessStatus.Ready, readopted.Reason);
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        await h.Queue.FlushSessionAsync(h.SessionId, default);

        var note = await RowAsync(h, noteId);
        note.DeliveryAttempts.ShouldBe(1);
        note.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        h.Adapter.SubmittedBodies.ShouldBe([NoteBody]);
        h.Adapter.Inputs.Count(input => input == "\r").ShouldBe(1);
        await using var verify = h.CreateObserverContext();
        (await verify.TranscriptEntries.Where(t => t.AgentSessionId == h.SessionId && t.Kind == TranscriptKinds.UserPrompt)
            .OrderBy(t => t.Sequence).Select(t => t.Text).ToListAsync())
            .ShouldBe(entries.Where(e => e.Kind == TranscriptKinds.UserPrompt).Select(e => e.Text));
    }

    [Test]
    public async Task Uuidless_snapshot_replay_after_a_lost_commit_ack_requires_full_catchup()
    {
        var commit = new CommitControl();
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = schema.ConnectionString,
            ConfigureServices = ConfigureReceiptRuntime(),
            ConfigureDbContext = options => options.AddInterceptors(commit)
        });
        var generation = await OwnAsync(h);
        const string stream = "original";
        SessionRunnerTranscriptEvent Prompt(long sequence, string body, string? uuid = null) =>
            new(h.SessionId, sequence, TranscriptKinds.UserPrompt, uuid, null,
                new DateTimeOffset(generation), "user", body, null, null, null, null, null);
        var original = new[] { Prompt(1, "older prompt"), Prompt(2, "older UUID prompt", "old-uuid") };
        var extended = original.Concat([Prompt(3, "new UUID-less prompt"), Prompt(4, "new UUID prompt", "new-uuid")])
            .ToArray();
        var visible = original;
        h.Runner.ReceiptTranscriptPull = (id, since, knownStream, _) =>
        {
            var start = knownStream == stream ? since : 0;
            return Task.FromResult(new SessionRunnerTranscriptDto(id,
                visible.Where(e => e.Sequence > start).ToArray(), visible.Length,
                AcceptedStartedAt: generation, Readiness: new("Ready", "binding", visible.Length * 100, visible.Length * 100),
                Stream: stream, PageStart: start));
        };
        Task<ReceiptReadinessObservation> Observe() =>
            h.Runtime.ObserveReceiptReadinessAsync(h.SessionId, generation, h.AgentId, default);

        await AssertFirstPageReadyAsync(h, generation);
        visible = extended;
        commit.LoseAcknowledgement = true;
        (await Observe()).Status.ShouldBe(ReceiptReadinessStatus.Unknown);
        commit.LoseAcknowledgement = false;

        (await Observe()).Status.ShouldBe(ReceiptReadinessStatus.Ready,
            "the full catch-up covers the rows committed before the lost acknowledgment");
        await h.Runtime.ObserveTranscriptAsync(extended[2], default);
        await using var db = h.CreateObserverContext();
        (await db.TranscriptEntries.Where(t => t.AgentSessionId == h.SessionId)
            .OrderBy(t => t.Sequence).Select(t => t.Text).ToListAsync())
            .ShouldBe(extended.Select(e => e.Text));

        visible = extended.Append(Prompt(5, "never committed")).ToArray();
        commit.Fail = true;
        (await Observe()).Status.ShouldBe(ReceiptReadinessStatus.Unknown);
        commit.Fail = false;
        visible = extended;
        var shortReplay = await Observe();
        shortReplay.Status.ShouldBe(ReceiptReadinessStatus.Unknown,
            "a complete read of a shorter snapshot cannot cover the failed write");
        shortReplay.AttentionRequired.ShouldBeTrue();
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
            ConnectionString = schema.ConnectionString,
            TimeProvider = time,
            QueueClockOptIn = QueueTestClock.WithoutQueueTimers("Move UTC backward while checking refused receipt custody and retention.")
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
#pragma warning disable EXTEXP0004 // FakeTimeProvider.SetUtcNow rejects backward steps.
        time.AdjustTime(time.GetUtcNow().AddDays(-2));
#pragma warning restore EXTEXP0004
        var note = await EnqueueNoteAsync(h, generation);
        (await RowAsync(h, note)).CreatedAt.ShouldBeLessThan(generation);
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        var incident = (await db.AgentIncidents.Where(i => i.SessionId == h.SessionId
            && i.FailureReason == "resume-receipt-unavailable").ToListAsync())
            .SingleOrDefault(i => i.Message.Contains(note.ToString("D")));
        incident.ShouldNotBeNull("an old incident cannot consume the current note's refusal");
        (await db.AgentIncidents.AnyAsync(i => i.Id == oldNote)).ShouldBeTrue("the old refusal is still present");
        var attention = new AttentionService(new AttentionStore(db), h.Runner, Options.Create(new SupervisionSettings()),
            Options.Create(new DelegationSettings()), time, NullLogger<AttentionService>.Instance);
        var beforePrune = (await attention.GetAsync(default, includeProgressProbe: false)).Items;
        beforePrune.ShouldContain(i => i.MessageId == note && i.Evidence.Contains(note.ToString("D")));
        beforePrune.ShouldNotContain(i => i.Evidence.Contains(oldNote.ToString("D")));

        var discoveryClosed = h.Now;
        await db.SessionQueuedMessages.Where(m => m.Id == note).ExecuteUpdateAsync(u => u
            .SetProperty(m => m.Status, QueuedMessageStatus.Sent)
            .SetProperty(m => m.SentAt, discoveryClosed)
            .SetProperty(m => m.ChannelReplyDiscoveryClosedAt, discoveryClosed));
        time.Advance(TimeSpan.FromDays(45));
        await using (var scope = h.Provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AgentSupervisorService>().PruneIncidentsAsync(default);
        var audit = Options.Create(new AuditSettings());
        var retention = new DataRetentionService(new DataRetentionStore(db, new EfUnitOfWork(db)), new EfUnitOfWork(db), Options.Create(new RetentionSettings()), audit, time,
            NullLogger<DataRetentionService>.Instance, new AuditService(new AuditStore(db), new EfUnitOfWork(db), new EfSetBasedWriter(db), audit),
            h.Provider.GetRequiredService<SessionStateStore>());
        await retention.PruneQueuedMessagesAsync(default);

        (await db.SessionQueuedMessages.AnyAsync(m => m.Id == note)).ShouldBeTrue();
        (await db.AgentIncidents.Where(i => i.SessionId == h.SessionId
            && i.FailureReason == "resume-receipt-unavailable").Select(i => i.Id).ToListAsync())
            .ShouldBe([incident.Id]);
        var items = (await attention.GetAsync(default, includeProgressProbe: false)).Items;
        items.ShouldContain(i => i.MessageId == note && i.Evidence.Contains(note.ToString("D")));
        items.ShouldNotContain(i => i.Evidence.Contains(oldNote.ToString("D")));
    }

}
