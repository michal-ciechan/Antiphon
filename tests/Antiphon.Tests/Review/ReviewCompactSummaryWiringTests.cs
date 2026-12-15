using System.Reflection;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2487 review D-2: the compact shape through the real steps, not hand-built facts. <see cref="ReviewGateSummary.FactsAsync"/> reads
/// the tracked findings from a store and fills <c>Compact</c>, <c>OpenSeverities</c> and <c>Cost</c>; <c>BotApprove</c> posts
/// <see cref="ReviewDecideSteps.ApprovalBodyFor"/> to a scripted code host. Dropping any of those wiring points turns a test here red
/// (the Publish step's <c>carriedFindings</c> argument has its witness in <see cref="ReviewEndToEndApiTests"/>). No model call, no database.
/// </summary>
[Category("Unit")]
public class ReviewCompactSummaryWiringTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid RunId = Guid.Parse("00000000-0000-0000-0000-000000002487");
    private const string HeadSha = "cccccccccccccccccccccccccccccccccccccccc";
    private const string BaseSha = "dddddddddddddddddddddddddddddddddddddddd";
    private const int PrNumber = 2487;
    private static readonly string RunUrl = $"https://antiphon.test/reviews/{RunId:D}";

    [Test]
    public async Task Gate_facts_from_the_store_carry_the_compact_flag_the_open_severities_and_the_cost()
    {
        using var world = World(new() { ShowCost = "footer", SummaryShape = "compact" },
            [Tracked("F1", ReviewSeverity.Blocker), Tracked("F2", ReviewSeverity.Nit, ReviewFindingStatus.Fixed)]);

        var facts = await ReviewGateSummary.FactsAsync(world.Walk, ReviewGateKind.ApprovalGate, ["the PR is large"], "@acme/payments",
            CancellationToken.None);

        facts.Compact.ShouldBeTrue("the effective policy asks for the compact shape");
        facts.OpenSeverities.ShouldBe([ReviewSeverity.Blocker], "the severities of the open blocking findings, as OpenKeys names them");
        facts.OpenKeys.ShouldBe(["F1"]);
        facts.Cost.ShouldBe("&#36;0.44", "the run's stored node usage, as ShowCost footer shows it");
        var body = ReviewGateSummary.Render(null, facts, new List<string>());
        body.ShouldStartWith(
            $"<details><summary>❌ <a href=\"{RunUrl}\">Antiphon review</a> · round 2 · blockers · 1 open (1 blocker) · &#36;0.44</summary>\n\n",
            Case.Sensitive);
        ReviewCompactSummaryTests.ShouldBeOneFoldedBlock(body);

        using var off = World(new(), [Tracked("F1", ReviewSeverity.Blocker)]);
        var plain = await ReviewGateSummary.FactsAsync(off.Walk, ReviewGateKind.ApprovalGate, ["the PR is large"], null, CancellationToken.None);
        (plain.Compact, plain.Cost).ShouldBe((false, null), "off, and with ShowCost off, the facts add nothing");
        ReviewGateSummary.Render(null, plain, new List<string>()).ShouldBe(ReviewGateSummary.DefaultBody(plain));
    }

    [Test]
    public async Task Bot_approve_posts_the_compact_approval_body_to_the_code_host()
    {
        using var world = World(new() { ShowCost = "footer", SummaryShape = "compact" }, []);

        var result = await BotApproveAsync(world.Walk);

        result.Summary.ShouldStartWith("Approved ", Case.Sensitive, result.Summary);
        var body = world.Host.Pr(PrNumber).Read(p => p.ApprovalBodies.ShouldHaveSingleItem());
        body.ShouldStartWith(
            $"<details><summary>✅ <a href=\"{RunUrl}\">Antiphon review</a> · round 2 · approved · 0 open · &#36;0.44</summary>\n\n"
            + "Approved by Antiphon: round 2 is clean and no rule needs a human.", Case.Sensitive);
        body.ShouldContain("<details><summary>Cost and cache details</summary>", Case.Sensitive, "the cost details are nested last");
        ReviewCompactSummaryTests.ShouldBeOneFoldedBlock(body);

        using var off = World(new() { ShowCost = "footer" }, []);
        await BotApproveAsync(off.Walk);
        var plain = off.Host.Pr(PrNumber).Read(p => p.ApprovalBodies.ShouldHaveSingleItem());
        plain.ShouldStartWith("Approved by Antiphon: round 2 is clean and no rule needs a human.\n\n<details>\n<summary>Why Antiphon approved: ",
            Case.Sensitive, "off, the body is the plain approval with the default structured rationale");
        plain.ShouldContain("\n\nCost up to approval: &#36;0.44", Case.Sensitive);
    }

    /// <summary>
    /// CARD-2501: an authored approval body's <c>{{human.reasons}}</c> lists the reasons this iteration's needs-human question recorded,
    /// read by the real BotApprove step and posted to the code host.
    /// </summary>
    [Test]
    public async Task Bot_approve_places_the_recorded_human_reasons_in_an_authored_approval_body()
    {
        using var world = World(new(), []);
        world.Walk.Run.Nodes.Add(new()
        {
            Id = Guid.NewGuid(), NodeId = "needs-human-approval", Iteration = 3, Sequence = 5, Status = ReviewNodeStatus.Succeeded, Outcome = "yes",
            OutputJson = ReviewWalk.ToJson(new ApprovalVerdict(true, ["the PR is large (size L, LargeSizes)"], [])),
        });

        await BotApproveAsync(world.Walk, "{{defaultBody}}\n\n{{human.reasons}}\n");

        var body = world.Host.Pr(PrNumber).Read(p => p.ApprovalBodies.ShouldHaveSingleItem());
        body.ShouldStartWith("Approved by Antiphon: round 2 is clean and no rule needs a human.", Case.Sensitive);
        body.ShouldEndWith("\n\n- the PR is large &#40;size L&#44; LargeSizes&#41;\n", Case.Sensitive, body);
        world.Walk.Warnings.ShouldBeEmpty();
    }

    private static async Task<NodeResult> BotApproveAsync(ReviewWalk walk, string? template = null)
    {
        var node = walk.Workflow.Nodes.Single(n => n.Run == "BotApprove");
        if (template is not null)
            node = node with { Params = new Dictionary<string, object?> { [ReviewGateSummary.TemplateField] = template } };
        return await ReviewDecideSteps.BotApproveAsync(walk, node, new ReviewNodeExecution { NodeId = node.Id, Iteration = 3 },
            CancellationToken.None);
    }

    private static ReviewFinding Tracked(string key, ReviewSeverity severity, ReviewFindingStatus status = ReviewFindingStatus.Open) => new()
    {
        Id = Guid.NewGuid(), RunId = RunId, Key = key, Severity = severity, Status = status, FilePath = "src/Lease.cs", LineStart = 3,
        Title = "kept", RoundRaised = 2, Confidence = 0.95, Placement = ReviewPlacementNames.Inline, Posted = true, CreatedAt = Now.UtcDateTime,
    };

    /// <summary>
    /// A round-2 run at iteration 3 on a scripted GitHub PR whose stored node usage totals $0.44, as in
    /// <see cref="ReviewCompactSummaryTests"/>; the store answers the tracked findings and nothing else.
    /// </summary>
    private static WalkWorld World(ReviewPolicySettings policy, List<ReviewFinding> findings)
    {
        var host = new ScriptedCodeHost();
        host.Open(PrNumber, "Lease fix", "dana", BaseSha, HeadSha, [], "");
        var hosts = new ReviewCodeHostSettings();
        hosts.ApplyDefaults();
        var services = new ServiceCollection()
            .AddSingleton(Options.Create(policy))
            .AddSingleton(Options.Create(new ReviewSettings { PublicBaseUrl = "https://antiphon.test" }))
            .AddSingleton(new CodeHostRouter([host], Options.Create(hosts)))
            .BuildServiceProvider();
        var now = Now.UtcDateTime;
        var current = new ReviewIteration { Iteration = 3, Round = 2, StartedAt = now.AddSeconds(-45), BaseSha = BaseSha, HeadSha = HeadSha };
        var run = new ReviewRun
        {
            Id = RunId, Round = 2, StartedAt = now.AddSeconds(-192),
            Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = PrNumber, Title = "Lease fix" },
            Iterations = [new() { Iteration = 1, Round = 1 }, new() { Iteration = 2, Round = 2 }, current],
            Nodes =
            [
                Usage("categorise", 1, 1, 0.0003m, "actual"),
                Usage("reviewer", 1, 2, 0.02m, "api-equivalent"),
                Usage("reviewer", 2, 3, 0.02m, "api-equivalent"),
                Usage("verify", 3, 4, 0.3997m, "actual"),
            ],
        };
        var walk = new ReviewWalk(services, FindingsStore.Create(findings), null!, run, current, ReviewWorkflowYaml.LoadDefault(),
            new FakeTimeProvider(Now));
        return new WalkWorld(walk, host, services);
    }

    private static ReviewNodeExecution Usage(string nodeId, int iteration, int sequence, decimal cost, string basis) => new()
    {
        Id = Guid.NewGuid(), NodeId = nodeId, Iteration = iteration, Sequence = sequence, Status = ReviewNodeStatus.Succeeded,
        Model = "scripted", InputTokens = 100, OutputTokens = 10, CostUsd = cost, CostBasis = basis,
    };

    private sealed class WalkWorld(ReviewWalk walk, ScriptedCodeHost host, ServiceProvider services) : IDisposable
    {
        public ReviewWalk Walk { get; } = walk;
        public ScriptedCodeHost Host { get; } = host;

        public void Dispose() => services.Dispose();
    }

    /// <summary>A walk store that answers the tracked findings (and no earlier approval at the head); any other call is refused.</summary>
    public class FindingsStore : DispatchProxy
    {
        private List<ReviewFinding> _findings = [];

        public static IReviewWalkStore Create(List<ReviewFinding> findings)
        {
            var store = DispatchProxy.Create<IReviewWalkStore, FindingsStore>();
            ((FindingsStore)(object)store)._findings = findings;
            return store;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(IReviewWalkStore.TrackedFindingsAsync) => Task.FromResult(_findings),
            nameof(IReviewWalkStore.ApprovedAtHeadAsync) => Task.FromResult<Guid?>(null),
            _ => throw new NotSupportedException($"The compact wiring walk does not read {targetMethod?.Name}."),
        };
    }
}
