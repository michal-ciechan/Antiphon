using System.Reflection;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public class ReviewLayerReviewerCountTests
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
        world.Chain.Requests.ShouldHaveSingleItem().Inputs.ShouldContain(input => input.Body.Contains("chained", StringComparison.Ordinal));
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

        var checks = (await world.Walk.ChecksAsync(default)).Checks.Where(check => check.Id != "sample").ToArray();
        (await ReviewSelectionSteps.ExpectedGroupCountAsync(world.Walk, checks, default)).ShouldBe(7);
        var records = result.Output.ShouldBeOfType<FanOutOutput>();
        records.Groups.Where(group => group.Key != "check-chained").Sum(group => group.CostUsd).ShouldBe(0.16m);
    }

    private sealed class ReviewerWorld : IDisposable
    {
        private readonly ServiceProvider _services;
        private readonly ReviewRun _run;
        private readonly ReviewIteration _iteration;
        private readonly IReviewWalkStore _store;
        private readonly InMemoryDatabase _database = new();

        public ScriptedReviewer Recipient { get; } = new();
        public ScriptedCompletions Chain { get; } = new();
        public Dictionary<string, ReviewContextPack> Packs { get; }
        public ReviewWalk Walk { get; }

        public ReviewerWorld(string? models, params (string Id, string Severity, string? Model, bool Shadow)[] checks)
        {
            var host = new ScriptedCodeHost();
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

            var review = Options.Create(new ReviewSettings { IncludeSeeds = false });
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
