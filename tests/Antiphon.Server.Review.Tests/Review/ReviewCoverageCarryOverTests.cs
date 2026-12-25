using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Layers;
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
/// GitHub #389: the #291 coverage guard carries a reviewed round's coverage over a later push that only removes lines, names (and
/// links) the lines an unreviewed push added, and an incremental round that selects no check runs the cheap coverage fallback check
/// instead of asking a person.
/// </summary>
[Category("Unit")]
public class ReviewCoverageCarryOverTests
{
    private static readonly string Base = new('a', 40);
    private static readonly string ReviewedHead = new('b', 40);
    private static readonly string Head = new('d', 40);
    private const string Doc = "docs/guide.md";

    /// <summary>The issue's push: 11 lines deleted from one of the reviewed docs.</summary>
    private static readonly string DeletionDiff = $"diff --git a/{Doc} b/{Doc}\nindex 1111111..2222222 100644\n--- a/{Doc}\n+++ b/{Doc}\n"
        + "@@ -10,11 +9,0 @@\n" + string.Concat(Enumerable.Range(1, 11).Select(i => $"-old line {i}\n"));

    private static readonly string AdditionDiff = $"diff --git a/{Doc} b/{Doc}\nindex 1111111..2222222 100644\n--- a/{Doc}\n+++ b/{Doc}\n"
        + "@@ -10,2 +10,4 @@\n keep\n+new one\n+new two\n keep\n";

    private static readonly CodeHostChangedFile Deleted = new(Doc, CodeHostFileStatus.Modified, 0, 11);
    private static readonly CodeHostChangedFile Added = new(Doc, CodeHostFileStatus.Modified, 2, 0);

    [Test]
    public async Task GH389_a_push_that_only_deletes_lines_keeps_the_reviewed_rounds_coverage()
    {
        using var world = new World(Deleted, DeletionDiff);
        var walk = world.Walk(Unreviewed());

        (await walk.ScopeAsync(CancellationToken.None)).Range.SinceSha.ShouldBe(ReviewedHead, "the push is reviewed incrementally");
        (await ReviewCoverage.GapAsync(walk, CancellationToken.None)).ShouldBeNull();
    }

    [Test]
    public async Task GH389_with_carry_over_off_a_deletion_only_push_must_be_reviewed_itself()
    {
        using var world = new World(Deleted, DeletionDiff, new ReviewCoverageSettings { CarryOver = false });

        (await ReviewCoverage.UnreviewedAsync(world.Walk(Unreviewed()), CancellationToken.None)).ShouldBe(
            "no reviewer that is not a shadow one reviewed the change at ddddddd, which only removed lines since bbbbbbb "
            + "(Review:Policy:Coverage:CarryOver is off)");
    }

    /// <summary>The coverage the deletion leans on must itself be a reviewed round: a shadow-only first round is not.</summary>
    [Test]
    public async Task GH389_a_deletion_only_push_after_a_round_only_a_shadow_group_reviewed_is_not_covered()
    {
        using var world = new World(Deleted, DeletionDiff);

        (await ReviewCoverage.UnreviewedAsync(world.Walk(Unreviewed(), firstShadow: true), CancellationToken.None)).ShouldBe(
            "no reviewer that is not a shadow one reviewed the change at ddddddd (iteration 1, which this round's delta leans on, was not reviewed either)");
    }

