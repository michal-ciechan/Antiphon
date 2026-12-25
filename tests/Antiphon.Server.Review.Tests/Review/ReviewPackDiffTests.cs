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
/// GitHub #161: the reviewer pack diff is ranked and summarised by file class, as the decision window is (#138), not filled
/// first fit in changed-file order.
/// </summary>
[Category("Unit")]
public class ReviewPackDiffTests
{
    private static string Section(string path, int bodyChars, string hunk = "@@ -1 +1 @@") =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n{hunk}\n+{new string('x', bodyChars)}\n";

    /// <summary>
    /// The issue's PR: 218 approval snapshots in a folder git sorts before the 3 production files and the new test. The pack
    /// used to hold only snapshot hunks; now it holds every production diff and the test, and the snapshots as one count.
    /// </summary>
    [Test]
    public void Prefix_with_a_snapshot_folder_that_sorts_first_carries_every_production_diff_and_counts_the_snapshots()
    {
        var snapshots = Enumerable.Range(1, 218).Select(i => $"IntegrationTests/Approvals/Case{i:000}.verified.txt").ToList();
        string[] production = ["src/Billing/Invoice.cs", "src/Billing/Ledger.cs", "src/Billing/Tax.cs"];
        const string test = "tests/Billing.Tests/TaxTests.cs";
        var paths = snapshots.Concat(production).Append(test).ToList();
        var diff = string.Concat(snapshots.Select(p => Section(p, 400)))
            + string.Concat(production.Select(p => Section(p, 3_000))) + Section(test, 2_000);
        diff.Length.ShouldBeGreaterThan(6_000 * 4, "the snapshots alone are over the budget");

        var walk = Walk(new ReviewPolicySettings { PackDiffTokenBudget = 6_000 });
        var spans = new List<ReviewPromptSpan>();
        var (prefix, ledger, packDiff) = ReviewSelectionSteps.Prefix(walk, Scope(paths), diff, [], null, [], spans, includeDiff: true);

        var diffSection = prefix[prefix.IndexOf("## Diff", StringComparison.Ordinal)..];
        foreach (var path in production.Append(test))
            diffSection.ShouldContain($"+++ b/{path}\n", Case.Sensitive, $"{path} is in the pack");
        diffSection.ShouldNotContain("+++ b/IntegrationTests/", Case.Sensitive, "no snapshot hunk is in the pack");
        diffSection.ShouldContain("... (218 snapshot/fixture files changed, +218 -0 lines; summarised, not shown; see the changed files list)\n");
        diffSection.IndexOf("+++ b/src/Billing/", StringComparison.Ordinal)
            .ShouldBeLessThan(diffSection.IndexOf($"+++ b/{test}", StringComparison.Ordinal), "production comes before tests");
        spans.Count(s => s.Source == "diff").ShouldBe(4, "one diff span per file shown");

        packDiff.ShouldNotBeNull().DescribeByClass()
            .ShouldBe("3 of 3 production files, 1 of 1 test file, 0 of 218 snapshot/fixture files (summarised)");
        var rows = ledger.Where(l => l.Source == "diff").ToList();
        rows.Count.ShouldBe(222);
        rows.Where(r => production.Contains(r.Path)).ShouldAllBe(r => r.Included && r.Reason == "production file, changed in this scope");
        rows.Single(r => r.Path == test).Reason.ShouldBe("test file, changed in this scope");
        rows.Where(r => snapshots.Contains(r.Path))
            .ShouldAllBe(r => !r.Included && r.Reason == "snapshot/fixture file, changed; summarised as a count");
    }

    /// <summary>
    /// GitHub #295: hunk headers sit outside the budget, so with no room for any whole section every file still shows its counts and
    /// every hunk header (no cap of 12 per file), and none is named only.
    /// </summary>
    [Test]
    public void GH295_every_file_over_the_budget_shows_all_its_hunk_headers_outside_the_budget_and_none_is_named_only()
    {
        var hunks = string.Concat(Enumerable.Range(1, 15).Select(i => $"@@ -{i * 10},2 +{i * 10},3 @@ void Step{i}()\n+{new string('s', 400)}\n"));
        var big = "diff --git a/src/Big.cs b/src/Big.cs\n--- a/src/Big.cs\n+++ b/src/Big.cs\n" + hunks;
        var paths = new[] { "src/Big.cs" }.Concat(Enumerable.Range(1, 30).Select(i => $"src/File{i:00}.cs")).ToList();
        var sections = ReviewDiffAnchors.Sections(big + string.Concat(paths.Skip(1).Select(p => Section(p, 2_000))));

        var packDiff = ReviewPackDiff.Build(paths, sections, 1_000);

        packDiff.Files.ShouldAllBe(f => f.State == ReviewPackDiffState.Headers);
        var text = string.Concat(packDiff.Parts.Select(p => p.Text));
        foreach (var i in Enumerable.Range(1, 15))
            text.ShouldContain($"@@ -{i * 10},2 +{i * 10},3 @@ void Step{i}()\n");
        text.ShouldNotContain("more hunks");
        text.ShouldNotContain("not shown");
        foreach (var path in paths)
            text.ShouldContain($"### {path}: production file over the diff budget");
        packDiff.LeftOut.Count().ShouldBe(31, "each file over the budget is one a reviewer may open");
    }

