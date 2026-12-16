using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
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
/// GitHub #295: the files the shared diff budget cuts to hunk headers are shared out among the reviewer groups, so each changed production
/// file is whole in some group's pack; a whole diff within <c>FullDiffTokens</c> goes to every group.
/// </summary>
[Category("Unit")]
public class ReviewPackShardTests
{
    private static string Section(string path, int bodyChars) =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -1 +1 @@\n+{new string('x', bodyChars)}\n";

    [Test]
    public void Each_production_file_goes_whole_to_the_group_its_checks_point_at_else_to_the_group_with_the_most_room()
    {
        string[] paths = ["src/Leases/LeaseStore.cs", "src/Alpha.cs", "src/Beta.cs", "tests/App.Tests/AlphaTests.cs"];
        var sections = ReviewDiffAnchors.Sections(Section(paths[0], 3_000) + Section(paths[1], 3_000) + Section(paths[2], 3_000) + Section(paths[3], 2_000));
        var packDiff = ReviewPackDiff.Build(paths, sections, 500);
        packDiff.Files.ShouldAllBe(f => f.State == ReviewPackDiffState.Headers, "no whole section fits the shared budget");
        var lease = Check("lease", globs: ["**/Leases/**"]);

        var shards = ReviewPackShards.Assign(packDiff, [("lease", ReviewSelectionSteps.Relevance([lease])), ("other", null)], 7_000);

        shards["lease"].Paths.ShouldBe(["src/Leases/LeaseStore.cs", "tests/App.Tests/AlphaTests.cs"],
            "the lease check points at the store; the test goes where room is left once production is placed");
        shards["other"].Paths.ShouldBe(["src/Alpha.cs", "src/Beta.cs"], "no check points at them, so the group with the most room takes each");
        shards.Values.ShouldAllBe(s => !s.OverBudget);
        shards["other"].Chars.ShouldBe(sections["src/Alpha.cs"].Length + sections["src/Beta.cs"].Length);
        ReviewPackShards.Describe(shards.Values, packDiff)
            .ShouldBe("4 of 4 files over the shared budget whole in 2 groups' packs (3 of 3 production)");

        var section = ReviewPackShards.Section(shards["other"], packDiff);
        section.ReplaceLineEndings("\n").ShouldStartWith("\n## Diff given to this group\nThe shared diff above shows these 2 files as hunk headers only; here is their whole diff.");
        section.ShouldContain(sections["src/Alpha.cs"]);
        section.ShouldContain(sections["src/Beta.cs"]);
        section.ShouldNotContain("+++ b/src/Leases/LeaseStore.cs");
    }

    [Test]
    public void A_production_file_no_group_has_room_for_runs_one_group_over_and_a_test_file_without_room_stays_as_headers()
    {
        string[] paths = ["src/Huge.cs", "tests/App.Tests/HugeTests.cs"];
        var sections = ReviewDiffAnchors.Sections(Section(paths[0], 5_000) + Section(paths[1], 5_000));
        var packDiff = ReviewPackDiff.Build(paths, sections, 500);

        var shards = ReviewPackShards.Assign(packDiff, [("a", null), ("b", null)], 1_000);

        shards.Keys.ShouldBe(["a"]);
        shards["a"].Paths.ShouldBe(["src/Huge.cs"]);
        shards["a"].OverBudget.ShouldBeTrue();
        ReviewPackShards.Describe(shards.Values, packDiff).ShouldBe("1 of 2 files over the shared budget whole in 1 group's pack (1 of 1 production); "
            + "1 group runs over PackShardTokenBudget to hold a production file");
    }

    [Test]
    public void A_budget_of_0_shares_nothing_out_and_the_summary_says_why()
    {
        var sections = ReviewDiffAnchors.Sections(Section("src/Huge.cs", 5_000));
        var packDiff = ReviewPackDiff.Build(["src/Huge.cs"], sections, 500);

        var shards = ReviewPackShards.Assign(packDiff, [("a", null)], 0);

        shards.ShouldBeEmpty();
        ReviewPackShards.Describe(shards.Values, packDiff).ShouldBe("0 of 1 file over the shared budget whole in 0 groups' packs (0 of 1 production); "
            + "PackShardTokenBudget is 0 or there is no reviewer group, so they are hunk headers only");
        ReviewPackShards.Describe([], ReviewPackDiff.Build(["src/Huge.cs"], sections, 50_000)).ShouldBeNull("nothing was cut to headers");
    }

