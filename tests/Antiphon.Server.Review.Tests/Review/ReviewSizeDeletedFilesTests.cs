using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Configuration;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #338: a PR that deletes files outright is sized by what it adds and changes. The deleted files are counted apart, at
/// <c>Review:Policy:SizeCountDeletedFiles</c>'s weight (<c>none</c> by default, <c>full</c> or <c>weighted:&lt;0..1&gt;</c>, per repo too),
/// and the size text and the large-PR gate reason say what they counted.
/// </summary>
[Category("Unit")]
public class ReviewSizeDeletedFilesTests
{
    /// <summary>
    /// The issue's PR, scaled: 198 retired files deleted outright (150 lines each, 29700 lines), a rewritten README and agent file and
    /// one CI setting (232 lines).
    /// </summary>
    private static IReadOnlyList<CodeHostChangedFile> RemovalFiles()
    {
        var files = new List<CodeHostChangedFile>
        {
            new("README.md", CodeHostFileStatus.Modified, 150, 50),
            new("AGENTS.md", CodeHostFileStatus.Modified, 20, 10),
            new(".github/workflows/ci.yml", CodeHostFileStatus.Modified, 1, 1),
        };
        for (var i = 0; i < 198; i++)
            files.Add(new($"src/Retired{i / 20}/Service{i:000}.cs", CodeHostFileStatus.Deleted, 0, 150));
        return files;
    }

    private static ReviewPolicySettings Bind(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build()
            .GetSection(ReviewPolicySettings.SectionName).Get<ReviewPolicySettings>() ?? new();

    [Test]
    public void A_removal_PR_is_sized_by_what_it_adds_and_changes_and_passes_the_large_PR_gate_by_default()
    {
        var policy = new ReviewPolicySettings();
        var size = ReviewSize.Measure(RemovalFiles(), policy, null);

        (size.DeletedFiles, size.DeletedLines, size.DeletedCountedLines).ShouldBe((198, 29700, 0));
        size.CountedLines.ShouldBe(232, "the README, agent file and CI setting; the deleted files count for nothing under the default none");
        size.TotalLines.ShouldBe(29932);
        (size.Bucket, size.TotalBucket).ShouldBe(("M", "XL"));
        size.Describe().ShouldBe("size M (232 counted lines; 29932 total, XL; 29700 lines in 198 deleted files not counted)");
        ReviewIntake.Summary(RemovalFiles(), size: size).Split('\n')[0]
            .ShouldBe("201 files, +171 -29761, size M (232 counted lines; 29932 total, XL; 29700 lines in 198 deleted files not counted)");
        ReviewDecideSteps.LargeSizeReason(RemovalFiles(), policy, null).ShouldBeNull("removal size on its own does not need a person");
        ReviewIntake.SizeBucket(232).ShouldBe(size.Bucket);
    }

    [Test]
    public void Intake_stores_the_deleted_files_beside_the_counted_size_and_the_subject_gets_the_counted_lines()
    {
        var pr = new CodeHostPullRequest(338, "Retire services", null, "dana", null, "main", new string('a', 40), "retire", new string('b', 40),
            null, CodeHostPullRequestState.Open, false);
        var subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "owner/app" };
        var node = new ReviewNodeExecution { NodeId = ReviewIntake.NodeId, Iteration = 1, Sequence = 1 };

        ReviewIntake.Apply(subject, new ReviewIteration { Iteration = 1 }, node, new IntakeSnapshot(pr, RemovalFiles()), DateTime.UtcNow);

        subject.ChangedLines.ShouldBe(232, "the review queue's size: filter reads the counted lines");
        node.Summary!.Split('\n')[0].ShouldBe("201 files, +171 -29761, size M (232 counted lines; 29932 total, XL; 29700 lines in 198 deleted files "
            + "not counted), base aaaaaaa, head bbbbbbb");
        var stored = ReviewIntake.Size([node]);
        stored.ShouldNotBeNull();
        (stored.DeletedFiles, stored.DeletedLines, stored.DeletedWeight, stored.Bucket).ShouldBe((198, 29700, 0d, "M"));
        stored.DeletedNote().ShouldBe("29700 lines in 198 deleted files not counted");
    }

    [Test]
    public void Full_counts_deleted_files_as_before_and_weighted_counts_that_share_of_their_lines()
    {
        var full = new ReviewPolicySettings { SizeCountDeletedFiles = "full" };
        var counted = ReviewSize.Measure(RemovalFiles(), full, null);
        (counted.CountedLines, counted.Bucket, counted.DeletedNote()).ShouldBe((29932, "XL", (string?)null));
        counted.Describe().ShouldBe("size XL", "every line counting is the pre-#338 size text");
        ReviewDecideSteps.LargeSizeReason(RemovalFiles(), full, null).ShouldBe("the PR is large (size XL, LargeSizes)");

        var tenth = new ReviewPolicySettings { SizeCountDeletedFiles = "weighted:0.1" };
        var weighted = ReviewSize.Measure(RemovalFiles(), tenth, null);
        (weighted.CountedLines, weighted.DeletedCountedLines, weighted.Bucket).ShouldBe((3202, 2970, "XL"));
        ReviewDecideSteps.LargeSizeReason(RemovalFiles(), tenth, null)
            .ShouldBe("the PR is large (size XL, 3202 counted of 29932 changed lines; 29700 lines in 198 deleted files counted at 0.1: 2970 lines, LargeSizes)");

        var hundredth = ReviewSize.Measure(RemovalFiles(), new ReviewPolicySettings { SizeCountDeletedFiles = "WEIGHTED: 0.01" }, null);
        (hundredth.CountedLines, hundredth.Bucket).ShouldBe((529, "L"), "the weight is case-insensitive and 297 deleted lines count");
        hundredth.Describe().ShouldBe("size L (529 counted lines; 29932 total, XL; 29700 lines in 198 deleted files counted at 0.01: 297 lines)");
    }