    [Test]
    public void A_production_file_over_the_budget_is_shown_as_its_hunk_headers()
    {
        var huge = "diff --git a/src/Huge.cs b/src/Huge.cs\n--- a/src/Huge.cs\n+++ b/src/Huge.cs\n"
            + "@@ -10,3 +10,40 @@ public class Huge\n+" + new string('h', 5_000) + "\n"
            + "@@ -200,2 +237,9 @@ void Run()\n+" + new string('r', 5_000) + "\n-gone\n";
        var sections = ReviewDiffAnchors.Sections(huge + Section("src/Small.cs", 600) + Section("tests/App.Tests/HugeTests.cs", 2_500));
        var packDiff = ReviewPackDiff.Build(["src/Huge.cs", "src/Small.cs", "tests/App.Tests/HugeTests.cs"], sections, 4_000);

        var text = string.Concat(packDiff.Parts.Select(p => p.Text));
        text.ShouldContain("### src/Huge.cs: production file over the diff budget, +2 -1 lines; hunk headers only, open the file to review it\n"
            + "@@ -10,3 +10,40 @@ public class Huge\n@@ -200,2 +237,9 @@ void Run()\n");
        text.ShouldNotContain(new string('h', 100));
        text.ShouldContain("+++ b/src/Small.cs\n");
        text.ShouldContain("+++ b/tests/App.Tests/HugeTests.cs\n", Case.Sensitive, "the test fits once the large file is cut to its headers");
        text.Length.ShouldBeLessThanOrEqualTo(4_000);
        packDiff.Files.Single(f => f.Path == "src/Huge.cs").State.ShouldBe(ReviewPackDiffState.Headers);
        packDiff.Files.Single(f => f.Path == "src/Huge.cs").Reason.ShouldBe("production file, changed; over the diff budget, hunk headers only");
        packDiff.DescribeByClass().ShouldBe("1 of 2 production files (1 as hunk headers), 1 of 1 test file");
    }

    [Test]
    public void Within_a_class_the_file_the_checks_point_at_comes_first_and_its_group_is_told_what_was_left_out()
    {
        // Alpha is larger and sorts first; the check's trigger glob points at the lease code.
        var sections = ReviewDiffAnchors.Sections(Section("src/Alpha.cs", 3_000) + Section("src/Leases/LeaseStore.cs", 2_500));
        string[] paths = ["src/Alpha.cs", "src/Leases/LeaseStore.cs"];
        var lease = Check("lease", globs: ["**/Leases/**"]);
        var alpha = Check("alpha", symbols: [new string('x', 20)]);

        var bySize = ReviewPackDiff.Build(paths, sections, 4_000);
        bySize.Files.Single(f => f.Path == "src/Alpha.cs").State.ShouldBe(ReviewPackDiffState.Full, "without checks, git's order breaks the tie between equal changes");

        var byRelevance = ReviewPackDiff.Build(paths, sections, 4_000, relevance: ReviewSelectionSteps.Relevance([lease]));
        byRelevance.Files.Single(f => f.Path == "src/Leases/LeaseStore.cs").State.ShouldBe(ReviewPackDiffState.Full);
        byRelevance.Files.Single(f => f.Path == "src/Alpha.cs").State.ShouldBe(ReviewPackDiffState.Headers);

        var checks = new Dictionary<string, ReviewCheck>(StringComparer.OrdinalIgnoreCase) { ["lease"] = lease, ["alpha"] = alpha };
        ReviewSelectionSteps.LeftOutFor(new ReviewGroup("lease", ["lease"], false, "deep", 100), checks, byRelevance)
            .ShouldBeEmpty("nothing this group's checks point at was left out");
        ReviewSelectionSteps.LeftOutFor(new ReviewGroup("alpha", ["alpha"], false, "deep", 100), checks, byRelevance)
            .Select(f => f.Path).ShouldBe(["src/Alpha.cs"], "the symbol trigger matches Alpha's diff");
    }

    [Test]
    public void A_diff_that_fits_keeps_the_changed_file_order_and_counts_only_the_summarised_classes()
    {
        var sections = ReviewDiffAnchors.Sections(Section("Approvals/A.verified.txt", 100) + Section("src/B.cs", 100) + Section("src/A.cs", 100));
        string[] paths = ["Approvals/A.verified.txt", "src/B.cs", "src/A.cs"];
        var packDiff = ReviewPackDiff.Build(paths, sections, 24_000);

        packDiff.Ranked.ShouldBeFalse();
        // GitHub #331: a summarised class stays one count line when the whole diff fits too; the files shown keep changed-file order.
        packDiff.Parts.Select(p => p.Text).ShouldBe([sections["src/B.cs"], sections["src/A.cs"],
            "... (1 snapshot/fixture file changed, +1 -0 lines; summarised, not shown; see the changed files list)\n"]);
        packDiff.DescribeByClass().ShouldBe("2 of 2 production files, 0 of 1 snapshot/fixture file (summarised)");

        // InPack whole: the pack, and its prompt cache, are as before #331 when everything fits.
        var settings = new ReviewFileSettings();
        settings.Classes["Snapshot"] = new ReviewFileClassSettings { InPack = "whole" };
        var whole = ReviewPackDiff.Build(paths, sections, 24_000, new ReviewFileClassifier(settings));
        whole.Parts.Select(p => p.Text).ShouldBe(paths.Select(p => sections[p]));
        whole.DescribeByClass().ShouldBe("2 of 2 production files, 1 of 1 snapshot/fixture file");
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
            Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 7, Title = "Tax rounding", AuthorLogin = "dev" },
        };
        return new ReviewWalk(services, null!, null!, run, new ReviewIteration { Iteration = 1, BaseSha = "base", HeadSha = "head" },
            ReviewWorkflowYaml.LoadDefault(), TimeProvider.System);
    }
}
