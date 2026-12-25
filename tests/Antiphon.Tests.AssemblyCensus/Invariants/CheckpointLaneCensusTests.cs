using Antiphon.Tests.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.TestHelpers.CheckpointLaneCensus;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// The spawn-lane census of the compiled Checkpoints assemblies (CARD-1807, CARD-1810, CARD-1816). ProcessSpawnLimitTests
/// (Antiphon.Tests) holds the counterexamples of the same census, over types it emits in memory.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class CheckpointLaneCensusTests
{
    // Of the seven classes the old roster named, the source walk must still find these, and every class it finds keeps
    // the marker and the strict limiter. Unit 20 of the 2026-11-22 plan moved the other five off a ProcessStartInfo in the
    // checkout: their run-checkpoint.ps1 and validate-checkpoint-receipt.ps1 children became the row and validate verbs in
    // process. CheckpointRepeatBuildIsolationTests keeps its marker by hand (its real leg's row verb builds in the
    // checkout through the ProcessDriver, which the walk does not see); PhaseJournalKillDiagnosticTests starts no child.
    // Group-110 round 26: CheckpointSourceExecutionTests had kept its hand marker and the strict lane since unit 20 although
    // its validators had become Program.RunAsync calls; its only children are `git init` in temp roots, so it is unlimited.
    private static readonly string[] SharedCheckoutFloor =
    [
        "Antiphon.Tests.Checkpoints.CheckpointRepeatHostTests",
        "Antiphon.Tests.Checkpoints.RerunFilterHostTests",
    ];

    private static readonly string[] CheckpointSourceDirectories =
    [
        Path.Combine(CheckpointFixtures.RepoRoot, "tests", "Antiphon.Tests", "Checkpoints"),
        Path.Combine(CheckpointFixtures.RepoRoot, "tests", "Antiphon.Tests.Checkpoints.Contracts", "Checkpoints"),
    ];

    // GetTypes, not LoadableTypes: a type this host cannot load is an error, never a class left out of the census.
    private static Type[] CheckpointTypes() => [.. CensusAssemblies.LoadCheckpoints().SelectMany(assembly => assembly.GetTypes())];

    [Test]
    public void Checkpoint_tool_classes_carry_their_own_limiter()
    {
        var types = CheckpointTypes();
        var misses = CheckpointLimiterMisses(types, out var limited);
        limited.ShouldBeGreaterThan(0, "the Checkpoints namespace has process-limited classes");
        types.Where(IsCheckpointsCensusType).Where(IsSharedCheckoutChild)
            .ShouldNotBeEmpty("Checkpoints classes that start a child in the shared checkout carry [SharedCheckoutChild]");
        misses.ShouldBeEmpty(string.Join(Environment.NewLine, misses));
    }

    [Test]
    public void No_checkpoint_class_carries_two_lanes()
    {
        var both = CheckpointTypes().Where(IsCheckpointsCensusType)
            .Select(type => (Type: type, Lanes: ClassLanes(type))).Where(row => row.Lanes.Count > 1)
            .Select(row => row.Type.FullName + " carries " + string.Join(" and ", row.Lanes)).ToArray();
        both.ShouldBeEmpty(string.Join(Environment.NewLine, both));
    }

    [Test]
    public void C1810_shared_checkout_source_keeps_marker_and_strict_limiter()
    {
        // Group-110 round 16: the contract classes of the namespace compile from the contracts project's own folder.
        var starters = SharedCheckoutSourceCensus.ClassesStartingInSharedCheckout(CheckpointSourceDirectories);
        foreach (var name in SharedCheckoutFloor)
            starters.ShouldContain(name);
        var assemblies = CensusAssemblies.LoadCheckpoints();
        var misses = new List<string>();
        foreach (var name in starters)
        {
            var type = assemblies.Select(assembly => assembly.GetType(name)).FirstOrDefault(found => found is not null);
            if (type is null
                || !IsSharedCheckoutChild(type)
                || !HasSpawnLimiter(type, typeof(ProcessSpawnLimit))
                || HasSpawnLimiter(type, typeof(CheckpointToolSpawnLimit)))
            {
                misses.Add(name + " assigns CheckpointFixtures.RepoRoot to a ProcessStartInfo working directory"
                    + " and must carry [SharedCheckoutChild] and [ParallelLimiter<ProcessSpawnLimit>]");
            }
        }

        misses.ShouldBeEmpty(string.Join(Environment.NewLine, misses));
    }
}
