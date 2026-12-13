using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

/// <summary>GitHub #236: who a change waits on, failed checks, the fix brief, repo names from git URLs and the auto-fix rule's switch.</summary>
[Category("Unit")]
public sealed class ChangeUnitTests
{
    private static readonly DateTime At = new(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);

    internal static ReviewRunSummaryDto Run(ReviewRunStatus status = ReviewRunStatus.AwaitingFixes, int openFindings = 0, ReviewWaitingOn? waitingOn = null,
        ReviewOpenGateDto? gate = null, int? prNumber = 42) => new()
    {
        Id = Guid.Parse("11111111-2222-3333-4444-555555555555"),
        Subject = new ReviewSubjectDto(Guid.NewGuid(), ReviewHost.GitHub, "acme/widgets", null, prNumber, "Flush before release",
            "https://github.com/acme/widgets/pull/42", "alice", null, null, "alice", "main", "antiphon/fix-flush", "base000", "head1234567890abcdef", []),
        Status = status,
        Stage = ReviewStage.AwaitingFixes,
        Round = 2,
        BotOnlyRounds = 0,
        NeedsHumanApproval = null,
        OpenFindings = openFindings,
        OpenBlockers = 0,
        Models = [],
        CostUsd = 0,
        CostActualUsd = 0,
        CostEstimatedUsd = 0,
        BlastRadius = null,
        StartedAt = At,
        UpdatedAt = At,
        WaitingOn = waitingOn,
        OpenGate = gate,
    };

    private static ChangeFixDto Fix(AgentTaskStatus? status) => new(Guid.NewGuid(), Guid.NewGuid(), 2, "head", [], [], "alice", false, "Sent by alice",
        Guid.NewGuid(), "Fix review findings", status, "resumed", At);

    [Test]
    public void A_change_waits_on_a_running_fix_first_then_a_gate_then_the_review_then_me_then_ci()
    {
        ChangeService.WaitingOn(Run(openFindings: 2), "alice", Fix(AgentTaskStatus.Working), 0, 0).WaitingOn.ShouldBe(ChangeWaitingOn.Agent);
        ChangeService.WaitingOn(Run(openFindings: 2), "alice", Fix(AgentTaskStatus.Succeeded), 0, 0)
            .ShouldBe((ChangeWaitingOn.Me, "2 open finding(s)"));

        var mine = new ReviewOpenGateDto(Guid.NewGuid(), ReviewGateKind.ReviewGate, null, "Human review", "alice", At) { AssigneeLogin = "alice" };
        ChangeService.WaitingOn(Run(ReviewRunStatus.AtGate, gate: mine), "alice", null, 0, 0).ShouldBe((ChangeWaitingOn.Me, "Human review: assigned to you"));
        var bobs = mine with { Assignee = "bob", AssigneeLogin = "bob" };
        ChangeService.WaitingOn(Run(ReviewRunStatus.AtGate, gate: bobs), "alice", null, 0, 0).ShouldBe((ChangeWaitingOn.Reviewer, "Human review: @bob"));

        ChangeService.WaitingOn(Run(ReviewRunStatus.Running), "alice", null, 0, 0).WaitingOn.ShouldBe(ChangeWaitingOn.Review);
        ChangeService.WaitingOn(Run(ReviewRunStatus.AwaitingMerge), "alice", null, 1, 0).ShouldBe((ChangeWaitingOn.Me, "1 failed check(s)"));
        ChangeService.WaitingOn(Run(ReviewRunStatus.AwaitingMerge), "alice", null, 0, 3).ShouldBe((ChangeWaitingOn.Ci, "3 check(s) running"));
        ChangeService.WaitingOn(Run(ReviewRunStatus.AwaitingMerge), "alice", null, 0, 0).WaitingOn.ShouldBe(ChangeWaitingOn.Merge);
        ChangeService.WaitingOn(Run(ReviewRunStatus.AtGate, waitingOn: ReviewWaitingOn.Humans), "alice", null, 0, 0).WaitingOn
            .ShouldBe(ChangeWaitingOn.Reviewer);
    }

