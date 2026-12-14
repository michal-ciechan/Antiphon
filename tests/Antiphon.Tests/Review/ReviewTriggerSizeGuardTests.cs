using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Review;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #273: trigger rules that keep very large PRs from starting on their own.</summary>
[Category("Unit")]
public sealed class ReviewTriggerSizeGuardTests
{
    private static readonly ReviewTriggerFacts Bob = new("bob", false, "main", [], "head");

    [Test]
    public void C273_an_oversized_pr_waits_for_a_command_and_the_reason_names_the_limit()
    {
        var repo = Rule(ReviewTriggerScope.Repo, "widgets", new() { MaxChangedFiles = 3, MaxChangedLines = 100 });
        var many = Decide(Size(4, 10), ReviewTriggerEvent.Opened, repo);
        many.Result.ShouldBe(ReviewTriggerResult.Ignore);
        many.Reason.ShouldBe("Not reviewed: PR is too large (4 changed files, over 3); a review command starts it (repo widgets)");
        many.Files.ShouldBeNull();
        var long_ = Decide(Size(2, 150), ReviewTriggerEvent.Opened, repo);
        long_.Reason.ShouldBe("Not reviewed: PR is too large (150 changed lines, over 100); a review command starts it (repo widgets)");
        long_.Provenance["maxChangedLines"].ShouldBe(repo.Origin);
        Decide(Size(3, 100), ReviewTriggerEvent.Opened, repo).Result.ShouldBe(ReviewTriggerResult.StartRun);
        Decide(Size(4, 10), ReviewTriggerEvent.Review, repo).Result.ShouldBe(ReviewTriggerResult.StartRun);
        Decide(Size(4, 10), ReviewTriggerEvent.Synchronize, repo, ReviewTrackedState.Open).Result.ShouldBe(ReviewTriggerResult.NewRound);

        var unknown = Decide(Bob, ReviewTriggerEvent.Opened, repo);
        unknown.Result.ShouldBe(ReviewTriggerResult.Ignore);
        unknown.Reason.ShouldStartWith("Not reviewed: the PR's size is required to decide");
        unknown.NeedsFilePolicyFacts.ShouldBeTrue();
        Decide(Bob with { ChangedPaths = ["a.cs", "b.cs"] }, ReviewTriggerEvent.Opened, repo).Result.ShouldBe(ReviewTriggerResult.StartRun);
    }

    [Test]
    public void C273_size_action_label_starts_an_oversized_pr_that_has_the_opt_in_label()
    {
        var org = Rule(ReviewTriggerScope.Org, "acme", new() { MaxChangedFiles = 3, SizeAction = ReviewSizeActions.Label });
        var unlabelled = Decide(Size(4, 10), ReviewTriggerEvent.Opened, org);
        unlabelled.Result.ShouldBe(ReviewTriggerResult.Ignore);
        unlabelled.Reason.ShouldBe("Not reviewed: PR is too large (4 changed files, over 3) and has no antiphon:review label (org acme)");
        Decide(Size(4, 10) with { Labels = ["antiphon:review"] }, ReviewTriggerEvent.Opened, org).Result.ShouldBe(ReviewTriggerResult.StartRun);

        // A more specific rule can lift the guard by raising the limit.
        var repo = Rule(ReviewTriggerScope.Repo, "widgets", new() { MaxChangedFiles = 1000 });
        DecideWith(Size(4, 10), ReviewTriggerEvent.Opened, org, repo).Result.ShouldBe(ReviewTriggerResult.StartRun);
    }

    [Test]
    public void C273_size_rules_read_the_file_list_without_per_file_policy_and_the_repo_file_takes_them()
    {
        var size = Rule(ReviewTriggerScope.Repo, "widgets", new() { MaxChangedLines = 500 });
        ReviewTriggerPaths.RequiresFiles([size], true, ReviewTrackedState.None).ShouldBeTrue();
        ReviewTriggerPaths.RequiresFilePolicy([size], true, ReviewTrackedState.None).ShouldBeFalse();

        var file = ReviewTriggerRepoFile.Parse("one", "triggers: { maxChangedFiles: 300, maxChangedLines: 5000, sizeAction: label }",
            DateTimeOffset.UnixEpoch, null);
        file.Error.ShouldBeNull();
        file.Triggers!.MaxChangedFiles.ShouldBe(300);
        file.Triggers.MaxChangedLines.ShouldBe(5000);
        file.Triggers.SizeAction.ShouldBe(ReviewSizeActions.Label);
        ReviewTriggerRepoFile.Parse("two", "triggers: { maxChangedFiles: 0 }", DateTimeOffset.UnixEpoch, null).Error
            .ShouldNotBeNull().ShouldContain("positive");
        ReviewTriggerRepoFile.Parse("three", "triggers: { sizeAction: workflow }", DateTimeOffset.UnixEpoch, null).Error
            .ShouldNotBeNull().ShouldContain("sizeAction");
    }

    private static ReviewTriggerFacts Size(int files, int lines) =>
        Bob with { ChangedPaths = Enumerable.Range(0, files).Select(i => $"src/file{i}.cs").ToArray(), ChangedFileCount = files, ChangedLineCount = lines };

    private static ReviewTriggerOutcome Decide(ReviewTriggerFacts facts, ReviewTriggerEvent trigger, ReviewTriggerRule rule,
        ReviewTrackedState tracked = ReviewTrackedState.None) =>
        ReviewTriggerResolver.Decide(true, tracked, facts, trigger, [rule]);

    private static ReviewTriggerOutcome DecideWith(ReviewTriggerFacts facts, ReviewTriggerEvent trigger, params ReviewTriggerRule[] rules) =>
        ReviewTriggerResolver.Decide(true, ReviewTrackedState.None, facts, trigger, rules);

    private static ReviewTriggerRule Rule(ReviewTriggerScope scope, string key, ReviewTriggerRuleSettings settings) =>
        new(Guid.NewGuid(), new(scope, key, "database", 2), settings);
}
