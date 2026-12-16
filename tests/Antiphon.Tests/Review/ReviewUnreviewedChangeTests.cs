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
/// GitHub #291: the bot never approves a change no reviewer (other than a shadow one) saw, in this round or in an earlier round the
/// delta leans on; and a round still queued when the head moved does not advance the round counter.
/// </summary>
[Category("Unit")]
public class ReviewUnreviewedChangeTests
{
    private static readonly string FirstBase = new('a', 40);
    private static readonly string FirstHead = new('b', 40);
    private static readonly string MergedBase = new('c', 40);
    private static readonly string Head = new('d', 40);
    private const string EditorConfig = ".editorconfig";

    private static readonly string Diff =
        $"diff --git a/{EditorConfig} b/{EditorConfig}\nindex 1111111..2222222 100644\n--- a/{EditorConfig}\n+++ b/{EditorConfig}\n"
        + "@@ -1,1 +1,7 @@\n root = true\n" + string.Concat(Enumerable.Range(1, 6).Select(i => $"+rule{i} = true\n"));

    /// <summary>
    /// The issue's run: round 1 only intook its head, the base was merged in, and round 2 selected one shadow check. Nobody but the
    /// shadow reviewer saw the change, so a person decides, and the reason says so.
    /// </summary>
    [Test]
    public async Task GH291_a_round_reviewed_only_by_a_shadow_group_is_unreviewed()
    {
        using var world = new World();
        var walk = world.Walk(MergedBase, [Node("intake")], [Groups(shadow: true), Node("collate")]);

        var reason = await ReviewCoverage.UnreviewedAsync(walk, CancellationToken.None);

        reason.ShouldBe("no reviewer that is not a shadow one reviewed the change at ddddddd");
    }

    [Test]
    public async Task GH291_a_non_shadow_group_whose_findings_were_collated_covers_the_change_and_one_never_collated_does_not()
    {
        using var world = new World();
        (await ReviewCoverage.UnreviewedAsync(world.Walk(MergedBase, [Node("intake")], [Groups(shadow: false), Node("collate")]),
            CancellationToken.None)).ShouldBeNull();
        (await ReviewCoverage.UnreviewedAsync(world.Walk(MergedBase, [Node("intake")], [Groups(shadow: false), Node("!collate")]),
            CancellationToken.None)).ShouldNotBeNull("a failed collate reviewed nothing");
        (await ReviewCoverage.UnreviewedAsync(world.Walk(MergedBase, [Node("intake")], [Groups(shadow: false)]),
            CancellationToken.None)).ShouldNotBeNull("the groups were never collated");
    }

    /// <summary>Simple-change rules that explained the whole change (GitHub #86) cover it without a model review.</summary>
    [Test]
    public async Task GH291_a_change_the_simple_change_rules_explained_is_covered()
    {
        using var world = new World();
        var simple = new ReviewNodeExecution { NodeId = "simple-change", Status = ReviewNodeStatus.Succeeded,
            OutputJson = """{"simple":true,"policySource":"repo","ruleIds":["editorconfig"],"files":[]}""" };

        (await ReviewCoverage.UnreviewedAsync(world.Walk(MergedBase, [Node("intake")], [simple]), CancellationToken.None)).ShouldBeNull();
    }

