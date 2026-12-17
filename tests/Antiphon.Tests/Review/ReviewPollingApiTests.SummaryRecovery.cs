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
    [Arguments(25774, "bare-audited")]
    [Arguments(25775, "legacy-bare")]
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
                "missing-verdict" or "legacy-exact" or "legacy-bare" => legacy,
                "missing-command" => body.Replace(tag + "\n", ""),
                "invalid-audit" => body + "\n\n<!-- antiphon-write:other -->",
                "audited" or "bare-audited" => body + $"\n\n<!-- antiphon-write:{Guid.NewGuid():N} -->",
                _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
            };
            var author = scenario is "bare-audited" or "legacy-bare" ? "antiphon" : "Antiphon[bot]";
            factory.Host.Comment(number, $"{number}3", author, "NONE", otherReply);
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
            check.Summaries.ShouldHaveSingleItem();
            await scope.ServiceProvider.GetRequiredService<ReviewPublications>()
                .DeliverAllAsync(check.Summaries, _ => binding, explicitReplay: true, default);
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
                user = new { login = ReviewWalk.BotLogin },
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
        // A command pass also reads the login for thread sync. Count the PR history reads
        // made by the summary sender, including the one healthy read without a marker.
        var firstListing = factory.Host.CommentListings.Count;
        int HistoryReads() => factory.Host.CommentListings.Skip(firstListing).Count(since => since == DateTime.UnixEpoch);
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
                factory.Host.Comment(number, $"accepted-{row.CommentId}", ReviewWalk.BotLogin, "NONE", row.Reply!);
            // Only the first twenty need an identity read. The later summary has no marker.
            factory.Host.PostingLogin = target =>
            {
                if (target.PrNumber != number)
                    return ReviewWalk.BotLogin;
                throw new CodeHostException(CodeHostFailureKind.Unavailable, "Permanent identity read failure");
            };
            await PassQueueAsync();
            HistoryReads().ShouldBe(blocked);
            pr.Read(p => p.ConversationReplies.Count).ShouldBe(0);
            for (var i = 0; i < 6; i++)
                await PassQueueAsync();

            var last = rows.Last().CommentId;
            (await claims.SingleAsync(c => c.CommentId == last)).AcknowledgedAt.ShouldNotBeNull();
            pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem()).ShouldBe(rows.Last().Reply);
            var oldIds = rows.Take(blocked).Select(c => c.CommentId).ToArray();
            (await claims.CountAsync(c => oldIds.Contains(c.CommentId) && c.AckAttempts == 0 && c.AcknowledgedAt == null))
                .ShouldBe(blocked);
            HistoryReads().ShouldBe(blocked * 6 + 1);
            await PassQueueAsync();
            HistoryReads().ShouldBe(blocked * 6 + 1, "automatic work must stop for the blocked deliveries");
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

    [Test]
    public async Task C2571_a_failed_ordinary_batch_cannot_starve_a_command_summary()
    {
        const int number = 25776;
        const string command = "257761";
        var (client, poller, _, pr) = await DisputableRunAsync(number);
        using var http = client;
        using var observer = factory.Services.CreateScope();
        var db = observer.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = db.Set<ReviewPollingCommandClaim>().AsNoTracking()
            .Where(c => c.RepositoryKey == DefaultIdentity.Key && c.PrNumber == number);
        var summary = CommandClaims(observer, number, command);
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice);
        factory.Host.Comment(number, command, "lee", "COLLABORATOR", "/antiphon check-fixes");
        factory.Host.BeforeConversationReply = (_, _) => throw new CodeHostException(CodeHostFailureKind.Unavailable, "Not accepted");
        try
        {
            (await PassAsync(poller)).CommandsHandled.ShouldBe(1);
            factory.Host.BeforeConversationReply = null;
            var pending = await summary.SingleAsync();
            pending.AcknowledgedAt.ShouldBeNull();
            pending.AckAttempts.ShouldBe(1);
            pending.Reply.ShouldNotBeNull().ShouldContain("F1 still present");
            var ordinary = Enumerable.Range(1, 20).Select(i => $"{number}{i:D3}").ToArray();
            db.AddRange(ordinary.Select(id => new ReviewPollingCommandClaim
            {
                RepositoryKey = DefaultIdentity.Key, PrNumber = number, CommentId = id,
                ClaimedAt = pending.ClaimedAt!.Value.AddMinutes(-1),
                Reply = $"Round 2 queued.\n\n{ReviewCommand.AnswerTag(id)}",
            }));
            await db.SaveChangesAsync();

            factory.Host.RepositoryFeedFailure = new CodeHostException(CodeHostFailureKind.Unavailable, "Repository feed outage");
            for (var pass = 0; pass < 2; pass++)
            {
                var result = await poller.PollOnceAsync("test", default);
                result.Repos.Single().Error.ShouldNotBeNull().ShouldContain("Repository feed outage");
            }
            (await rows.CountAsync(c => ordinary.Contains(c.CommentId) && c.AcknowledgedAt == null && c.AckAttempts == 0))
                .ShouldBe(20);
            var recovered = await summary.SingleAsync();
            recovered.AcknowledgedAt.ShouldNotBeNull();
            recovered.AckAttempts.ShouldBe(2);
            pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem()).ShouldBe(pending.Reply);
            factory.Decisions.Requests.ShouldHaveSingleItem();
        }
        finally
        {
            factory.Host.RepositoryFeedFailure = null;
            factory.Host.BeforeConversationReply = null;
            await rows.ExecuteDeleteAsync();
        }
    }

    [Test]
    public async Task C2571_a_poll_replays_each_summary_at_most_once()
    {
        const int number = 25779;
        const string command = "257791";
        var (client, poller, _, pr) = await DisputableRunAsync(number);
        using var http = client;
        using var observer = factory.Services.CreateScope();
        var claims = CommandClaims(observer, number, command);
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice);
        var posts = 0;
        factory.Host.BeforeConversationReply = (_, _) =>
        {
            posts++;
            throw new CodeHostException(CodeHostFailureKind.Unavailable, "Not accepted");
        };
        try
        {
            factory.Host.Comment(number, command, "lee", "COLLABORATOR", "/antiphon check-fixes");
            (await PassAsync(poller)).CommandsHandled.ShouldBe(1);
            (await claims.SingleAsync()).AckAttempts.ShouldBe(1);
            factory.Host.Comment(number, "257792", "lee", "COLLABORATOR", "/antiphon check-fixes");
            (await PassAsync(poller)).CommandsHandled.ShouldBe(1);
            posts.ShouldBe(2, "the automatic queue and the new command share one pass");
            var pending = await claims.SingleAsync();
            pending.AckAttempts.ShouldBe(2);
            pending.AcknowledgedAt.ShouldBeNull();
            pr.Read(p => p.ConversationReplies.Count).ShouldBe(0);
            factory.Decisions.Requests.Count.ShouldBe(2);
        }
        finally
        {
            factory.Host.BeforeConversationReply = null;
            await claims.ExecuteDeleteAsync();
        }
    }

    [Test]
    [Arguments(25777, false)]
    [Arguments(25778, true)]
    public async Task C2571_a_suspended_delivery_cannot_hide_an_exhausted_fixed_verdict(int number, bool byCommand)
    {
        var (client, poller, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        using var observer = factory.Services.CreateScope();
        var rows = observer.ServiceProvider.GetRequiredService<AppDbContext>().Set<ReviewPollingCommandClaim>().AsNoTracking()
            .Where(c => c.RepositoryKey == DefaultIdentity.Key && c.PrNumber == number);
        var summaries = SummaryClaims(observer, number);
        var executor = factory.Services.GetRequiredService<IOptions<ReviewExecutorSettings>>().Value;
        var enabled = executor.Enabled;
        var login = factory.Host.PostingLogin;
        var log = new RecordingLogger<ReviewPublications>();
        var outage = new CodeHostException(CodeHostFailureKind.Unavailable, "Unavailable");
        executor.Enabled = false;
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice);
        factory.Host.AfterConversationReply = (_, comment, body) =>
        {
            factory.Host.Comment(number, comment, ReviewWalk.BotLogin, "NONE", body);
            throw outage;
        };
        try
        {
            (await RequestFixCheckAsync(client, id)).Verdicts.ShouldHaveSingleItem().Verdict.ShouldBe("not-fixed");
            factory.Host.AfterConversationReply = null;
            var first = await summaries.SingleAsync();
            first.AcknowledgedAt.ShouldBeNull();
            first.AckAttempts.ShouldBe(1);
            var failures = rows.Where(c => c.CommentId == "fix-read:" + first.CommentId);
            factory.Host.PostingLogin = target => target.PrNumber == number ? throw outage : ReviewWalk.BotLogin;
            for (var i = 0; i < 6; i++)
                await RecoverSummaryAsync(log);
            (await failures.SingleAsync()).AckAttempts.ShouldBe(6);
            log.Entries.ShouldContain(e => e.Level == LogLevel.Warning && e.Message.Contains("exhausted")
                && e.Message.Contains(first.CommentId));

            // Commit the new verdict, then let the worker exhaust only its delivery.
            factory.Decisions.Pick("fix_f1", "fixed", DecisionQuestionKind.Choice);
            using (var scope = factory.Services.CreateScope())
            {
                var service = ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider, new ReviewViewer("ops", null, []));
                var check = await service.CheckFixesCoreAsync(Guid.Parse(id), null, default);
                check.Report.Verdicts.ShouldHaveSingleItem().Verdict.ShouldBe("fixed");
            }
            var posts = 0;
            factory.Host.BeforeConversationReply = (_, _) =>
            {
                posts++;
                throw outage;
            };
            for (var i = 0; i < 5; i++)
                await RecoverSummaryAsync(log);
            factory.Host.BeforeConversationReply = null;
            await RecoverSummaryAsync(log);
            posts.ShouldBe(5);
            (await failures.SingleAsync()).AckAttempts.ShouldBe(6);
            var later = summaries.Where(c => c.CommentId != first.CommentId);
            var decisive = await later.SingleAsync();
            decisive.AcknowledgedAt.ShouldBeNull();
            decisive.AckAttempts.ShouldBe(5);
            decisive.Reply.ShouldNotBeNull().ShouldContain("F1 fixed");
            pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem()).ShouldBe(first.Reply);

            if (byCommand)
            {
                factory.Host.Comment(number, $"{number}1", "lee", "COLLABORATOR", "/antiphon check-fixes");
                (await PassAsync(poller)).CommandsHandled.ShouldBe(1);
            }
            else
                (await RequestFixCheckAsync(client, id)).Verdicts.ShouldBeEmpty();

            (await failures.SingleAsync()).AckAttempts.ShouldBe(7);
            var suspended = await summaries.SingleAsync(c => c.CommentId == first.CommentId);
            suspended.AcknowledgedAt.ShouldBeNull();
            suspended.AckAttempts.ShouldBe(1);
            var recovered = await later.SingleAsync();
            recovered.AcknowledgedAt.ShouldNotBeNull();
            recovered.AckAttempts.ShouldBe(6);
            pr.Read(p => p.ConversationReplies.ToArray()).ShouldBe(new[] { first.Reply!, decisive.Reply! });
            factory.Decisions.Requests.Count.ShouldBe(2);
        }
        finally
        {
            factory.Host.AfterConversationReply = null;
            factory.Host.BeforeConversationReply = null;
            factory.Host.PostingLogin = login;
            executor.Enabled = enabled;
            await rows.ExecuteDeleteAsync();
        }
    }

    [Test]
    [Arguments(25766, "fixed")]
    [Arguments(25767, "fixed-command")]
    [Arguments(25768, "legacy")]
    [Arguments(25769, "legacy-fixed-accepted")]
    [Arguments(25770, "legacy-ambiguous")]
    [Arguments(25771, "legacy-other-head")]
    [Arguments(25772, "blocked-fixed")]
    public async Task C2571_explicit_check_replays_the_original_exhausted_delivery(int number, string scenario)
    {
        var (client, poller, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        using var observer = factory.Services.CreateScope();
        var db = observer.ServiceProvider.GetRequiredService<AppDbContext>();
        var executor = factory.Services.GetRequiredService<IOptions<ReviewExecutorSettings>>().Value;
        var enabled = executor.Enabled;
        var login = factory.Host.PostingLogin;
        var legacy = scenario.StartsWith("legacy", StringComparison.Ordinal);
        var command = legacy || scenario == "fixed-command";
        var blocked = scenario == "blocked-fixed";
        var accepted = scenario == "legacy-fixed-accepted";
        var shouldReplay = scenario is not ("legacy-ambiguous" or "legacy-other-head");
        var verdict = scenario == "legacy" ? "not-fixed" : "fixed";
        var commandId = $"{number}1";
        var keys = SummaryClaims(observer, number);
        var claims = command ? CommandClaims(observer, number, commandId) : keys;
        var failure = new CodeHostException(CodeHostFailureKind.Unavailable, "Delivery interrupted");
        var sends = 0;
        var log = new RecordingLogger<ReviewPublications>();
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", verdict, DecisionQuestionKind.Choice);
        executor.Enabled = false;
        factory.Host.PostingLogin = _ => ReviewWalk.BotLogin;
        factory.Host.BeforeConversationReply = (_, _) =>
        {
            if (++sends == 5 && accepted)
                return Task.CompletedTask;
            throw failure;
        };
        factory.Host.AfterConversationReply = (_, comment, body) =>
        {
            factory.Host.Comment(number, comment, ReviewWalk.BotLogin, "NONE", body);
            throw failure;
        };
        try
        {
            if (blocked)
                factory.Host.ListConversationCommentsFailure = failure;
            if (command)
            {
                factory.Host.Comment(number, commandId, "lee", "COLLABORATOR", "/antiphon check-fixes");
                (await PassAsync(poller)).CommandsHandled.ShouldBe(1);
            }
            else
                (await RequestFixCheckAsync(client, id)).Verdicts.ShouldHaveSingleItem().Verdict.ShouldBe(verdict);

            if (legacy)
            {
                var key = await keys.SingleAsync();
                key.Reply.ShouldBeNull();
                var tagged = (await claims.SingleAsync()).Reply.ShouldNotBeNull();
                var original = tagged[..tagged.LastIndexOf('\n')];
                original.ShouldEndWith(ReviewCommand.AnswerTag(commandId));
                await claims.ExecuteUpdateAsync(set => set.SetProperty(c => c.Reply, original));
                if (scenario == "legacy-ambiguous")
                {
                    key.CommentId = key.CommentId.Replace(Guid.Parse(id).ToString("N"), Guid.NewGuid().ToString("N"));
                    db.Add(key);
                    await db.SaveChangesAsync();
                }
                if (scenario == "legacy-other-head")
                {
                    var other = key.CommentId.Replace(HeadSha, FixedHeadSha);
                    other.ShouldNotBe(key.CommentId);
                    await keys.ExecuteUpdateAsync(set => set.SetProperty(c => c.CommentId, other));
                }
            }
            for (var i = 0; i < (blocked ? 5 : 4); i++)
            {
                if (command)
                    (await PassAsync(poller)).CommandsHandled.ShouldBe(0);
                else
                    await RecoverSummaryAsync(log);
            }
            var exhausted = await claims.SingleAsync();
            exhausted.AckAttempts.ShouldBe(blocked ? 0 : 5);
            exhausted.AcknowledgedAt.ShouldBeNull();
            sends.ShouldBe(blocked ? 0 : 5);
            factory.Host.ListConversationCommentsFailure = null;
            factory.Host.BeforeConversationReply = null;
            factory.Host.AfterConversationReply = null;
            if (command)
                await PassAsync(poller);
            else
                await RecoverSummaryAsync(log);
            (await claims.SingleAsync()).AcknowledgedAt.ShouldBeNull();
            pr.Read(p => p.ConversationReplies.Count).ShouldBe(accepted ? 1 : 0);

            if (scenario == "fixed-command")
            {
                factory.Host.Comment(number, $"{number}2", "lee", "COLLABORATOR", "/antiphon check-fixes");
                (await PassAsync(poller)).CommandsHandled.ShouldBe(1);
            }
            else
            {
                var report = await RequestFixCheckAsync(client, id);
                if (verdict == "fixed")
                    report.Verdicts.ShouldBeEmpty();
                else
                    report.Verdicts.ShouldHaveSingleItem().Verdict.ShouldBe(verdict);
            }
            var receipt = await claims.SingleAsync();
            receipt.AcknowledgedAt.HasValue.ShouldBe(shouldReplay);
            receipt.AckAttempts.ShouldBe(exhausted.AckAttempts + (shouldReplay ? 1 : 0));
            if (shouldReplay)
                pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem()).ShouldBe(exhausted.Reply);
            else
                pr.Read(p => p.ConversationReplies.Count).ShouldBe(0);
            factory.Decisions.Requests.Count.ShouldBe(verdict == "fixed" ? 1 : 2);
        }
        finally
        {
            factory.Host.ListConversationCommentsFailure = null;
            factory.Host.BeforeConversationReply = null;
            factory.Host.AfterConversationReply = null;
            factory.Host.PostingLogin = login;
            executor.Enabled = enabled;
            await db.Set<ReviewPollingCommandClaim>().Where(c => c.RepositoryKey == DefaultIdentity.Key && c.PrNumber == number)
                .ExecuteDeleteAsync();
        }
    }
}
