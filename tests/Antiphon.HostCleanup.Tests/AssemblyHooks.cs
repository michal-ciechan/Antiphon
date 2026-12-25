using Antiphon.Tests.Checkpoints;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

internal static class AssemblyHooks
{
    [Before(Assembly)]
    public static void Initialize() => CheckpointTempSweepAssemblyHook.Sweep();
}
