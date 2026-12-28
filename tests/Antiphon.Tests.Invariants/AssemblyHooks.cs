using Antiphon.Tests.Checkpoints;
using Antiphon.Tests.Invariants;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// CARD-1729 decision 4. A <c>[Before(Assembly)]</c> in another assembly does not run here. The CheckpointTestBase
/// classes of this project need the checkpoint temp sweep and the selected-roster record that Antiphon.Tests and
/// Antiphon.Tests.Checkpoints run. No class here needs PostgreSQL, a pty or the production-runner boot guard.
/// </summary>
internal static class AssemblyHooks
{
    [Before(Assembly)]
    public static void Initialize(AssemblyHookContext context)
    {
        // The lane row ProcessSpawnLimitTests held while the class was in Antiphon.Tests: the version row reads one shell.
        var reader = typeof(GrokRunnerImageContractTests).GetMethod(nameof(GrokRunnerImageContractTests.Image_version_row_accepts_only_the_successful_qualified_version))!;
        if (!Attribute.IsDefined(reader, typeof(ParallelLimiterAttribute<RepositoryReaderSpawnLimit>)))
            throw new InvalidOperationException($"{reader.Name} must carry [ParallelLimiter<RepositoryReaderSpawnLimit>].");
        CheckpointTempSweepAssemblyHook.Sweep();
        CheckpointTempSweepAssemblyHook.RecordSelectedRoster(context);
    }
}
