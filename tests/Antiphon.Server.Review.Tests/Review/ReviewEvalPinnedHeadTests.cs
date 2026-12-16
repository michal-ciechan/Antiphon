using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Learn;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #212: a GitHub eval case's baseSha/headSha pin the range its runs review. The pinned intake records the PR's own head beside
/// the pin (and a later intake re-reads the pin); the score fails a case whose run reviewed another head ("head moved since the case was
/// written") and shows the reviewed and PR heads; a pin must be a commit SHA; imported and learn cases are pinned, and a learn case keeps
/// the head its first signal was raised at.
/// </summary>
[Category("Unit")]
public sealed class ReviewEvalPinnedHeadTests
{
    private static readonly string Base = new('a', 40);
    private static readonly string Pinned = new('b', 40);
    private static readonly string Pushed = new('c', 40);

    private static ReviewEvalCase Case(string? headSha = null) => new()
    {
        Name = "lease", Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 7, BaseSha = headSha is null ? null : Base, HeadSha = headSha,
        Expect = new ReviewEvalExpectations
        {
            MustFind = [new ReviewEvalFindingExpectation { File = "src/Lease.cs", Phrases = ["released"], Posted = false }],
        },
    };

    private static ReviewEvalRunState Run(string? reviewed, string? prHead = null) =>
        new(Guid.NewGuid(), ReviewRunStatus.Closed, [], [],
            [new ReviewEvalFinding("F1", "src/Lease.cs", 12, ReviewSeverity.Major, "Released before the save", "", Posted: false)], 0.1m)
        {
            ReviewedHeadSha = reviewed, PullRequestHeadSha = prHead,
        };

    [Test]
    public void A_run_that_reviewed_the_moved_head_fails_the_pinned_case_and_one_on_the_pin_passes_showing_both_heads()
    {
        // A run made before pins were honoured reviewed the PR's head after the author pushed: the must-find "passes" on the fixed code.
        var moved = ReviewEvals.Score(Case(Pinned), Run(Pushed));
        moved.Passed.ShouldBeFalse();
        var check = moved.Checks.Single(c => !c.Passed);
        check.Expectation.ShouldBe($"reviews the pinned head {Pinned[..7]}");
        check.Detail.ShouldBe($"head moved since the case was written: the run reviewed {Pushed[..7]}, the case pins {Pinned[..7]}");
        (moved.ReviewedHeadSha, moved.PullRequestHeadSha, moved.HeadMoved).ShouldBe((Pushed, Pushed, (bool?)true));

        // A pinned run reviewed the case's head; the PR has moved on, and the score says so without failing the case.
        var onPin = ReviewEvals.Score(Case(Pinned), Run(Pinned, Pushed));
        onPin.Passed.ShouldBeTrue(string.Join("; ", onPin.Checks.Select(c => $"{c.Expectation}: {c.Passed} {c.Detail}")));
        onPin.Checks.Single(c => c.Expectation.StartsWith("reviews the pinned head", StringComparison.Ordinal)).Detail
            .ShouldBe($"reviewed {Pinned[..7]}; the pull request's head is now {Pushed[..7]}");
        (onPin.ReviewedHeadSha, onPin.PullRequestHeadSha, onPin.HeadMoved).ShouldBe((Pinned, Pushed, (bool?)true));
        ReviewEvals.Summarise("e1", "core", [moved, onPin]).HeadsMoved.ShouldBe(2);

        // The PR still at the pinned head (an abbreviated pin matches as a prefix): not moved.
        var still = ReviewEvals.Score(Case(Pinned[..12]), Run(Pinned));
        (still.Passed, still.HeadMoved).ShouldBe((true, (bool?)false));

        // No pin: no head check and no move, as before; a run that recorded no head (an older bundle) gets no check either.
        var unpinned = ReviewEvals.Score(Case(), Run(Pushed));
        (unpinned.Passed, unpinned.Checks.Count, unpinned.HeadMoved, unpinned.ReviewedHeadSha).ShouldBe((true, 1, (bool?)null, Pushed));
        ReviewEvals.Score(Case(Pinned), Run(null)).Checks.Count.ShouldBe(1);
    }

