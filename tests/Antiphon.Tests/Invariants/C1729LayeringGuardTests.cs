using Antiphon.Analyzers;
using Antiphon.Tests.TestHelpers;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-1729 layering, the part the compiler cannot check. LayeringAnalyzer (ANT1012-ANT1015) checks every server compilation's
/// names against the layer map and the allow list (src/Antiphon.Analyzers/Layering/layers.txt and allowlist.txt, embedded in
/// src/Antiphon.Analyzers), but it sees only the files a project compiles and cannot read the checkout. This class checks the
/// tracked server files: each one is mapped, no rule is dead, and every allow-list row names tracked files across an edge the
/// map forbids. Only the HostLoad folder's few files are parsed.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
// The census reads the process-wide tracked listing (one git ls-files per checkout). The analysis is in process.
[ParallelLimiter<RepositoryReaderSpawnLimit>]
[ClassDataSource<C1729LayeringRepository>(Shared = SharedType.PerClass)]
public sealed class C1729LayeringGuardTests
{
    private readonly C1729LayeringRepository _repository;

    public C1729LayeringGuardTests(C1729LayeringRepository repository) => _repository = repository;

    private static LayerMap Map => LayeringAnalyzer.Map;

    [Test]
    public void Map_covers_every_server_file_exactly_once()
    {
        var paths = _repository.Paths;
        paths.Length.ShouldBeGreaterThan(0, "nonempty-census");
        Map.Errors.ShouldBeEmpty("layers.txt parses");
        paths.Where(path => Map.LayerOf(path) is null).Select(path => "unmapped-file:" + path).ShouldBeEmpty("unmapped-file=0");
        Map.DeadRules(paths).Select(rule => "dead-rule:" + rule).ShouldBeEmpty("dead-rule=0");
    }

    [Test]
    public void Layer_of_pinned_files_follows_first_match()
    {
        (string Path, string Layer)[] pins =
        [
            ("server/Program.cs", "Host"),
            ("server/Infrastructure/Agents/ZombieCensusJob.cs", "Host"),
            ("server/Infrastructure/Agents/HangfireConfiguration.cs", "Host"),
            ("server/Infrastructure/Agents/AgentExecutor.cs", "Integrations"),
            ("server/Infrastructure/Agents/SessionRunner/PhoneHomeRunnerClient.cs", "Runners"),
            ("server/Infrastructure/Resilience/DatabaseResilienceExecutor.cs", "Persistence"),
            ("server/Infrastructure/Resilience/NpgsqlTransientFailureClassifier.cs", "Persistence"),
            ("server/Application/Core/ResilienceReadClients.cs", "Core"),
            ("server/Application/Services/GitWorkspaceService.cs", "Git"),
            ("server/Application/Services/AgentTaskService.cs", "Application"),
            ("server/Application/Services/HerdrLane.cs", "Herdr"),
            ("server/Infrastructure/Supervision/HerdrLabelFollowHostedService.cs", "Herdr"),
            ("server/Application/Services/HerdrStatusCorroborationService.cs", "Application"),
            ("server/Application/Core/StandingSpecialistSeats.cs", "Core"),
            ("server/Infrastructure/Agents/Pty/CodexAdapter.cs", "Codex"),
            ("server/Infrastructure/Agents/SessionRunner/PhoneHomeCodexQuotaRunnerProbe.cs", "Codex"),
            ("server/Application/Services/CodexCliProbeDescriptor.cs", "Codex"),
            // Slice 13b moved the Codex integrations out of server/ (src/Antiphon.Server.Codex); the
            // registry they register into stays in Core and the adapter factory in Runners.
            ("server/Application/Core/AgentKindIntegrations.cs", "Core"),
            ("server/Infrastructure/Agents/Pty/AgentProtocolAdapterFactory.cs", "Runners"),
            ("server/Application/Interfaces/ILandingGit.cs", "Core"),
            // Smaller builds step 3: src/Antiphon.Server.Review compiles both review folders; the AgentTaskService adapter stays.
            ("server/Application/Review/ReviewService.cs", "Review"),
            ("server/Infrastructure/Review/GitHubSignIn.cs", "Review"),
            ("server/Application/Review/AgentTaskReviewGateway.cs", "Application"),
            ("server/Application/Core/SafeYaml.cs", "Core"),
            ("server/Domain/Entities/AgentTask.cs", "Core")
        ];
        foreach (var (path, layer) in pins)
        {
            _repository.Paths.ShouldContain(path, "pinned file is tracked: " + path);
            Map.LayerOf(path).ShouldBe(layer, $"layer:{path}={layer}");
        }
    }

    [Test]
    public void Allowlist_parses_with_grouped_rows_and_a_mode_header()
    {
        var list = LayeringAnalyzer.AllowList;
        list.Errors.ShouldBeEmpty("header-ok rows-grouped no-duplicates");
        var server = _repository.Paths.ToHashSet(StringComparer.Ordinal);
        list.Rows.Where(row => !server.Contains(row.From) || !_repository.Tracked.Contains(row.To)).Select(row => "unknown-path:" + row)
            .ShouldBeEmpty("paths-exist: the file is a mapped server source, the declaring file is tracked");
        // A row across an allowed edge would never be needed: the analyzer reports only forbidden crossings. A type declared
        // outside server/ (a project directory) takes its project's layer, which only the analyzer knows.
        list.Rows.Where(row => row.To.StartsWith("server/", StringComparison.Ordinal)
                && (Map.LayerOf(row.From) is not { } from || Map.LayerOf(row.To) is not { } to || Map.MayDepend(from, to)))
            .Select(row => "allowed-edge-row:" + row).ShouldBeEmpty("rows-cross-a-forbidden-edge");
    }

