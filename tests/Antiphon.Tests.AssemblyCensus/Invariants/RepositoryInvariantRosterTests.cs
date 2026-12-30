using System.Text.Json;
using Antiphon.Nightly;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-2082: the candidate roster of the repository invariants against the compiled test assemblies. The source half,
/// that every checkout reader is designated an invariant, is PlanCheckpointClassSelectionGuardTests (Antiphon.Tests).
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class RepositoryInvariantRosterTests
{
    [Test]
    public void Split_destinations_keep_the_retained_methods_execution_metadata()
    {
        var failures = RepositoryInvariantRosterAudit.CheckSplitExecutionMetadata(DockerStackDocuments.RepoRoot);
        failures.ShouldBeEmpty(string.Join('\n', failures));
    }

    [Test]
    public void Deferred_roster_entries_require_compiled_owners_in_their_assembly()
    {
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            var projects = new[] { "Antiphon.Tests", "Antiphon.Agents.Pty.Tests", "Antiphon.E2E", "Antiphon.GitInProcess.Tests",
                "Antiphon.LiveClaude.Tests", "Antiphon.MarkdownPdf.Tests", "Antiphon.Messaging.Tests", "Antiphon.Observability.Tests",
                "Antiphon.PtyHost.Tests", "Antiphon.Resilience.Tests", "Antiphon.Server.Git.Tests", "Antiphon.SessionRunner.Tests" };
            var fixtures = projects.Select(project => new
            {
                assembly = project, type = "Fixture.Product.Tests",
                methods = new object[][] { ["Check", 0, 0, 0, "MOVE"] },
            }).ToArray();
            var statuses = projects.ToDictionary(project => project + "/Fixture.Product.Tests/Check", project => new
            {
                status = "deferred", phase = "checkout-guards/" + project, reason = "fixture",
                pendingOwners = new[] { "Fixture.Product.OtherTests/Check" },
            });
            Write(root, "docs/superpowers/plans/2026-11-26-card-2082-candidate-roster.json",
                JsonSerializer.Serialize(new { fixtures, implementation = statuses, earlierMixed = new { fixtures = Array.Empty<object>() } }));
            LiveLaneNode Case(string project, string type) => new()
            {
                Project = project, Namespace = "Fixture.Product", Type = type, Method = "Check", Uid = project + "-arg",
                Categories = ["Unit"],
            };
            var nodes = projects.Select(project => Case(project, "Tests(42)")).ToArray();
            var accepted = projects.SelectMany(project => RepositoryInvariantRosterAudit.Check(root, project, nodes)).ToArray();
            accepted.ShouldBeEmpty(string.Join('\n', accepted));
            var failures = projects.SelectMany(project => RepositoryInvariantRosterAudit.Check(root, project,
                nodes.Where(node => node.Project != project).Append(Case(project, "UnrelatedTests")).ToArray())).ToArray();
            failures.ShouldBe(projects.Select(project => project + "/Fixture.Product.Tests/Check: no compiled ordinary owner for deferred disposition"),
                ignoreOrder: true);
        }
        finally { OwnedTempRoot.Release(root); }
    }

    [Test]
    [Arguments("both", "")]
    [Arguments("extracted-missing", "Antiphon.Tests/Fixture.Product.Tests/Check: no compiled invariant cases at Antiphon.Tests.Scripts/Fixture.Invariants.Tests/Check|Antiphon.Tests/Fixture.Product.Tests/Check: expanded SPLIT cases disagree with the roster")]
    [Arguments("retained-missing", "Antiphon.Tests/Fixture.Product.Tests/Check: compiled SPLIT needs the extracted and retained cases")]
    [Arguments("extracted-twice", "Antiphon.Tests/Fixture.Product.Tests/Check: compiled SPLIT half Fixture.Invariants.Tests/Check compiles in Antiphon.Tests and Antiphon.Tests.Scripts")]
    [Arguments("retained-twice", "Antiphon.Tests/Fixture.Product.Tests/Check: compiled SPLIT half Fixture.Product.Tests/Check compiles in Antiphon.Tests and Antiphon.Tests.Scripts")]
    public void Split_halves_that_moved_together_compile_once_in_the_named_project(string shape, string expected)
    {
        const string moved = "Antiphon.Tests.Scripts";
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            Write(root, "docs/superpowers/plans/2026-11-26-card-2082-candidate-roster.json", JsonSerializer.Serialize(new
            {
                fixtures = new[] { new { assembly = CensusAssemblies.Main, type = "Fixture.Product.Tests", methods = new object[][] { ["Check", 0, 0, 0, "SPLIT"] } } },
                implementation = new Dictionary<string, object>
                {
                    [CensusAssemblies.Main + "/Fixture.Product.Tests/Check"] = new
                    {
                        status = "applied", owner = "Fixture.Invariants.Tests/Check", ownerProject = moved, ordinaryProject = moved, uids = new[] { "extracted" },
                    },
                },
                earlierMixed = new { fixtures = Array.Empty<object>() },
            }));
            LiveLaneNode Extracted(string project) => new()
            {
                Project = project, Namespace = "Fixture.Invariants", Type = "Tests", Method = "Check", Uid = "extracted",
                Categories = ["Unit", "RepositoryInvariant"],
            };
            LiveLaneNode Retained(string project) => new()
            {
                Project = project, Namespace = "Fixture.Product", Type = "Tests", Method = "Check", Uid = "retained", Categories = ["Unit"],
            };
            LiveLaneNode[] nodes = shape switch
            {
                "extracted-missing" => [Retained(moved)],
                "retained-missing" => [Extracted(moved)],
                "extracted-twice" => [Extracted(moved), Extracted(CensusAssemblies.Main), Retained(moved)],
                "retained-twice" => [Extracted(moved), Retained(moved), Retained(CensusAssemblies.Main)],
                _ => [Extracted(moved), Retained(moved)],
            };
            string.Join('|', RepositoryInvariantRosterAudit.Check(root, CensusAssemblies.Main, nodes)).ShouldBe(expected);
        }
        finally { OwnedTempRoot.Release(root); }
    }

    [Test]
    [Arguments("both", "")]
    [Arguments("retained-missing", "Antiphon.Tests/Fixture.Product.Tests/Check: compiled SPLIT needs the retained case")]
    [Arguments("retained-twice", "Antiphon.Tests/Fixture.Product.Tests/Check: compiled SPLIT half Fixture.Product.Tests/Check compiles in Antiphon.Tests and Antiphon.Tests.Scripts")]
    [Arguments("retained-elsewhere", "Antiphon.Tests/Fixture.Product.Tests/Check: compiled SPLIT needs the retained case")]
    [Arguments("unlisted-project", "Antiphon.Tests/Fixture.Product.Tests/Check: compiled SPLIT needs the retained case")]
    [Arguments("destination-twice", "Antiphon.Tests/Fixture.Product.Tests/Check: compiled SPLIT half Fixture.Migrations.ModelTests/Check compiles in Antiphon.Server.Persistence.Tests and Antiphon.Tests")]
    public void Reclassified_split_halves_compile_once_in_the_projects_the_row_names(string shape, string expected)
    {
        const string moved = "Antiphon.Tests.Scripts";
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            Write(root, "docs/superpowers/plans/2026-11-26-card-2082-candidate-roster.json", JsonSerializer.Serialize(new
            {
                fixtures = new[] { new { assembly = CensusAssemblies.Main, type = "Fixture.Product.Tests", methods = new object[][] { ["Check", 0, 0, 0, "SPLIT"] } } },
                implementation = new Dictionary<string, object>
                {
                    [CensusAssemblies.Main + "/Fixture.Product.Tests/Check"] = new
                    {
                        status = "reclassified", project = CensusAssemblies.Persistence, owner = "Fixture.Migrations.ModelTests/Check", reason = "fixture",
                        ordinaryProject = shape == "unlisted-project" ? "Antiphon.Unlisted.Tests" : moved,
                    },
                },
                earlierMixed = new { fixtures = Array.Empty<object>() },
            }));
            LiveLaneNode Destination(string project) => new()
            {
                Project = project, Namespace = "Fixture.Migrations", Type = "ModelTests", Method = "Check", Uid = "destination", Categories = ["Unit"],
            };
            LiveLaneNode Retained(string project) => new()
            {
                Project = project, Namespace = "Fixture.Product", Type = "Tests", Method = "Check", Uid = "retained", Categories = ["Unit"],
            };
            LiveLaneNode[] nodes = shape switch
            {
                "retained-missing" => [Destination(CensusAssemblies.Persistence)],
                "retained-twice" => [Destination(CensusAssemblies.Persistence), Retained(moved), Retained(CensusAssemblies.Main)],
                "retained-elsewhere" => [Destination(CensusAssemblies.Persistence), Retained(CensusAssemblies.Main)],
                "destination-twice" => [Destination(CensusAssemblies.Persistence), Destination(CensusAssemblies.Main), Retained(moved)],
                _ => [Destination(CensusAssemblies.Persistence), Retained(moved)],
            };
            string.Join('|', RepositoryInvariantRosterAudit.Check(root, CensusAssemblies.Main, nodes)).ShouldBe(expected);
        }
        finally { OwnedTempRoot.Release(root); }
    }

    // Its children are the CensusAssemblies test listings (owned temp roots), shared with
    // HistoricalCheckpointCaseSelectionTests.
    [Test]
    [ParallelLimiter<RepositoryReaderSpawnLimit>]
    public void C2082_Compiled_cases_match_the_roster()
    {
        // CARD-2082 follow-up: applied owners may compile in Antiphon.Tests.Invariants or here, and the reclassified
        // migration and model checks are ordinary cases of Antiphon.Server.Persistence.Tests.
        var failures = RepositoryInvariantRosterAudit.Check(DockerStackDocuments.RepoRoot, CensusAssemblies.Main,
            CensusAssemblies.Cases(CensusAssemblies.Main, CensusAssemblies.Self, CensusAssemblies.Checkpoints, CensusAssemblies.CheckpointContracts,
                CensusAssemblies.Invariants, CensusAssemblies.Persistence, CensusAssemblies.HostCleanup, CensusAssemblies.Core,
                CensusAssemblies.ReceiptScan, CensusAssemblies.DataRetention, CensusAssemblies.ContextCompaction, CensusAssemblies.Settings, CensusAssemblies.InstructionBundles, CensusAssemblies.OperatorCli, CensusAssemblies.Desktop, CensusAssemblies.ServerStack, CensusAssemblies.LandPublication, CensusAssemblies.Release, CensusAssemblies.Scripts,
                CensusAssemblies.TestHarness, CensusAssemblies.PhoneHome, CensusAssemblies.RunnerSettlement, CensusAssemblies.Herdr, CensusAssemblies.Sessions,
                CensusAssemblies.ServerGit, CensusAssemblies.WorktreeCleanup));
        failures.ShouldBeEmpty(string.Join('\n', failures));

        var migrationChecks = CensusAssemblies.Cases(CensusAssemblies.Persistence).Where(test => test.Namespace == "Antiphon.Tests.Migrations").ToArray();
        migrationChecks.ShouldNotBeEmpty("the reclassified migration and model checks compile in Persistence.Tests");
        migrationChecks.ShouldAllBe(test => !test.Categories.Contains("RepositoryInvariant"), "migration checks are ordinary Persistence cases");

        var landNonCodeSkip = CensusAssemblies.Cases(CensusAssemblies.Main)
            .Where(test => test.Namespace + "." + test.TypeOrClass == "Antiphon.Tests.Invariants.LandNonCodeSkipInvariantTests").ShouldHaveSingleItem();
        landNonCodeSkip.Categories.Order(StringComparer.Ordinal).ToArray()
            .ShouldBe(["Integration", "RepositoryInvariant", "Slow"], customMessage: landNonCodeSkip.Uid);
    }

    private static void Write(string root, string relative, string text)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }
}
