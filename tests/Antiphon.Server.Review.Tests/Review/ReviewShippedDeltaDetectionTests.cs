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
/// CARD-2418 S2 (GitHub #95): delta detects the shipped bumps from the whole pull request's file list and says so in its
/// summary; resolving a bump (the source compare and diff) stays with the later caller that needs the range.
/// </summary>
[Category("Unit")]
public class ReviewShippedDeltaDetectionTests
{
    private static readonly string Base = new('a', 40);
    private static readonly string PreviousHead = new('b', 40);
    private static readonly string Head = new('d', 40);
    private const string ValuesPath = "tenants/orders/prod/values.yaml";
    private const int PrNumber = 7;

    [Test]
    [Timeout(20_000)]
    public async Task Delta_detects_a_bump_without_resolving_it(CancellationToken ct)
    {
        using var world = new World(sources: true);
        var walk = world.Walk();

        var delta = await ReviewIntakeSteps.DeltaAsync(walk, walk.Workflow.Node("delta")!, new ReviewNodeExecution(), ct);

        delta.Summary.ShouldContain("Shipped bumps detected: 1.");
        delta.Outcome.ShouldBe("incremental", "the scope is the README-only increment, so detect read the whole range's files");
        world.Host.SourceReads.ShouldNotContain(r => r.Kind == "compare" && r.Repo == "acme/orders", "delta detects; it does not resolve");
        var listings = world.Host.ChangedFileListings.GetValueOrDefault(PrNumber);

        var ranges = await walk.TemplateBumpRangesAsync(ct);

        ranges.ShouldHaveSingleItem().Failure.ShouldBeNull();
        ranges[0].Comparison.ShouldNotBeNull().AheadBy.ShouldBe(2);
        world.Host.SourceReads.ShouldContain(("compare", "acme/orders", "v1.2.100", "v1.2.150"), "the later caller resolves the range");
        world.Host.ChangedFileListings.GetValueOrDefault(PrNumber).ShouldBe(listings, "the later caller reuses delta's detect");
    }

    [Test]
    [Timeout(20_000)]
    public async Task Delta_with_no_shipped_sources_leaves_the_summary(CancellationToken ct)
    {
        using (var none = new World(sources: false))
        {
            var walk = none.Walk();
            var delta = await ReviewIntakeSteps.DeltaAsync(walk, walk.Workflow.Node("delta")!, new ReviewNodeExecution(), ct);

            delta.Summary.ShouldNotContain("Shipped bumps detected");
            delta.Outcome.ShouldBe("incremental");
        }

        // A file-list failure during detect still returns the delta, without the sentence, and leaves the detect for a later caller.
        using var failing = new World(sources: true);
        var retried = failing.Walk();
        await retried.ScopeAsync(ct);
        failing.Host.ListChangedFilesFailure = _ => new CodeHostException(CodeHostFailureKind.Unavailable, "the file list timed out");

        var failed = await ReviewIntakeSteps.DeltaAsync(retried, retried.Workflow.Node("delta")!, new ReviewNodeExecution(), ct);

        failed.Outcome.ShouldBe("incremental");
        failed.Summary.ShouldNotContain("Shipped bumps detected");
        failing.Host.ListChangedFilesFailure = null;
        (await retried.TemplateBumpsAsync(ct)).ShouldHaveSingleItem().ToRef.ShouldBe("v1.2.150", "a failed list leaves the detect unset");
    }

    /// <summary>
    /// A deployment PR at round 2: the previous round reviewed <see cref="PreviousHead"/>, and the change since then is only
    /// README.md, while the whole pull request changes the values file whose image tag moved from 1.2.100 to 1.2.150.
    /// </summary>
    private sealed class World : IDisposable
    {
        private readonly ServiceProvider _services;
        public ScriptedCodeHost Host { get; } = new();

        public World(bool sources)
        {
            // No commit statuses: delta posts none, so the walk needs no audit store.
            Host.Capabilities = Host.Capabilities with { SupportsCommitStatuses = false, CanReadFiles = true };
            var pr = Host.Open(PrNumber, "Bump the orders image", "dana", Base, Head,
                [new CodeHostChangedFile(ValuesPath, CodeHostFileStatus.Modified, 1, 1), new CodeHostChangedFile("README.md", CodeHostFileStatus.Modified, 1, 1)], "");
            pr.Increments[PreviousHead] = ([new CodeHostChangedFile("README.md", CodeHostFileStatus.Modified, 1, 1)], "");
            Host.FileContents[(Base, ValuesPath)] = "orders:\n  image:\n    repository: registry/orders\n    tag: 1.2.100\n  replicas: 2\n";
            Host.FileContents[(Head, ValuesPath)] = "orders:\n  image:\n    repository: registry/orders\n    tag: 1.2.150\n  replicas: 2\n";
            Host.SourceComparisons[("acme/orders", "v1.2.100", "v1.2.150")] = new CodeHostComparison("v1.2.100", "v1.2.150", "", 2, 0,
                [new CodeHostChangedFile("src/Orders/Publisher.cs", CodeHostFileStatus.Modified, 1, 0)]);

            var hosts = new ReviewCodeHostSettings();
            hosts.ApplyDefaults();
            var policy = new ReviewPolicySettings
            {
                ShippedSources = sources
                    ? [new ReviewShippedSource
                    {
                        Files = ["tenants/**/values.yaml"],
                        Keys = ["**.image.tag"],
                        SourceRepo = "acme/orders",
                        RefTemplate = "v{version}",
                    }]
                    : null,
            };
            _services = new ServiceCollection()
                .AddSingleton(Options.Create(policy))
                .AddSingleton(new CodeHostRouter([Host], Options.Create(hosts)))
                .BuildServiceProvider();
        }

        public ReviewWalk Walk()
        {
            var first = new ReviewIteration { Iteration = 1, Round = 1, BaseSha = Base, HeadSha = PreviousHead };
            var second = new ReviewIteration { Iteration = 2, Round = 2, BaseSha = Base, HeadSha = Head };
            var run = new ReviewRun
            {
                Id = Guid.NewGuid(), Round = 2,
                Iterations = [first, second],
                // CARD-2523: round 1 published, so delta reads its head as the last reviewed one.
                Nodes = [new ReviewNodeExecution { Id = Guid.NewGuid(), Iteration = 1, Sequence = 1, NodeId = "publish", Status = ReviewNodeStatus.Succeeded }],
                Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/deployments", PrNumber = PrNumber, BaseSha = Base, HeadSha = Head },
            };
            return new ReviewWalk(_services, null!, null!, run, second, ReviewWorkflowYaml.LoadDefault(), TimeProvider.System);
        }

        public void Dispose() => _services.Dispose();
    }
}
