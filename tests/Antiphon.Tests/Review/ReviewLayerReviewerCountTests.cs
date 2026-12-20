using System.Reflection;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Cache;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Antiphon.Tests.Review;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[NotInParallel("ReviewLayerReviewerCount")]
public partial class ReviewLayerReviewerCountTests
{
    [Test]
    public async Task C2338_Tier_count_reaches_distinct_reviewer_children()
    {
        using var world = new ReviewerWorld("reviewerCounts: { deep: 2 }",
            ("main", "major", null, false),
            ("main-replica-2", "minor", null, false),
            ("second", "major", null, false),
            ("chained", "major", "{ chain: count-fixture }", false),
            ("profiled", "major", "{ profile: claude-code }", false),
            ("sample", "major", null, true));

        var groups = await world.GroupAndBuildAsync();
        var result = await world.ReviewAsync();

        var delivered = world.Recipient.Requests.Select(request => request.GroupKey).Order(StringComparer.Ordinal);
        var expected = new[]
        {
            "check-main", "check-main-replica-2", "check-main-replica-3", "check-profiled", "check-second", "check-second-replica-2",
            "shadow-check-sample", "shadow-check-sample-replica-2",
        };
        string.Join(", ", delivered).ShouldBe(string.Join(", ", expected),
            "the tier count must reach distinct reviewer keys while the pre-existing suffix keeps its key");
        world.Chain.Requests.ShouldHaveSingleItem().Instructions.ShouldContain("Inspect chained.");
        result.Kind.ShouldBe(NodeResultKind.Succeeded, result.Summary);
        groups.Groups.SelectMany(group => group.CheckIds).Order(StringComparer.Ordinal)
            .ShouldBe(["chained", "main", "main", "main-replica-2", "profiled", "sample", "sample", "second", "second"]);
        groups.ShadowKeys().Order(StringComparer.Ordinal).ShouldBe(["shadow-check-sample", "shadow-check-sample-replica-2"]);
        world.Packs.Keys.Order(StringComparer.Ordinal).ShouldBe(groups.Groups.Select(group => group.Key).Order(StringComparer.Ordinal));
        foreach (var request in world.Recipient.Requests)
        {
            var pack = world.Packs[request.GroupKey];
            (request.Pack, request.PackHash).ShouldBe((pack.Content, pack.Hash));
            request.Pack.ShouldContain($"Inspect {request.AssignedChecks.Single()}.");
        }

        var checks = await ReviewSelectionSteps.SelectedChecksAsync(world.Walk, default);
        (await ReviewSelectionSteps.ExpectedGroupCountAsync(world.Walk, checks, default)).ShouldBe(9);
        var records = result.Output.ShouldBeOfType<FanOutOutput>();
        records.Groups.Where(group => group.Key != "check-chained").Sum(group => group.CostUsd).ShouldBe(0.16m);
    }

    [Test]
    [Arguments(null, 1)]
    [Arguments("reviewerCounts: { deep: 1 }", 1)]
    [Arguments("reviewerCounts: { deep: 3 }", 3)]
    public async Task C2338_Tier_counts_default_to_one_and_accept_the_boundaries(string? models, int passes)
    {
        using var world = new ReviewerWorld(models, ("main", "major", null, false), ("minor", "minor", null, false));

        await world.GroupAndBuildAsync();
        (await world.ReviewAsync()).Kind.ShouldBe(NodeResultKind.Succeeded);
        world.Recipient.Requests.Count(request => request.GroupKey.StartsWith("check-main", StringComparison.Ordinal)).ShouldBe(passes);
        world.Recipient.Requests.Count(request => request.GroupKey == "check-minor").ShouldBe(1);
    }

    [Test]
    [Arguments("deep: 0", "'0'")]
    [Arguments("deep: 4", "'4'")]
    [Arguments("deep: 2.5", "'2.5'")]
    [Arguments("deep: 2, ' DEEP ': 3", "declares tier 'deep' more than once")]
    [Arguments("deep: 2, audit: 3", "declares tier 'deep' more than once")]
    [Arguments("missing: 2", "unknown tier 'missing'")]
    public async Task C2338_Reviewer_counts_refuse_out_of_range_fraction_and_duplicates(string declarations, string problem)
    {
        using var world = new ReviewerWorld($"reviewerCounts: {{ {declarations} }}", ("main", "major", null, false));
        world.InheritModels("tiers: { audit: deep }\nreviewerCounts: { audit: 2 }");

        await world.GroupAndBuildAsync();
        (await world.ReviewAsync()).Kind.ShouldBe(NodeResultKind.Succeeded);
        world.Recipient.Requests.Select(request => request.GroupKey).ShouldBe(["check-main", "check-main-replica-2"]);
        (await world.Walk.ReviewModelsAsync(default)).Problems.ShouldHaveSingleItem().ShouldContain(problem);
    }