    [Test]
    public async Task GH389_an_unreviewed_push_names_and_links_the_lines_it_added()
    {
        using var world = new World(Added, AdditionDiff);

        var gap = (await ReviewCoverage.GapAsync(world.Walk(Unreviewed()), CancellationToken.None)).ShouldNotBeNull();

        gap.Reason.ShouldBe("lines added since bbbbbbb were not reviewed by a reviewer that is not a shadow one (at ddddddd): docs/guide.md lines 11-12");
        var anchor = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Doc)));
        gap.Hunks.ShouldBe(new[] { new ReviewCoverageHunk(Doc, 11, 12, $"https://github.com/acme/widgets/pull/1/files#diff-{anchor}R11") });
    }

    [Test]
    public async Task GH389_a_push_a_non_shadow_reviewer_reviewed_is_covered()
    {
        using var world = new World(Added, AdditionDiff);

        (await ReviewCoverage.GapAsync(world.Walk([Node("intake"), Groups(shadow: false), Node("collate")]), CancellationToken.None)).ShouldBeNull();
    }

    [Test]
    public void GH389_only_deleted_files_and_files_that_lose_lines_remove_only()
    {
        ReviewCoverage.RemovesOnly([Deleted]).ShouldBeTrue();
        ReviewCoverage.RemovesOnly([Deleted, new("old.cs", CodeHostFileStatus.Deleted, 0, 30)]).ShouldBeTrue();
        ReviewCoverage.RemovesOnly([new("logo.png", CodeHostFileStatus.Deleted, 0, 0)]).ShouldBeTrue("a deleted binary file removes content");
        ReviewCoverage.RemovesOnly([]).ShouldBeFalse("no change");
        ReviewCoverage.RemovesOnly([Deleted, Added]).ShouldBeFalse();
        ReviewCoverage.RemovesOnly([new("logo.png", CodeHostFileStatus.Modified, 0, 0)]).ShouldBeFalse("a binary or mode change has no line counts");
        ReviewCoverage.RemovesOnly([new("b.cs", CodeHostFileStatus.Renamed, 0, 3, "a.cs")]).ShouldBeFalse("a rename moves content");
        ReviewCoverage.RemovesOnly([new("empty.txt", CodeHostFileStatus.Added, 0, 0)]).ShouldBeFalse();
        ReviewCoverage.RemovesOnly([new("lib", CodeHostFileStatus.Modified, 0, 1, null, new string('1', 40), new string('2', 40))])
            .ShouldBeFalse("a submodule move points at other code");
    }

    [Test]
    public async Task GH389_delta_records_that_a_push_only_removed_lines()
    {
        using var world = new World(Deleted, DeletionDiff);
        var walk = world.Walk([Node("intake")]);

        var delta = await ReviewIntakeSteps.DeltaAsync(walk, walk.Workflow.Node("delta")!, new ReviewNodeExecution(), CancellationToken.None);

        ReviewWalk.ToJson(delta.Output!).ShouldContain("\"removesOnly\":true");
    }

    [Test]
    public async Task GH389_an_incremental_round_that_selected_no_check_selects_the_coverage_fallback()
    {
        using var world = new World(Added, AdditionDiff);
        var walk = world.Walk([Node("intake")]);
        var scope = await walk.ScopeAsync(CancellationToken.None);
        var records = Records();

        var note = ReviewSelectionSteps.CoverageFallback(walk, scope, Set(), records);

        note.ShouldBe("Coverage fallback: no check was selected for this incremental round, so SEED-0001 reviews it on the cheap tier "
            + "(Review:Policy:Coverage, GitHub #389)");
        var seed = records.Single(r => r.Id == "SEED-0001");
        (seed.Selected, seed.Fallback).ShouldBe((true, true));
        seed.Reason.ShouldEndWith("; coverage fallback: no check was selected for this incremental round (Review:Policy:Coverage:FallbackCheck), "
            + "reviewed on the cheap tier");
        records.Single(r => r.Id == "DOC-1").Selected.ShouldBeFalse();
    }

    [Test]
    public async Task GH389_the_fallback_stays_out_when_a_check_was_selected_the_push_only_removed_lines_or_it_is_off()
    {
        using (var world = new World(Added, AdditionDiff))
        {
            var walk = world.Walk([Node("intake")]);
            var scope = await walk.ScopeAsync(CancellationToken.None);
            var picked = Records();
            picked[1] = picked[1] with { Selected = true };
            ReviewSelectionSteps.CoverageFallback(walk, scope, Set(), picked).ShouldBeNull();
            picked.Single(r => r.Id == "SEED-0001").Selected.ShouldBeFalse();
        }

        using (var world = new World(Deleted, DeletionDiff))
        {
            var walk = world.Walk([Node("intake")]);
            ReviewSelectionSteps.CoverageFallback(walk, await walk.ScopeAsync(CancellationToken.None), Set(), Records()).ShouldBeNull();
        }

        using (var world = new World(Added, AdditionDiff, new ReviewCoverageSettings { FallbackCheck = "none" }))
        {
            var walk = world.Walk([Node("intake")]);
            ReviewSelectionSteps.CoverageFallback(walk, await walk.ScopeAsync(CancellationToken.None), Set(), Records()).ShouldBeNull();
        }

        using (var world = new World(Added, AdditionDiff, new ReviewCoverageSettings { FallbackCheck = "MISSING-1" }))
        {
            var walk = world.Walk([Node("intake")]);
            var records = Records();
            ReviewSelectionSteps.CoverageFallback(walk, await walk.ScopeAsync(CancellationToken.None), Set(), records).ShouldBe(
                "Coverage fallback MISSING-1 is not an active model check of this run, so no reviewer covers this round "
                + "(Review:Policy:Coverage:FallbackCheck)");
            records.ShouldAllBe(r => !r.Selected);
        }
    }

    [Test]
    public void GH389_grouping_runs_the_fallback_check_on_the_fallback_tier()
    {
        using var world = new World(Added, AdditionDiff, new ReviewCoverageSettings { FallbackTier = "standard" });
        var records = Records();
        records[0] = records[0] with { Selected = true, Fallback = true };
        var select = new ReviewNodeExecution
        {
            NodeId = "select", Status = ReviewNodeStatus.Succeeded, OutputJson = ReviewWalk.ToJson(new SelectOutput("seed", [], records)),
        };
        var walk = world.Walk([Node("intake"), select]);
        var models = new ReviewBundleModelResolution(null, new Dictionary<string, ReviewTierAlias>(), new Dictionary<string, int>(),
            new Dictionary<(string Section, string Key), string>(), []);
        var own = new ReviewModelRoute(ReviewModelChoice.TierKind, "deep", ReviewModelRoute.CheckSource);

        var routes = ReviewSelectionSteps.WithCoverageFallback(walk, new Dictionary<string, ReviewModelRoute> { ["SEED-0001"] = own }, models);

        routes["SEED-0001"].ShouldBe(new ReviewModelRoute(ReviewModelChoice.TierKind, "standard", ReviewModelRoute.CoverageSource));
        ReviewSelectionSteps.WithCoverageFallback(world.Walk([Node("intake")]), new Dictionary<string, ReviewModelRoute>(), models)
            .ShouldBeEmpty("no fallback was selected");
    }

    private static ReviewCheck Check(string id, string category) => new(id, id, category, ReviewSeverity.Major, [], "active", false,
        new([], [], [], []), [], [], "", $"seed:{category}/{id}.md");

    private static ReviewCheckSet Set() => new([Check("SEED-0001", "correctness"), Check("DOC-1", "docs")], "seed", []);

    private static List<CheckSelection> Records() =>
    [
        new("SEED-0001", "SEED-0001", "correctness", ReviewSeverity.Major, 0.05, false, "no triggers; applies p=0.05"),
        new("DOC-1", "DOC-1", "docs", ReviewSeverity.Major, 0.1, false, "no triggers; applies p=0.10"),
    ];

    /// <summary>The pushed round reviewed nothing: select picked no check, so grouping made no group.</summary>
    private static ReviewNodeExecution[] Unreviewed() =>
    [
        Node("intake"), Node("delta"),
        new() { NodeId = "group", Status = ReviewNodeStatus.Succeeded, OutputJson = ReviewWalk.ToJson(new GroupOutput([])) },
        Node("collate"),
    ];

    private static int _sequence;

    private static ReviewNodeExecution Node(string id) => new() { NodeId = id, Status = ReviewNodeStatus.Succeeded };

    private static ReviewNodeExecution Groups(bool shadow) => new()
    {
        NodeId = "group", Status = ReviewNodeStatus.Succeeded,
        OutputJson = ReviewWalk.ToJson(new GroupOutput([new ReviewGroup("correctness", ["C-1"], false, "standard", 100) { Shadow = shadow }])),
    };

    /// <summary>
    /// One PR on <see cref="Base"/>: iteration 1 reviewed its first head in full; iteration 2 is the push to <see cref="Head"/>, whose
    /// change since <see cref="ReviewedHead"/> is the one given file and diff.
    /// </summary>
    private sealed class World : IDisposable
    {
        private readonly ServiceProvider _services;
        private readonly ScriptedCodeHost _host = new();

        public World(CodeHostChangedFile pushed, string pushDiff, ReviewCoverageSettings? coverage = null)
        {
            _host.Capabilities = _host.Capabilities with { SupportsCommitStatuses = false };
            var pr = _host.Open(1, "Add docs", "dana", Base, Head, [new CodeHostChangedFile(Doc, CodeHostFileStatus.Added, 120, 0)],
                $"diff --git a/{Doc} b/{Doc}\nnew file mode 100644\n--- /dev/null\n+++ b/{Doc}\n@@ -0,0 +1,1 @@\n+text\n");
            pr.Ranges[(ReviewedHead, Head)] = ([pushed], pushDiff);
            var hosts = new ReviewCodeHostSettings();
            hosts.ApplyDefaults();
            _services = new ServiceCollection()
                .AddSingleton(Options.Create(new ReviewPolicySettings { Coverage = coverage ?? new ReviewCoverageSettings() }))
                .AddSingleton(new CodeHostRouter([_host], Options.Create(hosts)))
                .BuildServiceProvider();
        }

        /// <summary>Iteration 1 at <see cref="ReviewedHead"/> was reviewed (by a shadow group alone with <paramref name="firstShadow"/>); iteration 2 ran <paramref name="current"/>.</summary>
        public ReviewWalk Walk(ReviewNodeExecution[] current, bool firstShadow = false)
        {
            ReviewNodeExecution[] first = [Node("intake"), FullDelta(), Groups(firstShadow), Node("collate"), Node("publish")];
            var now = new ReviewIteration { Iteration = 2, Round = 2, Trigger = "push", BaseSha = Base, HeadSha = Head };
            var nodes = first.Select(n => Place(n, 1)).Concat(current.Select(n => Place(n, 2))).ToList();
            var run = new ReviewRun
            {
                Id = Guid.NewGuid(), Round = 2, Nodes = nodes,
                Iterations = [new ReviewIteration { Iteration = 1, Round = 1, Trigger = "opened", BaseSha = Base, HeadSha = ReviewedHead }, now],
                Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 1, BaseSha = Base, HeadSha = Head },
            };
            return new ReviewWalk(_services, null!, null!, run, now, ReviewWorkflowYaml.LoadDefault(), TimeProvider.System);
        }

        private static ReviewNodeExecution FullDelta() => new()
        {
            NodeId = "delta", Status = ReviewNodeStatus.Succeeded,
            OutputJson = ReviewWalk.ToJson(new Dictionary<string, object?> { ["range"] = new CodeHostRange(Base, ReviewedHead), ["files"] = 1 }),
        };

        private static ReviewNodeExecution Place(ReviewNodeExecution node, int iteration) => new()
        {
            Id = Guid.NewGuid(), NodeId = node.NodeId, Status = node.Status, OutputJson = node.OutputJson, Iteration = iteration,
            Sequence = Interlocked.Increment(ref _sequence),
        };

        public void Dispose() => _services.Dispose();
    }
}
