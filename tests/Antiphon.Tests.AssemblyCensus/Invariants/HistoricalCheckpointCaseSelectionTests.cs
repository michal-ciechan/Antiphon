using System.Reflection;
using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.Nightly;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Microsoft.Testing.Platform.Extensions.Messages;
using Microsoft.Testing.Platform.Requests;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

[Category("Unit")]
[Category("RepositoryInvariant")]
// Its children are test listings (LiveLaneDiscovery) of built assemblies, with their capture and results in an owned
// temp root.
[ParallelLimiter<RepositoryReaderSpawnLimit>]
public sealed class HistoricalCheckpointCaseSelectionTests
{
    [Test]
    public void C2082_Historical_rows_keep_their_expanded_cases()
    {
        var root = DockerStackDocuments.RepoRoot;
        var failures = HistoricalCheckpointCaseAudit.Check(root, CensusAssemblies.Cases(CensusAssemblies.Main, CensusAssemblies.Checkpoints,
            CensusAssemblies.CheckpointContracts, CensusAssemblies.Invariants, CensusAssemblies.ApiKeys, CensusAssemblies.PhoneHome, CensusAssemblies.OperatorCli, CensusAssemblies.Release, CensusAssemblies.Scripts,
            CensusAssemblies.ServerStack, CensusAssemblies.ServerGit, CensusAssemblies.WorktreeCleanup, CensusAssemblies.LandProtocol, CensusAssemblies.RunnerCapacity));
        failures.ShouldBeEmpty(string.Join('\n', failures));
    }
}

internal static class HistoricalCheckpointCaseAudit
{
    private const string BaselinePath = "tests/fixtures/checkpoint-historical-case-selections.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Baseline(string BaselineSource, string[] ImportablePlans, RequiredRow[] Rows);
    private sealed record RequiredRow(string Plan, string Row, string Project, string[] Uids);

