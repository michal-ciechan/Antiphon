using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    [Test]
    [Arguments(25741, "delayed")]
    [Arguments(25742, "restart")]
    [Arguments(25743, "missing-author")]
    [Arguments(25744, "changed-login")]
    [Arguments(25745, "other-pr")]
    [Arguments(25746, "before-claim")]
    public async Task C2571_command_summary_requires_its_own_verified_receipt(int number, string scenario)
    {
        var (client, poller, _, pr) = await DisputableRunAsync(number);
        using var http = client;
        var command = $"{number}1";
        var marker = ReviewCommand.AnswerTag(command);
        using var observer = factory.Services.CreateScope();
        var claims = observer.ServiceProvider.GetRequiredService<AppDbContext>().Set<ReviewPollingCommandClaim>().AsNoTracking()
            .Where(c => c.RepositoryKey == DefaultIdentity.Key && c.PrNumber == number && c.CommentId == command);
        var executor = factory.Services.GetRequiredService<IOptions<ReviewExecutorSettings>>().Value;
        var enabled = executor.Enabled;
        var originalLogin = factory.Host.PostingLogin;
        var originalFilter = factory.Host.ContainsPullRequest;
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice);
        executor.Enabled = false;
        factory.Host.PostingLogin = _ => ReviewWalk.BotLogin;
        factory.Host.Comment(number, command, "lee", "COLLABORATOR", "/antiphon check-fixes");
        try
        {
            if (scenario == "before-claim")
            {
                OtherPrMarker();
                (await PassAsync(poller)).CommandsHandled.ShouldBe(1);
            }
            else
            {
                if (scenario == "other-pr")
                    factory.Host.BeforeConversationReply = (_, _) => throw new IOException("Interrupted before acceptance");
                else
                    factory.Host.AfterConversationReply = (target, id, body) =>
                    {
                        target.Repository.ShouldBe(DefaultIdentity);
                        target.PrNumber.ShouldBe(number);
                        factory.Host.Comment(number, id, scenario == "missing-author" ? "" : ReviewWalk.BotLogin, "NONE", body);
                        throw new IOException("Interrupted after acceptance");
                    };

                if (scenario == "delayed")
                {
                    // The first poller has committed but still owes its reaction. A second wins the send.
                    factory.Host.BeforeReaction = async (_, _) =>
                    {
                        factory.Host.BeforeReaction = null;
                        using var second = Restart();
                        await InterruptAsync(second);
                    };
                    (await PassAsync(poller)).CommandsHandled.ShouldBe(1);
                }
                else
                {
                    await InterruptAsync(poller);
                    if (scenario == "other-pr")
                        OtherPrMarker();
                    if (scenario == "changed-login")
                        factory.Host.PostingLogin = _ => "new-writer[bot]";
                    using var restarted = Restart();
                    (await PassAsync(restarted)).CommandsHandled.ShouldBe(0);
                }
            }

            var posted = pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem());
            posted.ShouldContain("F1 still present");
            posted.ShouldContain(marker);
            var claim = await claims.SingleAsync();
            claim.AcknowledgedAt.HasValue.ShouldBe(scenario is not ("missing-author" or "changed-login"));
            factory.Decisions.Requests.ShouldHaveSingleItem();
            pr.Read(p => p.Resolved.Count).ShouldBe(0);
        }
        finally
        {
            factory.Host.BeforeReaction = null;
            factory.Host.BeforeConversationReply = null;
            factory.Host.AfterConversationReply = null;
            factory.Host.PostingLogin = originalLogin;
            factory.Host.ContainsPullRequest = originalFilter;
            executor.Enabled = enabled;
            await claims.Where(c => c.AcknowledgedAt == null).ExecuteDeleteAsync();
        }

        ReviewPoller Restart() => ActivatorUtilities.CreateInstance<ReviewPoller>(factory.Services, new ReviewPollingState());

        async Task InterruptAsync(ReviewPoller sender)
        {
            var interrupted = await sender.PollOnceAsync("test", default);
            interrupted.Repos.Single().Error.ShouldNotBeNull().ShouldContain("Interrupted");
            factory.Host.BeforeConversationReply = null;
            factory.Host.AfterConversationReply = null;
            (await claims.SingleAsync()).AcknowledgedAt.ShouldBeNull();
            pr.Read(p => p.ConversationReplies.Count).ShouldBe(scenario == "other-pr" ? 0 : 1);
        }

        void OtherPrMarker()
        {
            var other = number + 1000;
            factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && (candidate == number || candidate == other);
            factory.Host.Comment(other, $"{number}2", ReviewWalk.BotLogin, "NONE", marker);
        }
    }

    [Test]
    [Arguments(25747, false)]
    [Arguments(25748, true)]
    public async Task C2571_summary_never_reposts_beyond_the_github_listing_cap(int number, bool crowdedPr)
    {
        var (client, _, id, _) = await DisputableRunAsync(number);
        using var http = client;
        var executor = factory.Services.GetRequiredService<IOptions<ReviewExecutorSettings>>().Value;
        var enabled = executor.Enabled;
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice);
        using var observer = factory.Services.CreateScope();
        var claims = SummaryClaims(observer, number);
        using var github = new SummaryHistory(number, crowdedPr);
        using var transport = new HttpClient(github);
        var settings = new ReviewCodeHostSettings();
        settings.Hosts["github"] = new ReviewCodeHost
        {
            Kind = ReviewHost.GitHub, BaseUrl = DefaultIdentity.Issuer.AbsoluteUri, Token = "fixture", PostingLogin = ReviewWalk.BotLogin,
        };
        var options = Options.Create(settings);
        var router = new CodeHostRouter([new GitHubCodeHost(transport, options, new CodeHostResponseCache())], options);
        var log = new RecordingLogger<ReviewPublications>();
        executor.Enabled = false;
        try
        {
            using (var scope = factory.Services.CreateScope())
            {
                var service = ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider, new ReviewViewer("ops", null, []));
                await service.CheckFixesCoreAsync(Guid.Parse(id), null, default);
            }
            await RecoverSummaryAsync(log, router);
            var pending = await claims.SingleAsync();
            pending.AcknowledgedAt.ShouldBeNull();
            github.Writes.ShouldHaveSingleItem().ShouldContain(ReviewCommand.AnswerTag(pending.CommentId));

            await RecoverSummaryAsync(log, router);
            github.Writes.Count.ShouldBe(1, "the host retained the accepted summary on repository page eleven");
            // A capped history stops at ten pages. Both pages of a complete history
            // must be read twice to verify the offset boundary stayed put.
            github.PrPages.ShouldBe(crowdedPr ? Enumerable.Range(1, 10).ToList() : new List<int> { 1, 2, 1, 2 });
            (await claims.SingleAsync()).AcknowledgedAt.HasValue.ShouldBe(!crowdedPr);
            if (crowdedPr)
                log.Entries.ShouldContain(e => e.Message.Contains("TooLarge"));
            factory.Decisions.Requests.ShouldHaveSingleItem();
        }
        finally
        {
            executor.Enabled = enabled;
            await claims.Where(c => c.AcknowledgedAt == null).ExecuteDeleteAsync();
        }
    }

    private static IQueryable<ReviewPollingCommandClaim> SummaryClaims(IServiceScope scope, int number) =>
        scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<ReviewPollingCommandClaim>().AsNoTracking()
            .Where(c => c.RepositoryKey == DefaultIdentity.Key && c.PrNumber == number && c.CommentId.StartsWith(IReviewPollingStore.FixSummaryPrefix));

    private async Task RecoverSummaryAsync(RecordingLogger<ReviewPublications> log, CodeHostRouter? router = null)
    {
        using var worker = factory.Services.CreateScope();
        var sp = worker.ServiceProvider;
        var publications = new ReviewPublications(sp.GetRequiredService<IReviewPollingStore>(),
            sp.GetRequiredService<IReviewFindingSyncStore>(), sp.GetRequiredService<IUnitOfWork>(),
            router ?? sp.GetRequiredService<CodeHostRouter>(), sp.GetRequiredService<TimeProvider>(), log);
        await publications.RecoverAsync(default);
    }

    private sealed class SummaryHistory(int number, bool crowdedPr) : HttpMessageHandler
    {
        public List<string> Writes { get; } = [];
        public List<int> PrPages { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var prPath = $"/api/v3/repositories/301/issues/{number}/comments";
            if (request.Method == HttpMethod.Post)
            {
                uri.AbsolutePath.ShouldBe(prPath);
                using var post = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Writes.Add(post.RootElement.GetProperty("body").GetString()!);
                if (Writes.Count == 1)
                    throw new HttpRequestException("Lost response after GitHub accepted the summary");
                return Json(new { id = 1002 });
            }

            request.Method.ShouldBe(HttpMethod.Get);
            var scoped = uri.AbsolutePath == prPath;
            if (!scoped)
                uri.AbsolutePath.ShouldBe("/api/v3/repositories/301/issues/comments");
            if (Writes.Count == 0)
                return Json(Array.Empty<object>());

            var page = int.Parse(System.Web.HttpUtility.ParseQueryString(uri.Query)["page"]!);
            if (scoped)
                PrPages.Add(page);
            // 1,000 older comments. Either 100 or all 1,000 are on this PR.
            var older = scoped && !crowdedPr ? 100 : 1000;
            return Json(Enumerable.Range(1, older).Select(i =>
                    Comment(i, crowdedPr || i <= 100 ? number : number + 1, "older"))
                .Append(Comment(1001, number, Writes[0])).Skip(100 * (page - 1)).Take(100));

            static object Comment(int id, int pr, string body) => new
            {
                id, body, html_url = $"https://github.example/acme/widgets/pull/{pr}#issuecomment-{id}",
                user = new { login = ReviewWalk.BotLogin },
            };

            HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
            {
                RequestMessage = request, Content = JsonContent.Create(value),
            };
        }
    }

    [Test]
    [Arguments(25749, "listing")]
    [Arguments(25750, "posting-login")]
    [Arguments(25751, "post")]
    [Arguments(25752, "lost-response")]
    [Arguments(25753, "command")]
    public async Task C2571_summary_recovers_after_exhaustion(int number, string fault)
    {
        var (client, poller, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        var executor = factory.Services.GetRequiredService<IOptions<ReviewExecutorSettings>>().Value;
        var enabled = executor.Enabled;
        var login = factory.Host.PostingLogin;
        var commandId = $"{number}1";
        using var observer = factory.Services.CreateScope();
        var claims = fault == "command"
            ? observer.ServiceProvider.GetRequiredService<AppDbContext>().Set<ReviewPollingCommandClaim>().AsNoTracking()
                .Where(c => c.RepositoryKey == DefaultIdentity.Key && c.PrNumber == number && c.CommentId == commandId)
            : SummaryClaims(observer, number);
        var log = new RecordingLogger<ReviewPublications>();
        var unavailable = new CodeHostException(CodeHostFailureKind.Unavailable, "Temporary outage");
        var posts = 0;
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice);
        executor.Enabled = false;
        factory.Host.PostingLogin = _ => ReviewWalk.BotLogin;
        factory.Host.BeforeConversationReply = (_, _) =>
        {
            posts++;
            if (fault is "post" or "command" || fault == "lost-response" && posts < 5)
                throw unavailable;
            return Task.CompletedTask;
        };
        factory.Host.AfterConversationReply = (_, comment, body) =>
        {
            factory.Host.Comment(number, comment, ReviewWalk.BotLogin, "NONE", body);
            if (fault is "lost-response" or "posting-login")
                throw unavailable;
        };
        try
        {
            if (fault == "command")
            {
                factory.Host.Comment(number, commandId, "lee", "COLLABORATOR", "/antiphon check-fixes");
                (await PassAsync(poller)).CommandsHandled.ShouldBe(1);
            }
            else
            {
                using var scope = factory.Services.CreateScope();
                var service = ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider, new ReviewViewer("ops", null, []));
                await service.CheckFixesCoreAsync(Guid.Parse(id), null, default);
            }

            if (fault == "listing")
                factory.Host.ListConversationCommentsFailure = unavailable;
            if (fault == "posting-login")
            {
                await RecoverSummaryAsync(log);
                factory.Host.PostingLoginFailure = unavailable;
            }
            for (var i = 0; i < 5; i++)
            {
                if (fault == "command")
                    (await PassAsync(poller)).CommandsHandled.ShouldBe(0);
                else
                    await RecoverSummaryAsync(log);
            }
            var pending = await claims.SingleAsync();
            pending.AcknowledgedAt.ShouldBeNull();
            factory.Decisions.Requests.ShouldHaveSingleItem();
            var expectedPosts = fault switch { "listing" => 0, "posting-login" => 1, _ => 5 };
            posts.ShouldBe(expectedPosts);
            factory.Host.ListConversationCommentsFailure = null;
            factory.Host.PostingLoginFailure = null;
            factory.Host.BeforeConversationReply = null;
            factory.Host.AfterConversationReply = null;

            if (fault == "command")
                await PassAsync(poller);
            else
                await RecoverSummaryAsync(log);
            if (expectedPosts == 5)
            {
                // A healthy automatic pass still cannot spend a sixth attempt.
                (await claims.SingleAsync()).AcknowledgedAt.ShouldBeNull();
                pr.Read(p => p.ConversationReplies.Count).ShouldBe(fault == "lost-response" ? 1 : 0);
            }
            else
                (await claims.SingleAsync()).AcknowledgedAt.ShouldNotBeNull();

            // The same verdict may recover an exhausted delivery. Once acknowledged it stays quiet.
            for (var i = 0; i < 2; i++)
                (await RequestFixCheckAsync(client, id)).Verdicts.ShouldHaveSingleItem().Verdict.ShouldBe("not-fixed");
            var receipt = await claims.SingleAsync();
            receipt.AcknowledgedAt.ShouldNotBeNull();
            receipt.CommentId.ShouldBe(pending.CommentId);
            receipt.Reply.ShouldBe(pending.Reply);
            pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem()).ShouldContain(ReviewCommand.AnswerTag(receipt.CommentId));
            pending.AckAttempts.ShouldBe(expectedPosts);
            receipt.AckAttempts.ShouldBe(expectedPosts + 1);
            if (fault is "post" or "lost-response")
                log.Entries.ShouldContain(e => e.Level == LogLevel.Warning && e.Message.Contains("exhausted")
                    && e.Message.Contains(pending.CommentId));
            factory.Decisions.Requests.Count.ShouldBe(3);
        }
        finally
        {
            factory.Host.ListConversationCommentsFailure = null;
            factory.Host.PostingLoginFailure = null;
            factory.Host.PostingLogin = login;
            factory.Host.BeforeConversationReply = null;
            factory.Host.AfterConversationReply = null;
            executor.Enabled = enabled;
            await claims.Where(c => c.AcknowledgedAt == null).ExecuteDeleteAsync();
        }
    }
}
