using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #331: snapshot, fixture and generated files (the summarised classes) stay one count line in the reviewer packs when the whole
/// diff fits the budget too, so raising <c>PackDiffTokenBudget</c> does not put every snapshot whole into every group's prefix.
/// <c>Review:Files:Classes:&lt;class&gt;:InPack: whole</c> keeps the old behaviour for a class.
/// </summary>
[Category("Unit")]
public sealed class ReviewPackSummarisedClassTests
{
    private const int LargeBudget = 600_000;

    private static string Section(string path, int bodyChars) =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -1 +1 @@\n+{new string('x', bodyChars)}\n";

    private static readonly (string Path, string Section)[] Change =
    [
        ("src/Lease.cs", Section("src/Lease.cs", 500)),
        ("tests/LeaseTests.cs", Section("tests/LeaseTests.cs", 300)),
        ("tests/__snapshots__/lease.snap", Section("tests/__snapshots__/lease.snap", 4_000)),
        ("tests/fixtures/orders.json", Section("tests/fixtures/orders.json", 3_000)),
    ];

    private static ReviewPackDiff Build((string Path, string Section)[] files, ReviewFileSettings? settings = null, int budget = LargeBudget) =>
        ReviewPackDiff.Build(files.Select(f => f.Path).ToList(), files.ToDictionary(f => f.Path, f => f.Section), budget,
            settings is null ? null : new ReviewFileClassifier(settings));

    private static ReviewPackDiffState State(ReviewPackDiff diff, string path) => diff.Files.Single(f => f.Path == path).State;

    private static string Text(ReviewPackDiff diff) => string.Concat(diff.Parts.Select(p => p.Text));

    [Test]
    public void C331_snapshots_and_fixtures_stay_one_count_line_when_the_whole_diff_fits()
    {
        var diff = Build(Change);

        (State(diff, "src/Lease.cs"), State(diff, "tests/LeaseTests.cs")).ShouldBe((ReviewPackDiffState.Full, ReviewPackDiffState.Full));
        State(diff, "tests/__snapshots__/lease.snap").ShouldBe(ReviewPackDiffState.Summarised);
        State(diff, "tests/fixtures/orders.json").ShouldBe(ReviewPackDiffState.Summarised);
        diff.DescribeByClass().ShouldBe("1 of 1 production file, 1 of 1 test file, 0 of 2 snapshot/fixture files (summarised)");
        diff.Ranked.ShouldBeFalse("the files that are shown keep their changed-file order");
        diff.SummarisedWholeChars.ShouldBe(0);
        var text = Text(diff);
        text.ShouldContain("... (2 snapshot/fixture files changed, +2 -0 lines; summarised, not shown; see the changed files list)");
        text.ShouldNotContain(new string('x', 3_000), Case.Sensitive, "no snapshot body is in the pack");
        text.IndexOf("src/Lease.cs", StringComparison.Ordinal).ShouldBeLessThan(text.IndexOf("tests/LeaseTests.cs", StringComparison.Ordinal));
    }

    [Test]
    public void C331_in_pack_whole_sends_a_summarised_class_whole_when_the_diff_fits_and_counts_it_when_it_does_not()
    {
        var settings = new ReviewFileSettings();
        settings.Classes["Snapshot"] = new ReviewFileClassSettings { InPack = "whole" };

        var fits = Build(Change, settings);
        fits.Files.ShouldAllBe(f => f.State == ReviewPackDiffState.Full);
        fits.SummarisedWholeChars.ShouldBe(Change[2].Section.Length + Change[3].Section.Length);
        fits.DescribeByClass().ShouldBe("1 of 1 production file, 1 of 1 test file, 2 of 2 snapshot/fixture files");

        var over = Build(Change, settings, budget: 1_500);
        State(over, "tests/__snapshots__/lease.snap").ShouldBe(ReviewPackDiffState.Summarised, "over the budget a summarised class is counted, as before");
        over.SummarisedWholeChars.ShouldBe(0);
    }

    [Test]
    public void C331_a_change_of_snapshots_alone_is_shown_whole()
    {
        var diff = Build([Change[2], Change[3]]);
        diff.Files.ShouldAllBe(f => f.State == ReviewPackDiffState.Full);
        diff.SummarisedWholeChars.ShouldBe(Change[2].Section.Length + Change[3].Section.Length);
    }

    [Test]
    public void C331_in_pack_is_summary_or_whole_in_one_spelling()
    {
        var settings = new ReviewFileSettings();
        settings.Classes["Snapshot"] = new ReviewFileClassSettings { InPack = "Whole" };
        settings.Classes["Generated"] = new ReviewFileClassSettings { InPack = "summary" };
        ReviewFileClassifier.Problems(settings).ShouldBe(["Review:Files:Classes:Snapshot:InPack must be summary or whole."]);
        var classifier = new ReviewFileClassifier(new ReviewFileSettings());
        (classifier.IsSummarisedInPack(ReviewFileClass.Snapshot),
            classifier.IsSummarisedInPack(ReviewFileClass.Test)).ShouldBe((true, false));
    }
}