    [Test]
    public async Task C2338_Downstream_count_cannot_reduce_the_upstream_minimum()
    {
        using var world = new ReviewerWorld("reviewerCounts: { deep: 1 }", ("main", "major", "{ tier: audit }", false));
        world.InheritModels("tiers: { audit: deep }\nreviewerCounts: { audit: 2 }");

        await world.GroupAndBuildAsync();
        (await world.ReviewAsync()).Kind.ShouldBe(NodeResultKind.Succeeded);
        world.Recipient.Requests.Select(request => (request.GroupKey, request.Tier))
            .ShouldBe([("check-main", "deep"), ("check-main-replica-2", "deep")]);
    }

    [Test]
    public async Task C2338_Minimum_tier_changes_the_actual_count_after_the_forecast()
    {
        using var world = new ReviewerWorld("reviewerCounts: { deep: 3 }", ("main", "minor", "{ tier: cheap }", false));
        world.Settings.Layers.Guards.MinModelTier.Checks["main"] = "deep";
        var selected = await ReviewSelectionSteps.SelectedChecksAsync(world.Walk, default);
        (await ReviewSelectionSteps.ExpectedGroupCountAsync(world.Walk, selected, default)).ShouldBe(1);

        var groups = await world.GroupAndBuildAsync();
        (await world.ReviewAsync()).Kind.ShouldBe(NodeResultKind.Succeeded);
        groups.Groups.Count.ShouldBe(3);
        world.Recipient.Requests.Select(request => (request.GroupKey, request.Tier))
            .ShouldBe([("check-main", "deep"), ("check-main-replica-2", "deep"), ("check-main-replica-3", "deep")]);
    }

    [Test]
    public async Task C2338_Replica_keys_stay_distinct_across_resume()
    {
        using var baseline = new ReviewerWorld(null, ("main", "major", null, false));
        using var world = new ReviewerWorld("reviewerCounts: { deep: 2 }", ("main", "major", null, false));
        await baseline.GroupAndBuildAsync();
        (await baseline.ReviewAsync()).Kind.ShouldBe(NodeResultKind.Succeeded);
        var grouping = await world.GroupAndBuildAsync();
        (await world.ReviewAsync()).Kind.ShouldBe(NodeResultKind.Succeeded);
        var first = world.Walk.Run.Nodes.Where(node => node.ItemKey is not null).ToDictionary(node => node.ItemKey!, node => node.Id);
        first.Keys.Order(StringComparer.Ordinal).ShouldBe(["check-main", "check-main-replica-2"]);

        (await world.ReviewAsync(world.OpenWalk())).Kind.ShouldBe(NodeResultKind.Succeeded);
        world.Walk.Run.Nodes.Where(node => node.ItemKey is not null).Select(node => (node.ItemKey, node.Id))
            .ShouldBe(first.Select(row => ((string?)row.Key, row.Value)));
        var requests = world.Recipient.Requests.ToArray();
        requests.Select(request => request.NodeExecutionId).ShouldBe([first["check-main"], first["check-main-replica-2"]]);
        requests.Select(request => request.GroupKey).ShouldBe(["check-main", "check-main-replica-2"]);
        var ordinary = baseline.Recipient.Requests.ShouldHaveSingleItem();
        requests[0].PackHash.ShouldBe(ordinary.PackHash);
        requests[0].Pack.ShouldBe(ordinary.Pack);
        var agents = new ReviewAgentSettings
        {
            GroupTransports = { ["check-main"] = ReviewAgentTransports.Cli, ["check-main-replica-2"] = ReviewAgentTransports.Api },
            Cli = { GroupProfiles = { ["check-main"] = "codex" } },
        };
        requests.Select(request => SelectedReviewAgentRunner.TransportOf(agents, request))
            .ShouldBe([ReviewAgentTransports.Cli, ReviewAgentTransports.Cli]);
        grouping.Groups.Select(group => ReviewerModel.For(group, agents, null, "acme/widgets").Model)
            .ShouldAllBe(model => model != null && model.StartsWith("codex", StringComparison.OrdinalIgnoreCase));
        using var cli = new CliReviewAgentRunner(null!, null!, Options.Create(agents), TimeProvider.System,
            NullLogger<CliReviewAgentRunner>.Instance, reviewers: Options.Create(new ReviewReviewerSettings
            {
                Limits = { Groups = { ["check-main"] = new() { MaxTurns = 7, MaxCostUsd = 0.2m } } },
            }));
        requests.Select(request => cli.LimitsFor(request, "fixture").MaxTurns).ShouldBe([7, 7]);
        requests.Select(request => cli.LimitsFor(request, "fixture").MaxCostUsd).ShouldBe([0.2m, 0.2m]);

        string CacheKey(ReviewAgentRequest request) => ReviewModelCacheKey.Hash(
            ReviewModelCacheKey.Reviewer("fixture", agents, request, new ReviewerAgent(null, HasCheckout: true)));
        CacheKey(requests[0]).ShouldBe(CacheKey(ordinary));
        CacheKey(requests[1]).ShouldNotBe(CacheKey(ordinary));
    }

