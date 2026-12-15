using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #282: which checks bot approval waits for and where they stand (required, all or off; required names from the branch and
/// policy, globs, ignored names and Antiphon's own statuses), the policy check, the failure comment, and the check webhooks that wake
/// a waiting run.
/// </summary>
[Category("Unit")]
public sealed class ReviewChecksWaitTests
{
    private static CodeHostCheck Check(string name, CodeHostCheckState state, string? url = null) => new(name, state, url);

    private static ReviewChecksWait.Spec Spec(string mode = ReviewChecksWait.Required, bool failedBlock = true, string[]? required = null,
        string[]? ignore = null) => new(mode, failedBlock, 120, required ?? [], ignore ?? []);

    [Test]
    public void Required_mode_awaits_the_branch_and_policy_checks_and_a_missing_one_is_expected()
    {
        var read = new CodeHostChecks(
        [
            Check("build", CodeHostCheckState.Passed), Check("lint", CodeHostCheckState.Pending), Check("docs", CodeHostCheckState.Failed),
            Check("antiphon/review", CodeHostCheckState.Pending), Check("deploy/eu", CodeHostCheckState.Passed), Check("deploy/us", CodeHostCheckState.Passed),
        ], ["build", "lint", "antiphon/review"]);

        var state = ReviewChecksWait.Evaluate(read, Spec(required: ["deploy/*", "e2e"]));

        state.Verdict.ShouldBe(ReviewChecksWait.Verdict.Pending);
        state.Checks.Select(c => (c.Name, c.State)).ShouldBe(
        [
            ("deploy/eu", "passed"), ("deploy/us", "passed"), ("e2e", "expected"), ("build", "passed"), ("lint", "pending"),
        ], "docs is not required; Antiphon's own status is never awaited, even when the branch requires it");
        state.Summary.ShouldBe("Waiting on CI: e2e, lint");
    }

    [Test]
    public void A_failed_awaited_check_fails_the_wait_unless_failed_checks_do_not_block()
    {
        var read = new CodeHostChecks([Check("build", CodeHostCheckState.Passed), Check("lint", CodeHostCheckState.Failed, "https://ci.example/7"),
            Check("e2e", CodeHostCheckState.Pending)], ["build", "lint", "e2e"]);

        var failed = ReviewChecksWait.Evaluate(read, Spec());
        failed.Verdict.ShouldBe(ReviewChecksWait.Verdict.Failed, "a failure decides at once, while others still run");
        failed.Summary.ShouldBe("CI: 1/3 passed, lint failed, e2e still running");
        ReviewChecksWait.Park(failed).WaitingOn.ShouldBe(Antiphon.Server.Domain.Enums.ReviewWaitingOn.Author);
        ReviewChecksWait.FailureComment(failed, "0123456789abcdef").ShouldContain("- required check failed: [lint](https://ci.example/7)");
        ReviewChecksWait.FailureKey(failed, "head").ShouldBe("head:lint");

        var over = ReviewChecksWait.Evaluate(read with { Checks = [.. read.Checks.Where(c => c.Name != "e2e"), Check("e2e", CodeHostCheckState.Passed)] },
            Spec(failedBlock: false));
        over.Verdict.ShouldBe(ReviewChecksWait.Verdict.Passed);
        over.Summary.ShouldBe("CI: 2/3 passed, lint failed (FailedChecksBlock off)");
    }

