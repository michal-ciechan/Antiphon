using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Checks;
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

/// <summary>GitHub #95: a resolved shipped range enters check selection and can refuse the simple edge.</summary>
[Category("Unit")]
public class ReviewShippedRangeSelectionTests
{
    private const string BaseSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string HeadSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string ValuesPath = "tenants/orders/prod/values.yaml";
    private const int PrNumber = 7;
    private const string Before = "orders:\n  image:\n    repository: registry/orders\n    tag: 1.2.100\n  replicas: 2\n";
    private const string After = "orders:\n  image:\n    repository: registry/orders\n    tag: 1.2.150\n  replicas: 2\n";

    private static readonly ShippedBump Bump = new(
        "tenants/orders/prod/values.yaml", "orders.image.tag", "1.2.100", "1.2.150", "acme/orders", "v1.2.100", "v1.2.150");

    private static readonly CodeHostChangedFile Values = Changed("tenants/orders/prod/values.yaml");

    private static readonly HashSet<string> None = new(StringComparer.OrdinalIgnoreCase);

    private static readonly ReviewCheck Seed0003 = new(
        "SEED-0003",
        "A schema or data change can lose or corrupt stored data",
        "data",
        ReviewSeverity.Blocker,
        [],
        "active",
        true,
        new ReviewCheckTriggers(["**/Migrations/**", "**/migrations/**", "**/*.sql"], [], [], []),
        [],
        [],
        "hash",
        "memory");

    [Test]
    public void A_resolved_migration_path_is_a_seed_0003_trigger()
    {
        var publisher = Changed("src/Orders/Publisher.cs");
        var migration = Changed("src/Orders/Migrations/20261101_AddOutbox.cs", CodeHostFileStatus.Added);
        var files = ReviewSelectionSteps.FilesForSelection([Values], [Resolved(publisher, migration)]);

        ReviewSelectionSteps.Trigger(Seed0003, files, None, None, "").ShouldBe("glob matched src/Orders/Migrations/20261101_AddOutbox.cs");

        var publisherOnly = ReviewSelectionSteps.FilesForSelection([Values], [Resolved(publisher)]);
        publisherOnly.Select(file => file.Path).ShouldContain("src/Orders/Publisher.cs");
        ReviewSelectionSteps.Trigger(Seed0003, publisherOnly, None, None, "").ShouldBeNull();
        ReviewShippedChanges.NormalReason([Resolved(publisher)]).ShouldBeNull();

        var displayed = Enumerable.Range(0, 100).Select(n => Changed($"src/Orders/F{n}.cs")).Append(migration).ToArray();
        var pastDisplay = ReviewSelectionSteps.FilesForSelection([Values], [Resolved(displayed)]);
        ReviewSelectionSteps.Trigger(Seed0003, pastDisplay, None, None, "").ShouldBe("glob matched src/Orders/Migrations/20261101_AddOutbox.cs");
    }

    [Test]
    public void A_resolved_migration_path_refuses_the_simple_edge()
    {
        var migration = Changed("src/Orders/Migrations/20261101_AddOutbox.cs", CodeHostFileStatus.Added);
        ReviewShippedChanges.NormalReason([Resolved(Changed("src/Orders/Publisher.cs"), migration)]).ShouldBe(
            "shipped range contains a migration or schema path (src/Orders/Migrations/20261101_AddOutbox.cs): the normal review");

        foreach (var path in new[] { "src/Orders/data-migrations/Note.cs", "docs/how-migrations-work.md" })
        {
            var list = ReviewSelectionSteps.FilesForSelection([Values], [Resolved(Changed(path))]);
            ReviewShippedChanges.NormalReason([Resolved(Changed(path))]).ShouldBeNull();
            ReviewSelectionSteps.Trigger(Seed0003, list, None, None, "").ShouldBeNull();
        }
    }

    [Test]
    public void An_unresolved_range_adds_no_path_and_keeps_simple()
    {
        var unresolved = new ShippedRange(Bump, null, null, "Not Found");
        var files = ReviewSelectionSteps.FilesForSelection([Values], [unresolved]);

        files.Select(file => file.Path).ShouldBe([Values.Path]);
        ReviewShippedChanges.NormalReason([unresolved]).ShouldBeNull();
        ReviewShippedChanges.Notes([unresolved]).ShouldContain("source range not resolved (Not Found)");
    }

