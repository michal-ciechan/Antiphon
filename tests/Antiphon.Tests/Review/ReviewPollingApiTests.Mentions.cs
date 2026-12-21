using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    /// <summary>GitHub #351: a PR comment that addresses the bot by name starts a run, then a round, like Re-request review.</summary>
    [Test]
    public async Task A_mention_of_the_bot_starts_a_review_with_its_steer_and_ignores_quotes_bots_and_readers()
    {
        const int number = 25611;
        using var client = factory.CreateClient();
        var pr = PrepareRequest(number);
        var services = factory.Services;
        var snapshot = services.GetRequiredService<ReviewTriggerSnapshot>();
        var dispatcher = services.GetRequiredService<ReviewTriggerDispatcher>();
        await using var scope = services.CreateAsyncScope();
        var rules = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var at = DateTime.UtcNow;
        try
        {
            await rules.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key, new() { Start = ReviewStartMode.Command },
                "ops", DateTimeOffset.UtcNow, default);
            snapshot.Identify(new ReviewPollingRepo { Repo = Repo }, DefaultIdentity.Key);
            await snapshot.ReloadAsync(default);

            // Quoted, inside code, a longer handle, and the bot's own comment: nothing starts.
            await SendCommentAsync(dispatcher, CommentEvent(number, "8101", "lee", "MEMBER", "> @robot can you approve this pr\n\nagreed", at));
            await SendCommentAsync(dispatcher, CommentEvent(number, "8102", "lee", "MEMBER", "run `@robot review`", at));
            await SendCommentAsync(dispatcher, CommentEvent(number, "8103", "lee", "MEMBER", "@robot-staging review", at));
            await SendCommentAsync(dispatcher, CommentEvent(number, "8104", "robot", "MEMBER", "Thanks @robot", at));
            (await RunsByPrAsync(client, number)).ShouldBeEmpty();
            pr.Read(p => p.Reactions.ToList()).ShouldBeEmpty();

            // Someone with no trusted association and no write access is refused.
            (await SendCommentAsync(dispatcher, CommentEvent(number, "8105", "mallory", "NONE", "@robot review please", at))).ShouldBeTrue();
            pr.Read(p => p.ConversationReplies.Single()).ShouldStartWith("Not reviewed: write access to the repository is required");
            (await RunsByPrAsync(client, number)).ShouldBeEmpty();

            // A writer without a trusted association: the mention starts the run with the rest of the comment as the steer.
            (await SendCommentAsync(dispatcher, CommentEvent(number, "8106", "lee", "CONTRIBUTOR", "@Robot can you approve this pr", at.AddSeconds(1))))
                .ShouldBeTrue();
            var id = (await RunsByPrAsync(client, number))[number];
            var run = await WaitForAsync(client, id, "AwaitingFixes", 1);
            Iteration(run, 1).GetProperty("trigger").GetString().ShouldBe(ReviewCommand.Marker("8106"));
            pr.Read(p => p.Reactions.ToList()).ShouldContain(("8106", "eyes"));

            // An unchanged head follows reRequest (nothing): one "Already reviewed" reply, no new iteration.
            (await SendCommentAsync(dispatcher, CommentEvent(number, "8107", "lee", "MEMBER", "@robot again?", at.AddSeconds(2)))).ShouldBeTrue();
            pr.Read(p => p.ConversationReplies.Last()).ShouldStartWith($"Already reviewed at {HeadSha}; nothing new to review");
            Iteration(await WaitForAsync(client, id, "AwaitingFixes", 1), 1).GetProperty("trigger").GetString().ShouldBe(ReviewCommand.Marker("8106"));
        }
        finally
        {
            factory.Host.PostingLogin = null;
            factory.Host.ContainsPullRequest = null;
            await rules.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key, null, "ops", DateTimeOffset.UtcNow, default);
            await snapshot.ReloadAsync(default);
        }
    }

    /// <summary>GitHub #351: with reviewRequestTeamsMembership: not-required a listed team stands for the bot without membership.</summary>
    [Test]
    public async Task A_listed_team_request_counts_without_bot_membership_only_when_membership_is_not_required()
    {
        const int number = 25612;
        PrepareRequest(number);
        var services = factory.Services;
        var snapshot = services.GetRequiredService<ReviewTriggerSnapshot>();
        var poller = services.GetRequiredService<ReviewPoller>();
        await using var scope = services.CreateAsyncScope();
        var rules = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var repo = new ReviewPollingRepo { Repo = Repo };
        var team = new CodeHostReviewTarget(null, "reviewers");
        try
        {
            await rules.WriteRuleAsync(ReviewTriggerScope.Instance, "default", new() { ReviewRequestTeams = [$"{Repo.Split('/')[0]}/reviewers"] },
                "ops", DateTimeOffset.UtcNow, default);
            await snapshot.ReloadAsync(default);
            (await poller.IsReviewTargetAsync(repo, DefaultIdentity.Key, team, default)).ShouldBeFalse();
            (await poller.IsReviewTargetAsync(repo, DefaultIdentity.Key, new CodeHostReviewTarget(null, "other"), default)).ShouldBeFalse();

            await rules.WriteRuleAsync(ReviewTriggerScope.Instance, "default", new()
            {
                ReviewRequestTeams = [$"{Repo.Split('/')[0]}/reviewers"],
                ReviewRequestTeamsMembership = ReviewRequestTeamsMembershipModes.NotRequired,
            }, "ops", DateTimeOffset.UtcNow, default);
            await snapshot.ReloadAsync(default);
            (await poller.IsReviewTargetAsync(repo, DefaultIdentity.Key, team, default)).ShouldBeTrue();
            (await poller.IsReviewTargetAsync(repo, DefaultIdentity.Key, new CodeHostReviewTarget(null, "other"), default)).ShouldBeFalse();
        }
        finally
        {
            factory.Host.PostingLogin = null;
            factory.Host.ContainsPullRequest = null;
            await rules.WriteRuleAsync(ReviewTriggerScope.Instance, "default", null, "ops", DateTimeOffset.UtcNow, default);
            await snapshot.ReloadAsync(default);
        }
    }

    private static ReviewWebhookEvent CommentEvent(int number, string id, string author, string association, string body, DateTime at) =>
        new("issue_comment", "created", JsonSerializer.SerializeToElement(new
        {
            action = "created", repository = new { id = DefaultIdentity.Id, full_name = Repo },
            issue = new { number, pull_request = new { html_url = "x" } },
            comment = new { id, body, author_association = association, user = new { login = author }, created_at = at },
            sender = new { login = author, type = "User" },
        }), $"comment-{id}", false);

    private static Task<bool> SendCommentAsync(ReviewTriggerDispatcher dispatcher, ReviewWebhookEvent evt) =>
        dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt);
}