    [Test]
    public void Lines_a_modified_file_loses_still_count_and_a_deleted_snapshot_stays_excluded_by_class()
    {
        IReadOnlyList<CodeHostChangedFile> files =
        [
            new("src/Lease.cs", CodeHostFileStatus.Modified, 10, 400),
            new("src/Old.cs", CodeHostFileStatus.Deleted, 0, 80),
            new("tests/Lease.Tests/Snapshots/Case1.verified.txt", CodeHostFileStatus.Deleted, 0, 300),
        ];

        var size = ReviewSize.Measure(files, new ReviewPolicySettings(), null);

        size.CountedLines.ShouldBe(410, "a rewrite that removes lines is a change, not a deletion");
        (size.DeletedFiles, size.DeletedLines).ShouldBe((1, 80));
        size.Excluded.ShouldBe([new ReviewSizeExclusion("snapshot/fixture", 1, 300)]);
        size.Describe().ShouldBe("size L (410 counted lines; 790 total, L, incl. 1 snapshot/fixture file; 80 lines in 1 deleted file not counted)");
    }

    [Test]
    public void A_repo_sets_its_own_weight_and_others_keep_the_instance_value()
    {
        var policy = Bind(new()
        {
            ["Review:Policy:SizeCountDeletedFiles"] = "full",
            ["Review:Policy:Repos:owner/retire:SizeCountDeletedFiles"] = "none",
        });

        policy.ForRepo("owner/retire").Policy.SizeCountDeletedFiles.ShouldBe("none");
        policy.ForRepo("owner/app").Policy.SizeCountDeletedFiles.ShouldBe("full");
        ReviewDecideSteps.LargeSizeReason(RemovalFiles(), policy.ForRepo("owner/retire").Policy, null).ShouldBeNull();
        ReviewDecideSteps.LargeSizeReason(RemovalFiles(), policy.ForRepo("owner/app").Policy, null).ShouldNotBeNull();
        new ReviewPolicySettings().ForRepo("owner/app").Policy.SizeCountDeletedFiles.ShouldBeNull("unset reads as the default, none");
    }

    [Test]
    public void The_validator_refuses_an_unusable_weight_naming_the_key()
    {
        var options = new ReviewPolicySettings
        {
            SizeCountDeletedFiles = "weighted:1.5",
            Repos = new(StringComparer.OrdinalIgnoreCase)
            {
                ["owner/app"] = new() { SizeCountDeletedFiles = "half" },
                ["owner/x"] = new() { SizeCountDeletedFiles = "weighted:" },
                ["owner/fine"] = new() { SizeCountDeletedFiles = "Weighted:0" },
            },
        };

        ReviewPolicySettingsValidator.Problems(options).ShouldBe([
            "Review:Policy:SizeCountDeletedFiles ('weighted:1.5') must be full, none or weighted:<0..1> (for example weighted:0.1).",
            "Review:Policy:Repos:owner/app:SizeCountDeletedFiles ('half') must be full, none or weighted:<0..1> (for example weighted:0.1).",
            "Review:Policy:Repos:owner/x:SizeCountDeletedFiles ('weighted:') must be full, none or weighted:<0..1> (for example weighted:0.1).",
        ]);
        foreach (var value in new[] { "full", "none", "NONE", "weighted:0", "weighted:1", "weighted:0.25" })
            ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings { SizeCountDeletedFiles = value }).ShouldBeEmpty(value);
    }

    [Test]
    public void Lowering_the_weight_in_a_layer_is_a_gate_change_and_raising_it_is_not()
    {
        static JsonObject Tree(string? value) => ReviewPolicyLayering.Tree(new ReviewPolicySettings { SizeCountDeletedFiles = value });

        ReviewPolicyLayering.Loosened(Tree("full"), Tree("weighted:0.1"))
            .ShouldHaveSingleItem().ShouldStartWith("lowering the gate sizeCountDeletedFiles (");
        ReviewPolicyLayering.Loosened(Tree("weighted:0.5"), Tree(null)).ShouldHaveSingleItem("unset is none, the lowest weight");
        ReviewPolicyLayering.Loosened(Tree(null), Tree("full")).ShouldBeEmpty("counting more is stricter");
        ReviewPolicyLayering.Loosened(Tree("none"), Tree(null)).ShouldBeEmpty("unset and none weigh the same");
    }
}