    [Test]
    public void An_over_cap_bump_adds_no_path_and_keeps_simple()
    {
        var over = new ShippedRange(Bump, null, null, "over the cap of 5 resolved bumps per PR") { OverCap = true };
        var files = ReviewSelectionSteps.FilesForSelection([Values], [over]);

        files.Select(file => file.Path).ShouldBe([Values.Path]);
        ReviewShippedChanges.NormalReason([over]).ShouldBeNull();
        ReviewShippedChanges.Notes([over]).ShouldContain("1 more bumps not resolved (over the cap of 5 per PR)");
    }

    [Test]
    public void A_proto_path_refuses_simple_without_selecting_SEED_0003()
    {
        const string path = "proto/orders.proto";
        var files = ReviewSelectionSteps.FilesForSelection([Values], [Resolved(Changed(path))]);

        ReviewShippedChanges.NormalReason([Resolved(Changed(path))]).ShouldBe(Sentence(path));
        ReviewSelectionSteps.Trigger(Seed0003, files, None, None, "").ShouldBeNull();
    }

    [Test]
    public void A_schema_substring_refuses_simple_without_selecting_SEED_0003()
    {
        const string path = "src/Orders/schema/User.cs";
        var files = ReviewSelectionSteps.FilesForSelection([Values], [Resolved(Changed(path))]);

        ReviewShippedChanges.NormalReason([Resolved(Changed(path))]).ShouldBe(Sentence(path));
        ReviewSelectionSteps.Trigger(Seed0003, files, None, None, "").ShouldBeNull();
    }

    [Test]
    public void A_sql_path_selects_SEED_0003_and_refuses_simple()
    {
        const string path = "db/migrate.sql";
        var files = ReviewSelectionSteps.FilesForSelection([Values], [Resolved(Changed(path))]);

        ReviewSelectionSteps.Trigger(Seed0003, files, None, None, "").ShouldBe($"glob matched {path}");
        ReviewShippedChanges.NormalReason([Resolved(Changed(path))]).ShouldBe(Sentence(path));
    }

    [Test]
    public void A_repeated_path_stays_the_pull_request_file()
    {
        var pullRequest = Changed("src/Orders/Publisher.cs");
        var comparison = Changed("src/Orders/Publisher.cs", CodeHostFileStatus.Added);
        var files = ReviewSelectionSteps.FilesForSelection([pullRequest], [Resolved(comparison)]);

        files.Count.ShouldBe(1);
        files[0].Status.ShouldBe(CodeHostFileStatus.Modified);
        ReferenceEquals(files[0], pullRequest).ShouldBeTrue();
    }

    [Test]
    public async Task No_ranges_leave_the_pull_request_files()
    {
        var files = ReviewSelectionSteps.FilesForSelection([Values], []);
        files.ShouldBe([Values]);
        ReviewShippedChanges.NormalReason([]).ShouldBeNull();

        using (var shipped = OpenWalk([Values]))
        {
            var bumps = await shipped.Walk.TemplateBumpsAsync(CancellationToken.None);
            bumps.ShouldBe([new ShippedBump(ValuesPath, "orders.image.tag", "1.2.100", "1.2.150", "acme/orders", "v1.2.100", "v1.2.150")]);

            var simple = await RunSimple(shipped.Walk);
            simple.Outcome.ShouldBe("normal");
            var simpleOutput = simple.Output.ShouldBeOfType<SimpleChangeOutput>();
            simpleOutput.Simple.ShouldBeFalse();
            simpleOutput.Broken.ShouldBe("shipped range");
            simple.Summary.ShouldContain(Sentence("src/Orders/Migrations/20261101_AddOutbox.cs"));
        }

        using (var conventions = OpenWalk([Values], outputNode: "conventions", output: Finding("line endings")))
        {
            var result = await RunSimple(conventions.Walk);
            result.Output.ShouldBeOfType<SimpleChangeOutput>().Broken.ShouldBe("file conventions");
            result.Summary.ShouldContain("file-convention findings");
            result.Summary.ShouldNotContain("shipped range");
        }

        using (var regex = OpenWalk([Values], outputNode: "regex-checks", output: Finding("a secret")))
        {
            var result = await RunSimple(regex.Walk);
            result.Output.ShouldBeOfType<SimpleChangeOutput>().Broken.ShouldBe("regex checks");
            result.Summary.ShouldNotContain("shipped range");
        }

        using (var readme = OpenWalk([Values, Changed("README.md")]))
        {
            var result = await RunSimple(readme.Walk);
            var output = result.Output.ShouldBeOfType<SimpleChangeOutput>();
            output.Broken.ShouldNotBeNull().ShouldStartWith("README.md:");
            output.Broken.ShouldNotBe("shipped range");
            result.Summary.ShouldContain("Not a simple change: README.md:");
        }

        using (var noSources = OpenWalk([Values], sources: false))
        {
            (await noSources.Walk.TemplateBumpsAsync(CancellationToken.None)).ShouldBeEmpty();
            noSources.Host.ChangedFileListings.GetValueOrDefault(PrNumber).ShouldBe(0);
        }

        using (var unreadable = OpenWalk([Values], canReadFiles: false))
        {
            (await unreadable.Walk.TemplateBumpsAsync(CancellationToken.None)).ShouldBeEmpty();
            unreadable.Host.ChangedFileListings.GetValueOrDefault(PrNumber).ShouldBe(0);
        }
    }

