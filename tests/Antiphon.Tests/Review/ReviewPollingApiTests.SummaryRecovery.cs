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
    [Arguments(25754, "steer")]
    [Arguments(25755, "wrong-body")]
    [Arguments(25756, "missing-verdict")]
    [Arguments(25757, "missing-command")]
    [Arguments(25758, "invalid-audit")]
    [Arguments(25759, "audited")]
    [Arguments(25760, "legacy-steer")]
    [Arguments(25761, "legacy-exact")]
    public async Task C2571_quoted_command_tags_cannot_acknowledge_a_summary(int number, string scenario)
    {
        var (client, poller, _, pr) = await DisputableRunAsync(number);
        using var http = client;
        using var observer = factory.Services.CreateScope();
        var command = $"{number}1";
        var claims = CommandClaims(observer, number, command);
        var login = factory.Host.PostingLogin;
        factory.Host.PostingLogin = _ => ReviewWalk.BotLogin;
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice);
        factory.Host.Comment(number, command, "lee", "COLLABORATOR", "/antiphon check-fixes");
        factory.Host.BeforeConversationReply = (_, _) => throw new CodeHostException(CodeHostFailureKind.Unavailable, "Not accepted");
        try
        {
            (await PassAsync(poller)).CommandsHandled.ShouldBe(1);
            factory.Host.BeforeConversationReply = null;
            var original = await claims.SingleAsync();
            original.AcknowledgedAt.ShouldBeNull();
            var body = original.Reply.ShouldNotBeNull();
            var tag = ReviewCommand.AnswerTag(command);
            var verdict = ReviewCommand.AnswerTag((await SummaryClaims(observer, number).SingleAsync()).CommentId);
            body.ShouldEndWith($"{tag}\n{verdict}");
            var legacy = body[..body.LastIndexOf('\n')];
            if (scenario.StartsWith("legacy", StringComparison.Ordinal))
                await claims.ExecuteUpdateAsync(set => set.SetProperty(c => c.Reply, legacy));

            var otherReply = scenario switch
            {
                "steer" or "legacy-steer" => $"Round 2 queued, steer: {tag}.\n\n{ReviewCommand.AnswerTag($"{number}2")}",
                "wrong-body" => $"**Fix check**\n- F1 fixed\n\n{tag}\n{verdict}",
                "missing-verdict" or "legacy-exact" => legacy,
                "missing-command" => body.Replace(tag + "\n", ""),
                "invalid-audit" => body + "\n\n<!-- antiphon-write:other -->",
                "audited" => body + $"\n\n<!-- antiphon-write:{Guid.NewGuid():N} -->",
                _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
            };
            factory.Host.Comment(number, $"{number}3", "antiphon", "NONE", otherReply);
            using var restart = ActivatorUtilities.CreateInstance<ReviewPoller>(factory.Services, new ReviewPollingState());
            (await PassAsync(restart)).CommandsHandled.ShouldBe(0);
            var recovered = await claims.SingleAsync();
            recovered.AckAttempts.ShouldBe(2);
            recovered.AcknowledgedAt.HasValue.ShouldBe(scenario is "audited" or "legacy-exact");
            pr.Read(p => p.ConversationReplies.Count).ShouldBe(0, "a conflicting marker must also prevent a resend");
            factory.Decisions.Requests.ShouldHaveSingleItem();
        }
        finally
        {
            factory.Host.BeforeConversationReply = null;
            factory.Host.PostingLogin = login;
            await claims.Where(c => c.AcknowledgedAt == null).ExecuteDeleteAsync();
        }
    }

    private static IQueryable<ReviewPollingCommandClaim> CommandClaims(IServiceScope scope, int number, string command) =>
        scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<ReviewPollingCommandClaim>().AsNoTracking()
            .Where(c => c.RepositoryKey == DefaultIdentity.Key && c.PrNumber == number && c.CommentId == command);

    [Test]
    [Arguments(25762, "delete")]
    [Arguments(25763, "overlap")]
    public async Task C2571_exhausted_replay_defers_on_a_moving_github_listing(int number, string movement)
    {
        var (client, _, id, _) = await DisputableRunAsync(number);
        using var http = client;
        using var observer = factory.Services.CreateScope();
        var claims = SummaryClaims(observer, number);
        var executor = factory.Services.GetRequiredService<IOptions<ReviewExecutorSettings>>().Value;
        var enabled = executor.Enabled;
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice);
        using var history = new MovingHistory(number, movement);
        using var transport = new HttpClient(history);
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
            for (var i = 0; i < 5; i++)
                await RecoverSummaryAsync(log, router);
            var exhausted = await claims.SingleAsync();
            exhausted.AckAttempts.ShouldBe(5);
            exhausted.AcknowledgedAt.ShouldBeNull();
            history.Accepted.ShouldHaveSingleItem().ShouldBe(exhausted.Reply);

            await ReplayAsync();
            history.Moved.ShouldBeTrue();
            history.Accepted.Count.ShouldBe(1, "the accepted summary moved from position 101 into page one");
            var deferred = await claims.SingleAsync();
            deferred.AcknowledgedAt.ShouldBeNull();
            deferred.AckAttempts.ShouldBe(5);
            await ReplayAsync();
            (await claims.SingleAsync()).AcknowledgedAt.ShouldNotBeNull();
            history.Accepted.Count.ShouldBe(1);
        }
        finally
        {
            executor.Enabled = enabled;
            await claims.Where(c => c.AcknowledgedAt == null).ExecuteDeleteAsync();
        }

        async Task ReplayAsync()
        {
            using var scope = factory.Services.CreateScope();
            var service = ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider, new ReviewViewer("ops", null, []));
            var check = await service.CheckFixesCoreAsync(Guid.Parse(id), null, default);
            var binding = router.Resolve(check.Subject);
            await scope.ServiceProvider.GetRequiredService<ReviewPublications>()
                .DeliverAsync(check.Summary.ShouldNotBeNull(), () => binding, default);
        }
    }

    private sealed class MovingHistory(int number, string movement) : HttpMessageHandler
    {
        public List<string> Accepted { get; } = [];
        public bool Moved { get; private set; }
        private int _posts;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            uri.AbsolutePath.ShouldBe($"/api/v3/repositories/301/issues/{number}/comments");
            if (request.Method == HttpMethod.Post)
            {
                if (++_posts < 5)
                    throw new HttpRequestException("Not accepted");
                using var post = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Accepted.Add(post.RootElement.GetProperty("body").GetString()!);
                if (_posts == 5)
                    throw new HttpRequestException("Accepted with lost response");
                return Json(new { id = 102 });
            }

            request.Method.ShouldBe(HttpMethod.Get);
            if (Accepted.Count == 0)
                return Json(Array.Empty<object>());
            var page = int.Parse(System.Web.HttpUtility.ParseQueryString(uri.Query)["page"]!);
            var comments = Enumerable.Range(1, 101).Select(i => new
            {
                id = i, body = i == 101 ? Accepted[0] : "older",
                html_url = $"https://github.example/acme/widgets/pull/{number}#issuecomment-{i}",
                user = new { login = "antiphon" },
            });
            if (page == 2 && !Moved)
            {
                Moved = true;
                if (movement == "overlap")
                    return Json(comments.Skip(99));
            }
            return Json(comments.Skip(Moved && movement == "delete" ? 1 : 0).Skip(100 * (page - 1)).Take(100));

            HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
            {
                RequestMessage = request, Content = JsonContent.Create(value),
            };
        }
    }

    [Test]
    [Arguments(25764, false)]
    [Arguments(25765, true)]
    public async Task C2571_failed_reads_cannot_starve_the_next_summary(int number, bool command)
    {
        var (client, _, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        using var observer = factory.Services.CreateScope();
        var db = observer.ServiceProvider.GetRequiredService<AppDbContext>();
        var executor = factory.Services.GetRequiredService<IOptions<ReviewExecutorSettings>>().Value;
        var enabled = executor.Enabled;
        var login = factory.Host.PostingLogin;
        var log = new RecordingLogger<ReviewPublications>();
        var reads = 0;
        var oldest = DateTime.UtcNow.AddHours(-1);
        const int blocked = 20;
        var rows = Enumerable.Range(1, blocked + 1).Select(i =>
        {
            var key = $"fix-check:{Guid.Parse(id):N}:{HeadSha}:{i:x64}";
            var delivery = command ? $"{number}{i:D3}" : key;
            var commandTag = command ? ReviewCommand.AnswerTag(delivery) + "\n" : "";
            return new ReviewPollingCommandClaim
            {
                RepositoryKey = DefaultIdentity.Key, PrNumber = number, CommentId = delivery, ClaimedAt = oldest.AddSeconds(i),
                Reply = $"**Fix check**\n- F{i} still present\n\n{commandTag}{ReviewCommand.AnswerTag(key)}",
            };
        }).ToList();
        var claims = db.Set<ReviewPollingCommandClaim>().AsNoTracking()
            .Where(c => c.RepositoryKey == DefaultIdentity.Key && c.PrNumber == number);
        executor.Enabled = false;
        try
        {
            db.AddRange(rows);
            await db.SaveChangesAsync();
            foreach (var row in rows.Take(blocked))
                factory.Host.Comment(number, $"accepted-{row.CommentId}", "antiphon", "NONE", row.Reply!);
            // Only the first twenty need an identity read. The later summary has no marker.
            factory.Host.PostingLogin = target =>
            {
                if (target.PrNumber != number)
                    return ReviewWalk.BotLogin;
                reads++;
                throw new CodeHostException(CodeHostFailureKind.Unavailable, "Permanent identity read failure");
            };
            await PassQueueAsync();
            reads.ShouldBe(blocked);
            pr.Read(p => p.ConversationReplies.Count).ShouldBe(0);
            for (var i = 0; i < 6; i++)
                await PassQueueAsync();

            var last = rows.Last().CommentId;
            (await claims.SingleAsync(c => c.CommentId == last)).AcknowledgedAt.ShouldNotBeNull();
            pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem()).ShouldBe(rows.Last().Reply);
            var oldIds = rows.Take(blocked).Select(c => c.CommentId).ToArray();
            (await claims.CountAsync(c => oldIds.Contains(c.CommentId) && c.AckAttempts == 0 && c.AcknowledgedAt == null))
                .ShouldBe(blocked);
            reads.ShouldBe(blocked * 6);
            await PassQueueAsync();
            reads.ShouldBe(blocked * 6, "automatic work must stop for the blocked deliveries");
            if (!command)
                log.Entries.ShouldContain(e => e.Level == LogLevel.Warning && e.Message.Contains("exhausted")
                    && e.Message.Contains(rows[0].CommentId));
        }
        finally
        {
            factory.Host.PostingLogin = login;
            executor.Enabled = enabled;
            await claims.ExecuteDeleteAsync();
        }

        async Task PassQueueAsync()
        {
            if (!command)
                await RecoverSummaryAsync(log);
            else
            {
                using var restarted = ActivatorUtilities.CreateInstance<ReviewPoller>(factory.Services, new ReviewPollingState());
                (await PassAsync(restarted)).CommandsHandled.ShouldBe(0);
            }
        }
    }
}
