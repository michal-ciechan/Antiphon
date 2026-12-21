using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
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
/// CARD-2523: delta compares against the last head a round actually reviewed (it reached publish, or needs-human-approval after a
/// simple change), not the last head intake pinned. A round still queued at intake when the head moved reviewed nothing, so the
/// next round reviews the whole change instead of the change since that unreviewed head (live: 0 files, approved unreviewed).
/// </summary>
[Category("Unit")]
public class ReviewDeltaReviewedHeadTests
{
    private static readonly string FirstBase = new('a', 40);
    private static readonly string FirstHead = new('b', 40);
    private static readonly string MergedBase = new('c', 40);
    private static readonly string MiddleHead = new('e', 40);
    private static readonly string Head = new('d', 40);
    private const string EditorConfig = ".editorconfig";

    private static readonly string Diff =
        $"diff --git a/{EditorConfig} b/{EditorConfig}\nindex 1111111..2222222 100644\n--- a/{EditorConfig}\n+++ b/{EditorConfig}\n"
        + "@@ -1,1 +1,7 @@\n root = true\n" + string.Concat(Enumerable.Range(1, 6).Select(i => $"+rule{i} = true\n"));

    /// <summary>
    /// The card's run: round 1 stayed queued after intake, the base was merged into the PR (its diff unchanged), and round 2's delta
    /// reviewed 0 files "changed since" round 1's head. Round 1 reviewed nothing, so round 2 reviews the whole change.
    /// </summary>
    [Test]
    public async Task A_round_still_queued_at_intake_when_the_head_moved_is_not_reviewed_so_the_next_round_reviews_the_whole_change()
    {
        using var world = new World();
        var walk = world.Walk(MergedBase, (FirstBase, FirstHead, ["intake"]));

        var scope = await walk.ScopeAsync(CancellationToken.None);

        scope.Description.ShouldBe("full review", "the first-round head was intaken, never reviewed");
        scope.Interdiff.ShouldBeNull();
        scope.Range.ShouldBe(new CodeHostRange(MergedBase, Head));
        scope.Files.Select(f => f.Path).ShouldBe([EditorConfig]);
        scope.Note.ShouldBe("No earlier round reached its review; reviewing the whole change.");
        var delta = await ReviewIntakeSteps.DeltaAsync(walk, walk.Workflow.Node("delta")!, new ReviewNodeExecution(), CancellationToken.None);
        delta.Outcome.ShouldBe("full");
        delta.Summary.ShouldStartWith("1 file, ");
    }

    /// <summary>The control: the same move after a round that published keeps the interdiff, so the fix narrows nothing it should not.</summary>
    [Test]
    public async Task A_round_that_published_is_reviewed_so_the_interdiff_still_leaves_the_unchanged_file_out()
    {
        using var world = new World();
        var walk = world.Walk(MergedBase, (FirstBase, FirstHead, ["intake", "review", "collate", "publish"]));

        var scope = await walk.ScopeAsync(CancellationToken.None);

        scope.Interdiff.ShouldBe(new DeltaInterdiff(FirstBase, FirstHead, 1));
        scope.Files.ShouldBeEmpty("the reviewed round's diff is unchanged");
    }

    /// <summary>A simple change (GitHub #86) reaches needs-human-approval without a model review; its rules explained the change, so it counts.</summary>
    [Test]
    public async Task A_simple_change_round_that_reached_the_approval_check_is_reviewed()
    {
        using var world = new World();
        world.Pr.Ranges[(FirstHead, Head)] = ([new CodeHostChangedFile("src/Lease.cs", CodeHostFileStatus.Modified, 2, 0)], "");
        world.Pr.BaseSha = world.Pr.BaseTip = world.Pr.MergeBase = FirstBase;
        world.Pr.Files = [.. world.Pr.Files, new("src/Lease.cs", CodeHostFileStatus.Modified, 2, 0)];
        var walk = world.Walk(FirstBase, (FirstBase, FirstHead, ["intake", "simple-change", "needs-human-approval"]));

        var scope = await walk.ScopeAsync(CancellationToken.None);

        scope.Range.ShouldBe(new CodeHostRange(FirstBase, Head, FirstHead));
        scope.Description.ShouldBe($"changes since {FirstHead[..7]}");
        scope.Files.Select(f => f.Path).ShouldBe(["src/Lease.cs"]);
    }

