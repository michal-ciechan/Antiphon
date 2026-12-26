using Antiphon.Server.Infrastructure.Data;
using System.Net;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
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
    public async Task C2748_equal_titles_across_receipt_pages_match_the_full_snapshot()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = schema.ConnectionString,
            ConfigureServices = ConfigureReceiptRuntime(clock: new FakeTimeProvider())
        });
        var generation = await OwnAsync(h);
        SessionRunnerTranscriptEvent Title(long sequence) => new(h.SessionId, sequence, TranscriptKinds.TurnTitle,
            null, null, null, null, "again", null, null, null, null, null);
        h.Runner.ReceiptTranscriptPull = (id, since, _, _) => Task.FromResult(new SessionRunnerTranscriptDto(
            id, [Title(since + 1)], 2, AcceptedStartedAt: generation, Readiness: new("Ready", "binding", 100, 100),
            Stream: "titles", PageStart: since));

        AssertReady(await h.Runtime.ObserveReceiptReadinessAsync(h.SessionId, generation, h.AgentId, default));
        await using var db = h.CreateObserverContext();
        (await db.TranscriptEntries.CountAsync(t => t.AgentSessionId == h.SessionId && t.Kind == TranscriptKinds.TurnTitle))
            .ShouldBe(2);
        (await h.Runtime.PersistTranscriptAsync(h.SessionId, [Title(11), Title(12)])).LastStoredSeq.ShouldBeNull();
    }

    [Test]
    public async Task Failed_page_save_replays_past_committed_rows_before_becoming_ready()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var commit = new CommitControl();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = schema.ConnectionString,
            ConfigureServices = ConfigureReceiptRuntime(),
            ConfigureDbContext = options => options.AddInterceptors(commit)
        });
        var generation = await OwnAsync(h);
        var requests = new List<long>();
        var visibleLength = 1;
        h.Runner.ReceiptTranscriptPull = (id, since, stream, _) =>
        {
            requests.Add(since);
            var next = since + 1;
            SessionRunnerTranscriptEvent[] entries = next > visibleLength ? [] :
                [new(id, next, TranscriptKinds.AssistantText, $"replay-{next}", null,
                    new DateTimeOffset(generation), "assistant", "history", null, null, null, null, null)];
            return Task.FromResult(new SessionRunnerTranscriptDto(id, entries, visibleLength,
                AcceptedStartedAt: generation, Readiness: new("Ready", "binding", visibleLength * 100, visibleLength * 100),
                Stream: "replay-stream", PageStart: since));
        };
        Task<ReceiptReadinessObservation> Observe() =>
            h.Runtime.ObserveReceiptReadinessAsync(h.SessionId, generation, h.AgentId, default);

        AssertReady(await Observe());
        visibleLength = 2;
        commit.Fail = true;
        (await Observe()).Status.ShouldBe(ReceiptReadinessStatus.Unknown);
        commit.Hits.ShouldBe(1);
        requests.ShouldBe([0L, 1L]);

        // The reload after the failed commit discarded the cursor. A temporarily short
        // page-zero replay cannot prove that the second page was saved.
        commit.Fail = false;
        visibleLength = 1;
        requests.Clear();
        var shortReplay = await Observe();
        shortReplay.Status.ShouldBe(ReceiptReadinessStatus.Unknown);
        shortReplay.AttentionRequired.ShouldBeTrue();
        await using (var db = h.CreateObserverContext())
            (await db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == h.SessionId
                && t.Uuid == "replay-2")).ShouldBeFalse();

        visibleLength = 2;
        requests.Clear();
        var recovered = await Observe();
        requests.ShouldContain(1L, "the failed page is retried despite the earlier duplicate");
        AssertReady(recovered);
        await using var verify = h.CreateObserverContext();
        (await verify.TranscriptEntries.Where(t => t.AgentSessionId == h.SessionId
            && t.Uuid != null && t.Uuid.StartsWith("replay-")).OrderBy(t => t.Sequence)
            .Select(t => t.Uuid).ToListAsync()).ShouldBe(["replay-1", "replay-2"]);

        visibleLength = 3;
        commit.LoseAcknowledgement = true;
        (await Observe()).Status.ShouldBe(ReceiptReadinessStatus.Unknown, "the failed acknowledgement is uncertain");
        (await verify.TranscriptEntries.AnyAsync(t => t.AgentSessionId == h.SessionId && t.Uuid == "replay-3"))
            .ShouldBeTrue("the page actually committed before the acknowledgement failed");
        commit.LoseAcknowledgement = false;
        requests.Clear();
        AssertReady(await Observe(),
            "the all-duplicate replay proves that the failed page is fully present");
        requests.ShouldBe([0L, 1L, 2L]);
    }

    [Test]
    public async Task Hard_receipt_refusals_back_off_and_operator_abandon_releases_the_queue()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var time = new FakeTimeProvider(new DateTimeOffset(SessionGeneration.Normalize(DateTime.UtcNow)));
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = schema.ConnectionString,
            TimeProvider = time,
            QueueClockOptIn = QueueTestClock.WithoutQueueTimers("Step across exact receipt backoff boundaries on an already-sent note.")
        });
        var generation = await OwnAsync(h);
        var noteId = await EnqueueNoteAsync(h, generation);
        await using (var db = h.CreateObserverContext())
        {
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == noteId);
            row.Status = QueuedMessageStatus.Sent;
            row.SentAt = row.LastDeliveryStartedAt = h.Now;
            row.LastDeliveryGeneration = generation;
            row.LastDeliveryBaselineSequence = 0;
            row.DeliveryAttempts = 1;
            await db.SaveChangesAsync();
        }

        var reads = 0;
        var recoveredReader = false;
        h.Runner.ReceiptTranscriptPull = (id, _, _, _) =>
        {
            reads++;
            return Task.FromResult(recoveredReader
                ? new SessionRunnerTranscriptDto(id, [], 0, AcceptedStartedAt: generation,
                    Readiness: new("Ready", "binding", 100, 100), Stream: "recovered", PageStart: 0)
                : new SessionRunnerTranscriptDto(id, [], 0, PageRefusal: TranscriptPage.TooLarge));
        };
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        var expected = 1;
        reads.ShouldBe(expected);
        foreach (var seconds in new[] { 5, 10, 20, 40, 80, 160, 300, 300 })
        {
            time.Advance(TimeSpan.FromSeconds(seconds - 1));
            await h.Queue.FlushSessionAsync(h.SessionId, default);
            reads.ShouldBe(expected, "polling within a backoff must not read the refused page");
            time.Advance(TimeSpan.FromSeconds(1));
            await h.Queue.FlushSessionAsync(h.SessionId, default);
            reads.ShouldBe(++expected, "the original page is retried when the backoff expires");
        }

        var note = await RowAsync(h, noteId);
        note.DeliveryAttempts.ShouldBe(1);
        note.DeliveryVerdict.ShouldBeNull();
        h.Adapter.Inputs.ShouldBeEmpty();
        await using (var db = h.CreateObserverContext())
            (await db.AgentIncidents.CountAsync(i => i.SessionId == h.SessionId
                && i.FailureReason == "resume-receipt-unavailable")).ShouldBe(1);

        recoveredReader = true;
        time.Advance(TimeSpan.FromMinutes(5));
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        reads.ShouldBe(++expected);
        (await RowAsync(h, noteId)).Status.ShouldBe(QueuedMessageStatus.Sent,
            "a healthy reader without the complete UserPrompt does not resolve a hard refusal");
        h.Adapter.Inputs.ShouldBeEmpty();
        time.Advance(TimeSpan.FromDays(45));
        await using (var scope = h.Provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AgentSupervisorService>().PruneIncidentsAsync(default);
        await using (var db = h.CreateObserverContext())
        {
            (await db.AgentIncidents.CountAsync(i => i.SessionId == h.SessionId
                && i.FailureReason == "resume-receipt-unavailable")).ShouldBe(1,
                "incident retention cannot expire an unresolved queue hold");
            // Channel discovery can already be closed while the input receipt is outstanding.
            // Exercise queue retention after that independent protection has ended.
            var discoveryClosedAt = h.Now;
            await db.SessionQueuedMessages.Where(m => m.Id == noteId).ExecuteUpdateAsync(u =>
                u.SetProperty(m => m.ChannelReplyDiscoveryClosedAt, discoveryClosedAt));
            var audit = Options.Create(new AuditSettings());
            var retention = new DataRetentionService(new DataRetentionStore(db, new EfUnitOfWork(db)), new EfUnitOfWork(db), Options.Create(new RetentionSettings()), audit, time,
                NullLogger<DataRetentionService>.Instance, new AuditService(new AuditStore(db), new EfUnitOfWork(db), new EfSetBasedWriter(db), audit),
                h.Provider.GetRequiredService<SessionStateStore>());
            await retention.PruneQueuedMessagesAsync(default);
            (await db.SessionQueuedMessages.AnyAsync(m => m.Id == noteId)).ShouldBeTrue(
                "queue history retention cannot delete the still-unconfirmed Sent attempt");
        }
        await h.Queue.AbandonAsync(h.SessionId, noteId, "Reviewed the blocked receipt", "test operator", default);
        await h.Queue.FlushSessionAsync(h.SessionId, default);
        note = await RowAsync(h, noteId);
        note.Status.ShouldBe(QueuedMessageStatus.Canceled);
        note.DeliveryVerdict.ShouldBeNull();
        reads.ShouldBe(expected, "after the operator decision there is no outstanding receipt read");
    }

    [Test]
    public async Task Inflight_page_cannot_advance_a_cursor_invalidated_by_reconciliation()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = schema.ConnectionString,
            ConfigureServices = ConfigureReceiptRuntime()
        });
        var generation = await OwnAsync(h);
        var entered = Signal();
        var release = Signal();
        var requests = new List<long>();
        h.Runner.ReceiptTranscriptPull = async (id, since, _, ct) =>
        {
            requests.Add(since);
            if (requests.Count == 2)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            var next = since + 1;
            return new(id, [new(id, next, TranscriptKinds.AssistantText, $"frontier-{next}", null,
                new DateTimeOffset(generation), "assistant", "history", null, null, null, null, null)], next,
                AcceptedStartedAt: generation, Readiness: new("Ready", "binding", 100, 100),
                Stream: "frontier-stream", PageStart: since);
        };
        Task<ReceiptReadinessObservation> Observe() =>
            h.Runtime.ObserveReceiptReadinessAsync(h.SessionId, generation, h.AgentId, default);

        AssertReady(await Observe());
        var pending = Observe();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var lease = await h.Provider.GetRequiredService<SessionStateStore>().BeginWriteAsync(h.SessionId, default);
            await lease.ReconcileAsync(reset: true, default);
        }
        finally { release.TrySetResult(); }
        (await pending).Reason.ShouldBe("frontier_changed");
        await using (var db = h.CreateObserverContext())
            (await db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == h.SessionId
                && t.Uuid == "frontier-2")).ShouldBeFalse();
        AssertReady(await Observe());
        requests.ShouldBe([0L, 1L, 0L]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Phone_home_legacy_size_and_inflight_close_raise_attention_and_hold_the_queue(bool disconnect)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var host = await PhoneHomeTestHost.StartAsync();
        await using var peer = await host.ConnectPeerAsync();
        var connection = await host.WaitLiveAsync();
        host.Directory.MarkRecovered(connection);
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = schema.ConnectionString,
            TimeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow),
            QueueClockOptIn = QueueTestClock.WithoutQueueTimers("A refused or disconnected receipt read must hold the note before any input.")
        });
        var generation = await OwnAsync(h);
        var client = new RunnerScopedSessionRunnerClient(host.Directory, host.AllowedRunnerId);
        h.Runner.ReceiptTranscriptPull = client.GetReceiptTranscriptAsync;
        var id = await EnqueueNoteAsync(h, generation);
        peer.Reply = frame =>
        {
            if (frame.Operation != PhoneHomeOperation.Transcript)
                return null;
            if (disconnect)
            {
                peer.Socket.Abort();
                return null;
            }
            var legacy = new RunnerTranscriptDto(h.SessionId,
                [new(h.SessionId, 1, TranscriptKinds.AssistantText, "legacy-row", null,
                    new DateTimeOffset(generation), "assistant", new string('x', 5 * 1024 * 1024),
                    null, null, null, null, null)], 1, AcceptedStartedAt: generation);
            return new PhoneHomeFrame(PhoneHomeFrameKind.Result, frame.Epoch, frame.RequestId, frame.Operation,
                JsonSerializer.SerializeToElement(legacy, PhoneHomeFraming.Json));
        };

        using var decode = RunnerReadJson.Watch();
        await h.Queue.FlushSessionAsync(h.SessionId, default);

        await using (var db = h.CreateObserverContext())
        {
            (await db.AgentIncidents.Where(i => i.SessionId == h.SessionId
                && i.FailureReason == "resume-receipt-unavailable").ToListAsync())
                .ShouldHaveSingleItem("version skew must raise Attention").Message.ShouldContain(TranscriptPage.TooLarge);
            (await db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == h.SessionId && t.Uuid == "legacy-row"))
                .ShouldBeFalse();
        }
        decode.Count.ShouldBe(0, "a refused legacy body must never reach the typed transcript decoder");
        (await RowAsync(h, id)).DeliveryAttempts.ShouldBe(0);
        h.Adapter.Inputs.ShouldBeEmpty();
        peer.RequestCount(PhoneHomeOperation.Transcript).ShouldBe(1);

        if (disconnect)
        {
            await using var replacement = await host.ConnectPeerAsync();
            await h.Queue.FlushSessionAsync(h.SessionId, default);
            replacement.RequestCount(PhoneHomeOperation.Transcript).ShouldBe(0);
        }
        else
        {
            (await connection.RequestAsync(PhoneHomeOperation.Health, null, default))
                .Kind.ShouldBe(PhoneHomeFrameKind.Result, "an over-cap reply must not close the shared socket");
            await h.Queue.FlushSessionAsync(h.SessionId, default);
            peer.RequestCount(PhoneHomeOperation.Transcript).ShouldBe(1);
        }
    }

    [Test]
    public async Task Large_history_receipt_check_reads_only_the_committed_cursor_page()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var peer = new LargeReceiptPeer();
        using var http = new HttpClient(peer);
        var client = new SessionRunnerHttpClient(http, new HttpFactory(peer),
            Options.Create(new SessionRunnerSettings { BaseUrl = "http://runner.invalid" }));
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = schema.ConnectionString,
            ConfigureServices = ConfigureReceiptRuntime(client)
        });
        peer.Session = h.SessionId;
        peer.Generation = await OwnAsync(h);
        Task<ReceiptReadinessObservation> Observe() =>
            h.Runtime.ObserveReceiptReadinessAsync(h.SessionId, peer.Generation, h.AgentId, default);

        AssertReady(await Observe());
        peer.Queries.Clear();
        peer.Bulk = true;

        var second = await Observe();

        peer.Queries.ShouldBe(["?since=1&stream=bound-stream&page=1"]);
        peer.BytesRead.ShouldBeInRange(1, 1024);
        AssertReady(second);
        second.BaselineSequence.ShouldBe(1L);
    }

    [Test]
    public async Task Invalid_cursor_and_oversized_legacy_reply_hold_the_attempt_with_attention()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var peer = new LargeReceiptPeer();
        using var http = new HttpClient(peer);
        var client = new SessionRunnerHttpClient(http, new HttpFactory(peer),
            Options.Create(new SessionRunnerSettings { BaseUrl = "http://runner.invalid" }));
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = schema.ConnectionString,
            ConfigureServices = ConfigureReceiptRuntime(client),
            ConfigureDeliveryVerification = settings => settings.PostFailureConfirmGraceSeconds = 0
        });
        peer.Session = h.SessionId;
        peer.Generation = await OwnAsync(h);
        AssertReady(await h.Runtime.ObserveReceiptReadinessAsync(h.SessionId, peer.Generation, h.AgentId, default));
        var id = await EnqueueNoteAsync(h, peer.Generation);
        var attemptedAt = h.Now;
        await using (var db = h.CreateObserverContext())
        {
            var note = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
            note.Status = QueuedMessageStatus.Sent;
            note.SentAt = note.LastDeliveryStartedAt = attemptedAt;
            note.LastDeliveryGeneration = peer.Generation;
            note.LastDeliveryBaselineSequence = 1;
            note.DeliveryAttempts = 1;
            await db.SaveChangesAsync();
        }
        peer.Queries.Clear();
        peer.Bulk = peer.CursorInvalid = true;

        await h.Queue.HandleDeliveryFailureAsync(h.SessionId, [id], DeliveryVerdict.NoTranscriptRecord,
            default, peer.Generation);

        peer.Queries.ShouldBe(["?since=1&stream=bound-stream&page=1"]);
        peer.BytesRead.ShouldBeLessThan(5 * 1024 * 1024);
        var after = await RowAsync(h, id);
        after.DeliveryAttempts.ShouldBe(1);
        after.LastDeliveryBaselineSequence.ShouldBe(1L);
        after.LastDeliveryGeneration.ShouldBe(peer.Generation);
        after.DeliveryVerdictAt.ShouldBeNull();
        after.DeliveryVerdict.ShouldBe(DeliveryVerdict.NoTranscriptRecord);
        h.Adapter.Inputs.ShouldBeEmpty();
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        await using var verify = h.CreateObserverContext();
        (await verify.AgentSessions.SingleAsync(s => s.Id == h.SessionId)).Status.ShouldBe(SessionStatus.Running);
        (await verify.AgentIncidents.CountAsync(i => i.SessionId == h.SessionId
            && i.FailureReason == "resume-receipt-unavailable")).ShouldBe(1);
    }

    private sealed class LargeReceiptPeer : HttpMessageHandler
    {
        public Guid Session { get; set; }
        public DateTime Generation { get; set; }
        public bool Bulk { get; set; }
        public bool CursorInvalid { get; set; }
        public int BytesRead { get; private set; }
        public List<string> Queries { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = request.RequestUri!.Query;
            Queries.Add(query);
            var cursor = query.Contains("since=1&stream=bound-stream", StringComparison.Ordinal);
            var paged = query.Contains("page=1", StringComparison.Ordinal);
            Stream body;
            if (Bulk && (CursorInvalid || !cursor || !paged))
            {
                // An old runner ignores page=1 and answers a refused cursor with the whole body.
                // The text alone would weigh 128 MiB in the hold. Generate it on demand.
                body = new SyntheticTranscript(
                    Encoding.UTF8.GetBytes(
                        $"{{\"sessionId\":\"{Session}\",\"entries\":[{{\"sessionId\":\"{Session}\",\"sequence\":1,\"kind\":\"AssistantText\",\"text\":\""),
                    Encoding.UTF8.GetBytes(
                        $"\"}}],\"lastSequence\":1,\"stream\":\"new-stream\",\"acceptedStartedAt\":\"{Generation:O}\"}}"),
                    64 * 1024 * 1024);
            }
            else
            {
                RunnerTranscriptEvent[] entries = cursor ? [] :
                    [new(Session, 1, TranscriptKinds.AssistantText, "history", null,
                        new DateTimeOffset(Generation), "assistant", "history", null, null, null, null, null)];
                body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    sessionId = Session, entries, lastSequence = 1, acceptedStartedAt = Generation,
                    stream = paged ? "bound-stream" : null,
                    pageStart = cursor ? 1 : 0,
                    readiness = new RunnerTranscriptReadiness("Ready", "binding", 100, 100)
                }, RunnerContractMapper.Json));
            }

            BytesRead = 0;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new ReceiptCountingStream(body, bytes => BytesRead += bytes))
            });
        }
    }

    private sealed class SyntheticTranscript(byte[] prefix, byte[] suffix, int textLength) : Stream
    {
        private int _position;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int count;
            if (_position < prefix.Length)
            {
                count = Math.Min(buffer.Length, prefix.Length - _position);
                prefix.AsSpan(_position, count).CopyTo(buffer);
            }
            else if (_position < prefix.Length + textLength)
            {
                count = Math.Min(buffer.Length, prefix.Length + textLength - _position);
                buffer[..count].Fill((byte)'x');
            }
            else
            {
                var offset = _position - prefix.Length - textLength;
                count = Math.Min(buffer.Length, suffix.Length - offset);
                suffix.AsSpan(offset, count).CopyTo(buffer);
            }
            _position += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ReceiptCountingStream(Stream inner, Action<int> count) : Stream
    {
        public override int Read(byte[] buffer, int offset, int length)
        {
            var read = inner.Read(buffer, offset, length);
            count(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            count(read);
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