    // Group-110 round 16: contracts-project split class -> the Checkpoints class the historical rows recorded.
    private static readonly IReadOnlyDictionary<string, string> SplitClasses = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["CheckpointAdmissionGitContractTests"] = "CheckpointAdmissionContractTests",
        ["CheckpointTrackedBaselineBuildContractTests"] = "CheckpointTrackedBaselineTests",
        ["CheckpointCleanSourceBuildContractTests"] = "CheckpointCleanSourceTests",
        // Group-110 round 22: the process-boundary and custody halves of three more classes.
        ["TimeoutProcessContractTests"] = "TimeoutTests",
        ["CheckpointStepDeadlineProcessContractTests"] = "CheckpointStepDeadlineTests",
        ["OutputCleanupContractTests"] = "OutputCleanupTests",
        // Group-110 round 23: the evidence snapshot's real-git agreement.
        ["EvidenceFolderGitContractTests"] = "EvidenceFolderTests",
    };

    internal static IReadOnlyList<string> Check(string root, IReadOnlyList<LiveLaneNode> discovered)
    {
        var baseline = JsonSerializer.Deserialize<Baseline>(File.ReadAllText(Path.Combine(root, BaselinePath)), Json)
            ?? throw new InvalidDataException("Empty historical checkpoint case baseline.");
        if (baseline.ImportablePlans.Length == 0 || baseline.Rows.Length == 0)
            throw new InvalidDataException("The historical checkpoint baseline must contain import and case obligations.");

        // CARD-2082 follow-up: historical Antiphon.Tests rows bound invariants that now compile, with unchanged types,
        // in Antiphon.Tests.Invariants. Those cases still answer for the build the rows recorded.
        // Group-110 round 16: likewise, the checkpoint contract classes moved out of Antiphon.Tests.Checkpoints keep their
        // namespace in Antiphon.Tests.Checkpoints.Contracts and answer for the Checkpoints rows recorded before the split.
        string Owner(LiveLaneNode node) => node.Project switch
        {
            // Historical rows still bind ApiKeys, PhoneHomeDirectoryTests, C1008PlatformContractTests, DerivedImpactIndexTests,
            // QualificationCheckoutSourceTests and the two delegate switch classes under the original assembly, and since
            // smaller builds group 2 the landing git, repository lease and land verification window classes.
            CensusAssemblies.Invariants or CensusAssemblies.ApiKeys or CensusAssemblies.PhoneHome or CensusAssemblies.OperatorCli
                or CensusAssemblies.Release or CensusAssemblies.Scripts or CensusAssemblies.ServerStack or CensusAssemblies.ServerGit or CensusAssemblies.WorktreeCleanup or CensusAssemblies.LandProtocol or CensusAssemblies.RunnerCapacity => CensusAssemblies.Main,
            CensusAssemblies.CheckpointContracts => CensusAssemblies.Checkpoints,
            _ => node.Project,
        };
        // Group-110 round 16 split these classes: their real-git and real-build halves compile in the contracts project
        // under a new class name, method names kept. A historical row recorded them under the original class, so a
        // contracts-project case of a split class answers under that class name (path and UID alike).
        string Class(LiveLaneNode node) =>
            node.Project == CensusAssemblies.CheckpointContracts && SplitClasses.TryGetValue(node.TypeOrClass, out var original)
                ? original
                : node.TypeOrClass;
        string Uid(LiveLaneNode node) =>
            Class(node) == node.TypeOrClass
                ? node.Uid
                : node.Uid.Replace(node.Namespace + "." + node.TypeOrClass + ".", node.Namespace + "." + Class(node) + ".", StringComparison.Ordinal);
        var cases = discovered.Select(node => (
            Project: Owner(node), Uid: Uid(node),
            Path: "/" + string.Join('/', new[] { Owner(node), node.Namespace, Class(node), node.Method }.Select(Uri.EscapeDataString)),
            Properties: new PropertyBag(node.Categories.Select(category => new TestMetadataProperty("Category", Uri.EscapeDataString(category))))))
            .ToArray();
        var failures = new List<string>();
        foreach (var isWindows in new[] { false, true })
        {
            var platform = isWindows ? "windows" : "linux";
            var manifests = new Dictionary<string, CheckpointManifest>(StringComparer.Ordinal);
            foreach (var plan in baseline.ImportablePlans.Concat(baseline.Rows.Select(row => row.Plan)).Distinct(StringComparer.Ordinal))
            {
                var result = PlanTableImporter.ImportMarkdown(File.ReadAllText(Path.Combine(root, plan)), plan, isWindows);
                if (result.ExitCode != 0 || result.Manifest is null)
                    failures.Add($"{platform} {plan}: {result.Error}");
                else
                    manifests.Add(plan, result.Manifest);
            }

            foreach (var expect in baseline.Rows)
            {
                if (!manifests.TryGetValue(expect.Plan, out var manifest))
                    continue;
                var key = $"{platform} {expect.Plan} {expect.Row}";
                var row = manifest.Checkpoints.SingleOrDefault(candidate => candidate.Id == expect.Row);
                var build = manifest.Builds.SingleOrDefault(candidate => candidate.Id == row?.Build);
                if (row?.Filter is null || build?.Project != expect.Project || expect.Uids.Length == 0)
                {
                    failures.Add(key + ": missing case obligation or project binding");
                    continue;
                }
#pragma warning disable TPEXP // Match with the pinned MTP parser rather than approximating its selection semantics.
                var filter = (TreeNodeFilter)(Activator.CreateInstance(typeof(TreeNodeFilter),
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, binder: null, [row.Filter], culture: null)
                    ?? throw new InvalidOperationException("Pinned MTP treenode matcher is unavailable."));
                var project = Path.GetFileNameWithoutExtension(expect.Project.EndsWith(".csproj", StringComparison.Ordinal)
                    ? expect.Project : expect.Project + ".csproj");
                var selected = cases.Where(test => test.Project == project && filter.MatchesFilter(test.Path, test.Properties))
                    .Select(test => test.Uid).ToHashSet(StringComparer.Ordinal);
#pragma warning restore TPEXP
                var missing = expect.Uids.Where(uid => !selected.Contains(uid)).ToArray();
                if (missing.Length > 0)
                    failures.Add($"{key}: missing {missing.Length}/{expect.Uids.Length} UIDs ({string.Join(", ", missing.Take(5))})");
            }
        }
        return failures;
    }
}