    [Test]
    public void A_group_tail_does_not_list_its_own_share_as_left_out_and_names_the_group_holding_another_file()
    {
        string[] paths = ["src/Leases/LeaseStore.cs", "src/Alpha.cs"];
        var sections = ReviewDiffAnchors.Sections(Section(paths[0], 3_000) + Section(paths[1], 3_000));
        // The symbol is in every diff, so both groups' checks point at both files; the lease glob points at the store as well.
        var lease = Check("lease", globs: ["**/Leases/**"], symbols: [new string('x', 20)]);
        var alpha = Check("alpha", symbols: [new string('x', 20)]);
        var checks = new Dictionary<string, ReviewCheck>(StringComparer.OrdinalIgnoreCase) { ["lease"] = lease, ["alpha"] = alpha };
        var packDiff = ReviewPackDiff.Build(paths, sections, 500, relevance: ReviewSelectionSteps.Relevance([lease, alpha]));
        var shards = ReviewPackShards.Assign(packDiff, [("lease", ReviewSelectionSteps.Relevance([lease])), ("alpha", ReviewSelectionSteps.Relevance([alpha]))],
            4_000);
        shards["lease"].Paths.ShouldBe(["src/Leases/LeaseStore.cs"], "both groups point at the store; lease scores it higher (glob and symbol)");
        shards["alpha"].Paths.ShouldBe(["src/Alpha.cs"], "an equal score goes to the group with more room");

        var tail = ReviewSelectionSteps.Suffix(new ReviewGroup("alpha", ["alpha"], false, "deep", 100), checks, packDiff, null, shards);

        tail.ShouldContain("- src/Leases/LeaseStore.cs (production, hunk headers only here; whole in the lease group's pack)");
        tail.ShouldNotContain("- src/Alpha.cs", Case.Sensitive, "the group's own share is whole in its pack");
    }

    [Test]
    public void A_whole_diff_within_FullDiffTokens_goes_whole_into_the_shared_prefix_and_a_repo_can_set_it()
    {
        string[] paths = ["src/A.cs", "src/B.cs"];
        var diff = Section(paths[0], 3_000) + Section(paths[1], 3_000);

        ReviewPackDiff Packed(ReviewPolicySettings policy) =>
            ReviewSelectionSteps.Prefix(Walk(policy), Scope(paths), diff, [], null, [], [], includeDiff: true).Diff.ShouldNotBeNull();

        Packed(new ReviewPolicySettings { PackDiffTokenBudget = 500 }).Files.ShouldAllBe(f => f.State == ReviewPackDiffState.Headers);
        Packed(new ReviewPolicySettings { PackDiffTokenBudget = 500, FullDiffTokens = 10_000 }).Files.ShouldAllBe(f => f.State == ReviewPackDiffState.Full);
        Packed(new ReviewPolicySettings { PackDiffTokenBudget = 500, FullDiffTokens = 1_000 }).Files
            .ShouldAllBe(f => f.State == ReviewPackDiffState.Headers, "a diff over FullDiffTokens keeps the shared budget");
        var repo = new ReviewPolicySettings { PackDiffTokenBudget = 500 };
        repo.Repos["acme/widgets"] = new ReviewRepoPolicySettings { FullDiffTokens = 10_000 };
        Packed(repo).Files.ShouldAllBe(f => f.State == ReviewPackDiffState.Full);
    }

