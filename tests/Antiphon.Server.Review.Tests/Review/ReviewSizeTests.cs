using System.Text;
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
/// GitHub #137: the PR size counts production lines, not snapshots, fixtures and generated files (<c>Review:Policy:SizeExclude</c>);
/// the total is recorded beside it, the large-PR gate reads the counted size, and <c>LargeSizes: ["none"]</c> turns the gate off.
/// </summary>
[Category("Unit")]
public class ReviewSizeTests
{
    /// <summary>
    /// The issue's PR: 3 production files (151 lines), 1 new unit test (19 lines) and 218 approval-test snapshots (6 lines each):
    /// +1007 -471, 1478 changed lines.
    /// </summary>
    private static IReadOnlyList<CodeHostChangedFile> IssueFiles()
    {
        var files = new List<CodeHostChangedFile>
        {
            new("src/Lease/LeaseService.cs", CodeHostFileStatus.Modified, 100, 30),
            new("src/Lease/LeaseStore.cs", CodeHostFileStatus.Modified, 15, 5),
            new("src/Lease/LeaseOptions.cs", CodeHostFileStatus.Modified, 1, 0),
            new("tests/Lease.Tests/LeaseServiceTests.cs", CodeHostFileStatus.Added, 19, 0),
        };
        for (var i = 0; i < 218; i++)
            files.Add(new($"tests/Lease.IntegrationTests/Snapshots/Case{i:000}.verified.txt", CodeHostFileStatus.Modified, 4, 2));
        return files;
    }

    private static ReviewPolicySettings Bind(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build()
            .GetSection(ReviewPolicySettings.SectionName).Get<ReviewPolicySettings>() ?? new();

    [Test]
    public void Snapshots_do_not_count_so_the_issue_PR_is_M_counted_and_XL_in_total()
    {
        var size = ReviewSize.Measure(IssueFiles());

        size.CountedFiles.ShouldBe(4);
        size.CountedLines.ShouldBe(170, "151 production lines and the 19-line unit test; tests count by default");
        size.TotalFiles.ShouldBe(222);
        size.TotalLines.ShouldBe(1478);
        size.Bucket.ShouldBe("M");
        size.TotalBucket.ShouldBe("XL");
        size.ExcludedFiles.ShouldBe(218);
        size.Excluded.ShouldBe([new ReviewSizeExclusion("snapshot/fixture", 218, 1308)]);
        size.Describe().ShouldBe("size M (170 counted lines; 1478 total, XL, incl. 218 snapshot/fixture files)");
        ReviewIntake.Summary(IssueFiles(), size: size).Split('\n')[0]
            .ShouldBe("222 files, +1007 -471, size M (170 counted lines; 1478 total, XL, incl. 218 snapshot/fixture files)");
    }

    [Test]
    public void Nothing_excluded_keeps_the_legacy_size_text()
    {
        IReadOnlyList<CodeHostChangedFile> files = [new("src/Lease.cs", CodeHostFileStatus.Modified, 12, 3)];
        var size = ReviewSize.Measure(files);

        size.Describe().ShouldBe("size S");
        ReviewIntake.Summary(files, size: size).ShouldStartWith("1 file, +12 -3, size S");
        // Without a measured size every changed line counts, as before.
        ReviewIntake.Summary(files).ShouldStartWith("1 file, +12 -3, size S");
    }

    [Test]
    public void Generated_files_and_lockfiles_do_not_count_by_default()
    {
        IReadOnlyList<CodeHostChangedFile> files =
        [
            new("src/Lease.cs", CodeHostFileStatus.Modified, 20, 0),
            new("server/Migrations/20261203_Lease.Designer.cs", CodeHostFileStatus.Added, 600, 0),
            new("client/package-lock.json", CodeHostFileStatus.Modified, 300, 200),
            new("tests/__snapshots__/lease.snap", CodeHostFileStatus.Modified, 5, 5),
        ];

        var size = ReviewSize.Measure(files);

        size.CountedLines.ShouldBe(20);
        size.Bucket.ShouldBe("S");
        size.TotalBucket.ShouldBe("XL");
        size.Describe().ShouldBe("size S (20 counted lines; 1130 total, XL, incl. 2 generated and 1 snapshot/fixture files)");
    }

    [Test]
    public void SizeExclude_classes_and_globs_are_configurable_and_none_counts_every_file()
    {
        var files = IssueFiles().Append(new CodeHostChangedFile("src/Api/openapi.json", CodeHostFileStatus.Modified, 40, 10)).ToList();

        var withTests = ReviewSize.Measure(files, new ReviewPolicySettings
        {
            SizeExclude = new() { Classes = ["Snapshot", "generated", "Test"], Globs = ["src/Api/openapi.json"] },
        });
        withTests.CountedLines.ShouldBe(151, "only the production files count");
        withTests.Excluded.Select(e => (e.Label, e.Files)).ShouldBe([("test", 1), ("snapshot/fixture", 218), (ReviewSize.GlobLabel, 1)]);
        withTests.Describe().ShouldBe("size M (151 counted lines; 1528 total, XL, incl. 1 test, 218 snapshot/fixture and 1 glob-excluded files)");

        var none = ReviewSize.Measure(files, new ReviewPolicySettings { SizeExclude = new() { Classes = ["none"] } });
        none.CountedLines.ShouldBe(1528);
        none.Bucket.ShouldBe("XL");
        none.Describe().ShouldBe("size XL");
    }

    [Test]
    public void A_repo_SizeExclude_replaces_the_members_it_sets_and_keeps_the_others()
    {
        var policy = Bind(new()
        {
            ["Review:Policy:SizeExclude:Globs:0"] = "**/*.approved.txt",
            ["Review:Policy:SizeExclude:Classes:0"] = "Generated",
            ["Review:Policy:Repos:owner/app:SizeExclude:Classes:0"] = "Snapshot",
            ["Review:Policy:Repos:owner/app:SizeExclude:Classes:1"] = "Docs",
        });

        var app = policy.ForRepo("owner/app").Policy.SizeExclude!;
        app.Classes.ShouldBe(["Snapshot", "Docs"]);
        app.Globs.ShouldBe(["**/*.approved.txt"], "the repo did not set Globs, so it keeps the instance globs");
        ReviewSize.ExcludedClasses(app).OrderBy(c => c).ShouldBe([ReviewFileClass.Docs, ReviewFileClass.Snapshot]);

        policy.ForRepo("owner/other").Policy.SizeExclude!.Classes.ShouldBe(["Generated"]);
        ReviewSize.ExcludedClasses(null).OrderBy(c => c).ShouldBe([ReviewFileClass.Snapshot, ReviewFileClass.Generated]);
    }

    /// <summary>GitHub #280: intake keeps the PR's labels, draft flag and counted lines on the subject for the review list query.</summary>
    [Test]
    public void Intake_keeps_the_labels_draft_flag_and_counted_size_on_the_subject()
    {
        var pr = new CodeHostPullRequest(7, "Lease fix", null, "dana", null, "main", new string('a', 40), "fix", new string('b', 40), null,
            CodeHostPullRequestState.Open, true, Labels: ["needs-review", " ", "Needs-Review", "lease"]);
        var subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "owner/app" };

        ReviewIntake.Apply(subject, new ReviewIteration { Iteration = 1 }, new ReviewNodeExecution { NodeId = ReviewIntake.NodeId, Iteration = 1, Sequence = 1 },
            new IntakeSnapshot(pr, IssueFiles()), DateTime.UtcNow);

        subject.Labels.ShouldBe(["needs-review", "lease"]);
        subject.IsDraft.ShouldBeTrue();
        subject.ChangedLines.ShouldBe(170);
        var dto = ReviewService.ToDto(subject);
        dto.Labels.ShouldBe(["needs-review", "lease"]);
        dto.IsDraft.ShouldBeTrue();
        dto.Size.ShouldBe("M");
    }