    [Test]
    public void Failed_checks_are_the_failing_conclusions_once_each()
    {
        var signals = new CodeHostPullRequestSignals(
        [
            new CodeHostCheckRun("build", "completed", "failure"),
            new CodeHostCheckRun("build", "completed", "failure"),
            new CodeHostCheckRun("lint", "completed", "success"),
            new CodeHostCheckRun("e2e", "completed", "timed_out"),
            new CodeHostCheckRun("docs", "in_progress", null),
        ], []);
        ChangeService.FailedChecks(signals).ShouldBe(["build", "e2e"]);
        ChangeService.FailedChecks(null).ShouldBeEmpty();
    }

    [Test]
    public void The_brief_names_the_branch_to_push_the_findings_and_the_checks()
    {
        var finding = new ReviewFindingDto(Guid.NewGuid(), Guid.NewGuid(), "F1", null, null, ReviewSeverity.Blocker, [], false, 0.9, "src/Lease.cs", 12, 14,
            "anchor", "The lock is released before the flush", "Release it after the flush completes.", "await flush;\nrelease();", null,
            ReviewFindingStatus.Open, 2, true, default, null, []);
        var brief = ChangeService.Brief(Run(openFindings: 1), [finding], ["build"], "alice", false, "Sent by alice", "keep the API", "https://antiphon.example/",
            fresh: true);
        brief.ShouldContain("acme/widgets#42 \"Flush before release\", branch antiphon/fix-flush, review round 2");
        brief.ShouldContain("Started by alice.");
        brief.ShouldContain("Note from alice: keep the API");
        brief.ShouldContain("`git fetch origin antiphon/fix-flush` then `git reset --hard FETCH_HEAD`");
        brief.ShouldContain("`git push origin HEAD:antiphon/fix-flush`");
        brief.ShouldContain("1. [Blocker] src/Lease.cs:12-14: The lock is released before the flush (finding F1)");
        brief.ShouldContain("   Suggested change:\n   await flush;\n   release();");
        brief.ShouldContain("Failed checks on the head: build.");
        brief.ShouldContain("Review run: https://antiphon.example/reviews/11111111-2222-3333-4444-555555555555");

        var resumed = ChangeService.Brief(Run(), [], ["build"], "auto-fix", true, "Repo rule X", null, null, fresh: false);
        resumed.ShouldContain("Started automatically: Repo rule X.");
        resumed.ShouldContain("bring your branch up to `FETCH_HEAD`");
        resumed.ShouldNotContain("Open findings");
    }

    [Test]
    public void A_repo_name_comes_from_https_and_ssh_git_urls()
    {
        ChangeStore.RepoOf("https://github.com/acme/widgets.git").ShouldBe("acme/widgets");
        ChangeStore.RepoOf("https://github.com/acme/widgets/").ShouldBe("acme/widgets");
        ChangeStore.RepoOf("git@github.com:acme/widgets.git").ShouldBe("acme/widgets");
        ChangeStore.RepoOf("C:/src/widgets").ShouldBeNull();
        ChangeStore.RepoOf(null).ShouldBeNull();
    }

    [Test]
    public void The_auto_fix_rule_is_on_only_with_a_severity_or_a_check()
    {
        new ReviewAutoFixSettings().Enabled.ShouldBeFalse();
        new ReviewAutoFixSettings { Severities = [" "] }.Enabled.ShouldBeFalse();
        new ReviewAutoFixSettings { Severities = ["Blocker"] }.Enabled.ShouldBeTrue();
        new ReviewAutoFixSettings { CheckNames = ["build"] }.Enabled.ShouldBeTrue();
        new ReviewAutoFixSettings().AgentChangesOnly.ShouldBeTrue();
    }
}
