using Antiphon.TestSupport;
using Antiphon.Tests.Checkpoints;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.Scripts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// The guards the Checkpoints assemblies do not compile themselves: the slow-test registry, the native Linux policy
/// witness (tests/Shared holds both, with the projects that link them) and the CARD-1199 compiled roster.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class CheckpointAssemblyGuardTests
{
    [Test]
    [Arguments(CensusAssemblies.Checkpoints)]
    [Arguments(CensusAssemblies.CheckpointContracts)]
    public void Registry_matches_compiled_metadata(string project)
    {
        var assembly = CensusAssemblies.Load(project);
        var errors = TestClassificationMetadata.AssertRegistryMatches(assembly, TestClassificationMetadata.FindRegistryPath(assembly), repositoryMode: true);
        // string.ShouldBeEmpty enumerates characters, so a long mismatch truncates before the class names.
        errors.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).ShouldBeEmpty(errors);
    }

    [Test]
    [Arguments(CensusAssemblies.Checkpoints)]
    [Arguments(CensusAssemblies.CheckpointContracts)]
    public void Policy_rows_require_pinned_attribute(string project)
    {
        var assembly = CensusAssemblies.Load(project);
        var tests = Path.Combine(DockerStackDocuments.RepoRoot, "tests");
        var report = NativeLinuxPolicyWitness.Inspect(new InspectionRequest(assembly, NativeLinuxPolicyWitness.KnownSuite(assembly).ShouldNotBeNull(),
            File.ReadAllText(Path.Combine(tests, "test-execution-policy.json")),
            File.ReadAllText(Path.Combine(tests, "Shared", "NativeLinuxWindowsBaseline.json"))));
        report.Success.ShouldBeTrue(report.Text);
    }

    /// <summary>
    /// The compiled S/T identities are the 27 of <see cref="C1199CheckpointRoster"/>; test source is never scanned for this
    /// roster. ReleaseGatePlatformTests.C1199_WindowsRequiredRoster checks the policy and coverage of the same 27.
    /// </summary>
    [Test]
    public void C1199_compiled_roster_is_the_required_one()
    {
        // Group-110 round 16: the real-build half of TrackedBaseline compiles in the checkpoint-contracts suite.
        string[] classes = ["CheckpointShapeConflictTests", "CheckpointTrackedBaselineTests", "CheckpointTrackedBaselineBuildContractTests"];
        var roster = CensusAssemblies.LoadCheckpoints()
            .SelectMany(assembly => CheckpointRoster.CompiledCases(assembly, CheckpointLaneCensus.CheckpointsNamespace))
            .Where(row => classes.Contains(row.ClassName[(CheckpointLaneCensus.CheckpointsNamespace.Length + 1)..], StringComparer.Ordinal))
            .Select(row => row.ClassName + "." + row.Method)
            .ToArray();
        roster.Length.ShouldBe(27);
        roster.ShouldBe(C1199CheckpointRoster.Required, ignoreOrder: true);
    }
}
