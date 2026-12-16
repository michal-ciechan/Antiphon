using System.Reflection;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #325: the round's reviewers' <c>outstanding</c> rows, applied at collate, and the PR summary's fix check list. Groups that
/// disagree on one finding never close it, whatever the order of their rows, and the list shows each finding as collate left it.
/// No database and no host: a store fake holds the findings and records the bot events.
/// </summary>
[Category("Unit")]
public class ReviewReviewerRowsTests
{
    private const string Head = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string Short = "bbbbbbb";

    [Test]
    public void C325_the_fix_check_list_shows_what_the_reviewers_did_with_its_source()
    {
        var report = new FixVerifyReport("diff", null, "aaaaaaa", "bbbbbbb",
        [
            Verdict("F4", FixVerifyVerdicts.Partly, 0.80),
            Verdict("F6", FixVerifyVerdicts.Unverified, 0.72, FixVerifyVerdicts.NotFixed),
            Verdict("F11", FixVerifyVerdicts.Unverified, 0.67, FixVerifyVerdicts.Partly),
            Verdict("F29", FixVerifyVerdicts.Unverified, 0.60, FixVerifyVerdicts.Fixed),
            Verdict("F7", FixVerifyVerdicts.Fixed, 0.90) with { Commit = "cccccccccccc" },
            Verdict("F8", FixVerifyVerdicts.Untouched, null),
        ]);
        ReviewerRowOutcome[] rows =
        [
            new("F6", ReviewerRowOutcome.Closed, ["A"], []),
            new("F29", ReviewerRowOutcome.Closed, ["A", "C"], []),
            new("F11", ReviewerRowOutcome.Disputed, ["A"], ["B"]),
            new("F7", ReviewerRowOutcome.Reopened, [], ["B"]),
            new("F8", ReviewerRowOutcome.Closed, ["B"], []),
            new("F2", ReviewerRowOutcome.Closed, ["A"], []),
        ];

        ReviewFixVerifySteps.SummarySection(report, rows).ShouldBe(string.Join("\n",
            "**Fix check**",
            "- F4 partly fixed, still open",
            "- F6 fixed (confirmed by reviewer A; fix check leaned not fixed at p=0.72)",
            "- F11 still open: the reviewers disagree (reviewer A says fixed, reviewer B says still present; fix check leaned partly fixed at p=0.67)",
            "- F29 fixed (confirmed by reviewers A, C; fix check leaned fixed at p=0.60)",
            "- F7 still present, reopened (reviewer B says still present; fix check said fixed in `ccccccc`)",
            "- F8 fixed (confirmed by reviewer B; fix check saw no change to it)",
            "- F2 fixed (confirmed by reviewer A)"));

        // With no reviewer rows the list is the fix check's, as before; with no fix check, the reviewers' outcomes alone.
        ReviewFixVerifySteps.SummarySection(report).ShouldNotBeNull().ShouldContain("- F29 not verified (leans fixed, p=0.60), still open");
        ReviewFixVerifySteps.SummarySection(null, [rows[^1]]).ShouldBe("**Fix check**\n- F2 fixed (confirmed by reviewer A)");
        ReviewFixVerifySteps.SummarySection(null, []).ShouldBeNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C325_groups_that_disagree_never_close_a_finding_whatever_the_order(bool stillPresentFirst)
    {
        var world = new World();
        var split = world.Add("F11");
        var agreed = world.Add("F29");
        var challenged = world.Add("F7", ReviewFindingStatus.Fixed, claimedBy: "dana");
        (string, AbfOutstanding)[] a = [("A", Row("F11", "fixed", "the guard was added")), ("A", Row("F29", "fixed")), ("A", Row("F7", "fixed"))];
        (string, AbfOutstanding)[] b = [("B", Row("F11", "still-present", "the second caller still skips it")), ("B", Row("F7", "still-present"))];

        var (notes, outcomes) = await world.ApplyAsync(stillPresentFirst ? [.. b, .. a] : [.. a, .. b]);

        split.Status.ShouldBe(ReviewFindingStatus.Open, "a split never closes the finding");
        split.Events.ShouldHaveSingleItem().Text.ShouldBe(
            $"Still open at `{Short}`: the round's reviewers disagree: A says fixed (the guard was added); B says still present (the second caller still skips it).");
        agreed.Status.ShouldBe(ReviewFindingStatus.Fixed);
        agreed.Events.ShouldHaveSingleItem().Text.ShouldBe($"At `{Short}`, confirmed by the round's reviewer (A).");
        challenged.Status.ShouldBe(ReviewFindingStatus.Open, "a person's Fixed the groups disagree on is reopened");
        challenged.Events.ShouldContain(e => e.Text.StartsWith($"Reopened at `{Short}`: dana marked this fixed, but the round's reviewers disagree"));

        outcomes.OrderBy(o => o.Finding, StringComparer.Ordinal).ShouldBe(
        [
            new ReviewerRowOutcome("F11", ReviewerRowOutcome.Disputed, ["A"], ["B"]),
            new ReviewerRowOutcome("F29", ReviewerRowOutcome.Closed, ["A"], []),
            new ReviewerRowOutcome("F7", ReviewerRowOutcome.Disputed, ["A"], ["B"]),
        ], new OutcomeComparer());
        notes.ShouldContain("F11 disputed: reviewer A says fixed, reviewer B says still-present; kept open");
        notes.ShouldContain("F7 disputed: reviewer A says fixed, reviewer B says still-present; reopened");
    }

    [Test]
    public async Task C325_two_groups_agreeing_close_once_and_a_lone_still_present_on_an_open_finding_is_a_note()
    {
        var world = new World();
        var agreed = world.Add("F1");
        var open = world.Add("F2");

        var (notes, outcomes) = await world.ApplyAsync([("A", Row("F1", "fixed")), ("B", Row("F1", "fixed", "both callers guard it")), ("B", Row("F2", "still-present"))]);

        agreed.Status.ShouldBe(ReviewFindingStatus.Fixed);
        agreed.Events.ShouldHaveSingleItem().Text.ShouldBe($"At `{Short}`, confirmed by the round's reviewers (A, B): both callers guard it.");
        open.Status.ShouldBe(ReviewFindingStatus.Open);
        open.Events.ShouldBeEmpty();
        outcomes.ShouldHaveSingleItem().Finding.ShouldBe("F1");
        notes.ShouldBe(["F1 fixed: confirmed by reviewer A, B", "F2: reviewer B says still-present; status Open kept"]);
    }

    private static FixVerdict Verdict(string key, string verdict, double? confidence, string? leaning = null) =>
        new(key, verdict, confidence, "cheap", "cheap-model", false, null, null, null, null) { Leaning = leaning };

    private static AbfOutstanding Row(string finding, string status, string? detail = null) => new(finding, status, detail, 1);

    private sealed class OutcomeComparer : IEqualityComparer<ReviewerRowOutcome>
    {
        public bool Equals(ReviewerRowOutcome? x, ReviewerRowOutcome? y) => x is not null && y is not null && x.Finding == y.Finding
            && x.Outcome == y.Outcome && x.Fixed.SequenceEqual(y.Fixed) && x.StillPresent.SequenceEqual(y.StillPresent);

        public int GetHashCode(ReviewerRowOutcome obj) => obj.Finding.GetHashCode(StringComparison.Ordinal);
    }

    /// <summary>A walk at collate with no fix check this iteration: services with the policy, and a store over <see cref="Findings"/>.</summary>
    private sealed class World
    {
        private readonly ReviewRun _run;
        private readonly ReviewIteration _iteration;

        public List<ReviewFinding> Findings { get; } = [];

        public World()
        {
            _iteration = new ReviewIteration { Iteration = 2, Round = 2, BaseSha = "1111111", HeadSha = Head };
            _run = new ReviewRun
            {
                Id = Guid.NewGuid(), Round = 2, Iterations = [_iteration],
                Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 1, BaseSha = "1111111", HeadSha = Head },
            };
        }

        public ReviewFinding Add(string key, ReviewFindingStatus status = ReviewFindingStatus.Open, string? claimedBy = null)
        {
            var finding = new ReviewFinding
            {
                Id = Guid.NewGuid(), RunId = _run.Id, Key = key, Status = status, RoundRaised = 1, FilePath = "src/A.cs", LineStart = 3,
                Title = $"Defect {key}", Severity = ReviewSeverity.Major,
            };
            if (claimedBy is not null)
                finding.Events.Add(new ReviewFindingEvent
                {
                    Id = Guid.NewGuid(), FindingId = finding.Id, Action = ReviewFindingAction.Fixed, ActorLogin = claimedBy, Text = "fixed",
                    CreatedAt = DateTime.UtcNow,
                });
            Findings.Add(finding);
            return finding;
        }

        public async Task<(IReadOnlyList<string> Notes, IReadOnlyList<ReviewerRowOutcome> Outcomes)> ApplyAsync(
            IReadOnlyList<(string Group, AbfOutstanding Row)> rows)
        {
            using var services = new ServiceCollection().AddSingleton(Options.Create(new ReviewPolicySettings())).BuildServiceProvider();
            var store = DispatchProxy.Create<IReviewWalkStore, Store>();
            ((Store)(object)store).World = this;
            var walk = new ReviewWalk(services, store, null!, _run, _iteration, ReviewWorkflowYaml.LoadDefault(), TimeProvider.System);
            var outputs = rows.GroupBy(r => r.Group).Select(g => (g.Key, (ReviewerOutput?)new ReviewerOutput([], [], null, [])
            {
                Outstanding = g.Select(r => r.Row).ToList(),
            }));
            // Rows keep their order across groups: interleave by position so "still-present first" reaches the step first.
            var ordered = rows.Select(r => r.Group).Distinct().Select(group => outputs.First(o => o.Key == group));
            return await ReviewFixVerifySteps.ApplyReviewerRowsAsync(walk, ordered, CancellationToken.None);
        }
    }

    /// <summary>The walk store collate's row step reaches: the tracked findings and the added events.</summary>
    public class Store : DispatchProxy
    {
        internal object? World { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var world = (World)World!;
            return method?.Name switch
            {
                nameof(IReviewWalkStore.TrackedFindingsWithEventsAsync) => Task.FromResult(world.Findings.ToList()),
                nameof(IReviewWalkStore.AddFindingEvent) => null,
                _ => throw new NotSupportedException(method?.Name),
            };
        }
    }
}