    private sealed class ReviewerWorld : IDisposable
    {
        private readonly ServiceProvider _services;
        private readonly ScriptedCodeHost _host = new();
        private readonly ReviewRun _run;
        private readonly ReviewIteration _iteration;
        private readonly IReviewWalkStore _store;
        private readonly InMemoryDatabase _database = new();

        public ScriptedReviewer Recipient { get; } = new();
        public ScriptedCompletions Chain { get; } = new();
        public ReviewSettings Settings { get; } = new() { IncludeSeeds = false };
        public Dictionary<string, ReviewContextPack> Packs { get; }
        public ReviewWalk Walk { get; }

        public ReviewerWorld(string? models, params (string Id, string Severity, string? Model, bool Shadow)[] checks)
        {
            var host = _host;
            host.Capabilities = host.Capabilities with { CanReadFiles = true, SupportsCommitStatuses = false };
            host.Open(1, "Reviewer counts", "author", "base", "head",
                [new("Example.cs", CodeHostFileStatus.Modified, 1, 0)], "");
            foreach (var (id, severity, model, _) in checks)
                host.FileContents[("base", $".antiphon/review/checks/{id}.md")] = $"""
                    ---
                    id: {id}
                    title: Check {id}
                    severity: {severity}
                    {(model is null ? "" : "model: " + model)}
                    ---
                    # @model: Check
                    Inspect {id}.
                    """;

            var review = Options.Create(Settings);
            var hosts = new ReviewCodeHostSettings();
            hosts.ApplyDefaults();
            var router = new CodeHostRouter([host], Options.Create(hosts));
            var completions = new ReviewCompletionSettings
            {
                Providers = { ["fixture"] = new() { Dialect = "scripted", Model = ScriptedCompletions.Model } },
                Chains = { ["count-fixture"] = [new() { Provider = "fixture" }] },
            };
            Chain.Prompted = (_, _, _) => Task.FromResult<CompletionResult?>(new CompletionResult(
                ScriptedReviewer.Document(["chained"], []), new DecisionUsage(1, 1), 0m, "fixture",
                new DecisionServedBy("fixture", "Http", ScriptedCompletions.Model)));
            _services = new ServiceCollection()
                .AddSingleton(review)
                .AddSingleton(Options.Create(new ReviewPolicySettings()))
                .AddSingleton(Options.Create(new ReviewContextSelectionSettings { Packs = new() { Mode = ReviewPackContextMode.UnitsPerCheck } }))
                .AddSingleton<IReviewAgentRunner>(Recipient)
                .AddSingleton<ILogger<ReviewWalkLog>>(NullLogger<ReviewWalkLog>.Instance)
                .AddSingleton(new CompletionChain([Chain], Options.Create(completions), NullLogger<CompletionChain>.Instance))
                .AddSingleton(new ReviewCheckCatalogue(review, NullLogger<ReviewCheckCatalogue>.Instance))
                .AddSingleton(router)
                .AddSingleton(new ReviewLayerResolver(review, router))
                .BuildServiceProvider();

            _run = new ReviewRun
            {
                Id = Guid.NewGuid(), Round = 1,
                Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 1, BaseSha = "base", HeadSha = "head" },
            };
            if (models is not null)
            {
                host.FileContents[("base", ".antiphon/review/models.yaml")] = models;
                var bundle = new ReviewBundle(ReviewLayerKinds.Repo, _run.Subject.Repo, ReviewHost.GitHub, _run.Subject.Repo,
                    ".antiphon/review", "base", true, null, new Dictionary<string, string> { ["models.yaml"] = models }, []);
                _run.ConfigBundles = new ReviewConfigBundleStamp([bundle.Entry()], null, [], [], bundle.Hash).ToJson();
            }