    private static string Sentence(string path) =>
        $"shipped range contains a migration or schema path ({path}): the normal review";

    private static CodeHostChangedFile Changed(string path, CodeHostFileStatus status = CodeHostFileStatus.Modified) =>
        new(path, status, 1, 0);

    private static ShippedRange Resolved(params CodeHostChangedFile[] files) =>
        new(Bump, new CodeHostComparison("v1.2.100", "v1.2.150", "", files.Length, 0, files), null, null);

    private static async Task<NodeResult> RunSimple(ReviewWalk walk)
    {
        var node = walk.Workflow.Node("simple-change").ShouldNotBeNull();
        return await ReviewIntakeSteps.SimpleChangeAsync(walk, node, new ReviewNodeExecution(), CancellationToken.None);
    }

    private static ReviewerOutput Finding(string title) => new(
        [new AbfFinding("f1", "check", "minor", 1, ValuesPath, "tag:", "body", title, [], null, null, 1)],
        [],
        null,
        []);

    private static WalkScope OpenWalk(IReadOnlyList<CodeHostChangedFile> files, bool sources = true, bool canReadFiles = true,
        string? outputNode = null, ReviewerOutput? output = null)
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = canReadFiles };
        var pr = host.Open(PrNumber, "Bump the orders image", "dana", BaseSha, HeadSha, files, "");
        pr.Increments[BaseSha] = ([Changed("README.md")], "");
        host.FileContents[(BaseSha, ValuesPath)] = Before;
        host.FileContents[(HeadSha, ValuesPath)] = After;
        host.SourceComparisons[("acme/orders", "v1.2.100", "v1.2.150")] = new CodeHostComparison("v1.2.100", "v1.2.150", "", 2, 0,
        [
            Changed("src/Orders/Publisher.cs"),
            Changed("src/Orders/Migrations/20261101_AddOutbox.cs", CodeHostFileStatus.Added),
        ]);

        var hosts = new ReviewCodeHostSettings();
        hosts.ApplyDefaults();
        var policy = new ReviewPolicySettings
        {
            SimpleChange = [new ReviewSimpleChangeRule
            {
                Id = "image-tag",
                Files = ["tenants/**/values.yaml"],
                AllowedKeys = ["**.image.tag"],
                ValuePattern = @"^\d+\.\d+\.\d+$",
            }],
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
        var run = new ReviewRun
        {
            Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/deployments", PrNumber = PrNumber },
        };
        if (outputNode is not null && output is not null)
        {
            run.Nodes.Add(new ReviewNodeExecution
            {
                NodeId = outputNode,
                Iteration = 1,
                Sequence = 1,
                Status = ReviewNodeStatus.Succeeded,
                OutputJson = ReviewWalk.ToJson(output),
            });
        }

        var services = new ServiceCollection()
            .AddSingleton(Options.Create(policy))
            .AddSingleton(Options.Create(new ReviewSettings()))
            .AddSingleton(new CodeHostRouter([host], Options.Create(hosts)))
            .BuildServiceProvider();
        var walk = new ReviewWalk(services, new EmptyFindings(), null!, run,
            new ReviewIteration { Iteration = 1, BaseSha = BaseSha, HeadSha = HeadSha },
            ReviewWorkflowYaml.LoadDefault(), TimeProvider.System);
        return new WalkScope(walk, host, services);
    }

    private sealed class WalkScope(ReviewWalk walk, ScriptedCodeHost host, ServiceProvider services) : IDisposable
    {
        public ReviewWalk Walk { get; } = walk;
        public ScriptedCodeHost Host { get; } = host;

        public void Dispose() => services.Dispose();
    }

    /// <summary>Open findings are empty. Simple-change reads nothing else from the store.</summary>
    private sealed class EmptyFindings : IReviewWalkStore
    {
        public IReviewSourcePinStore SourcePins => throw new NotSupportedException();
        public IReviewContextReadStore ContextReads => throw new NotSupportedException();
        public IReviewModelCacheReadStore CacheReads => throw new NotSupportedException();
        public Task LockRunWriteAsync(Guid runId, CancellationToken ct) => throw new NotSupportedException();
        public Task RebaseRunCostAsync(ReviewRun run, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HoldsClaimAsync(Guid runId, Guid claimId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> ReviewerIterationCurrentAsync(ReviewRun run, ReviewIteration iteration, CancellationToken ct) => throw new NotSupportedException();
        public Task<ReviewRunStatus> RunStatusAsync(ReviewRun run, CancellationToken ct) => throw new NotSupportedException();
        public void AddNodeExecution(ReviewNodeExecution execution) => throw new NotSupportedException();
        public void AddGate(ReviewGate gate) => throw new NotSupportedException();
        public void AddFinding(ReviewFinding finding) => throw new NotSupportedException();
        public void AddFindingEvent(ReviewFindingEvent evt) => throw new NotSupportedException();
        public Task<List<ReviewFinding>> TrackedFindingsAsync(ReviewRun run, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ReviewFinding>> TrackedFindingsWithEventsAsync(ReviewWalkKey walk, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ReviewFinding>> TrackedOpenFindingsAsync(ReviewWalkKey walk, List<ReviewFindingStatus> open, CancellationToken ct) =>
            Task.FromResult(new List<ReviewFinding>());
        public Task<List<ReviewFinding>> TrackedOpenFindingsWithEventsAsync(ReviewWalkKey walk, List<ReviewFindingStatus> open, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<int> ConcededDisputesAsync(ReviewRun run, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<string, ReviewFinding>> FindingsByKeyAsync(ReviewWalkKey walk, List<string> keys, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<List<ReviewFinding>> EarlierRoundFindingsAsync(ReviewWalkKey walk, CancellationToken ct) => throw new NotSupportedException();
        public Task<ReviewGate?> TrackedOpenGateAsync(ReviewWalkKey walk, ReviewWalkNodeKey node, CancellationToken ct) => throw new NotSupportedException();
        public Task<ReviewGate?> LastDecidedGateAsync(ReviewWalkKey walk, CancellationToken ct) => throw new NotSupportedException();
        public Task<ReviewGate?> ApprovingGateAsync(ReviewWalkKey walk, ReviewNodeExecution execution, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<string, ReviewContextPack>> ContextPacksAsync(ReviewWalkKey walk, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ReviewContextPack>> TrackedContextPacksAsync(ReviewWalkKey walk, int iteration, CancellationToken ct) => throw new NotSupportedException();
        public void AddContextPack(ReviewContextPack pack) => throw new NotSupportedException();
        public void RemoveContextPack(ReviewContextPack pack) => throw new NotSupportedException();
        public Task DeletePackLedgerAsync(ReviewWalkKey walk, int iteration, CancellationToken ct) => throw new NotSupportedException();
        public void AddPackLedgerEntry(ReviewPackLedgerEntry entry) => throw new NotSupportedException();
        public Task<List<string>> DiffLedgerPathsAsync(ReviewWalkKey walk, int iteration, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> PinTemplateSnapshotAsync(ReviewWalkKey walk, string? original, string candidate, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> TemplateSnapshotAsync(ReviewWalkKey walk, CancellationToken ct) => throw new NotSupportedException();
        public Task<ReviewEarlierRunRow?> EarlierRunAsync(ReviewWalkKey walk, ReviewSubject subject, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ReviewEarlierVerdictRow>> EarlierVerdictsAsync(ReviewEarlierRunRow earlier, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ReviewEarlierFindingRow>> EarlierFindingsAsync(ReviewWalkKey walk, ReviewSubject subject, string path, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
