using Antiphon.Tests.Checkpoints;
using TUnit.Core;

namespace Antiphon.Checkpoints.LifecycleHost;

internal static class AssemblyHooks
{
    [Before(Assembly)]
    public static void Initialize(AssemblyHookContext context)
    {
        CheckpointTempSweepAssemblyHook.Sweep();
        CheckpointTempSweepAssemblyHook.RecordSelectedRoster(context);
    }
}
