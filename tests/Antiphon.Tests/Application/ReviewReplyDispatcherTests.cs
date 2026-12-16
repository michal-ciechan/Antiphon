using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0071 S8: an API-error stub must never be posted as a review-thread reply, and must never
/// consume the in-memory correlation. Mirrors ChannelReplyDurabilityTests' S2 guard, on the
/// remaining unguarded fan-out consumer.
/// </summary>
[Category("Unit")]
public class ReviewReplyDispatcherTests
{
    // CARD-0071 (S8 of the usage-limit spec). A turn killed by the API writes its error string as
    // ordinary AssistantText, so before this guard "API Error: 529 Overloaded" was authored as the
    // Agent on the thread — and TakeAllMatching consumed the correlation, flipping the thread to
    // AwaitingHuman on garbage with nothing left to re-answer. The stub turn must post NOTHING and
    // leave the correlation pending for a resumed turn (or, failing that, the TTL eviction).
    [Test]
    public async Task A_turn_killed_by_an_api_error_posts_nothing_and_stays_pending()
    {
        await using var h = new UnitHarness();
        var prompt = h.TrackThread();

        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, prompt);
        await h.InsertApiErrorStubAsync();

        await h.Dispatcher.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        var thread = await h.ReloadThreadAsync();
        thread.Status.ShouldBe(ReviewThreadStatus.AwaitingAgent, "the thread must not flip on garbage");
        thread.Comments.Count.ShouldBe(1, "no ReviewComment is authored from an API-error stub");
        thread.Comments.ShouldAllBe(c => c.Author == ReviewCommentAuthor.Human);
        h.Dispatcher.PendingCount(h.SessionId).ShouldBe(1, "the correlation stays pending for a resumed turn");
    }

    // The spec's decision is to withhold the TURN, not to strip the stub line: a multi-call turn can
    // produce real text before a later API call dies, and posting the fragment would settle the
    // correlation against half an answer.
    [Test]
    public async Task A_mixed_turn_with_real_text_beside_the_stub_is_withheld_whole()
    {
        await using var h = new UnitHarness();
        var prompt = h.TrackThread();

        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, prompt);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.AssistantText, "Looking at the line now.");
        await h.InsertApiErrorStubAsync(
            errorText: "API Error: 529 Overloaded", apiErrorClass: "server_error", apiErrorStatus: 529);

        await h.Dispatcher.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        var thread = await h.ReloadThreadAsync();
        thread.Status.ShouldBe(ReviewThreadStatus.AwaitingAgent);
        thread.Comments.Count.ShouldBe(1, "half an answer would settle the correlation against an interim fragment");
        h.Dispatcher.PendingCount(h.SessionId).ShouldBe(1);
    }

    // Withholding is only useful if the correlation is actually preserved: the genuine answer on a
    // later (resumed) turn must still land on the thread by the same [Review #id] tag match.
    [Test]
    public async Task The_genuine_answer_on_a_later_turn_still_lands()
    {
        await using var h = new UnitHarness();
        var prompt = h.TrackThread();

        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, prompt);
        await h.InsertApiErrorStubAsync();
        await h.Dispatcher.OnTurnEndAsync(h.SessionId, CancellationToken.None);
        h.Dispatcher.PendingCount(h.SessionId).ShouldBe(1);

        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, prompt);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.AssistantText, "The number is correct — source linked.");
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        await h.Dispatcher.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        var thread = await h.ReloadThreadAsync();
        thread.Status.ShouldBe(ReviewThreadStatus.AwaitingHuman);
        thread.Comments.Count.ShouldBe(2);
        thread.Comments[^1].Author.ShouldBe(ReviewCommentAuthor.Agent);
        thread.Comments[^1].Body.ShouldBe("The number is correct — source linked.");
        h.Dispatcher.PendingCount(h.SessionId).ShouldBe(0);
    }

    [Test]
    public async Task A_normal_turn_is_unaffected()
    {
        await using var h = new UnitHarness();
        var prompt = h.TrackThread();

        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, prompt);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.AssistantText, "Checked — the number is correct.");
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        await h.Dispatcher.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        var thread = await h.ReloadThreadAsync();
        thread.Status.ShouldBe(ReviewThreadStatus.AwaitingHuman);
        thread.Comments.Count.ShouldBe(2);
        thread.Comments[^1].Author.ShouldBe(ReviewCommentAuthor.Agent);
        thread.Comments[^1].Body.ShouldBe("Checked — the number is correct.");
        h.Dispatcher.PendingCount(h.SessionId).ShouldBe(0);
    }

    // The fake supplies an already resolved turn window. Boundary selection stays on Postgres.
    private sealed class UnitHarness : IReviewReplyStore, IAsyncDisposable
    {
        private readonly InMemoryRows<SessionQueuedMessage> _queue = new(m => m.Id);
        private readonly InMemoryRows<ReviewThread> _threads = new(t => t.Id);
        private readonly InMemoryRows<ReviewComment> _comments = new(c => c.Id);
        private readonly List<TranscriptEntry> _transcript = [];
        private readonly List<ReviewComment> _added = [];
        private readonly Guid _threadId = Guid.NewGuid();
        private readonly ServiceProvider _provider;
        private ReviewThread? _trackedThread;

        public UnitHarness()
        {
            var database = new InMemoryDatabase();
            database.Table(_queue, m => m.Id);
            database.Table(_threads, t => t.Id);
            database.Table(_comments, c => c.Id);
            _threads.Insert(new ReviewThread { Id = _threadId, Status = ReviewThreadStatus.AwaitingAgent });
            _comments.Insert(new ReviewComment
            {
                Id = Guid.NewGuid(), ThreadId = _threadId, Author = ReviewCommentAuthor.Human,
                Body = "Is this number right?",
            });
            var services = new ServiceCollection();
            services.AddSingleton<IReviewReplyStore>(this);
            services.AddScoped<IUnitOfWork>(_ =>
            {
                var unit = database.OpenUnitOfWork();
                unit.Participate(() =>
                {
                    if (_trackedThread is not null)
                        _threads.Update(_trackedThread);
                    foreach (var comment in _added)
                        _comments.Insert(comment);
                    Discard();
                }, Discard);
                return unit;
            });
            services.AddSingleton<ISetBasedWriter>(new InMemorySetBasedWriter(database));
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<ReviewReplyDispatcher>();
            services.AddLogging();
            _provider = services.BuildServiceProvider();
        }

        public Guid SessionId { get; } = Guid.NewGuid();
        public ReviewReplyDispatcher Dispatcher => _provider.GetRequiredService<ReviewReplyDispatcher>();

        public string TrackThread()
        {
            var prompt = $"{ReviewPromptFormat.EnvelopePrefix(_threadId)} notes/report.md:12\nIs this number right?";
            _queue.Insert(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = SessionId, ReviewThreadId = _threadId,
                Origin = QueuedMessageOrigin.Channel, ConversationKey = $"review:{_threadId}",
                Body = prompt, Sequence = 1, CreatedAt = DateTime.UtcNow, Status = QueuedMessageStatus.Sent,
            });
            return prompt;
        }

        public Task InsertTranscriptEntryAsync(string kind, string? text = null, string? stopReason = null,
            bool? isApiError = null)
        {
            _transcript.Add(new TranscriptEntry
            {
                AgentSessionId = SessionId, Sequence = _transcript.Count + 1,
                Kind = kind, Text = text, StopReason = stopReason, IsApiError = isApiError,
            });
            return Task.CompletedTask;
        }

        public async Task InsertApiErrorStubAsync(
            string errorText = "API Error: 429 You've hit your usage limit. Your limit will reset at 6:10pm (Europe/London).",
            string apiErrorClass = "rate_limit", int? apiErrorStatus = 429)
        {
            await InsertTranscriptEntryAsync(TranscriptKinds.AssistantText, errorText, isApiError: true);
            var stub = _transcript[^1];
            stub.ApiErrorClass = apiErrorClass;
            stub.ApiErrorStatus = apiErrorStatus;
            await InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "stop_sequence", isApiError: true);
        }

        public Task<ReviewThread> ReloadThreadAsync()
        {
            var thread = _threads.Snapshot().Single();
            thread.Comments = _comments.Snapshot().ToList();
            return Task.FromResult(thread);
        }

        public int CountPending(Guid sessionId, DateTime cutoff) =>
            Pending(sessionId, cutoff).Count(m => m.ReviewThreadId is not null);

        public Task<long?> FindLatestBoundaryAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(_transcript.Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.TurnEnd)
                .Max(t => (long?)t.Sequence));

        public Task<long?> FindActionBoundaryAsync(Guid sessionId, long triggerSequence, CancellationToken ct) =>
            throw new NotSupportedException("The transcript action boundary is exercised on Postgres.");

        public Task<TranscriptEntry?> FindOwningPromptAsync(Guid sessionId, long boundary, CancellationToken ct) =>
            Task.FromResult(_transcript.LastOrDefault(t => t.AgentSessionId == sessionId
                && t.Sequence < boundary && t.Kind == TranscriptKinds.UserPrompt));

        public Task<IReadOnlyList<ReviewReplyText>> ReadAssistantTextAsync(Guid sessionId, long promptSequence, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewReplyText>>(_transcript.Where(t => t.AgentSessionId == sessionId
                && t.Sequence > promptSequence && t.Kind == TranscriptKinds.AssistantText)
                .Select(t => new ReviewReplyText(t.Text, t.Kind, t.IsApiError)).ToList());

        public Task<IReadOnlyList<SessionQueuedMessage>> ReadCandidatesAsync(Guid sessionId, DateTime cutoff, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionQueuedMessage>>(Pending(sessionId, cutoff)
                .Where(m => m.ConversationKey?.StartsWith("review:", StringComparison.Ordinal) == true)
                .OrderBy(m => m.Sequence).ToList());

        public Task<ReviewThread?> FindThreadAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(_trackedThread = _threads.FirstOrDefault(t => t.Id == id));

        public void AddComment(ReviewComment comment) => _added.Add(comment);

        public ValueTask DisposeAsync() => _provider.DisposeAsync();

        private IEnumerable<SessionQueuedMessage> Pending(Guid sessionId, DateTime cutoff) =>
            _queue.Snapshot().Where(m => m.AgentSessionId == sessionId && m.Origin == QueuedMessageOrigin.Channel
                && m.ReviewReplyConsumedAt == null && m.CreatedAt >= cutoff);

        private void Discard()
        {
            _trackedThread = null;
            _added.Clear();
        }
    }
}