    [Test]
    public void The_diff_budgets_must_leave_a_quarter_of_the_reviewer_context_window()
    {
        var root = ReviewPolicySettings.SectionName;
        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings()).ShouldBeEmpty();
        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings { FullDiffTokens = 150_000 }).ShouldBeEmpty();
        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings { FullDiffTokens = 150_001 }).ShouldContain(
            $"{root}:FullDiffTokens must be at most 150000 tokens, three quarters of ReviewerContextTokens (200000), so the pack leaves room in the reviewer's context window.");
        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings { PackShardTokenBudget = -1 })
            .ShouldContain($"{root}:PackShardTokenBudget must be 0 or more.");
        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings { ReviewerContextTokens = 1_000_000, FullDiffTokens = 600_000 }).ShouldBeEmpty();
        var repo = new ReviewPolicySettings();
        repo.Repos["acme/widgets"] = new ReviewRepoPolicySettings { PackShardTokenBudget = 160_000 };
        ReviewPolicySettingsValidator.Problems(repo).ShouldContain(p => p.StartsWith($"{root}:Repos:acme/widgets:PackShardTokenBudget must be at most 150000 tokens"));
    }

    [Test]
    public void Coverage_counts_whole_headers_opened_and_unseen_files_and_the_summary_names_the_unseen_production_files()
    {
        (string, ReviewFileClass)[] changed =
        [
            ("src/A.cs", ReviewFileClass.Production), ("src/B.cs", ReviewFileClass.Production), ("src/C.cs", ReviewFileClass.Production),
            ("tests/ATests.cs", ReviewFileClass.Test), ("src/A.cs", ReviewFileClass.Production),
        ];
        var whole = new HashSet<string>(StringComparer.Ordinal) { "src/A.cs" };
        var opened = new HashSet<string>(StringComparer.Ordinal) { "src/B.cs", "src/A.cs" };
        var skip = new ReviewCoverageSkip("regex checks", "RegexMaxFiles", 2, 300, ["src/X.cs", "src/Y.cs"]);

        var coverage = ReviewDiffCoverage.Measure(1, changed, whole, opened, [skip]);

        (coverage.Changed, coverage.Whole, coverage.HeadersOnly, coverage.Opened, coverage.Unseen, coverage.ProductionUnseen)
            .ShouldBe((4, 1, 3, 2, 2, 1), "a path listed twice counts once");
        coverage.UnseenProduction.ShouldBe(["src/C.cs"]);
        coverage.Skipped.ShouldBe([skip]);
        coverage.Partial.ShouldBeTrue();
        coverage.Describe().ShouldBe("4 changed files: 1 whole in a reviewer's pack, 3 hunk headers only, 2 opened by a reviewer; "
            + "2 no reviewer saw (1 production); regex checks did not check 2 files over the cap of 300 (RegexMaxFiles)");
        coverage.SummaryLine("\n").ShouldBe("**Diff coverage:** " + coverage.Describe() + ".\nProduction files no reviewer saw: `src/C.cs`.");
        coverage.Warning().ShouldBe("1 changed production file no reviewer saw whole or opened: src/C.cs");

        var full = ReviewDiffCoverage.Measure(1, changed, changed.Select(c => c.Item1).ToHashSet(StringComparer.Ordinal), opened, []);
        full.Partial.ShouldBeFalse();
        full.SummaryLine("\n").ShouldBeNull("full coverage leaves the summary comment as it was");
        full.Warning().ShouldBeNull();
    }

    private static ReviewCheck Check(string id, string[]? globs = null, string[]? symbols = null) =>
        new(id, $"Check {id}", "correctness", ReviewSeverity.Major, [], "active", false,
            new ReviewCheckTriggers(globs ?? [], [], [], symbols ?? []), [], [], "", "seed:" + id);

    private static DeltaScope Scope(IReadOnlyList<string> paths) =>
        new(new CodeHostBinding(null!, new CodeHostTarget("github", ReviewHost.GitHub, "acme/widgets", 7)), new CodeHostRange("base", "head"),
            paths.Select(p => new CodeHostChangedFile(p, CodeHostFileStatus.Modified, 1, 0)).ToList(), "the whole PR", null);

    private static ReviewWalk Walk(ReviewPolicySettings policy)
    {
        var services = new ServiceCollection().AddSingleton(Options.Create(policy)).BuildServiceProvider();
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Round = 1,
            Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 7, Title = "Shards", AuthorLogin = "dev" },
        };
        return new ReviewWalk(services, null!, null!, run, new ReviewIteration { Iteration = 1, BaseSha = "base", HeadSha = "head" },
            ReviewWorkflowYaml.LoadDefault(), TimeProvider.System);
    }
}
