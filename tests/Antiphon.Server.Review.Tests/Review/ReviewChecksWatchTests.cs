using System.Net;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #337: <c>WaitForChecks: watch</c> approves while the awaited checks run and watches them afterwards (<c>WatchOnFailure</c>:
/// comment, status or dismiss); a waiting check that counts approvals is named, with its description, while the wait holds the approval;
/// and the code host's description of each check is read and kept.
/// </summary>
[Category("Unit")]
public sealed class ReviewChecksWatchTests
{
    private const string ApprovalBot = "approval-bot/bot-review";
    private const string TwoApprovals = "Bot PR by renovate requires 2 approvals (1 so far)";

    private static CodeHostChecks Read(params CodeHostCheck[] checks) => new(checks, ["build", ApprovalBot]);

    private static ReviewChecksWait.Spec Spec(string mode, params string[] ignore) => new(mode, true, 120, [], ignore);

    [Test]
    public void Watch_is_a_mode_and_WatchOnFailure_is_read_per_repo_and_validated()
    {
        var policy = new ReviewPolicySettings
        {
            WaitForChecks = "watch",
            Repos = new(StringComparer.OrdinalIgnoreCase) { ["owner/app"] = new() { WatchOnFailure = "Status" } },
        };

        var spec = ReviewChecksWait.For(policy.ForRepo("owner/app").Policy);
        (spec.Mode, spec.OnFailure).ShouldBe((ReviewChecksWait.Watch, ReviewChecksWait.WatchStatus));
        ReviewChecksWait.For(policy).OnFailure.ShouldBe(ReviewChecksWait.WatchComment, "unset is comment");
        ReviewPolicySettingsValidator.Problems(policy).ShouldBeEmpty();

        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings
        {
            WaitForChecks = "sometimes",
            WatchOnFailure = "revert",
            Repos = new(StringComparer.OrdinalIgnoreCase) { ["owner/app"] = new() { WatchOnFailure = "shout" } },
        }).ShouldBe([
            "Review:Policy:WaitForChecks 'sometimes' is not required, all, off, watch.",
            "Review:Policy:WatchOnFailure 'revert' is not comment, status, dismiss.",
            "Review:Policy:Repos:owner/app:WatchOnFailure 'shout' is not comment, status, dismiss.",
        ]);
    }

    [Test]
    public void A_waiting_check_that_counts_approvals_is_named_with_its_description_while_the_wait_holds_the_approval()
    {
        var read = Read(
            new CodeHostCheck("build", CodeHostCheckState.Passed, "https://ci.example/build/1", "success", "Build succeeded"),
            new CodeHostCheck(ApprovalBot, CodeHostCheckState.Pending, "https://bot.example/pr/7", "pending", TwoApprovals));

        var held = ReviewChecksWait.Evaluate(read, Spec(ReviewChecksWait.Required));
        held.Verdict.ShouldBe(ReviewChecksWait.Verdict.Pending);
        held.Summary.ShouldBe($"Waiting on CI: {ApprovalBot}; {ApprovalBot} waits for approvals (\"{TwoApprovals}\"): Antiphon approves only after the "
            + "awaited checks pass, so list it in IgnoreChecks, or use WaitForChecks: watch");
        var kept = ReviewChecksWait.Kept(held, Spec(ReviewChecksWait.Required), "head1", DateTime.UtcNow);
        var bot = kept.Checks.Single(c => c.Name == ApprovalBot);
        (bot.Description, bot.WaitsForApprovals).ShouldBe((TwoApprovals, true));
        kept.Checks.Single(c => c.Name == "build").WaitsForApprovals.ShouldBeFalse("a passed check waits for nothing");

        ReviewChecksWait.Evaluate(read, Spec(ReviewChecksWait.Watch)).Summary.ShouldBe($"Waiting on CI: {ApprovalBot}",
            "watch does not hold the approval, so there is no circle to break");

        // Acceptance: in required mode with the approval-counting status ignored, the other checks passing is enough.
        var ignored = ReviewChecksWait.Evaluate(read, Spec(ReviewChecksWait.Required, "approval-bot/*"));
        (ignored.Verdict, ignored.Summary).ShouldBe((ReviewChecksWait.Verdict.Passed, "CI: 1/1 passed"));
    }

    [Test]
    public void Moving_to_watch_lowers_the_checks_gate_and_moving_back_does_not()
    {
        static JsonObject Tree(string? mode) => ReviewPolicyLayering.Tree(new ReviewPolicySettings { WaitForChecks = mode });

        ReviewPolicyLayering.Loosened(Tree("required"), Tree("watch")).ShouldHaveSingleItem().ShouldStartWith("lowering the gate waitForChecks (");
        ReviewPolicyLayering.Loosened(Tree(null), Tree("watch")).ShouldHaveSingleItem("unset is required");
        ReviewPolicyLayering.Loosened(Tree("watch"), Tree("off")).ShouldHaveSingleItem();
        ReviewPolicyLayering.Loosened(Tree("watch"), Tree("required")).ShouldBeEmpty();
        ReviewPolicyLayering.Loosened(Tree("off"), Tree("watch")).ShouldBeEmpty();
    }

    [Test]
    public void The_failure_comment_names_the_check_and_says_what_watch_did()
    {
        var state = ReviewChecksWait.Evaluate(new CodeHostChecks([new CodeHostCheck("lint", CodeHostCheckState.Failed, "https://ci.example/lint/7")], ["lint"]),
            Spec(ReviewChecksWait.Watch));

        var comment = ReviewChecksWatch.FailureComment(state, ReviewChecksWait.WatchComment, "abcdef1234567");
        comment.ShouldStartWith("**A required check failed on abcdef1 after Antiphon approved it.**\n\n- required check failed: [lint](https://ci.example/lint/7)");
        comment.ShouldContain("The approval stands (WatchOnFailure: comment)");
        ReviewChecksWatch.FailureComment(state, ReviewChecksWait.WatchStatus, "abcdef1234567").ShouldContain("set `antiphon/approval` to failure");
        ReviewChecksWatch.FailureComment(state, ReviewChecksWait.WatchDismiss, "abcdef1234567").ShouldContain("dismissed its approval");
    }

    [Test]
    public async Task GitHub_reads_each_checks_description_and_dismisses_the_bots_approval_at_the_head()
    {
        var settings = new ReviewCodeHostSettings();
        settings.Hosts["ghe"] = new ReviewCodeHost
        {
            Kind = ReviewHost.GitHub, BaseUrl = "https://ghe.example/api/v3/", Token = "test", PostingLogin = "antiphon[bot]",
        };
        var handler = new DescribedChecksHandler();
        using var http = new HttpClient(handler);
        var host = new GitHubCodeHost(http, Options.Create(settings), new CodeHostResponseCache());
        var target = new CodeHostTarget("ghe", ReviewHost.GitHub, "acme/widgets", 42);
        var bound = target with { Repository = new CodeHostRepositoryIdentity(new Uri("https://ghe.example/api/v3/"), 501) };

        var read = (await host.GetChecksAsync(target, "main", "head1", default)).ShouldNotBeNull();
        read.Checks.Select(c => (c.Name, c.Description)).ShouldBe([("lint", "3 warnings"), (ApprovalBot, TwoApprovals)], ignoreOrder: true);

        (await host.DismissApprovalAsync(bound, "head1", "A required check failed", default)).ShouldBeTrue();
        handler.Dismissed.ShouldBe(["/api/v3/repositories/501/pulls/42/reviews/77/dismissals"]);
        (await host.DismissApprovalAsync(bound, "head2", "A required check failed", default)).ShouldBeFalse("only a person approved that head");
    }

    private sealed class DescribedChecksHandler : HttpMessageHandler
    {
        public List<string> Dismissed { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            if (request.Method == HttpMethod.Put)
            {
                Dismissed.Add(path);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":77,"state":"DISMISSED"}"""), RequestMessage = request,
                });
            }

            var (status, body) = path switch
            {
                "/api/v3/repos/acme/widgets/commits/head1/check-runs?per_page=100" => (HttpStatusCode.OK,
                    """{"check_runs":[{"name":"lint","status":"completed","conclusion":"success","output":{"title":"3 warnings"}}]}"""),
                "/api/v3/repos/acme/widgets/commits/head1/status?per_page=100" => (HttpStatusCode.OK,
                    $$"""{"statuses":[{"context":"{{ApprovalBot}}","state":"pending","description":"{{TwoApprovals}}"}]}"""),
                "/api/v3/repos/acme/widgets/branches/main/protection/required_status_checks" => (HttpStatusCode.OK, """{"contexts":["lint"]}"""),
                "/api/v3/repos/acme/widgets/rules/branches/main?per_page=100" => (HttpStatusCode.OK, "[]"),
                "/api/v3/repositories/501/pulls/42/reviews?per_page=100&page=1" => (HttpStatusCode.OK,
                    """[{"id":77,"state":"APPROVED","commit_id":"head1","user":{"login":"antiphon[bot]"}},{"id":78,"state":"APPROVED","commit_id":"head2","user":{"login":"dana"}}]"""),
                var other => throw new InvalidOperationException($"Unexpected request {request.Method} {other}"),
            };
            // A bound target's calls are checked against the endpoint that answered.
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body), RequestMessage = request });
        }
    }
}
