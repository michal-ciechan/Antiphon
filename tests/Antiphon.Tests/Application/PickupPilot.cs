using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Antiphon.SessionRunner.Contracts;
using System.Net;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Antiphon.Tests.Application;

internal sealed class PickupPilot(PickupFixture fixture) : IReviewApiModel
{
    public const string Master = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    public const string Rc = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    public const string Fix = "cccccccccccccccccccccccccccccccccccccccc";
    public const string Release = "rc/2026-12-15";
    public const string Newer = "dddddddddddddddddddddddddddddddddddddddd";
    public const string Numbered = "rc/2026-12-15.9";
    public const string NumberedTip = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
    public readonly List<ReviewApiRequest> Calls = [];
    public readonly PickupCuts Cuts = new();
    public readonly PickupWrites Writes = new();
    public readonly PickupCommands Commands = new();
    public bool Available = true;
    public bool ToolCall;
    public bool MissingRc;
    public string Answer = """{"Master":"present","Release":"absent"}""";
    public Func<Task>? OnCall;

    public bool Serves(string dialect) => Available && dialect is "openai-chat" or "anthropic-messages";

    public async Task<ReviewApiResponse> SendAsync(ReviewApiRequest request, CancellationToken ct)
    {
        if (Writes.Truncate)
        {
            Writes.Truncate = false;
            Writes.Fired++;
            request = request with { User = [new(request.User[0].Text[..200])] };
        }
        Calls.Add(request);
        using var http = new HttpClient(new ModelTransport(this));
        return await new ReviewApiHttpModel(() => http).SendAsync(request, ct);
    }