    /// <summary>
    /// Round 1 published, round 2 was still queued at intake when the head moved again: round 3 reviews the change since round 1's
    /// head, not since round 2's unreviewed one.
    /// </summary>
    [Test]
    public async Task An_unreviewed_round_between_is_skipped_and_delta_runs_from_the_last_reviewed_head()
    {
        using var world = new World();
        world.Pr.Ranges[(FirstHead, Head)] = ([new CodeHostChangedFile("src/Lease.cs", CodeHostFileStatus.Modified, 2, 0),
            new CodeHostChangedFile("src/Clock.cs", CodeHostFileStatus.Modified, 1, 0)], "");
        world.Pr.Ranges[(MiddleHead, Head)] = ([new CodeHostChangedFile("src/Clock.cs", CodeHostFileStatus.Modified, 1, 0)], "");
        world.Pr.BaseSha = world.Pr.BaseTip = world.Pr.MergeBase = FirstBase;
        world.Pr.Files = [.. world.Pr.Files, new("src/Lease.cs", CodeHostFileStatus.Modified, 2, 0), new("src/Clock.cs", CodeHostFileStatus.Modified, 1, 0)];
        var walk = world.Walk(FirstBase, (FirstBase, FirstHead, ["intake", "review", "publish", "route"]), (FirstBase, MiddleHead, ["intake"]));

        var scope = await walk.ScopeAsync(CancellationToken.None);

        scope.Range.ShouldBe(new CodeHostRange(FirstBase, Head, FirstHead), "round 2's head was never reviewed");
        scope.Files.Select(f => f.Path).ShouldBe(["src/Lease.cs", "src/Clock.cs"]);
    }

    /// <summary>A round whose publish failed (and stopped the run) is not a reviewed round either.</summary>
    [Test]
    public async Task A_round_whose_publish_failed_is_not_reviewed()
    {
        using var world = new World();
        world.Pr.Ranges[(FirstHead, Head)] = ([], "");
        var walk = world.Walk(FirstBase, (FirstBase, FirstHead, ["intake", "review", "!publish"]));

        var scope = await walk.ScopeAsync(CancellationToken.None);

        scope.Description.ShouldBe("full review");
        scope.Files.Select(f => f.Path).ShouldBe([EditorConfig]);
    }

    /// <summary>One PR whose whole diff is one <c>.editorconfig</c> file (+6) at <see cref="Head"/>.</summary>
    private sealed class World : IDisposable
    {
        private readonly ServiceProvider _services;
        public ScriptedCodeHost Host { get; } = new();
        public ScriptedPr Pr { get; }

        public World()
        {
            // No commit statuses: delta posts none, so the walk needs no audit store.
            Host.Capabilities = Host.Capabilities with { SupportsCommitStatuses = false };
            Pr = Host.Open(1, "Add editorconfig", "dana", MergedBase, Head,
                [new CodeHostChangedFile(EditorConfig, CodeHostFileStatus.Modified, 6, 0)], Diff);
            Pr.Ranges[(FirstBase, FirstHead)] = ([], Diff);
            var hosts = new ReviewCodeHostSettings();
            hosts.ApplyDefaults();
            _services = new ServiceCollection()
                .AddSingleton(Options.Create(new ReviewPolicySettings()))
                .AddSingleton(new CodeHostRouter([Host], Options.Create(hosts)))
                .BuildServiceProvider();
        }

        /// <summary>
        /// A walk on the iteration after <paramref name="earlier"/>, at <paramref name="baseSha"/> and <see cref="Head"/>. Each earlier
        /// iteration lists the top-level nodes it ran, succeeded unless prefixed with <c>!</c> (failed).
        /// </summary>
        public ReviewWalk Walk(string baseSha, params (string Base, string Head, string[] Nodes)[] earlier)
        {
            var iterations = earlier.Select((e, i) => new ReviewIteration { Iteration = i + 1, Round = i + 1, Trigger = i == 0 ? "opened" : "push", BaseSha = e.Base, HeadSha = e.Head })
                .ToList();
            var current = new ReviewIteration { Iteration = earlier.Length + 1, Round = earlier.Length + 1, Trigger = "push", BaseSha = baseSha, HeadSha = Head };
            iterations.Add(current);
            var sequence = 0;
            var nodes = earlier.SelectMany((e, i) => e.Nodes.Select(id => new ReviewNodeExecution
            {
                Id = Guid.NewGuid(), Iteration = i + 1, Sequence = ++sequence, NodeId = id.TrimStart('!'),
                Status = id.StartsWith('!') ? ReviewNodeStatus.Failed : ReviewNodeStatus.Succeeded,
            })).ToList();
            var run = new ReviewRun
            {
                Id = Guid.NewGuid(), Round = current.Round,
                Iterations = iterations,
                Nodes = nodes,
                Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 1, BaseSha = baseSha, HeadSha = Head },
            };
            return new ReviewWalk(_services, null!, null!, run, current, ReviewWorkflowYaml.LoadDefault(), TimeProvider.System);
        }

        public void Dispose() => _services.Dispose();
    }
}