            _iteration = new ReviewIteration { Iteration = 1, BaseSha = "base", HeadSha = "head" };
            _run.Iterations.Add(_iteration);
            _store = DispatchProxy.Create<IReviewWalkStore, ReviewerStore>();
            Packs = ((ReviewerStore)_store).Packs;
            Walk = OpenWalk();
            Record(ReviewWorkflowSteps.SelectChecks, new SelectOutput("fixture", [],
                checks.Select(check => new CheckSelection(check.Id, check.Id, "", ReviewSeverity.Major, null, !check.Shadow, "")
                    { ShadowSelected = check.Shadow }).ToArray()));
        }

        public ReviewWalk OpenWalk() => new(_services, _store, _database.OpenUnitOfWork(), _run, _iteration,
            ReviewWorkflowYaml.LoadDefault(), TimeProvider.System);

        public void InheritModels(string models)
        {
            var sha = new string('a', 40);
            _host.FileContents[(sha, "org/models.yaml")] = models;
            var bundle = new ReviewBundle(ReviewLayerKinds.Org, "org", ReviewHost.GitHub, _run.Subject.Repo,
                "org", sha, true, null, new Dictionary<string, string> { ["models.yaml"] = models }, []);
            var stamp = ReviewConfigBundleStamp.Read(_run.ConfigBundles).ShouldNotBeNull();
            _run.ConfigBundles = (stamp with { Bundles = [bundle.Entry(), .. stamp.Bundles] }).ToJson();
        }

        public async Task<GroupOutput> GroupAndBuildAsync()
        {
            var grouping = await ReviewSelectionSteps.GroupChecksAsync(Walk, Step(ReviewWorkflowSteps.GroupChecks), new(), default);
            grouping.Kind.ShouldBe(NodeResultKind.Succeeded, grouping.Summary);
            var groups = grouping.Output.ShouldBeOfType<GroupOutput>();
            Record(ReviewWorkflowSteps.GroupChecks, groups);
            var packs = await ReviewSelectionSteps.BuildPacksAsync(Walk, Step(ReviewWorkflowSteps.BuildPacks), new(), default);
            packs.Kind.ShouldBe(NodeResultKind.Succeeded, packs.Summary);
            Record(ReviewWorkflowSteps.BuildPacks, packs.Output.ShouldBeOfType<PacksOutput>());
            return groups;
        }

        public Task<NodeResult> ReviewAsync(ReviewWalk? walk = null) =>
            ReviewReviewSteps.FanOutAsync(walk ?? Walk, Walk.Workflow.Node("review")!, new(), default);

        private WorkflowNode Step(string run) => Walk.Workflow.Nodes.Single(node => node.Run == run);

        private void Record(string run, object output)
        {
            var node = Step(run);
            var row = Walk.NewExecution(node.Id, node.Kind);
            row.Status = ReviewNodeStatus.Succeeded;
            row.OutputJson = ReviewWalk.ToJson(output);
        }

        public void Dispose() => _services.Dispose();
    }

    public class ReviewerStore : DispatchProxy
    {
        public Dictionary<string, ReviewContextPack> Packs { get; } = new(StringComparer.Ordinal);

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method?.Name)
            {
                case nameof(IReviewWalkStore.AddNodeExecution):
                case nameof(IReviewWalkStore.AddPackLedgerEntry):
                    return null;
                case nameof(IReviewWalkStore.AddContextPack):
                    var pack = (ReviewContextPack)args![0]!;
                    Packs.Add(pack.GroupKey, pack);
                    return null;
                case nameof(IReviewWalkStore.LockRunWriteAsync):
                case nameof(IReviewWalkStore.RebaseRunCostAsync):
                case nameof(IReviewWalkStore.DeletePackLedgerAsync):
                    return Task.CompletedTask;
                case nameof(IReviewWalkStore.ReviewerIterationCurrentAsync):
                    return Task.FromResult(true);
                case nameof(IReviewWalkStore.ContextPacksAsync):
                    return Task.FromResult(Packs);
                case nameof(IReviewWalkStore.TrackedContextPacksAsync):
                    return Task.FromResult(Packs.Values.ToList());
                case nameof(IReviewWalkStore.TrackedOpenFindingsAsync):
                    return Task.FromResult(new List<ReviewFinding>());
                default:
                    throw new NotSupportedException(method?.Name);
            }
        }
    }
}
