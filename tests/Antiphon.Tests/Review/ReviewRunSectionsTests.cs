using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #285: the runs list's built-in sections name the other owner team a run waits on, split what is left by state (awaiting fixes,
/// running, queued, failed, finished) and keep eval and dry runs in their own section; <c>kind:</c> and <c>waiting:@team</c> read the same;
/// a failed run says why.
/// </summary>
[Category("Unit")]
public sealed class ReviewRunSectionsTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);

    private static readonly IReadOnlyList<ReviewQueueSectionDto> BuiltIns =
    [
        .. new (string Key, int Order, bool Collapsed)[]
        {
            ("me", 10, false), ("teams", 30, false), ("other-teams", 35, true), ("anyone", 40, false), ("fixes", 70, true), ("running", 72, true),
            ("queued", 74, true), ("failed", 76, false), ("evals", 90, true), ("rest", 100, true), ("finished", 110, true),
        }.Select(b => new ReviewQueueSectionDto(b.Key, b.Key, null, b.Key, b.Order, b.Collapsed, false, false, "built-in")),
    ];

    [Test]
    public void GH285_each_run_goes_to_one_built_in_section_other_teams_by_name_and_evals_never_in_a_live_section()
    {
        var mine = Run(1, ReviewRunStatus.AtGate, ReviewWaitingOn.Humans, owners: ["@acme/platform"]);
        var billing = Run(2, ReviewRunStatus.AtGate, ReviewWaitingOn.Humans, owners: ["@acme/billing", "@acme/risk"]);
        var nobody = Run(3, ReviewRunStatus.AtGate, ReviewWaitingOn.Humans);
        var fixes = Run(4, ReviewRunStatus.AwaitingFixes, ReviewWaitingOn.Author);
        var running = Run(5, ReviewRunStatus.Running, ReviewWaitingOn.Bot);
        var queued = Run(6, ReviewRunStatus.Queued, ReviewWaitingOn.Bot);
        var failed = Run(7, ReviewRunStatus.Failed, null);
        var merged = Run(8, ReviewRunStatus.Merged, null);
        var checks = Run(9, ReviewRunStatus.AwaitingChecks, ReviewWaitingOn.Bot);
        var evalAtGate = Run(10, ReviewRunStatus.AtGate, ReviewWaitingOn.Humans, owners: ["@acme/platform"],
            eval: new ReviewRunEvalDto("ab12", "golden", "one", "candidate", 1));
        var dryFailed = Run(11, ReviewRunStatus.Failed, null, dryRun: true);

        var groups = ReviewRunSections.Group([mine, billing, nobody, fixes, running, queued, failed, merged, checks, evalAtGate, dryFailed], BuiltIns,
            new Dictionary<string, ReviewQueueSectionStateDto>(), "lee", ["platform"]);

        groups.Select(g => (g.Key, g.Kind, g.Name, g.Collapsed, string.Join(",", g.RunIds.Select(Number)))).ShouldBe(
        [
            ("me", "me", "me", false, ""),
            ("team:acme/platform", "team", "Waiting for @acme/platform", false, "1"),
            ("other-team:acme/billing", "other-team", "Waiting for @acme/billing", true, "2"),
            ("other-team:acme/risk", "other-team", "Waiting for @acme/risk", true, "2"),
            ("anyone", "anyone", "anyone", false, "3"),
            ("fixes", "fixes", "fixes", true, "4"),
            ("running", "running", "running", true, "5"),
            ("queued", "queued", "queued", true, "6"),
            ("failed", "failed", "failed", false, "7"),
            ("evals", "evals", "evals", true, "10,11"),
            ("rest", "rest", "rest", true, "9"),
            ("finished", "finished", "finished", true, "8"),
        ]);

        int Number(Guid id) => new[] { mine, billing, nobody, fixes, running, queued, failed, merged, checks, evalAtGate, dryFailed }
            .Single(r => r.Id == id).Subject.PrNumber!.Value;
    }

    [Test]
    public void GH285_a_team_section_takes_its_built_ins_fold_choice_unless_the_viewer_chose_for_it()
    {
        var billing = Run(2, ReviewRunStatus.AtGate, ReviewWaitingOn.Humans, owners: ["@acme/billing"]);
        var risk = Run(3, ReviewRunStatus.AtGate, ReviewWaitingOn.Humans, owners: ["@acme/risk"]);
        var state = new Dictionary<string, ReviewQueueSectionStateDto>
        {
            ["other-teams"] = new(Collapsed: false),
            ["other-team:acme/risk"] = new(Collapsed: true, Hidden: true),
        };

        var groups = ReviewRunSections.Group([billing, risk], BuiltIns, state, "lee", ["platform"]).Where(g => g.Kind == "other-team").ToList();

        groups.Select(g => (g.Key, g.Collapsed, g.Hidden)).ShouldBe([("other-team:acme/billing", false, false), ("other-team:acme/risk", true, true)]);
    }

    [Test]
    [Arguments("kind:live", new[] { 1, 4 })]
    [Arguments("kind:eval", new[] { 2 })]
    [Arguments("kind:dry-run", new[] { 3 })]
    [Arguments("-kind:eval,dry-run", new[] { 1, 4 })]
    [Arguments("waiting:@acme/billing", new[] { 1 })]
    [Arguments("waiting:@billing", new[] { 1 })]
    [Arguments("waiting:@acme/billing,@acme/risk", new[] { 1, 2 })]
    [Arguments("waiting:@acme/platform", new int[0])]
    public void GH285_kind_and_waiting_on_a_team_keep_the_runs_they_name(string query, int[] numbers)
    {
        ReviewRunSummaryDto[] runs =
        [
            Run(1, ReviewRunStatus.AtGate, ReviewWaitingOn.Humans, owners: ["@acme/billing"]),
            Run(2, ReviewRunStatus.AtGate, ReviewWaitingOn.Humans, owners: ["@acme/risk"], eval: new ReviewRunEvalDto("ab12", "golden", "one", null, 1)),
            Run(3, ReviewRunStatus.Running, ReviewWaitingOn.Bot, dryRun: true),
            // Owned by platform, but it waits on its author: no person on the team is asked.
            Run(4, ReviewRunStatus.AwaitingFixes, ReviewWaitingOn.Author, owners: ["@acme/platform"]),
        ];
        var context = new ReviewQueryContext("lee", ["acme/platform"], new Dictionary<string, IReadOnlySet<string>>(), [], Now);

        runs.Where(r => ReviewRunQuery.Parse(query).Matches(r, context)).Select(r => r.Subject.PrNumber!.Value).ShouldBe(numbers);
    }

    [Test]
    public void GH285_kind_names_its_values_when_one_does_not_read() =>
        Should.Throw<ReviewQueryException>(() => ReviewRunQuery.Parse("kind:shadow")).Message.ShouldContain("use live, eval, dry-run");

    [Test]
    public void GH285_a_failed_run_says_which_node_failed_and_the_first_line_of_why()
    {
        var run = Guid.NewGuid();
        ReviewNodeExecution Node(string id, ReviewNodeStatus status, int minute, string? summary) => new()
        {
            RunId = run, NodeId = id, Status = status, CompletedAt = Now.AddMinutes(minute), Summary = summary,
        };

        ReviewService.FailureReason([
            Node("intake", ReviewNodeStatus.Succeeded, 1, "ok"),
            Node("review", ReviewNodeStatus.Failed, 2, "older failure"),
            Node("collate", ReviewNodeStatus.Failed, 5, "\nThe reviewer CLI exited 1\nstderr: boom"),
        ]).ShouldBe("collate: The reviewer CLI exited 1");
        ReviewService.FailureReason([Node("post", ReviewNodeStatus.Failed, 1, null)]).ShouldBe("post");
        ReviewService.FailureReason([Node("post", ReviewNodeStatus.Failed, 1, new string('x', 400))])!.Length.ShouldBe(200);
        ReviewService.FailureReason([Node("intake", ReviewNodeStatus.Succeeded, 1, "ok")]).ShouldBeNull();
    }

    [Test]
    public void GH288_the_viewers_own_prs_waiting_on_others_go_to_my_prs_not_to_their_team()
    {
        var ownAtGate = Run(1, ReviewRunStatus.AtGate, ReviewWaitingOn.Humans, owners: ["@acme/platform"]);
        var ownFixes = Run(2, ReviewRunStatus.AwaitingFixes, ReviewWaitingOn.Author, owners: ["@acme/platform"]);
        var othersAtGate = Run(3, ReviewRunStatus.AtGate, ReviewWaitingOn.Humans, owners: ["@acme/platform"], author: "erin");
        IReadOnlyList<ReviewQueueSectionDto> sections =
            [.. BuiltIns.Append(new ReviewQueueSectionDto("my-prs", "my-prs", null, "my-prs", 20, false, false, false, "built-in")).OrderBy(s => s.Order)];

        var groups = ReviewRunSections.Group([ownAtGate, ownFixes, othersAtGate], sections, new Dictionary<string, ReviewQueueSectionStateDto>(), "Dana",
            ["platform"]);

        groups.Where(g => g.RunIds.Count > 0).Select(g => (g.Key, string.Join(",", g.RunIds.Select(Number)))).ShouldBe(
            [("me", "2"), ("my-prs", "1"), ("team:acme/platform", "3")],
            "waiting on its author is the author's own work (me); waiting on someone else is My PRs; another author's PR stays with the team");

        int Number(Guid id) => new[] { ownAtGate, ownFixes, othersAtGate }.Single(r => r.Id == id).Subject.PrNumber!.Value;
    }

    private static ReviewRunSummaryDto Run(int number, ReviewRunStatus status, ReviewWaitingOn? waiting, string[]? owners = null,
        ReviewRunEvalDto? eval = null, bool dryRun = false, string author = "dana") => new()
    {
        Id = Guid.NewGuid(),
        Subject = ReviewRunQueryTests.Subject(number, author, "acme/api", $"PR {number}") with
        {
            Owners = [.. (owners ?? []).Select(o => new ReviewOwnerDto("Team", o))],
        },
        Status = status, Stage = ReviewStage.Review, Round = 1, BotOnlyRounds = 0, NeedsHumanApproval = null, OpenFindings = 0, OpenBlockers = 0,
        Models = [], CostUsd = 0, CostActualUsd = 0, CostEstimatedUsd = 0, BlastRadius = null, StartedAt = Now.AddHours(-1), UpdatedAt = Now,
        WaitingOn = waiting, Eval = eval, DryRun = dryRun || eval is not null,
    };
}