    [Test]
    public void All_mode_awaits_every_reported_check_but_the_ignored_ones_and_off_awaits_none()
    {
        var read = new CodeHostChecks([Check("build", CodeHostCheckState.Passed), Check("Codecov/patch", CodeHostCheckState.Failed),
            Check("antiphon/approval", CodeHostCheckState.Pending)], null);

        ReviewChecksWait.Evaluate(read, Spec(ReviewChecksWait.All, ignore: ["codecov/*"])).Summary.ShouldBe("CI: 1/1 passed");
        ReviewChecksWait.Evaluate(read, Spec(ReviewChecksWait.All)).Verdict.ShouldBe(ReviewChecksWait.Verdict.Failed);
        ReviewChecksWait.Evaluate(read, Spec(ReviewChecksWait.Off)).Summary.ShouldBe("Not waiting for checks (WaitForChecks off)");
        ReviewChecksWait.Evaluate(read, Spec()).Summary.ShouldBe("No required checks are configured, and the branch protection could not be read");
        ReviewChecksWait.Evaluate(null, Spec(required: ["build"])).Verdict.ShouldBe(ReviewChecksWait.Verdict.Passed, "a host that reads no checks");
    }

    [Test]
    public void The_policy_reads_the_repo_value_and_refuses_an_unknown_mode_a_timeout_out_of_range_and_blank_names()
    {
        var policy = new ReviewPolicySettings
        {
            RequiredChecks = ["build"],
            Repos = { ["acme/infra"] = new ReviewRepoPolicySettings { WaitForChecks = "ALL", ChecksTimeoutMinutes = 30, FailedChecksBlock = false } },
        };

        var infra = ReviewChecksWait.For(policy.ForRepo("acme/infra").Policy);
        (infra.Mode, infra.FailedBlock, infra.TimeoutMinutes, string.Join(",", infra.Required)).ShouldBe((ReviewChecksWait.All, false, 30, "build"),
            "a repo entry overrides key by key");
        ReviewChecksWait.For(policy.ForRepo("acme/widgets").Policy).Mode.ShouldBe(ReviewChecksWait.Required);
        ReviewChecksWait.Problems("Review:Policy", "sometimes", 0, [" "], ["x"]).ShouldBe(
        [
            "Review:Policy:WaitForChecks 'sometimes' is not required, all, off.",
            "Review:Policy:ChecksTimeoutMinutes 0 is not between 1 and 10080.",
            "Review:Policy:RequiredChecks:0 is blank.",
        ]);
    }

    [Test]
    public void Finished_check_webhooks_wake_the_runs_at_their_head_and_antiphons_own_statuses_and_pending_ones_do_not()
    {
        var repository = new { id = 301, full_name = "acme/widgets" };
        ReviewTriggerAction Map(string type, string? action, object payload) => ReviewWebhookEvents.Map(
            new ReviewWebhookEvent(type, action, JsonSerializer.SerializeToElement(payload), $"d-{Guid.NewGuid():N}", false), "/antiphon");

        var run = Map("check_run", "completed", new
        {
            action = "completed", repository,
            check_run = new { id = 9, name = "build", head_sha = "abc", conclusion = "success", pull_requests = new[] { new { number = 7 } } },
        });
        (run.Kind, run.PrNumber, run.HeadSha).ShouldBe((ReviewTriggerKind.RefreshPullRequest, (int?)7, "abc"));

        var status = Map("status", null, new { repository, sha = "def", context = "ci/lint", state = "failure", id = 4 });
        (status.Kind, status.PrNumber, status.HeadSha).ShouldBe((ReviewTriggerKind.RefreshPullRequest, (int?)null, "def"), "a status names no PR: the head finds it");

        Map("status", null, new { repository, sha = "def", context = "antiphon/review", state = "success" }).Kind.ShouldBe(ReviewTriggerKind.Ignore);
        Map("status", null, new { repository, sha = "def", context = "ci/lint", state = "pending" }).Kind.ShouldBe(ReviewTriggerKind.Ignore);
        Map("check_run", "created", new { action = "created", repository, check_run = new { name = "build", head_sha = "abc" } }).Kind
            .ShouldBe(ReviewTriggerKind.Ignore);
        Map("check_suite", "completed", new { action = "completed", repository, check_suite = new { id = 3, head_sha = "abc", conclusion = "failure",
            app = new { slug = "github-actions" }, pull_requests = Array.Empty<object>() } }).HeadSha.ShouldBe("abc");
    }
}
