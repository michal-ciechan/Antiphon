using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #138: changed files classified as production, test, config, docs, snapshot or fixture, or generated.</summary>
[Category("Unit")]
public class ReviewFileClassifierTests
{
    [Test]
    [Arguments("src/Lease.cs", ReviewFileClass.Production)]
    [Arguments("server/Application/Review/ReviewDiffWindow.cs", ReviewFileClass.Production)]
    [Arguments("server/Latest.cs", ReviewFileClass.Production)]
    [Arguments("server/Contest.cs", ReviewFileClass.Production)]
    [Arguments("Dockerfile", ReviewFileClass.Production)]
    [Arguments("client/src/app.test.tsx", ReviewFileClass.Test)]
    [Arguments("client/src/app.spec.ts", ReviewFileClass.Test)]
    [Arguments("tests/Antiphon.Tests/X.cs", ReviewFileClass.Test)]
    [Arguments("src/Foo.Tests/Bar.cs", ReviewFileClass.Test)]
    [Arguments("server/LeaseTests.cs", ReviewFileClass.Test)]
    [Arguments("pkg/thing_test.go", ReviewFileClass.Test)]
    [Arguments("tests/Antiphon.Tests/appsettings.json", ReviewFileClass.Test)]
    [Arguments("tests/Integration/Approvals/Lease.Renews.verified.txt", ReviewFileClass.Snapshot)]
    [Arguments("tests/Lease.received.json", ReviewFileClass.Snapshot)]
    [Arguments("client/src/__snapshots__/app.test.tsx.snap", ReviewFileClass.Snapshot)]
    [Arguments("tests/fixtures/pr.json", ReviewFileClass.Snapshot)]
    [Arguments("pkg/testdata/input.txt", ReviewFileClass.Snapshot)]
    [Arguments("server/Migrations/20261130_Init.Designer.cs", ReviewFileClass.Generated)]
    [Arguments("server/Migrations/AppDbContextModelSnapshot.cs", ReviewFileClass.Generated)]
    [Arguments("src/Api.g.cs", ReviewFileClass.Generated)]
    [Arguments("src/Forms/Main.Designer.cs", ReviewFileClass.Generated)]
    [Arguments("client/package-lock.json", ReviewFileClass.Generated)]
    [Arguments("Cargo.lock", ReviewFileClass.Generated)]
    [Arguments("client/dist/app.js", ReviewFileClass.Generated)]
    [Arguments("docs/readme.md", ReviewFileClass.Docs)]
    [Arguments("README.md", ReviewFileClass.Docs)]
    [Arguments("tests/README.md", ReviewFileClass.Docs)]
    [Arguments("docs/diagrams/flow.svg", ReviewFileClass.Docs)]
    [Arguments("appsettings.json", ReviewFileClass.Config)]
    [Arguments("server/appsettings.Development.json", ReviewFileClass.Config)]
    [Arguments(".github/workflows/ci.yml", ReviewFileClass.Config)]
    [Arguments("server/Antiphon.Server.csproj", ReviewFileClass.Config)]
    [Arguments("src\\Windows\\Path.cs", ReviewFileClass.Production)]
    [Arguments("tests\\Windows\\PathTests.cs", ReviewFileClass.Test)]
    [Arguments("/docs/leading-slash.md", ReviewFileClass.Docs)]
    [Arguments("", ReviewFileClass.Production)]
    public void The_default_globs_classify_common_paths(string path, ReviewFileClass expected) =>
        ReviewFileClassifier.Default.Classify(path).ShouldBe(expected, path);

