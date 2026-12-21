using System.Net.Http.Json;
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

    /// <summary>GitHub #352: a mention gets a facts-only reply: started, status, why not approved, a finding; thanks get nothing.</summary>
    [Test]
    public async Task Mentions_are_answered_from_run_state_and_questions_start_no_round()
    {
        const int number = 25613;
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

            // No run: a status question says so and starts nothing.
            (await SendCommentAsync(dispatcher, CommentEvent(number, "8201", "lee", "MEMBER", "@robot what's the status?", at))).ShouldBeTrue();
            pr.Read(p => p.ConversationReplies.Single()).ShouldStartWith("There is no Antiphon review of this PR yet.");
            (await RunsByPrAsync(client, number)).ShouldBeEmpty();

            // "Can you approve": a run starts, and the reply says approval is the workflow's, never the request's.
            (await SendCommentAsync(dispatcher, CommentEvent(number, "8202", "lee", "MEMBER", "@robot can you approve this pr", at.AddSeconds(1)))).ShouldBeTrue();
            var id = (await RunsByPrAsync(client, number))[number];
            await WaitForAsync(client, id, "AwaitingFixes", 1);
            var started = pr.Read(p => p.ConversationReplies.Last());
            started.ShouldStartWith("Starting a review now: round 1 queued.");
            started.ShouldContain(ReviewMentionReplies.ApprovalRule);

            // Asking again on the same head: why it is not approved, with the open finding; no new round.
            (await SendCommentAsync(dispatcher, CommentEvent(number, "8203", "lee", "MEMBER", "@robot why haven't you approved?", at.AddSeconds(2)))).ShouldBeTrue();
            var why = pr.Read(p => p.ConversationReplies.Last());
            why.ShouldStartWith("Round 1 is done and waiting for fixes.");
            why.ShouldContain("The lock is released before the flush completes");
            why.ShouldContain(ReviewMentionReplies.ApprovalRule);
            var key = System.Text.RegularExpressions.Regex.Match(why, @"- (F\d+) \(major\)").Groups[1].Value;
            key.ShouldNotBeEmpty();

            (await SendCommentAsync(dispatcher, CommentEvent(number, "8204", "lee", "MEMBER", $"@robot what does {key} mean", at.AddSeconds(3)))).ShouldBeTrue();
            pr.Read(p => p.ConversationReplies.Last()).ShouldStartWith($"**{key}** (major) at `src/Lease.cs");

            // Thanks: no reply, no reaction.
            var replies = pr.Read(p => p.ConversationReplies.Count);
            await SendCommentAsync(dispatcher, CommentEvent(number, "8205", "lee", "MEMBER", "@robot thanks!", at.AddSeconds(4)));
            pr.Read(p => p.ConversationReplies.Count).ShouldBe(replies);
            pr.Read(p => p.Reactions.Any(r => r.Item1 == "8205")).ShouldBeFalse();
            (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}")).GetProperty("iterations").GetArrayLength().ShouldBe(1);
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