    [Test]
    public void HostLoad_direct_database_users_are_confined_to_known_files()
    {
        const string folder = "server/Infrastructure/HostLoad/";
        const string reader = folder + "HostLoadCapacityReader.cs";
        var paths = _repository.Paths.Where(path => path.StartsWith(folder, StringComparison.Ordinal)).ToArray();
        paths.ShouldContain(reader);
        Map.LayerOf(reader).ShouldBe("Application");

        string[] expected =
        [
            folder + "HostLoadDerivedService.cs",
            folder + "HostLoadHistoryService.cs",
            folder + "HostLoadIngestPump.cs",
            folder + "HostLoadTaskWindowObserver.cs"
        ];
        var actual = paths.Where(path => CheckoutSnapshot.Tree(path).GetRoot().DescendantNodes()
                .OfType<SimpleNameSyntax>().Any(NamesDatabase))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        actual.ShouldBe(expected,
            $"Unexpected: [{string.Join(", ", actual.Except(expected))}] Stale: [{string.Join(", ", expected.Except(actual))}]");

        static bool NamesDatabase(SimpleNameSyntax name) =>
            name.Identifier.ValueText is "AppDbContext" or "EntityFrameworkCore"
            || name.Identifier.ValueText == "Data" && name.Parent is QualifiedNameSyntax or MemberAccessExpressionSyntax
                && string.Concat(name.Parent.DescendantTokens().Select(t => t.ValueText))
                    is "Antiphon.Server.Infrastructure.Data" or "global::Antiphon.Server.Infrastructure.Data";
    }

    // The claim query's parameters come from its caller: its layer may not name Application, and no allow-list row lets it,
    // so LayeringAnalyzer reports any Application name in it (ANT1012).
    [Test]
    public void Runtime_action_claim_query_has_no_application_dependency()
    {
        const string query = "server/Infrastructure/Data/SessionRuntimeActionClaimQuery.cs";
        _repository.Paths.ShouldContain(query, "the real claim query is tracked");
        Map.MayDepend(Map.LayerOf(query)!, "Application").ShouldBeFalse();
        LayeringAnalyzer.AllowList.Rows.Where(row => row.From == query && row.To.StartsWith("server/Application/", StringComparison.Ordinal))
            .ShouldBeEmpty("claim query parameters must come from its caller");
    }

    // The producer obtains managed roots from its Application caller seam: no allow-list row lets it name an Infrastructure type
    // across a forbidden edge, so LayeringAnalyzer reports one (ANT1012).
    [Test]
    public void Ref_only_producer_has_no_infrastructure_dependency()
    {
        const string producer = "server/Application/Services/RefOnlyDesktopProvisioner.cs";
        _repository.Paths.ShouldContain(producer, "the real producer is tracked");
        LayeringAnalyzer.AllowList.Rows.Where(row => row.From == producer && row.To.StartsWith("server/Infrastructure/", StringComparison.Ordinal))
            .ShouldBeEmpty("the producer must obtain managed roots from its Application caller seam");
    }
}

/// <summary>The tracked files, from the process-wide listing, read once for every assertion.</summary>
public sealed class C1729LayeringRepository
{
    // TUnit creates a class data source while it discovers tests, in every host whose filter is not a plain class name
    // (a category row, a --list-tests child) and whether or not a layering test runs. The census is read on first use.
    private readonly Lazy<HashSet<string>> _tracked = new(TrackedPaths);
    private readonly Lazy<string[]> _paths;

    public C1729LayeringRepository() => _paths = new(() => ServerSources(_tracked.Value));

    /// <summary>Every tracked path, as `git ls-files` lists them.</summary>
    internal HashSet<string> Tracked => _tracked.Value;

    /// <summary>The mapped server sources: tracked server/**/*.cs outside server/Migrations and build output.</summary>
    internal string[] Paths => _paths.Value;

    private static HashSet<string> TrackedPaths() => TrackedCheckout.Files(RepoRoot).ToHashSet(StringComparer.Ordinal);

    private static string[] ServerSources(IEnumerable<string> tracked) =>
        tracked
        .Where(p => p.StartsWith("server/", StringComparison.Ordinal))
        .Where(p => p.EndsWith(".cs", StringComparison.Ordinal))
        .Where(LayeringAnalyzer.IsMapped)
        .Where(p => !p.Split('/').Any(s => s is "bin" or "obj" || s.StartsWith("bin-", StringComparison.Ordinal)))
        .Order(StringComparer.Ordinal).ToArray();

    private static string RepoRoot
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Antiphon.sln"))) directory = directory.Parent;
            return directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate repo root (Antiphon.sln).");
        }
    }
}