[Category("Integration")]
[NotInParallel("MessageQueue")]
public class ReviewReplyDispatcherPostgresTests
{
    [Test]
    public async Task Concurrent_dispatch_consumes_one_reply_and_posts_one_comment()
    {
        await using var h = await Harness.CreateAsync();
        var prompt = h.TrackThread();
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, prompt);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.AssistantText, "Checked.");
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");

        await Task.WhenAll(h.Dispatcher.OnTurnEndAsync(h.SessionId, default),
            h.Dispatcher.OnTurnEndAsync(h.SessionId, default));

        var thread = await h.ReloadThreadAsync();
        thread.Status.ShouldBe(ReviewThreadStatus.AwaitingHuman);
        thread.Comments.Count(c => c.Author == ReviewCommentAuthor.Agent).ShouldBe(1);
        h.Dispatcher.PendingCount(h.SessionId).ShouldBe(0);
    }

    // CARD-0154: a review prompt queued into a busy composer is QueuedUserPrompt. Without the
    // kind-set widen the reply-match query misses it and the in-memory correlation ages out.
    [Test]
    public async Task A_queued_review_prompt_still_routes_the_reply()
    {
        await using var h = await Harness.CreateAsync();
        var prompt = h.TrackThread();

        await h.InsertTranscriptEntryAsync(TranscriptKinds.QueuedUserPrompt, prompt);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.AssistantText, "Checked — the number is correct.");
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        await h.Dispatcher.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        var thread = await h.ReloadThreadAsync();
        thread.Status.ShouldBe(ReviewThreadStatus.AwaitingHuman);
        thread.Comments.Count.ShouldBe(2);
        thread.Comments[^1].Author.ShouldBe(ReviewCommentAuthor.Agent);
        thread.Comments[^1].Body.ShouldBe("Checked — the number is correct.");
        h.Dispatcher.PendingCount(h.SessionId).ShouldBe(0);
    }

    // CARD-0154 / CARD-0068: a queued prompt after the TurnEnd must cap the extraction window.
    // Without the cap kind matching the reply-match kind, the next turn's assistant text would
    // join into this reply.
    [Test]
    public async Task A_queued_prompt_caps_the_turn_window()
    {
        await using var h = await Harness.CreateAsync();
        var prompt = h.TrackThread();

        await h.InsertTranscriptEntryAsync(TranscriptKinds.QueuedUserPrompt, prompt);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.AssistantText, "Checked — the number is correct.");
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        await h.InsertTranscriptEntryAsync(
            TranscriptKinds.QueuedUserPrompt, "a completion note that queued while the composer was busy");
        await h.InsertTranscriptEntryAsync(
            TranscriptKinds.AssistantText, "This belongs to the next turn and must not be posted.");

        await h.Dispatcher.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        var thread = await h.ReloadThreadAsync();
        thread.Status.ShouldBe(ReviewThreadStatus.AwaitingHuman);
        thread.Comments.Count.ShouldBe(2);
        thread.Comments[^1].Author.ShouldBe(ReviewCommentAuthor.Agent);
        thread.Comments[^1].Body.ShouldBe("Checked — the number is correct.");
        h.Dispatcher.PendingCount(h.SessionId).ShouldBe(0);
    }

    // CARD-0233 lockstep with ChannelReplyDispatcher: a QueuedUserPrompt landing INSIDE a review
    // UserPrompt turn must not become the turn's identity, and must not cap the extraction window.
    [Test]
    public async Task A_mid_turn_queued_prompt_does_not_steal_the_review_reply()
    {
        await using var h = await Harness.CreateAsync();
        var prompt = h.TrackThread();

        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, prompt);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.QueuedUserPrompt, ChannelPreamble.BootstrapBody);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.AssistantText, "Checked — the number is correct.");
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        await h.Dispatcher.OnTurnEndAsync(h.SessionId, CancellationToken.None);

        var thread = await h.ReloadThreadAsync();
        thread.Status.ShouldBe(ReviewThreadStatus.AwaitingHuman);
        thread.Comments.Count.ShouldBe(2);
        thread.Comments[^1].Author.ShouldBe(ReviewCommentAuthor.Agent);
        thread.Comments[^1].Body.ShouldBe("Checked — the number is correct.");
        h.Dispatcher.PendingCount(h.SessionId).ShouldBe(0);
    }

    private sealed class Harness : IAsyncDisposable
    {
        public required ServiceProvider Provider { get; init; }
        public required ReviewReplyDispatcher Dispatcher { get; init; }
        public required Guid AgentId { get; init; }
        public required Guid SessionId { get; init; }
        public required Guid ThreadId { get; init; }

        public static async Task<Harness> CreateAsync()
        {
            var services = new ServiceCollection();
            services.AddDbContext<AppDbContext>(options =>
                options.UseNpgsql(TestDbFixture.ConnectionString, npgsql =>
                {
                    npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                    npgsql.SetPostgresVersion(16, 0);
                }));
            services.AddSingleton(TimeProvider.System);
            services.AddScoped<IReviewReplyStore, ReviewReplyStore>();
            services.AddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddScoped<ISetBasedWriter, EfSetBasedWriter>();
            services.AddSingleton<ReviewReplyDispatcher>();
            services.AddLogging();
            var provider = services.BuildServiceProvider();

            var agentId = Guid.NewGuid();
            var sessionId = Guid.NewGuid();
            var threadId = Guid.NewGuid();
            var now = DateTime.UtcNow;
            await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions()))
            {
                db.Agents.Add(new Agent
                {
                    Id = agentId,
                    Name = $"ReviewDisp-{agentId:N}"[..30],
                    Slug = $"rev-disp-{agentId:N}"[..20],
                    WorkingDirectory = Path.GetTempPath(),
                    Status = AgentStatus.Running,
                    PersistentSessionId = sessionId.ToString("D"),
                    CreatedAt = now,
                    UpdatedAt = now,
                });
                db.AgentSessions.Add(new AgentSession
                {
                    Id = sessionId, CardId = null, DefinitionName = "fake", AgentKind = AgentKind.ClaudeCode,
                    Status = SessionStatus.Running, Cwd = Path.GetTempPath(), Cols = 120, Rows = 30,
                    CreatedAt = now, StartedAt = now, LastSeenAt = now,
                });
                db.ReviewThreads.Add(new ReviewThread
                {
                    Id = threadId,
                    AgentId = agentId,
                    Path = "notes/report.md",
                    Line = 12,
                    Snippet = "the questionable line",
                    Status = ReviewThreadStatus.AwaitingAgent,
                    CreatedAt = now,
                    UpdatedAt = now,
                    Comments =
                    [
                        new ReviewComment
                        {
                            Id = Guid.NewGuid(),
                            ThreadId = threadId,
                            Author = ReviewCommentAuthor.Human,
                            Body = "Is this number right?",
                            CreatedAt = now,
                        },
                    ],
                });
                await db.SaveChangesAsync();
            }

            return new Harness
            {
                Provider = provider,
                Dispatcher = provider.GetRequiredService<ReviewReplyDispatcher>(),
                AgentId = agentId,
                SessionId = sessionId,
                ThreadId = threadId,
            };
        }

        /// <summary>Enqueue the in-memory correlation the dispatcher matches on the [Review #id] tag.</summary>
        public string TrackThread()
        {
            var prompt =
                $"{ReviewPromptFormat.EnvelopePrefix(ThreadId)} notes/report.md:12\nIs this number right?";
            using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            db.SessionQueuedMessages.Add(new SessionQueuedMessage { Id = Guid.NewGuid(), AgentSessionId = SessionId,
                ReviewThreadId = ThreadId, Origin = QueuedMessageOrigin.Channel, ConversationKey = $"review:{ThreadId}",
                Body = prompt, Sequence = 1, CreatedAt = DateTime.UtcNow, Status = QueuedMessageStatus.Sent });
            db.SaveChanges();
            return prompt;
        }

        public async Task InsertTranscriptEntryAsync(
            string kind,
            string? text = null,
            string? stopReason = null,
            bool? isApiError = null,
            string? apiErrorClass = null,
            int? apiErrorStatus = null)
        {
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            var seq = ((await db.TranscriptEntries
                .Where(t => t.AgentSessionId == SessionId)
                .MaxAsync(t => (long?)t.Sequence)) ?? 0) + 1;
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(),
                AgentSessionId = SessionId,
                Sequence = seq,
                Kind = kind,
                Text = text,
                StopReason = stopReason,
                IsApiError = isApiError,
                ApiErrorClass = apiErrorClass,
                ApiErrorStatus = apiErrorStatus,
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        public async Task<ReviewThread> ReloadThreadAsync()
        {
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            return await db.ReviewThreads
                .AsNoTracking()
                .Include(t => t.Comments)
                .SingleAsync(t => t.Id == ThreadId);
        }

        public async ValueTask DisposeAsync()
        {
            await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions()))
            {
                await db.ReviewComments.Where(c => c.ThreadId == ThreadId).ExecuteDeleteAsync();
                await db.ReviewThreads.Where(t => t.Id == ThreadId).ExecuteDeleteAsync();
                await db.TranscriptEntries.Where(t => t.AgentSessionId == SessionId).ExecuteDeleteAsync();
                await db.AgentSessions.Where(s => s.Id == SessionId).ExecuteDeleteAsync();
                await db.Agents.Where(a => a.Id == AgentId).ExecuteDeleteAsync();
            }
            await Provider.DisposeAsync();
        }
    }
}
