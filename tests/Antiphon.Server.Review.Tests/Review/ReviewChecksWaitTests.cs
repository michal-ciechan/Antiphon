using System.Net;
using System.Text.Json;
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
    [Arguments("success", ReviewChecksWait.Verdict.Passed, "passed", "CI: 2/2 passed")]
    [Arguments("failure", ReviewChecksWait.Verdict.Failed, "failed", "CI: 1/2 passed, build failed")]
    [Arguments("pending", ReviewChecksWait.Verdict.Pending, "pending", "Waiting on CI: build")]
    [Arguments("missing", ReviewChecksWait.Verdict.Pending, "expected", "Waiting on CI: build")]
    public async Task C2557_default_wait_tracks_the_recovered_build_alongside_green_ruleset_checks(
        string result, ReviewChecksWait.Verdict verdict, string buildState, string summary)
    {
        var settings = new ReviewCodeHostSettings();
        settings.Hosts["ghe"] = new ReviewCodeHost { Kind = ReviewHost.GitHub, BaseUrl = "https://ghe.example/api/v3/", Token = "test" };
        using var http = new HttpClient(new HiddenProtectionHandler(result));
        var host = new GitHubCodeHost(http, Options.Create(settings), new CodeHostResponseCache());
        var read = await host.GetChecksAsync(new CodeHostTarget("ghe", ReviewHost.GitHub, "acme/widgets", 42), "main", "head1", default);

        var state = ReviewChecksWait.Evaluate(read, ReviewChecksWait.For(new()));

        state.Verdict.ShouldBe(verdict);
        state.Summary.ShouldBe(summary);
        state.Checks.Select(c => (c.Name, c.State)).ShouldBe([("build", buildState), ("lint", "passed")]);
    }

    private sealed class HiddenProtectionHandler(string result) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = request.RequestUri!.PathAndQuery switch
            {
                "/api/v3/repos/acme/widgets/commits/head1/check-runs?per_page=100" => (HttpStatusCode.OK,
                    """{"check_runs":[{"name":"lint","status":"completed","conclusion":"success"}]}"""),
                "/api/v3/repos/acme/widgets/commits/head1/status?per_page=100" => (HttpStatusCode.OK, result == "missing"
                    ? """{"statuses":[]}""" : $$"""{"statuses":[{"context":"build","state":"{{result}}"}]}"""),
                "/api/v3/repos/acme/widgets/branches/main/protection/required_status_checks" => (HttpStatusCode.NotFound, """{"message":"Not Found"}"""),
                "/api/v3/repos/acme/widgets/branches/main" => (HttpStatusCode.OK,
                    """{"protected":true,"protection":{"required_status_checks":{"checks":[{"context":"build"}]}}}"""),
                "/api/v3/repos/acme/widgets/rules/branches/main?per_page=100" => (HttpStatusCode.OK,
                    """[{"type":"required_status_checks","parameters":{"required_status_checks":[{"context":"lint"}]}}]"""),
                var other => throw new InvalidOperationException($"Unexpected request {other}"),
            };
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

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

        var known = read with { Required = [] };
        ReviewChecksWait.Evaluate(known, Spec(ReviewChecksWait.All, ignore: ["codecov/*"])).Summary.ShouldBe("CI: 1/1 passed");
        ReviewChecksWait.Evaluate(known, Spec(ReviewChecksWait.All)).Verdict.ShouldBe(ReviewChecksWait.Verdict.Failed);
        ReviewChecksWait.Evaluate(read, Spec(ReviewChecksWait.All)).Verdict.ShouldBe(ReviewChecksWait.Verdict.Failed, "a failed awaited check still fails");
        ReviewChecksWait.Evaluate(read, Spec(ReviewChecksWait.Off)).Summary.ShouldBe("Not waiting for checks (WaitForChecks off)");
        ReviewChecksWait.Evaluate(null, Spec()).Verdict.ShouldBe(ReviewChecksWait.Verdict.Passed, "a host with no checks (a local repository)");
    }

    /// <summary>
    /// CARD-2534: an unknown result never approves. A host that reads no checks while policy RequiredChecks names some, and a required
    /// list that could not be read (null, or incomplete: protection 403, or a 404 not proven to mean unprotected) with RequiredChecks
    /// unset, leave the wait pending with a visible reason, so it times out to a person; a declared RequiredChecks list is evaluated.
    /// </summary>
    [Test]
    public void C2534_an_unknown_result_is_pending_never_passed()
    {
        var none = ReviewChecksWait.Evaluate(null, Spec(required: ["build"]));
        none.Verdict.ShouldBe(ReviewChecksWait.Verdict.Pending, "RequiredChecks names build, and the host reads no checks");
        none.Summary.ShouldStartWith("CI unknown:");

        var failedBuild = new CodeHostChecks([Check("build", CodeHostCheckState.Failed)], null);
        var unknown = ReviewChecksWait.Evaluate(failedBuild, Spec());
        unknown.Verdict.ShouldBe(ReviewChecksWait.Verdict.Pending, "the required list is unknown: build may be required");
        unknown.Summary.ShouldStartWith("CI unknown: cannot read the required checks");
        ReviewChecksWait.Park(unknown).WaitingOn.ShouldBe(ReviewWaitingOn.Bot);
        ReviewChecksWait.Evaluate(new CodeHostChecks([Check("build", CodeHostCheckState.Passed)], null), Spec()).Verdict
            .ShouldBe(ReviewChecksWait.Verdict.Pending, "a passing check that may not be the required one");
        ReviewChecksWait.Evaluate(new CodeHostChecks([Check("build", CodeHostCheckState.Passed)], null), Spec(ReviewChecksWait.All)).Verdict
            .ShouldBe(ReviewChecksWait.Verdict.Pending, "all mode cannot see a required check that has not reported yet");

        var incomplete = new CodeHostChecks([Check("build", CodeHostCheckState.Failed), Check("e2e", CodeHostCheckState.Passed)], ["e2e"],
            "branch protection of main: HTTP 403");
        var partial = ReviewChecksWait.Evaluate(incomplete, Spec());
        partial.Verdict.ShouldBe(ReviewChecksWait.Verdict.Pending, "protection 403 with readable rulesets: the classic-protection checks are unknown");
        partial.Summary.ShouldContain("branch protection of main: HTTP 403");
        partial.Checks.Select(c => c.Name).ShouldBe(["e2e"], "the ruleset-required checks are still awaited");

        var declared = ReviewChecksWait.Evaluate(incomplete, Spec(required: ["build"]));
        declared.Verdict.ShouldBe(ReviewChecksWait.Verdict.Failed, "RequiredChecks declares the list: the failed build fails the wait");
        ReviewChecksWait.Evaluate(incomplete with { Checks = [Check("build", CodeHostCheckState.Passed), Check("e2e", CodeHostCheckState.Passed)] },
            Spec(required: ["build"])).Verdict.ShouldBe(ReviewChecksWait.Verdict.Passed);

        ReviewChecksWait.Unreadable("GitHub GET check-runs: HTTP 403").Verdict.ShouldBe(ReviewChecksWait.Verdict.Pending);
        ReviewChecksWait.Unreadable("GitHub GET check-runs: HTTP 403").Summary.ShouldStartWith("CI unknown: cannot read the checks");
        ReviewChecksWait.Evaluate(failedBuild, Spec(ReviewChecksWait.Off)).Verdict.ShouldBe(ReviewChecksWait.Verdict.Passed, "a repo with no CI opts out");
    }

    /// <summary>
    /// CARD-2534 (Review 40574444 D-1): a RequiredChecks list whose every name is ignored (Antiphon's own status, or an IgnoreChecks glob)
    /// awaits nothing, so it does not declare the required list: with the branch protection unreadable (403) and the rulesets readable
    /// and empty, a failed build may still be required, so the wait stays pending (never passed, so never bot-approved).
    /// </summary>
    [Test]
    public void C2534_required_checks_naming_only_ignored_checks_leave_an_unknown_required_list_pending()
    {
        var read = new CodeHostChecks([Check("build", CodeHostCheckState.Failed)], [], "the branch protection of main could not be read: HTTP 403");

        foreach (var spec in new[] { Spec(required: ["antiphon/review"]), Spec(required: ["codecov/patch"], ignore: ["codecov/*"]) })
        {
            var state = ReviewChecksWait.Evaluate(read, spec);
            state.Verdict.ShouldBe(ReviewChecksWait.Verdict.Pending, $"RequiredChecks [{string.Join(", ", spec.Required)}] awaits nothing");
            state.Summary.ShouldStartWith("CI unknown: cannot read the required checks (the branch protection of main could not be read: HTTP 403)");
        }

        ReviewChecksWait.Evaluate(read, Spec(ReviewChecksWait.All, required: ["antiphon/review"])).Verdict
            .ShouldBe(ReviewChecksWait.Verdict.Failed, "all mode awaits the reported build itself, and it failed");
        var passedBuild = read with { Checks = [Check("build", CodeHostCheckState.Passed)] };
        ReviewChecksWait.Evaluate(passedBuild, Spec(ReviewChecksWait.All, required: ["antiphon/review"])).Verdict
            .ShouldBe(ReviewChecksWait.Verdict.Pending, "all mode cannot see a required check that has not reported: still unknown");

        ReviewChecksWait.Evaluate(read, Spec(required: ["codecov/patch", "build"], ignore: ["codecov/*"])).Verdict
            .ShouldBe(ReviewChecksWait.Verdict.Failed, "build is declared and not ignored: the list is declared and build failed");
        var local = ReviewChecksWait.Evaluate(null, Spec(required: ["antiphon/review", "codecov/patch"], ignore: ["codecov/*"]));
        local.Verdict.ShouldBe(ReviewChecksWait.Verdict.Passed, "a host with no checks, and only ignored names: nothing is awaited");
        ReviewChecksWait.Evaluate(null, Spec(required: ["antiphon/review", "e2e"])).Summary
            .ShouldBe("CI unknown: the code host reports no checks, and RequiredChecks names e2e", "the ignored name is not listed as awaited");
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
            "Review:Policy:WaitForChecks 'sometimes' is not required, all, off, watch.",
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

    [Test]
    public void C283_the_recorded_checks_show_on_the_same_head_and_the_list_filters_by_checks_and_clean()
    {
        var at = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
        var read = new CodeHostChecks([Check("build", CodeHostCheckState.Failed, "https://ci.example/7"), Check("lint", CodeHostCheckState.Passed)], ["build", "lint"]);
        var json = ReviewChecksWait.Record(ReviewChecksWait.Evaluate(read, Spec()), Spec(), "abc123", at);

        var checks = ReviewChecksWait.Snapshot(json, "ABC123").ShouldNotBeNull("the head is compared case-insensitively");
        (checks.State, checks.Passed, checks.Total, checks.ReadAt).ShouldBe(("failed", 1, 2, at));
        checks.Checks.Select(c => (c.Name, c.State, c.Url)).ShouldBe([("build", "failed", "https://ci.example/7"), ("lint", "passed", (string?)null)]);
        ReviewChecksWait.Snapshot(json, "def456").ShouldBeNull("a push moved the head: the old read is not shown");
        ReviewChecksWait.Snapshot("{not json", "abc123").ShouldBeNull();
        ReviewChecksWait.Snapshot(null, "abc123").ShouldBeNull();

        ReviewChecksWait.Snapshot(ReviewChecksWait.Record(ReviewChecksWait.Evaluate(new CodeHostChecks([], []), Spec()), Spec(), "h", at), "h")!.State
            .ShouldBe("none");
        ReviewChecksWait.Snapshot(ReviewChecksWait.Record(ReviewChecksWait.Evaluate(read, Spec(ReviewChecksWait.Off)), Spec(ReviewChecksWait.Off), "h", at), "h")!
            .State.ShouldBe("off");
        var pending = ReviewChecksWait.Evaluate(read with { Checks = [Check("build", CodeHostCheckState.Pending)] }, Spec());
        ReviewChecksWait.Snapshot(ReviewChecksWait.Record(pending, Spec(), "h", at), "h")!.State.ShouldBe("pending");

        ReviewRunChecksDto Of(string state) => new("h", state, 1, 1, "", at, []);
        var subject = ReviewRunQueryTests.Subject(1, "dana", "acme/api", "t");
        ReviewRunSummaryDto Summary(ReviewRunChecksDto? checks, int open = 0, int belowBar = 0, int advice = 0, int majors = 0) => new()
        {
            Id = Guid.NewGuid(), Subject = subject, Status = ReviewRunStatus.AwaitingChecks, Stage = ReviewStage.Approval, Round = 1, BotOnlyRounds = 0,
            NeedsHumanApproval = null, OpenFindings = open, OpenBlockers = 0, OpenMajors = majors, OpenBelowBar = belowBar, OpenAdvice = advice, Models = [],
            CostUsd = 0, CostActualUsd = 0, CostEstimatedUsd = 0, BlastRadius = null, StartedAt = at, UpdatedAt = at, WaitingOn = null, OpenGate = null,
            Checks = checks,
        };
        var green = Summary(Of("passed"), open: 2, belowBar: 1, advice: 1);
        green.Clean.ShouldBeTrue("the two open findings are below the bar or advice");
        var red = Summary(Of("failed"));
        red.Clean.ShouldBeFalse("a required check failed");
        var unread = Summary(null);
        unread.Clean.ShouldBeFalse("checks not read on this head: never shown clean");
        var majors = Summary(Of("none"), open: 1, majors: 1);
        majors.Clean.ShouldBeFalse("an open major above the bar");
        Summary(Of("off")).Clean.ShouldBeTrue("WaitForChecks off and nothing open");

        var context = ReviewQueryContext.Empty(at);
        ReviewRunSummaryDto[] all = [green, red, unread, majors];
        int[] Hits(string query) => [.. all.Select((run, i) => (run, i)).Where(p => ReviewRunQuery.Parse(query).Matches(p.run, context)).Select(p => p.i)];
        Hits("checks:failed").ShouldBe([1]);
        Hits("checks:unknown").ShouldBe([2]);
        Hits("checks:none").ShouldBe([3]);
        Hits("checks:passed,failed").ShouldBe([0, 1]);
        Hits("clean:true").ShouldBe([0]);
        Hits("clean:false").ShouldBe([1, 2, 3]);
        Should.Throw<ReviewQueryException>(() => ReviewRunQuery.Parse("checks:green")).Message.ShouldContain("passed, pending, failed, none, off, unknown");
    }
}