    // Exercise real model serialization and the submission callback. Only the HTTP peer is scripted.
    private sealed class ModelTransport(PickupPilot pilot) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            var body = await message.Content!.ReadAsStringAsync(ct);
            using var parsed = System.Text.Json.JsonDocument.Parse(body);
            var request = parsed.RootElement;
            request.TryGetProperty("tools", out _).ShouldBeFalse();
            var user = request.GetProperty("messages").EnumerateArray().First(m =>
                m.GetProperty("role").GetString() == "user").GetProperty("content");
            var prompt = user.ValueKind == System.Text.Json.JsonValueKind.Array
                ? user[0].GetProperty("text").GetString() : user.GetString();
            prompt.ShouldBe(pilot.Calls.Last().User[0].Text);
            pilot.Writes.Submissions++;
            if (pilot.OnCall is { } action) await action();
            return pilot.ToolCall
                ? PickupFixture.Json(new
                {
                    stop_reason = "tool_use",
                    content = new[] { new { type = "tool_use", name = "close", id = "1", input = new { number = 1 } } },
                    usage = new { input_tokens = 1, output_tokens = 1 }
                })
                : PickupFixture.Json(new
                {
                    choices = new[] { new { message = new { content = pilot.Answer }, finish_reason = "stop" } },
                    usage = new { prompt_tokens = 1, completion_tokens = 1 }
                });
        }
    }

    public HttpResponseMessage? Evidence(string path, CancellationToken ct)
    {
        if (path.Contains("/timeline?")) return PickupFixture.Json(new[] { new
        {
            @event = "cross-referenced", source = new { issue = new
            {
                number = 88, pull_request = new { }, repository = new { full_name = "acme/app" }
            }}
        } });
        if (path.EndsWith("/pulls/88")) return PickupFixture.Json(new
        {
            number = 88, merged = true, merge_commit_sha = Fix, title = "Verified change", body = "Closes #1",
            @base = new { repo = new { full_name = "acme/app" } }
        });
        if (path.EndsWith("/git/ref/heads/master"))
            return PickupFixture.Json(new { @ref = "refs/heads/master", @object = new { sha = Master } });
        if (path.EndsWith("/git/matching-refs/heads/rc/"))
            return PickupFixture.Json(new[]
            {
                new { @ref = "refs/heads/rc/2026-12-16", @object = new { sha = Newer } },
                new { @ref = "refs/heads/" + Numbered, @object = new { sha = NumberedTip } },
                new { @ref = "refs/heads/" + Release, @object = new { sha = Rc } }
            });
        if (path.Contains($"/compare/{Fix}...{Newer}") || path.Contains($"/compare/{Fix}...{NumberedTip}"))
            return PickupFixture.Json(new { status = "ahead" });
        if (path.Contains($"/compare/{Fix}...{Master}")) return PickupFixture.Json(new { status = "ahead" });
        if (path.Contains($"/compare/{Fix}...{Rc}"))
            return MissingRc ? new(HttpStatusCode.NotFound) : PickupFixture.Json(new { status = "diverged" });
        return null;
    }

    public Task<BridgeQueueHarness> Start()
    {
        fixture.Respond = Evidence;
        var delegation = new DelegationSettings();
        delegation.RolePolicy["Debug"] = new() { Kind = AgentKind.ClaudeCode, Level = AgentModelLevel.Low };
        return fixture.Start(services =>
        {
            services.AddSingleton<IReviewApiModel>(this);
            services.AddSingleton(Options.Create(new LlmSettings
            {
                Providers = { ["openai"] = new() { ApiKey = "test-only" }, ["anthropic"] = new() { ApiKey = "test-only" } }
            }));
            services.AddSingleton<IDelegateSessionStopper>(new RecordingSessionStopper());
            services.AddSingleton(sp => new DelegationWorkspaceResolver(
                sp.GetRequiredService<ILogger<DelegationWorkspaceResolver>>(), (path, _) => Task.FromResult<string?>(path)));
            services.AddDelegationWorktreeGraph();
            services.AddScoped<IAgentTaskStore, AgentTaskStore>();
            services.AddScoped<IRoutingPinStore, RoutingPinStore>();
            services.AddScoped<RoutingPinService>();
            services.AddScoped<ISubscriptionUsageSampleReader, SubscriptionUsageSampleReader>();
            services.AddScoped<SubscriptionUsageReader>();
            services.AddSingleton(Options.Create(new SubscriptionQuotaGateSettings()));
            services.AddScoped<SubscriptionQuotaGate>();
            services.AddScoped<AgentTaskService>();
            services.AddScoped<GitHubReviewWorker>();
            services.AddPhase9DispatcherStore();
            services.AddScoped<AgentTaskDispatcher>();
            services.AddScoped<ICardCommentStore, CardCommentStore>();
            services.AddScoped<CardCommentService>();
            services.AddScoped<ICardWorkTransitionStore, CardWorkTransitionStore>();
            services.AddSingleton(Options.Create(new CardWorkTransitionSettings()));
            services.AddScoped<CardWorkTransitionService>();
            services.AddScoped<ITrackerBidirectionalSyncStore, TrackerBidirectionalSyncStore>();
            services.AddScoped<TrackerBidirectionalSyncService>();
        }, options => options.AddInterceptors(Cuts, Writes, Commands), delegation);
    }

    public async Task Pass(BridgeQueueHarness h)
    {
        using var scope = h.Provider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ExternalTrackerSyncService>()
            .PickUpReviewsAsync(fixture.Settings.GitHubReviewPickup, default);
    }

    public async Task<AgentTask[]> Tasks()
    {
        await using var db = fixture.Db();
        return await db.AgentTasks.OrderBy(t => t.CreatedAt).ToArrayAsync();
    }

    public async Task<AgentTask> TaskFor(long id)
    {
        var row = (await fixture.Ledger()).Single(r => r.EventId == id);
        row.TaskId.ShouldNotBeNull($"missing admission for event {id}: {string.Join(", ", fixture.Log.Entries.Select(e => e.Message))}");
        await using var db = fixture.Db();
        return await db.AgentTasks.SingleAsync(t => t.Id == row.TaskId);
    }

    public async Task Status(AgentTask task, AgentTaskStatus status, string? result = null)
    {
        await using var db = fixture.Db();
        await db.AgentTasks.Where(t => t.Id == task.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.Status, status).SetProperty(t => t.Result, result)
                .SetProperty(t => t.ConcurrencyToken, Guid.NewGuid()));
    }

    public async Task<Card> CardAsync(Guid boardId, string identifier, int? linked = null, string repo = "acme/app")
    {
        var board = await fixture.Reload(boardId);
        var card = new Card
        {
            Id = Guid.NewGuid(), BoardId = boardId, BoardColumnId = board.Columns.First().Id,
            Identifier = identifier, Title = identifier, Status = CardStatus.Backlog,
            CreatedAt = fixture.Now, UpdatedAt = fixture.Now
        };
        if (linked != null)
            card.ExternalIssueRef = new ExternalIssueRef
            {
                Id = Guid.NewGuid(), ExternalId = $"{repo}#{linked}", ExternalKey = $"#{linked}",
                TrackerKind = TrackerKind.GitHubIssues, LastSyncedAt = fixture.Now
            };
        await using var db = fixture.Db();
        db.Cards.Add(card);
        await db.SaveChangesAsync();
        return card;
    }

    public static async Task Dispatch(BridgeQueueHarness h)
    {
        using var scope = h.Provider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().DispatchQueuedAsync(default);
        await h.Provider.GetRequiredService<AgentSessionLaunchQueue>().WaitForIdleAsync(TimeSpan.FromSeconds(30), default);
    }

    public async Task<SessionQueuedMessage> Receipt(AgentTask task, DeliveryVerdict expected = DeliveryVerdict.Delivered)
    {
        await using var db = fixture.Db();
        var stored = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.AgentSessionId.ShouldNotBeNull(stored.FailureReason);
        var session = await db.AgentSessions.SingleAsync(s => s.Id == stored.AgentSessionId);
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == session.Id);
        row.LastDeliveryGeneration.ShouldBe(session.StartedAt);
        row.LastDeliveryBaselineSequence.ShouldNotBeNull();
        var prompts = await db.TranscriptEntries.Where(t => t.AgentSessionId == session.Id
            && t.Kind == TranscriptKinds.UserPrompt && t.Sequence > row.LastDeliveryBaselineSequence).ToArrayAsync();
        prompts.Length.ShouldBe(1);
        var intended = DelegationReportFormatter.TaskMarker(task.Id) + "\n" + task.Goal;
        row.Body.ShouldBe(intended);
        PromptSubmissionMatch.IsCompleteIn(intended, prompts[0].Text).ShouldBeTrue();
        PromptSubmissionMatch.Normalize(prompts[0].Text!).ShouldBe(PromptSubmissionMatch.Normalize(intended));
        row.DeliveryVerdict.ShouldBe(expected);
        row.DeliveryAttempts.ShouldBe(1);
        return row;
    }

    public static async Task<IReadOnlyList<CardDiscussionCommentDto>> Comments(BridgeQueueHarness h, Guid card)
    {
        using var scope = h.Provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<CardCommentService>().ListAsync(card, default);
    }
}

