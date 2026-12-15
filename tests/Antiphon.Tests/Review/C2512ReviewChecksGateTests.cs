using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2512: the await-checks verdict (which checks are awaited, own statuses never), the wait's wake rule and the check webhook
/// events. Pure: no code host, database or clock.
/// </summary>
[Category("Unit")]
public class C2512ReviewChecksGateTests
{
    private const string Link = "https://ci.example/runs/7";

    private static CodeHostCheck Check(string name, CodeHostCheckState state, string? url = null) => new(name, state, url);

    [Test]
    public async Task C2512_a_running_required_build_is_pending_and_a_passed_one_is_green()
    {
        var policy = new ReviewPolicySettings();
        var running = ReviewChecksGate.Evaluate(new(["build"], [Check("build", CodeHostCheckState.Pending), Check("docs", CodeHostCheckState.Failure)]),
            policy);
        (running.Outcome, running.Read, running.RequiredSource).ShouldBe(("pending", true, "branch protection"));
        running.Summary.ShouldBe("CI: 0/1 passed; waiting on CI: build");

        var passed = ReviewChecksGate.Evaluate(new(["build"], [Check("build", CodeHostCheckState.Success), Check("docs", CodeHostCheckState.Failure)]),
            policy);
        passed.Outcome.ShouldBe("green", "an unrequired failed check does not hold the required mode");
        passed.Summary.ShouldBe("CI: 1/1 passed");

        var missing = ReviewChecksGate.Evaluate(new(["build", "lint"], [Check("build", CodeHostCheckState.Success)]), policy);
        missing.Outcome.ShouldBe("pending", "a required check not yet reported is pending");
        missing.Pending.Select(c => c.Name).ShouldBe(["lint"]);
        await Task.CompletedTask;
    }

    [Test]
    public async Task C2512_a_failed_required_check_blocks_and_names_the_check_with_its_link()
    {
        var verdict = ReviewChecksGate.Evaluate(new(["build", "lint", "test", "deploy"], [
            Check("build", CodeHostCheckState.Success), Check("lint", CodeHostCheckState.Failure, Link),
            Check("test", CodeHostCheckState.Success), Check("deploy", CodeHostCheckState.Success),
        ]), new ReviewPolicySettings());

        verdict.Outcome.ShouldBe("failed");
        verdict.Summary.ShouldBe($"CI: 3/4 passed, lint failed; required check failed: lint ({Link})");
        ReviewChecksGate.GateReason(verdict.Failed.Single()).ShouldBe($"required check failed: lint ({Link})");

        var notBlocking = ReviewChecksGate.Evaluate(new(["lint"], [Check("lint", CodeHostCheckState.Failure, Link)]),
            new ReviewPolicySettings { FailedChecksBlock = false });
        notBlocking.Outcome.ShouldBe("green", "failedChecksBlock false treats a failed check as finished");
        await Task.CompletedTask;
    }

    [Test]
    public async Task C2512_antiphon_own_statuses_are_never_awaited_even_when_required_or_waiting_on_all()
    {
        var host = new CodeHostChecks(["antiphon/review", "antiphon/approval", "build"], [
            Check("antiphon/review", CodeHostCheckState.Failure), Check("antiphon/approval", CodeHostCheckState.Pending),
            Check("build", CodeHostCheckState.Success), Check("bot/coverage", CodeHostCheckState.Pending),
        ]);

        var required = ReviewChecksGate.Evaluate(host, new ReviewPolicySettings { RequiredChecks = ["antiphon/approval", "build"] });
        required.Outcome.ShouldBe("green");
        required.Checks.Select(c => c.Name).ShouldBe(["build"]);

        var all = ReviewChecksGate.Evaluate(host, new ReviewPolicySettings { WaitForChecks = "all", IgnoreChecks = ["bot/coverage"] });
        all.Outcome.ShouldBe("green", "own statuses and IgnoreChecks are left out of all");
        all.Checks.Select(c => c.Name).ShouldBe(["build"]);
        ReviewChecksGate.Evaluate(host, new ReviewPolicySettings { WaitForChecks = "all" }).Outcome.ShouldBe("pending");
        await Task.CompletedTask;
    }