    /// <summary>
    /// A base merge leaves the PR's diff unchanged: delta's interdiff has 0 files and reviews nothing itself, so the change leans on
    /// round 1, which a non-shadow reviewer reviewed. Had round 1 been reviewed by a shadow group only, it would not be covered.
    /// </summary>
    [Test]
    public async Task GH291_a_zero_file_delta_leans_on_the_round_it_is_relative_to()
    {
        using var world = new World();
        ReviewNodeExecution[] Reviewed(bool shadow) => [Node("intake"), Delta(files: 1), Groups(shadow), Node("collate"), Node("publish")];

        var covered = world.Walk(MergedBase, Reviewed(shadow: false), [Groups(shadow: true), Node("collate")]);
        (await covered.ScopeAsync(CancellationToken.None)).Files.ShouldBeEmpty("the interdiff of an unchanged diff");
        (await ReviewCoverage.UnreviewedAsync(covered, CancellationToken.None)).ShouldBeNull();

        var shadowOnly = world.Walk(MergedBase, Reviewed(shadow: true), []);
        (await ReviewCoverage.UnreviewedAsync(shadowOnly, CancellationToken.None)).ShouldBe(
            "no reviewer that is not a shadow one reviewed the change at ddddddd (iteration 1, which this round's delta leans on, was not reviewed either)");
    }

    /// <summary>Delta records its file count so a later round can tell an empty delta from one that predates the count.</summary>
    [Test]
    public async Task GH291_delta_records_its_file_count()
    {
        using var world = new World();
        var walk = world.Walk(MergedBase, [Node("intake")], []);

        var delta = await ReviewIntakeSteps.DeltaAsync(walk, walk.Workflow.Node("delta")!, new ReviewNodeExecution(), CancellationToken.None);

        ReviewWalk.ToJson(delta.Output!).ShouldContain("\"files\":1");
    }

    /// <summary>A workflow without a grouping step reviews with no model by design; the guard does not apply to it.</summary>
    [Test]
    public async Task GH291_a_workflow_with_no_grouping_step_is_not_checked()
    {
        using var world = new World();
        var workflow = ReviewWorkflowYaml.LoadDefault();
        workflow = workflow with { Nodes = workflow.Nodes.Where(n => n.Run != "GroupChecks").ToList() };
        var walk = world.Walk(MergedBase, [Node("intake")], [], workflow);

        ReviewCoverage.Applies(walk).ShouldBeFalse();
        (await ReviewCoverage.UnreviewedAsync(walk, CancellationToken.None)).ShouldBeNull();
    }

    /// <summary>A round that only intook its head never started, so the next head is reviewed as the same round, and says so.</summary>
    [Test]
    public void GH291_a_round_that_never_started_keeps_its_number()
    {
        var run = new ReviewRun
        {
            Round = 1,
            Iterations = [new ReviewIteration { Iteration = 1, Round = 1 }],
            Nodes = [new ReviewNodeExecution { NodeId = ReviewIntake.NodeId, Iteration = 1, Status = ReviewNodeStatus.Succeeded }],
        };

        ReviewRounds.Started(run, 1).ShouldBeFalse();
        ReviewRounds.Next(run, advance: true).ShouldBe((1, "round 1 was still queued and reviewed nothing, so this head is reviewed as round 1"));
        ReviewRounds.Next(run, advance: false).ShouldBe((1, null));

        run.Nodes.Add(new ReviewNodeExecution { NodeId = "delta", Iteration = 1, Status = ReviewNodeStatus.Pending });
        ReviewRounds.Started(run, 1).ShouldBeFalse("a pending node has not run");
        run.Nodes.Add(new ReviewNodeExecution { NodeId = "delta", Iteration = 1, Status = ReviewNodeStatus.Running });
        ReviewRounds.Next(run, advance: true).ShouldBe((2, null));
    }

    /// <summary>
    /// rc 691dca88 group 129: a round whose intake failed is not still queued. It ran and failed, so a push after it is the next
    /// round (GH-62 S4 applies the next round's workflow revision then), even though no step after intake ran.
    /// </summary>
    [Test]
    public void GH291_a_round_whose_intake_failed_started()
    {
        var run = new ReviewRun
        {
            Round = 1,
            Iterations = [new ReviewIteration { Iteration = 1, Round = 1 }, new ReviewIteration { Iteration = 2, Round = 1 }],
            Nodes =
            [
                new ReviewNodeExecution { NodeId = ReviewIntake.NodeId, Iteration = 1, Status = ReviewNodeStatus.Failed },
                new ReviewNodeExecution { NodeId = ReviewIntake.NodeId, Iteration = 2, Status = ReviewNodeStatus.Pending },
            ],
        };

        ReviewRounds.Started(run, 1).ShouldBeTrue("a failed intake ran");
        ReviewRounds.Next(run, advance: true).ShouldBe((2, null));
    }