    [Test]
    public void Snapshots_and_generated_files_are_summarised_by_default_and_rank_last()
    {
        var classifier = ReviewFileClassifier.Default;
        Enum.GetValues<ReviewFileClass>().Where(classifier.IsSummarised)
            .ShouldBe([ReviewFileClass.Snapshot, ReviewFileClass.Generated], ignoreOrder: true);
        ReviewFileClassifier.Rank(ReviewFileClass.Production).ShouldBe(0);
        ReviewFileClassifier.Rank(ReviewFileClass.Test).ShouldBe(1);
        ReviewFileClassifier.Rank(ReviewFileClass.Config).ShouldBe(2);
        ReviewFileClassifier.Rank(ReviewFileClass.Docs).ShouldBe(2);
        ReviewFileClassifier.Rank(ReviewFileClass.Snapshot).ShouldBe(3);
        ReviewFileClassifier.Rank(ReviewFileClass.Generated).ShouldBe(3);
        classifier.GlobsFor(ReviewFileClass.Production).ShouldBeEmpty();
        classifier.GlobsFor(ReviewFileClass.Snapshot).ShouldContain("**/*.verified.*");
    }

    [Test]
    public void Configured_globs_replace_or_extend_the_defaults_and_production_globs_win()
    {
        var classifier = new ReviewFileClassifier(new ReviewFileSettings
        {
            Classes =
            {
                ["snapshot"] = new() { ExtraGlobs = ["**/Approvals/**"], Summarise = false },
                ["Docs"] = new() { Globs = ["handbook/**"] },
                ["Production"] = new() { Globs = ["tests/Shared/Contracts/**"] },
            },
        });

        classifier.Classify("tests/Integration/Approvals/Case001.txt").ShouldBe(ReviewFileClass.Snapshot, "an extra glob");
        classifier.Classify("tests/Lease.verified.txt").ShouldBe(ReviewFileClass.Snapshot, "the defaults are kept");
        classifier.IsSummarised(ReviewFileClass.Snapshot).ShouldBeFalse();
        classifier.IsSummarised(ReviewFileClass.Generated).ShouldBeTrue();
        classifier.Classify("handbook/intro.txt").ShouldBe(ReviewFileClass.Docs);
        classifier.Classify("README.md").ShouldBe(ReviewFileClass.Production, "Docs globs were replaced, and .md is not config");
        classifier.Classify("tests/Shared/Contracts/Lease.cs").ShouldBe(ReviewFileClass.Production, "production globs win");
        classifier.Classify("tests/Shared/LeaseTests.cs").ShouldBe(ReviewFileClass.Test);
    }

    [Test]
    public void Bad_settings_name_their_key()
    {
        ReviewFileClassifier.Problems(new ReviewFileSettings()).ShouldBeEmpty();
        var problems = ReviewFileClassifier.Problems(new ReviewFileSettings
        {
            Classes =
            {
                ["Snapshots"] = new() { Globs = ["**/*.snap"] },
                ["Production"] = new() { Summarise = true },
                ["Test"] = new() { Globs = ["", "tests\\**", "/tests/**", "../tests/**"], ExtraGlobs = ["**/*.it.cs"] },
                ["3"] = new(),
            },
        });

        problems.ShouldBe(
        [
            "Review:Files:Classes:Snapshots is not a file class; use one of Production, Test, Config, Docs, Snapshot, Generated.",
            "Review:Files:Classes:Production:Summarise cannot be true: production files are always shown.",
            "Review:Files:Classes:Test:Globs:0 is empty.",
            "Review:Files:Classes:Test:Globs:1 ('tests\\**') uses '\\'; globs use '/' separators.",
            "Review:Files:Classes:Test:Globs:2 ('/tests/**') starts with '/'; globs are relative to the repo root.",
            "Review:Files:Classes:Test:Globs:3 ('../tests/**') has a '..' segment.",
            "Review:Files:Classes:3 is not a file class; use one of Production, Test, Config, Docs, Snapshot, Generated.",
        ]);
        new ReviewFileSettingsValidator().Validate(null, new ReviewFileSettings
        {
            Classes = { ["Generated"] = new() { Summarise = false, ExtraGlobs = ["**/*.pb.go"] } },
        }).Succeeded.ShouldBeTrue();
        new ReviewFileSettingsValidator().Validate(null, new ReviewFileSettings { Classes = { ["Nope"] = new() } }).Failed.ShouldBeTrue();
    }
}
