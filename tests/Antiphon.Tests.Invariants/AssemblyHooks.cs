using Antiphon.Tests.Checkpoints;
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
        CheckpointTempSweepAssemblyHook.Sweep();
        CheckpointTempSweepAssemblyHook.RecordSelectedRoster(context);
    }
}