    [Test]
    public void Intake_records_the_counted_size_and_the_total_in_its_summary_and_output()
    {
        var files = IssueFiles();
        var pr = new CodeHostPullRequest(7, "Lease fix", null, "dana", null, "main", new string('a', 40), "fix", new string('b', 40), null,
            CodeHostPullRequestState.Open, false);
        var snapshot = new IntakeSnapshot(pr, files);
        var subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "owner/app" };
        var iteration = new ReviewIteration { Iteration = 1 };
        var node = new ReviewNodeExecution { NodeId = ReviewIntake.NodeId, Iteration = 1, Sequence = 1 };

        snapshot.SizeBucket.ShouldBe("M");
        ReviewIntake.Apply(subject, iteration, node, snapshot, DateTime.UtcNow);

        node.Summary!.Split('\n')[0].ShouldBe(
            "222 files, +1007 -471, size M (170 counted lines; 1478 total, XL, incl. 218 snapshot/fixture files), base aaaaaaa, head bbbbbbb");
        node.OutputJson.ShouldNotBeNull("the size is recorded even when no owners were resolved");
        var stored = ReviewIntake.Size([node]);
        stored.ShouldNotBeNull();
        stored.CountedLines.ShouldBe(170);
        stored.TotalLines.ShouldBe(1478);
        stored.Bucket.ShouldBe("M");
        stored.TotalBucket.ShouldBe("XL");
        stored.Excluded.ShouldBe([new ReviewSizeExclusion("snapshot/fixture", 218, 1308)]);
        ReviewIntake.OwnersSource([node]).ShouldBeNull("no owners were resolved");
    }

    [Test]
    public void The_large_PR_gate_reads_the_counted_size()
    {
        var policy = new ReviewPolicySettings();
        ReviewDecideSteps.LargeSizeReason(IssueFiles(), policy, null).ShouldBeNull("170 counted lines is M, which is not large by default");

        var production = Enumerable.Range(0, 3).Select(i => new CodeHostChangedFile($"src/Big{i}.cs", CodeHostFileStatus.Modified, 300, 100)).ToList();
        ReviewDecideSteps.LargeSizeReason(production, policy, null).ShouldBe("the PR is large (size XL, LargeSizes)");

        var mixed = production.Concat(IssueFiles()).ToList();
        ReviewDecideSteps.LargeSizeReason(mixed, policy, null)
            .ShouldBe("the PR is large (size XL, 1370 counted of 2678 changed lines, LargeSizes)");

        var countEverything = new ReviewPolicySettings { SizeExclude = new() { Classes = ["none"] } };
        ReviewDecideSteps.LargeSizeReason(IssueFiles(), countEverything, null).ShouldBe("the PR is large (size XL, LargeSizes)");
    }

    [Test]
    public void LargeSizes_none_turns_the_size_gate_off_for_a_repo_and_an_empty_list_cannot()
    {
        var policy = Bind(new()
        {
            ["Review:Policy:Repos:owner/deployments:LargeSizes:0"] = "none",
        });
        var deployments = policy.ForRepo("owner/deployments").Policy;
        deployments.EffectiveLargeSizes.ShouldBeEmpty();
        var production = Enumerable.Range(0, 3).Select(i => new CodeHostChangedFile($"src/Big{i}.cs", CodeHostFileStatus.Modified, 300, 100)).ToList();
        ReviewDecideSteps.LargeSizeReason(production, deployments, null).ShouldBeNull("a genuinely XL production change passes in this repo");
        ReviewDecideSteps.LargeSizeReason(production, policy.ForRepo("owner/app").Policy, null).ShouldNotBeNull("other repos keep the gate");

        const string json = """{ "Review": { "Policy": { "Repos": { "owner/deployments": { "LargeSizes": [] } } } } }""";
        var empty = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build()
            .GetSection(ReviewPolicySettings.SectionName).Get<ReviewPolicySettings>() ?? new();
        empty.ForRepo("owner/deployments").Policy.EffectiveLargeSizes.ShouldBe(["L", "XL"],
            "configuration binds [] as unset, which is why the no-gate value is [\"none\"]");
    }

    [Test]
    public void The_validator_refuses_unusable_size_settings_naming_each_key()
    {
        var options = new ReviewPolicySettings
        {
            LargeSizes = ["none", "XL"],
            SizeExclude = new() { Classes = ["Snapshots", "Production"], Globs = ["", "src\\Gen.cs", "/abs/*.cs", "a/../b.cs"] },
            Repos = new(StringComparer.OrdinalIgnoreCase)
            {
                ["owner/app"] = new() { LargeSizes = ["none"], SizeExclude = new() { Classes = ["none", "Snapshot"] } },
                ["owner/fine"] = new() { LargeSizes = ["XXL"], SizeExclude = new() { Classes = ["none"], Globs = ["**/*.approved.*"] } },
            },
        };

        ReviewPolicySettingsValidator.Problems(options).ShouldBe([
            "Review:Policy:LargeSizes lists 'none' with size buckets; 'none' must be alone (it turns the size gate off).",
            "Review:Policy:SizeExclude:Classes:0 ('Snapshots') is not a file class; use one of Test, Config, Docs, Snapshot, Generated, or 'none'.",
            "Review:Policy:SizeExclude:Classes:1 is Production; production files always count toward the size.",
            "Review:Policy:SizeExclude:Globs:0 is empty.",
            "Review:Policy:SizeExclude:Globs:1 ('src\\Gen.cs') uses '\\'; globs use '/' separators.",
            "Review:Policy:SizeExclude:Globs:2 ('/abs/*.cs') starts with '/'; globs are relative to the repo root.",
            "Review:Policy:SizeExclude:Globs:3 ('a/../b.cs') has a '..' segment.",
            "Review:Policy:Repos:owner/app:SizeExclude:Classes lists 'none' with other classes; 'none' must be alone (it excludes no class).",
        ]);
        new ReviewPolicySettingsValidator().Validate(null, new ReviewPolicySettings
        {
            LargeSizes = ["none"],
            SizeExclude = new() { Classes = ["Snapshot", "Generated", "Docs"], Globs = ["src/Api/openapi.json"] },
        }).Succeeded.ShouldBeTrue();
    }
}
