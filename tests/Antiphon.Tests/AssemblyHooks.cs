using Antiphon.Tests.Checkpoints;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

internal static partial class AssemblyHooks
{
    [Before(Assembly, Order = 1)]
    public static async Task InitializeAsync(AssemblyHookContext context)
    {
        PtyBackendEnvGuard.ClearInheritedPtyBackend();
        await TestDbFixtureAssemblyHook.InitializeAsync(context);
        CheckpointTempSweepAssemblyHook.Sweep();
        CheckpointTempSweepAssemblyHook.RecordSelectedRoster(context);
    }

    [After(Assembly)]
    public static Task DisposeAsync() => TestDbFixtureAssemblyHook.DisposeAsync();
}
