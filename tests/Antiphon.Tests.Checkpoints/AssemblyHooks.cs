using Antiphon.Tests.Checkpoints;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

internal static class AssemblyHooks
{
    [Before(Assembly)]
    public static void Initialize(AssemblyHookContext context)
    {
        CheckpointTempSweepAssemblyHook.Sweep();
        CheckpointTempSweepAssemblyHook.RecordSelectedRoster(context);
    }

    // Stops the session's warm compiler server(s) (CheckpointWarmCompiler) so no process outlives the run.
    [After(Assembly)]
    public static void StopWarmCompiler() => CheckpointWarmCompiler.Shutdown();
}