    [Test]
    public async Task C2512_policy_required_checks_cover_a_repo_without_branch_protection()
    {
        var host = new CodeHostChecks(null, [Check("ci/build", CodeHostCheckState.Pending)]);

        ReviewChecksGate.Evaluate(host, new ReviewPolicySettings()).Outcome.ShouldBe("green", "unprotected, nothing is required");
        var listed = ReviewChecksGate.Evaluate(host, new ReviewPolicySettings
        {
            Repos = { ["acme/loose"] = new() { RequiredChecks = ["ci/build"] } },
        }.ForRepo("acme/loose").Policy);
        (listed.Outcome, listed.RequiredSource).ShouldBe(("pending", "policy"));
        await Task.CompletedTask;
    }

    [Test]
    public async Task C2512_off_and_unreadable_checks_pass_but_stay_not_checked()
    {
        var off = ReviewChecksGate.Evaluate(new(["build"], [Check("build", CodeHostCheckState.Failure)]),
            new ReviewPolicySettings { WaitForChecks = "OFF" });
        (off.Outcome, off.Read).ShouldBe(("green", false));
        var unreadable = ReviewChecksGate.Evaluate(null, new ReviewPolicySettings());
        (unreadable.Outcome, unreadable.Read).ShouldBe(("green", false));
        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings { WaitForChecks = "sometimes", ChecksTimeoutMinutes = 0 })
            .ShouldBe(["Review:Policy:WaitForChecks 'sometimes' is not required, all, off.", "Review:Policy:ChecksTimeoutMinutes must be at least 1."]);
        await Task.CompletedTask;
    }

    [Test]
    public async Task C2512_the_wait_wakes_only_when_the_check_state_changed_or_the_timeout_passed()
    {
        var start = new DateTime(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);
        var run = new ReviewRun { Id = Guid.NewGuid() };
        var pending = ReviewChecksGate.Evaluate(new(["build"], [Check("build", CodeHostCheckState.Pending)]), new ReviewPolicySettings());
        var green = ReviewChecksGate.Evaluate(new(["build"], [Check("build", CodeHostCheckState.Success)]), new ReviewPolicySettings());
        var failed = ReviewChecksGate.Evaluate(new(["build"], [Check("build", CodeHostCheckState.Failure, Link)]), new ReviewPolicySettings());
        var checks = Execution(run, "await-checks", 1, "pending", start, pending);
        var wait = Execution(run, "checks-wait", 2, null, start.AddSeconds(1), null);
        var hour = TimeSpan.FromMinutes(60);

        ReviewChecksSteps.Wake(run, wait, pending, start.AddMinutes(5), hour).ShouldBeNull("nothing changed: no new execution");
        ReviewChecksSteps.Wake(run, wait, green, start.AddMinutes(5), hour).ShouldBe("checks pending -> green: CI: 1/1 passed");
        ReviewChecksSteps.Wake(run, wait, failed, start.AddMinutes(5), hour)!.ShouldStartWith("checks pending -> failed: ");
        ReviewChecksSteps.Wake(run, wait, pending, start.AddMinutes(61), hour).ShouldBe("checks still pending past 60 minutes");

        // Timed out, the run stays parked: still pending is no change; a check finishing is.
        checks.Outcome = "timed-out";
        checks.OutputJson = ReviewWalk.ToJson(pending with { Outcome = "timed-out" });
        ReviewChecksSteps.Wake(run, wait, pending, start.AddMinutes(500), hour).ShouldBeNull("still pending after the timeout is not a change");
        ReviewChecksSteps.Wake(run, wait, green, start.AddMinutes(500), hour)!.ShouldStartWith("checks timed-out -> green: ");

        checks.Outcome = "failed";
        checks.OutputJson = ReviewWalk.ToJson(failed);
        ReviewChecksSteps.Wake(run, wait, failed, start.AddMinutes(500), hour).ShouldBeNull("a failed check waits for a change, not a timeout");
        ReviewChecksSteps.Wake(run, wait, pending, start.AddMinutes(5), hour).ShouldBe("checks failed -> pending: CI: 0/1 passed; waiting on CI: build");
        await Task.CompletedTask;
    }

    [Test]
    public async Task C2512_pending_time_counts_from_the_first_pending_read_after_the_last_settled_one()
    {
        var start = new DateTime(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);
        var run = new ReviewRun { Id = Guid.NewGuid() };
        Execution(run, "await-checks", 1, "pending", start, null);
        Execution(run, "await-checks", 3, "failed", start.AddMinutes(10), null);
        var rerun = Execution(run, "await-checks", 5, "pending", start.AddMinutes(20), null);
        var current = Execution(run, "await-checks", 7, null, start.AddMinutes(30), null);

        ReviewChecksSteps.PendingSince(run.Nodes, current, start.AddMinutes(31)).ShouldBe(rerun.StartedAt!.Value);
        await Task.CompletedTask;
    }

    [Test]
    public async Task C2512_check_events_map_to_a_refresh_and_antiphon_own_statuses_are_ignored()
    {
        var completed = Event("check_run", "completed", new
        {
            check_run = new { id = 9, name = "build", head_sha = "abc123", conclusion = "success", pull_requests = new[] { new { number = 42 } } },
        });
        var action = ReviewWebhookEvents.Map(completed, "/antiphon");
        (action.Kind, action.PrNumber, action.HeadSha, action.Reason).ShouldBe((ReviewTriggerKind.RefreshPullRequest, 42, "abc123", "check_run completed: build"));

        var fork = ReviewWebhookEvents.Map(Event("check_suite", "completed",
            new { check_suite = new { id = 3, head_sha = "def456", conclusion = "failure", app = new { slug = "actions" }, pull_requests = Array.Empty<object>() } }),
            "/antiphon");
        (fork.Kind, fork.PrNumber, fork.HeadSha).ShouldBe((ReviewTriggerKind.RefreshPullRequest, (int?)null, "def456"));

        var status = ReviewWebhookEvents.Map(Event("status", null, new { sha = "abc123", context = "ci/lint", state = "failure" }), "/antiphon");
        (status.Kind, status.HeadSha).ShouldBe((ReviewTriggerKind.RefreshPullRequest, "abc123"));

        ReviewWebhookEvents.Map(Event("status", null, new { sha = "abc123", context = "antiphon/approval", state = "pending" }), "/antiphon")
            .Kind.ShouldBe(ReviewTriggerKind.Ignore);
        ReviewWebhookEvents.Map(Event("check_run", "created", new { check_run = new { name = "build", head_sha = "abc123" } }), "/antiphon")
            .Kind.ShouldBe(ReviewTriggerKind.Ignore, "a check that only started changes nothing a wait reads");
        ReviewWebhookEvents.IsCheckEvent("status").ShouldBeTrue();
        await Task.CompletedTask;
    }

    [Test]
    public async Task C2512_a_check_event_without_a_pr_number_reaches_the_tracked_run_at_its_head()
    {
        var tracked = new ReviewTrackedPr("gh:1", 42, ReviewTrackedState.Open, Guid.NewGuid(), "acme/widgets", "main", "ABC123", "dana");
        var other = tracked with { Pr = 43, RunId = Guid.NewGuid(), HeadSha = "fff000" };
        var snapshot = new ReviewTriggerSnapshot.Snapshot([], [], [tracked, other]);

        snapshot.RelevantRuns("gh:1", null, null, "abc123").ShouldBe([tracked]);
        snapshot.RelevantRuns("gh:2", null, null, "abc123").ShouldBeEmpty();
        snapshot.RelevantRuns("gh:1", 43, null, "abc123").ShouldBe([other], "a listed PR number wins over the head");
        await Task.CompletedTask;
    }

    private static ReviewWebhookEvent Event(string type, string? action, object payload)
    {
        var json = JsonSerializer.SerializeToElement(payload);
        var merged = new Dictionary<string, JsonElement>();
        foreach (var property in json.EnumerateObject())
            merged[property.Name] = property.Value.Clone();
        if (action is not null)
            merged["action"] = JsonSerializer.SerializeToElement(action);
        merged["repository"] = JsonSerializer.SerializeToElement(new { id = 501, full_name = "acme/widgets" });
        var element = JsonSerializer.SerializeToElement(merged);
        return new ReviewWebhookEvent(type, action, element, $"delivery-{Guid.NewGuid():N}", false);
    }

    private static ReviewNodeExecution Execution(ReviewRun run, string node, int sequence, string? outcome, DateTime started, ReviewChecksVerdict? output)
    {
        var execution = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = node, Iteration = 1, Sequence = sequence, Kind = ReviewNodeKind.Code,
            Outcome = outcome, StartedAt = started, OutputJson = output is null ? null : ReviewWalk.ToJson(output),
        };
        run.Nodes.Add(execution);
        return execution;
    }
}