    [Test]
    public void A_github_case_pins_commit_shas_and_a_base_needs_a_head_while_a_local_case_may_name_refs()
    {
        ReviewEvals.Problems("core", Case(Pinned)).ShouldBeEmpty();
        var branch = Case(Pinned);
        branch.HeadSha = "feature/lease";
        ReviewEvals.Problems("core", branch).Select(p => p.Field).ShouldBe(["lease.headSha"]);
        var baseOnly = Case(Pinned);
        baseOnly.HeadSha = null;
        ReviewEvals.Problems("core", baseOnly).Single().Message.ShouldContain("baseSha pins the base only with headSha beside it");
        var local = Case(Pinned);
        (local.Host, local.PrNumber, local.BaseSha, local.HeadSha) = (ReviewHost.Local, null, "main~20", "HEAD");
        ReviewEvals.Problems("core", local).ShouldBeEmpty();
    }

    [Test]
    public void A_pinned_intake_records_the_pull_requests_own_head_and_a_later_intake_re_reads_the_pin()
    {
        var pr = new CodeHostPullRequest(7, "Release the lease", null, "dana", null, "main", Base, "fix/lease", Pinned, null,
            CodeHostPullRequestState.Merged, false);
        IReadOnlyList<CodeHostChangedFile> files = [new("src/Lease.cs", CodeHostFileStatus.Modified, 3, 1)];
        var (subject, iteration) = (new ReviewSubject(), new ReviewIteration { Iteration = 1 });
        var node = new ReviewNodeExecution { NodeId = ReviewIntake.NodeId, Iteration = 1 };
        ReviewIntake.Apply(subject, iteration, node, new IntakeSnapshot(pr, files) { PullRequestHeadSha = Pushed }, DateTime.UtcNow);

        (subject.HeadSha, iteration.HeadSha).ShouldBe((Pinned, Pinned));
        node.Summary!.ShouldContain($"head {Pinned[..7]} (pinned by the eval case; the pull request's head is now {Pushed[..7]})");
        var pin = ReviewIntake.Pin([node]).ShouldNotBeNull();
        (pin.BaseSha, pin.HeadSha, pin.PullRequestHeadSha, pin.Moved).ShouldBe((Base, Pinned, Pushed, true));
        ReviewIntake.PinnedRange([node]).ShouldBe(new CodeHostRange(Base, Pinned));

        // An unpinned intake records no pin, and its output is unchanged (no pin field).
        var plain = new ReviewNodeExecution { NodeId = ReviewIntake.NodeId, Iteration = 1 };
        ReviewIntake.Apply(new ReviewSubject(), new ReviewIteration { Iteration = 1 }, plain, new IntakeSnapshot(pr, files), DateTime.UtcNow);
        ReviewIntake.Pin([plain]).ShouldBeNull();
        plain.OutputJson!.ShouldNotContain("\"pin\"");
    }

    [Test]
    public void Imported_and_learn_cases_are_pinned_and_a_learn_case_keeps_the_head_its_first_signal_was_raised_at()
    {
        var imported = ReviewEvals.FromRun(ReviewHost.GitHub, "acme/widgets", 7, Base, Pinned,
            [("src/Lease.cs", 40, ReviewSeverity.Major, ReviewFindingStatus.Fixed, false)]);
        (imported.BaseSha, imported.HeadSha).ShouldBe((Base, Pinned));
        ReviewEvals.Parse(ReviewEvals.Write(imported)).HeadSha.ShouldBe(Pinned);

        ReviewLearnCaseInput Input(string head, string key) => new(ReviewHost.GitHub, "acme/widgets", 7, Base, head, Guid.NewGuid(), key,
            "src/Lease.cs", 12, ReviewSeverity.Major, "Released early", null, "", ReviewReplyIntent.FixedOrWillFix, false, null);
        var first = ReviewLearnCases.Update(null, Input(Pinned, "F1"), out _);
        (first.BaseSha, first.HeadSha).ShouldBe((Base, Pinned));
        var later = ReviewLearnCases.Update(first, Input(Pushed, "F2"), out _);
        later.HeadSha.ShouldBe(Pinned, "a later signal leaves the case's pin alone");
        later.Expect.MustFind.Count.ShouldBe(2);
    }
}