    private static int _sequence;

    private static ReviewNodeExecution Node(string id) => new()
    {
        NodeId = id.TrimStart('!'), Status = id.StartsWith('!') ? ReviewNodeStatus.Failed : ReviewNodeStatus.Succeeded,
    };

    private static ReviewNodeExecution Groups(bool shadow) => new()
    {
        NodeId = "group", Status = ReviewNodeStatus.Succeeded,
        OutputJson = ReviewWalk.ToJson(new GroupOutput([new ReviewGroup("correctness", ["C-1"], false, "standard", 100) { Shadow = shadow }])),
    };

    private static ReviewNodeExecution Delta(int files) => new()
    {
        NodeId = "delta", Status = ReviewNodeStatus.Succeeded,
        OutputJson = ReviewWalk.ToJson(new Dictionary<string, object?> { ["range"] = new CodeHostRange(FirstBase, FirstHead), ["files"] = files }),
    };

    /// <summary>One PR whose whole diff is one <c>.editorconfig</c> file (+6) at <see cref="Head"/>, as in ReviewDeltaReviewedHeadTests.</summary>
    private sealed class World : IDisposable
    {
        private readonly ServiceProvider _services;
        private readonly ScriptedCodeHost _host = new();

        public World()
        {
            _host.Capabilities = _host.Capabilities with { SupportsCommitStatuses = false };
            var pr = _host.Open(1, "Add editorconfig", "dana", MergedBase, Head,
                [new CodeHostChangedFile(EditorConfig, CodeHostFileStatus.Modified, 6, 0)], Diff);
            pr.Ranges[(FirstBase, FirstHead)] = ([], Diff);
            var hosts = new ReviewCodeHostSettings();
            hosts.ApplyDefaults();
            _services = new ServiceCollection()
                .AddSingleton(Options.Create(new ReviewPolicySettings()))
                .AddSingleton(new CodeHostRouter([_host], Options.Create(hosts)))
                .BuildServiceProvider();
        }

        /// <summary>Iteration 1 at the first base and head ran <paramref name="first"/>; iteration 2 at <paramref name="baseSha"/> and <see cref="Head"/> ran <paramref name="current"/>.</summary>
        public ReviewWalk Walk(string baseSha, ReviewNodeExecution[] first, ReviewNodeExecution[] current, WorkflowDefinition? workflow = null)
        {
            var now = new ReviewIteration { Iteration = 2, Round = 2, Trigger = "push", BaseSha = baseSha, HeadSha = Head };
            var nodes = first.Select(n => Place(n, 1)).Concat(current.Select(n => Place(n, 2))).ToList();
            var run = new ReviewRun
            {
                Id = Guid.NewGuid(), Round = 2, Nodes = nodes,
                Iterations = [new ReviewIteration { Iteration = 1, Round = 1, Trigger = "opened", BaseSha = FirstBase, HeadSha = FirstHead }, now],
                Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 1, BaseSha = baseSha, HeadSha = Head },
            };
            return new ReviewWalk(_services, null!, null!, run, now, workflow ?? ReviewWorkflowYaml.LoadDefault(), TimeProvider.System);
        }

        private static ReviewNodeExecution Place(ReviewNodeExecution node, int iteration) => new()
        {
            Id = Guid.NewGuid(), NodeId = node.NodeId, Status = node.Status, OutputJson = node.OutputJson, Iteration = iteration,
            Sequence = Interlocked.Increment(ref _sequence),
        };

        public void Dispose() => _services.Dispose();
    }
}