internal sealed class PickupCuts : DbTransactionInterceptor
{
    public bool Abort;
    public bool LostCreate;
    public bool LostWakeup;
    public int Fired;

    private static bool Creating(DbContext? db) => db?.ChangeTracker.Entries<AgentTask>()
        .Any(e => e.Entity.Status == AgentTaskStatus.Queued) == true;

    public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
        TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (Abort && Creating(eventData.Context))
        {
            Abort = false;
            Fired++;
            throw new IOException("before create commit");
        }
        return ValueTask.FromResult(result);
    }

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        if (LostCreate && Creating(eventData.Context))
        {
            LostCreate = false;
            Fired++;
            throw new IOException("after create commit");
        }
        if (LostWakeup && eventData.Context?.ChangeTracker.Entries<SessionQueuedMessage>()
            .Any(e => e.Entity.Status == QueuedMessageStatus.Pending) == true)
        {
            LostWakeup = false;
            Fired++;
            throw new IOException("queue commit before wakeup");
        }
        return Task.CompletedTask;
    }
}

internal sealed class PickupWrites : SaveChangesInterceptor
{
    public string? Stale;
    public bool Busy;
    public bool FailInsert;
    public bool FailVerdict;
    public bool Truncate;
    public bool FailComment;
    public bool LostComment;
    public int Fired;
    public int Submissions;
    public Func<Task>? BeforeFinding;

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        var tracker = data.Context!.ChangeTracker;
        if (Busy && tracker.Entries<AgentSession>().FirstOrDefault(e => e.State == EntityState.Added) is { } session)
        {
            Busy = false;
            Fired++;
            data.Context.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = session.Entity.Id, Sequence = 1, Kind = "AssistantText",
                CreatedAt = session.Entity.StartedAt, Text = "previous turn"
            });
        }
        if (Stale != null && tracker.Entries<AgentSession>().FirstOrDefault(e => e.State == EntityState.Added) is { } added)
        {
            data.Context.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = added.Entity.Id, Sequence = 1, Kind = TranscriptKinds.UserPrompt,
                CreatedAt = added.Entity.StartedAt.AddSeconds(-1), Timestamp = added.Entity.StartedAt.AddSeconds(-1), Text = Stale
            });
            data.Context.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = added.Entity.Id, Sequence = 2, Kind = TranscriptKinds.TurnEnd,
                CreatedAt = added.Entity.StartedAt
            });
            Stale = null;
        }
        if (FailInsert && tracker.Entries<SessionQueuedMessage>().Any(e => e.State == EntityState.Added))
        {
            FailInsert = false;
            Fired++;
            throw new IOException("before brief insert");
        }
        if (FailVerdict && tracker.Entries<SessionQueuedMessage>().Any(e => e.Entity.DeliveryVerdict == DeliveryVerdict.Delivered))
        {
            FailVerdict = false;
            Fired++;
            throw new IOException("prompt committed before verdict");
        }
        if (tracker.Entries<CardComment>().Any(e => e.State == EntityState.Added))
        {
            if (BeforeFinding != null) await BeforeFinding();
            if (FailComment)
            {
                FailComment = false;
                Fired++;
                throw new IOException("before finding save");
            }
        }
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result,
        CancellationToken cancellationToken = default)
    {
        if (LostComment && data.Context!.ChangeTracker.Entries<CardComment>().Any())
        {
            LostComment = false;
            Fired++;
            throw new IOException("after finding save");
        }
        return ValueTask.FromResult(result);
    }
}

internal sealed class PickupCommands : DbCommandInterceptor
{
    public Func<Task>? BeforeCardLock;
    public readonly ConcurrentQueue<string> Locks = new();
    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
        CommandEventData data, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (command.CommandText.Contains("FOR NO KEY UPDATE") && command.CommandText.Contains("Cards"))
        {
            if (BeforeCardLock != null) await BeforeCardLock();
            Locks.Enqueue("card");
        }
        if (command.CommandText.Contains("pg_advisory_xact_lock") && command.Parameters.Count > 0)
        {
            Locks.Enqueue(command.Parameters[0].Value!.ToString()!);
        }
        return result;
    }
}
