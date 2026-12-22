using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Review;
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
    [Arguments(25787, false)]
    [Arguments(25788, true)]
    public async Task C2571_capped_history_refuses_once_and_releases_later_commands(int number, bool queued)
    {
        var (client, _, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        using var observer = factory.Services.CreateScope();
        var db = observer.ServiceProvider.GetRequiredService<AppDbContext>();
        var runId = Guid.Parse(id);
        var finding = await db.ReviewFindings.SingleAsync(f => f.RunId == runId);
        finding.Status = ReviewFindingStatus.Accepted;
        await db.SaveChangesAsync();
        factory.Decisions.Reset();

        using var history = new CappedHistory(number);
        using var transport = new HttpClient(history);
        var scopes = factory.Services.GetRequiredService<IServiceScopeFactory>();
        var polling = Options.Create(new ReviewPollingSettings { Repos = [new() { Repo = Repo }], SyncThreads = false });
        using var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()),
            TimeProvider.System, NullLogger<ReviewTriggerSnapshot>.Instance);
        using var queue = new ReviewRefreshQueue(Options.Create(new ReviewTriggerSettings { RefreshAttempts = 2 }),
            TimeProvider.System, NullLogger<ReviewRefreshQueue>.Instance);
        using var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, TimeProvider.System,
            NullLogger<ReviewPoller>.Instance, policy: snapshot, refreshes: queue);
        var command = history.Id(1).ToString();
        var later = history.Id(1001).ToString();
        factory.Host.ConversationReader = ConversationHost(transport);
        try
        {
            if (queued)
            {
                await DispatchAsync(1);
                var first = queue.ToDto();
                (first.Done, first.Failed, first.Retried).ShouldBe((1L, 0L, 0L));
                await DispatchAsync(1); // A new consumer redelivers the original command.
                await DispatchAsync(1001);
                var end = queue.ToDto();
                (end.Done, end.Failed, end.Retried, end.Waiting, end.Running).ShouldBe((3L, 0L, 0L, 0, 0));
            }
            else
            {
                // A host 406 also maps to TooLarge. It is not proof that pagination hit its cap.
                history.RejectNextRead = true;
                var failed = await poller.PollOnceAsync("test", default);
                failed.Repos.ShouldHaveSingleItem().Error.ShouldNotBeNull();
                (await CommandClaims(observer, number, command).AnyAsync()).ShouldBeFalse();
                pr.Read(p => p.ConversationReplies.Count).ShouldBe(0);
                (await PassAsync(poller)).CommandsHandled.ShouldBe(1);
                (await PassAsync(poller)).CommandsHandled.ShouldBe(1);
                (await PassAsync(poller)).CommandsHandled.ShouldBe(0);
                history.RepositoryCursors.ShouldContain(history.At(1000).ToString("yyyy-MM-ddTHH:mm:ssZ"));
            }

            history.PrPages.ShouldBe(Enumerable.Range(1, 10));
            factory.Decisions.Requests.ShouldBeEmpty();
            (await db.ReviewNodeExecutions.AnyAsync(n => n.RunId == runId && n.NodeId == ReviewNodeExecution.ManualFixCheck)).ShouldBeFalse();
            (await SummaryClaims(observer, number).AnyAsync()).ShouldBeFalse();
            (await db.ReviewFindings.AsNoTracking().SingleAsync(f => f.RunId == runId)).Status.ShouldBe(ReviewFindingStatus.Accepted);
            var refusal = await CommandClaims(observer, number, command).SingleAsync();
            refusal.AcknowledgedAt.ShouldNotBeNull();
            refusal.AckAttempts.ShouldBe(1);
            var reply = refusal.Reply.ShouldNotBeNull();
            reply.ShouldStartWith("Fix check refused:");
            reply.ShouldContain("incomplete");
            reply.ShouldContain(ReviewCommand.AnswerTag(command));
            var next = await CommandClaims(observer, number, later).SingleAsync();
            next.AcknowledgedAt.ShouldNotBeNull();
            var flow = next.Reply.ShouldNotBeNull();
            flow.ShouldContain("Flows:");
            flow.ShouldContain(ReviewCommand.AnswerTag(later));
            pr.Read(p => p.ConversationReplies.ToArray()).ShouldBe([reply, flow]);
            pr.Read(p => p.Reactions.ToArray()).ShouldBe([(command, "confused"), (later, "eyes")]);
        }
        finally
        {
            factory.Host.ConversationReader = null;
        }

        async Task DispatchAsync(int index)
        {
            var evt = new ReviewWebhookEvent("issue_comment", "created", JsonSerializer.SerializeToElement(new
            {
                repository = new { id = DefaultIdentity.Id, full_name = Repo },
                issue = new { number, pull_request = new { } },
                comment = history.Comment(index),
            }), Guid.NewGuid().ToString(), false);
            var actions = new ReviewTriggerActions(poller, snapshot, factory.Services.GetRequiredService<IOptions<ReviewCodeHostSettings>>());
            var dispatcher = new ReviewTriggerDispatcher(actions, factory.Services.GetRequiredService<ReviewTriggerHealth>(),
                NullLogger<ReviewTriggerDispatcher>.Instance);
            var receipt = new ReviewTriggerReceipt();
            using (receipt.Enter())
                (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
            await receipt.Completion.WaitAsync(StepTimeout);
        }
    }

    [Test]
    public async Task C2571_capped_history_sync_imports_the_early_comment_and_submitted_review()
    {
        const int number = 25789;
        var (client, _, id, _) = await DisputableRunAsync(number);
        using var http = client;
        using var history = new CappedHistory(number);
        using var transport = new HttpClient(history);
        factory.Host.ConversationReader = ConversationHost(transport);
        try
        {
            using var worker = factory.Services.CreateScope();
            var service = ActivatorUtilities.CreateInstance<ReviewService>(worker.ServiceProvider, new ReviewViewer("ops", null, []));
            await service.SyncRunThreadsAsync(Guid.Parse(id), default);

            using var observer = factory.Services.CreateScope();
            var db = observer.ServiceProvider.GetRequiredService<AppDbContext>();
            var finding = await db.ReviewFindings.SingleAsync(f => f.RunId == Guid.Parse(id));
            // ImportedCommentId is transient. Sync deduplicates by the source marker stored in Text.
            var saved = await db.ReviewFindingEvents.AsNoTracking()
                .Where(e => e.FindingId == finding.Id && e.ActorLogin == "dana").ToListAsync();
            history.PrPages.ShouldBe(Enumerable.Range(1, 10));
            saved.Count.ShouldBe(2);
            saved.Select(e => e.Text.ShouldNotBeNull().ReplaceLineEndings("\n")).Order().ShouldBe([
                $"F1: fixed in abc1234\n\n(pr comment {history.Id(2)} F1)",
                $"F1: fixed in def5678\n\n(pr review {history.Id(1002)} F1)",
            ]);
        }
        finally
        {
            factory.Host.ConversationReader = null;
        }
    }

    private static GitHubCodeHost ConversationHost(HttpClient transport)
    {
        var settings = new ReviewCodeHostSettings();
        settings.Hosts["github"] = new ReviewCodeHost { Kind = ReviewHost.GitHub, BaseUrl = DefaultIdentity.Issuer.AbsoluteUri, Token = "fixture" };
        return new GitHubCodeHost(transport, Options.Create(settings), new CodeHostResponseCache());
    }

    // Command 1001 is beyond the repository's first ten pages. Only an advancing cursor can reach it.
    private sealed class CappedHistory(int number) : HttpMessageHandler
    {
        private readonly DateTime _start = DateTime.UtcNow;
        public bool RejectNextRead { get; set; }
        public List<int> PrPages { get; } = [];
        public List<string> RepositoryCursors { get; } = [];
        public int Id(int index) => number * 10000 + index;
        public DateTime At(int index) => _start.AddSeconds(index);

        public object Comment(int index) => new
        {
            id = Id(index),
            html_url = $"https://github.example/acme/widgets/pull/{number}#issuecomment-{Id(index)}",
            user = new { login = index == 2 ? "dana" : "lee" }, author_association = "COLLABORATOR",
            created_at = At(index),
            body = index switch
            {
                1 => "/antiphon check-fixes",
                2 => "F1: fixed in abc1234",
                1001 => "/antiphon flow",
                _ => "other",
            },
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            const string repo = "/api/v3/repositories/301";
            if (uri.AbsolutePath == $"{repo}/pulls/{number}/reviews")
                return Respond(new[] { new { id = Id(1002), state = "COMMENTED", submitted_at = At(1002),
                    body = "F1: fixed in def5678", user = new { login = "dana" } } });

            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            var page = int.Parse(query["page"]!);
            var since = query["since"].ShouldNotBeNull();
            if (uri.AbsolutePath == $"{repo}/issues/comments")
                RepositoryCursors.Add(since);
            else
            {
                uri.AbsolutePath.ShouldBe($"{repo}/issues/{number}/comments");
                if (RejectNextRead)
                {
                    RejectNextRead = false;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotAcceptable)
                        { RequestMessage = request, Content = new StringContent("{}") });
                }
                PrPages.Add(page);
            }

            var cursor = DateTimeOffset.Parse(since).UtcDateTime;
            return Respond(Enumerable.Range(1, 1001).Where(i => At(i) >= cursor).Skip((page - 1) * 100).Take(100).Select(Comment));

            Task<HttpResponseMessage> Respond(object value) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { RequestMessage = request, Content = JsonContent.Create(value) });
        }
    }
}
