using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    [Test]
    [Arguments(25780, false)]
    [Arguments(25781, true)]
    public async Task C2571_redelivered_webhook_recovers_only_the_committed_summary(int number, bool accepted)
    {
        var (client, _, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        using var observer = factory.Services.CreateScope();
        var command = number * 10 + 1;
        var claims = CommandClaims(observer, number, command.ToString());
        var evt = new ReviewWebhookEvent("issue_comment", "created", JsonSerializer.SerializeToElement(new
        {
            repository = new { id = DefaultIdentity.Id, full_name = Repo },
            issue = new { number, pull_request = new { } },
            comment = new { id = command, body = "/antiphon check-fixes", user = new { login = "lee" }, author_association = "COLLABORATOR" },
        }), Guid.NewGuid().ToString(), false);
        var action = ReviewWebhookEvents.Map(evt, "/antiphon");
        var login = factory.Host.PostingLogin;
        factory.Host.PostingLogin = _ => ReviewWalk.BotLogin;
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice);
        try
        {
            if (accepted)
                factory.Host.AfterConversationReply = (_, key, body) =>
                {
                    factory.Host.Comment(number, key, ReviewWalk.BotLogin, "NONE", body);
                    throw new IOException("Lost the response");
                };
            else
                factory.Host.BeforeReaction = (_, _) => throw new IOException("Stopped after committing the verdict");

            (await DispatchAsync()).ShouldBeFalse();
            var pending = await claims.SingleAsync();
            pending.AcknowledgedAt.ShouldBeNull();
            var original = pending.Reply.ShouldNotBeNull();
            original.ShouldContain("F1 still present");
            original.ShouldContain(ReviewCommand.AnswerTag(command.ToString()));
            original.ShouldContain(ReviewCommand.AnswerTag((await SummaryClaims(observer, number).SingleAsync()).CommentId));
            pr.Read(p => p.ConversationReplies.Count).ShouldBe(accepted ? 1 : 0);

            factory.Host.BeforeReaction = null;
            factory.Host.AfterConversationReply = null;
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            (await DispatchAsync()).ShouldBeTrue();
            (await claims.SingleAsync()).AcknowledgedAt.ShouldNotBeNull();
            (await DispatchAsync()).ShouldBeTrue();
            pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem()).ShouldBe(original);
            factory.Decisions.Requests.ShouldHaveSingleItem();
        }
        finally
        {
            factory.Host.BeforeReaction = null;
            factory.Host.AfterConversationReply = null;
            factory.Host.PostingLogin = login;
            await claims.Where(c => c.AcknowledgedAt == null).ExecuteDeleteAsync();
        }

        // A restarted consumer knows about the tracked run, but has no enrolled repositories.
        async Task<bool> DispatchAsync()
        {
            var services = factory.Services;
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            var options = Options.Create(new ReviewPollingSettings());
            using var snapshot = new ReviewTriggerSnapshot(scopes, options, Options.Create(new ReviewTriggerRuleSettings()),
                TimeProvider.System, NullLogger<ReviewTriggerSnapshot>.Instance);
            using var poller = new ReviewPoller(scopes, new ReviewPollingState(), options, TimeProvider.System,
                NullLogger<ReviewPoller>.Instance, policy: snapshot);
            var actions = new ReviewTriggerActions(poller, snapshot, services.GetRequiredService<IOptions<ReviewCodeHostSettings>>());
            var route = (await actions.RouteAsync(action, evt, default)).ShouldNotBeNull();
            route.Enrolled.ShouldBeFalse();
            route.Tracked.ShouldHaveSingleItem().RunId.ShouldBe(Guid.Parse(id));
            var dispatcher = new ReviewTriggerDispatcher(actions, services.GetRequiredService<ReviewTriggerHealth>(),
                NullLogger<ReviewTriggerDispatcher>.Instance);
            return await dispatcher.HandleAsync(action, default, evt);
        }
    }
    [Test]
    [Arguments(25782, true)]
    [Arguments(25783, false)]
    public async Task C2571_interrupted_posts_are_bounded_and_leave_other_work_running(int number, bool command)
    {
        var (client, poller, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        using var observer = factory.Services.CreateScope();
        var db = observer.ServiceProvider.GetRequiredService<AppDbContext>();
        var executor = factory.Services.GetRequiredService<IOptions<ReviewExecutorSettings>>().Value;
        var enabled = executor.Enabled;
        var runId = Guid.Parse(id);
        var now = DateTime.UtcNow;
        var failed = Summary(1);
        var healthy = Summary(2);
        var ordinary = new ReviewPollingCommandClaim
        {
            RepositoryKey = DefaultIdentity.Key, PrNumber = number, CommentId = $"{number}3",
            ClaimedAt = now, Reply = $"Queued.\n\n{ReviewCommand.AnswerTag($"{number}3")}",
        };
        var rows = db.Set<ReviewPollingCommandClaim>().AsNoTracking()
            .Where(c => c.RepositoryKey == DefaultIdentity.Key && c.PrNumber == number);
        executor.Enabled = false;
        try
        {
            db.AddRange(failed, healthy);
            if (command)
                db.Add(ordinary);
            else
                db.Add(new ReviewFindingEvent
                {
                    Id = Guid.NewGuid(), FindingId = await db.ReviewFindings.Where(f => f.RunId == runId).Select(f => f.Id).SingleAsync(),
                    Action = ReviewFindingAction.Reply, Text = "Please check the flush.", ActorLogin = "dana",
                    CreatedAt = now, SyncState = ReviewSyncState.Pending,
                });
            await db.SaveChangesAsync();

            var interruptions = 0;
            for (var pass = 0; pass < 7; pass++)
            {
                // Only the oldest summary fails. The second summary and ordinary reply can post.
                var first = true;
                factory.Host.BeforeConversationReply = (_, _) =>
                {
                    if (!first)
                        return Task.CompletedTask;
                    first = false;
                    interruptions++;
                    throw new IOException("Interrupted before acceptance");
                };
                if (command)
                    await poller.PollOnceAsync("test", default);
                else
                {
                    using var worker = factory.Services.CreateScope();
                    await worker.ServiceProvider.GetRequiredService<ReviewFindingSync>().SyncAsync(default);
                }

                if (pass == 0)
                {
                    (await rows.SingleAsync(c => c.CommentId == healthy.CommentId)).AcknowledgedAt.ShouldNotBeNull();
                    if (command)
                        (await rows.SingleAsync(c => c.CommentId == ordinary.CommentId)).AcknowledgedAt.ShouldNotBeNull();
                    else
                        pr.Read(p => p.Replies.ShouldHaveSingleItem().Body).ShouldContain("Please check the flush.");
                }
            }
            interruptions.ShouldBe(5);
            var pending = await rows.SingleAsync(c => c.CommentId == failed.CommentId);
            pending.AckAttempts.ShouldBe(5);
            pending.AcknowledgedAt.ShouldBeNull();
            pr.Read(p => p.ConversationReplies.ToArray()).ShouldBe(command ? [healthy.Reply!, ordinary.Reply!] : [healthy.Reply!]);
        }
        finally
        {
            factory.Host.BeforeConversationReply = null;
            executor.Enabled = enabled;
            await rows.ExecuteDeleteAsync();
        }

        ReviewPollingCommandClaim Summary(int index)
        {
            var key = $"fix-check:{runId:N}:{HeadSha}:{index:x64}";
            var delivery = command ? $"{number}{index}" : key;
            var tag = command ? ReviewCommand.AnswerTag(delivery) + "\n" : "";
            return new()
            {
                RepositoryKey = DefaultIdentity.Key, PrNumber = number, CommentId = delivery, ClaimedAt = now.AddMinutes(index - 3),
                Reply = $"**Fix check**\n- F{index} still present\n\n{tag}{ReviewCommand.AnswerTag(key)}",
            };
        }
    }
    [Test]
    public async Task C2571_waiting_worker_observes_the_sixth_failed_read_before_sending()
    {
        const int number = 25784;
        var (client, _, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        using var observer = factory.Services.CreateScope();
        var db = observer.ServiceProvider.GetRequiredService<AppDbContext>();
        var summaries = SummaryClaims(observer, number);
        var executor = factory.Services.GetRequiredService<IOptions<ReviewExecutorSettings>>().Value;
        var enabled = executor.Enabled;
        var login = factory.Host.PostingLogin;
        executor.Enabled = false;
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "fixed", DecisionQuestionKind.Choice);
        using var deadline = new CancellationTokenSource(StepTimeout);
        var ct = deadline.Token;
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var reads = 0;
        try
        {
            using (var request = factory.Services.CreateScope())
            {
                var service = ActivatorUtilities.CreateInstance<ReviewService>(request.ServiceProvider, new ReviewViewer("ops", null, []));
                await service.CheckFixesCoreAsync(Guid.Parse(id), null, ct);
            }
            var summary = await summaries.SingleAsync(ct);
            factory.Host.Comment(number, "accepted", ReviewWalk.BotLogin, "NONE", summary.Reply!);
            factory.Host.PostingLogin = _ =>
            {
                var attempt = Interlocked.Increment(ref reads);
                if (attempt == 6)
                {
                    reached.SetResult();
                    release.Wait(ct);
                }
                return attempt > 6 ? ReviewWalk.BotLogin : throw new IOException("Cannot verify the author");
            };
            for (var i = 0; i < 5; i++)
                await RecoverSummaryAsync(new RecordingLogger<ReviewPublications>());
            var failures = CommandClaims(observer, number, "fix-read:" + summary.CommentId);
            (await failures.SingleAsync(ct)).AckAttempts.ShouldBe(5);

            using var first = factory.Services.CreateScope();
            using var second = factory.Services.CreateScope();
            var waitingDb = second.ServiceProvider.GetRequiredService<AppDbContext>();
            await waitingDb.Database.OpenConnectionAsync(ct);
            var pid = (await waitingDb.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").ToListAsync(ct)).Single();
            var holder = first.ServiceProvider.GetRequiredService<ReviewPublications>().RecoverAsync(ct);
            Task waiter = Task.CompletedTask;
            try
            {
                await reached.Task.WaitAsync(ct);
                waiter = second.ServiceProvider.GetRequiredService<ReviewPublications>().RecoverAsync(ct);
                // The second UPDATE must have started before the first transaction commits.
                while (!waiter.IsCompleted && !(await db.Database.SqlQuery<bool>(
                           $"SELECT cardinality(pg_blocking_pids({pid})) > 0 AS \"Value\"").ToListAsync(ct)).Single())
                    await Task.Delay(20, ct);
                waiter.IsCompleted.ShouldBeFalse();
            }
            finally
            {
                release.Set();
                await Task.WhenAll(holder, waiter);
            }

            reads.ShouldBe(6);
            (await failures.SingleAsync(ct)).AckAttempts.ShouldBe(6);
            var suspended = await summaries.SingleAsync(ct);
            suspended.AckAttempts.ShouldBe(0);
            suspended.AcknowledgedAt.ShouldBeNull();
            (await RequestFixCheckAsync(client, id)).Verdicts.ShouldBeEmpty();
            reads.ShouldBe(7);
            var confirmed = await summaries.SingleAsync(ct);
            confirmed.AckAttempts.ShouldBe(1);
            confirmed.AcknowledgedAt.ShouldNotBeNull();
            pr.Read(p => p.ConversationReplies.Count).ShouldBe(0);
            factory.Decisions.Requests.ShouldHaveSingleItem();
        }
        finally
        {
            factory.Host.PostingLogin = login;
            executor.Enabled = enabled;
            await summaries.Where(c => c.AcknowledgedAt == null).ExecuteDeleteAsync();
        }
    }
    [Test]
    [Arguments(25785, false)]
    [Arguments(25786, true)]
    public async Task C2571_on_demand_claims_use_the_targets_incremental_github_history(int number, bool crowdedPr)
    {
        var (client, _, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        using var observer = factory.Services.CreateScope();
        var db = observer.ServiceProvider.GetRequiredService<AppDbContext>();
        var finding = await db.ReviewFindings.SingleAsync(f => f.RunId == Guid.Parse(id));
        finding.Status = ReviewFindingStatus.Accepted;
        await db.SaveChangesAsync();
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice);
        using var history = new ClaimHistory(number, crowdedPr, finding.CreatedAt);
        using var transport = new HttpClient(history);
        var settings = new ReviewCodeHostSettings();
        settings.Hosts["github"] = new ReviewCodeHost { Kind = ReviewHost.GitHub, BaseUrl = DefaultIdentity.Issuer.AbsoluteUri, Token = "fixture" };
        factory.Host.ConversationReader = new GitHubCodeHost(transport, Options.Create(settings), new CodeHostResponseCache());
        try
        {
            if (crowdedPr)
            {
                using var response = await client.PostAsync($"/api/review-runs/{id}/fix-check", null);
                response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
                (await response.Content.ReadAsStringAsync()).ShouldContain("review_code_host_too_large");
                factory.Decisions.Requests.ShouldBeEmpty();
                pr.Read(p => p.ConversationReplies.Count).ShouldBe(0);
                (await SummaryClaims(observer, number).AnyAsync()).ShouldBeFalse();
            }
            else
            {
                var report = await RequestFixCheckAsync(client, id);
                var verdict = report.Verdicts.ShouldHaveSingleItem();
                (verdict.Key, verdict.Verdict).ShouldBe(("F1", "not-fixed"));
                factory.Decisions.Requests.ShouldHaveSingleItem().State.ShouldContain("abc1234");
                var receipt = await SummaryClaims(observer, number).SingleAsync();
                receipt.AcknowledgedAt.ShouldNotBeNull();
                pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem()).ShouldBe(receipt.Reply);
                receipt.Reply.ShouldNotBeNull().ShouldContain("F1 still present");
            }
            history.RepositoryPages.ShouldBe(0);
            history.Since.ShouldBe(Enumerable.Repeat(finding.CreatedAt.ToString("yyyy-MM-ddTHH:mm:ssZ"), crowdedPr ? 10 : 1));
        }
        finally
        {
            factory.Host.ConversationReader = null;
        }
    }

    private sealed class ClaimHistory(int number, bool crowdedPr, DateTime created) : HttpMessageHandler
    {
        public int RepositoryPages { get; private set; }
        public List<string> Since { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            var page = int.Parse(query["page"]!);
            var scoped = uri.AbsolutePath == $"/api/v3/repositories/301/issues/{number}/comments";
            if (!scoped)
            {
                uri.AbsolutePath.ShouldBe("/api/v3/repositories/301/issues/comments");
                RepositoryPages++;
            }
            else if (query["since"] is { } since)
                Since.Add(since);

            // In the repo feed the claim is on page 11. Only a crowded target PR needs that many pages itself.
            var older = scoped && !crowdedPr ? 0 : 1000;
            var entries = Enumerable.Range(1, older).Select(i => Comment(i, crowdedPr ? number : number + 1, "other"))
                .Append(Comment(1001, number, "F1: Fixed in abc1234.")).Skip(100 * (page - 1)).Take(100);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request, Content = JsonContent.Create(entries),
            });

            object Comment(int id, int pr, string body) => new
            {
                id, body, html_url = $"https://github.example/acme/widgets/pull/{pr}#issuecomment-{id}",
                user = new { login = "dana" }, created_at = created.AddSeconds(id),
            };
        }
    }
}
