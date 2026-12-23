using Antiphon.Tests.AgentTui;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Preserve the strict process-spawn check in the assembly that owns the limiter.
        if (!Attribute.IsDefined(typeof(RunnerProcessProbeTests), typeof(ParallelLimiterAttribute<ProcessSpawnLimit>)))
            throw new InvalidOperationException("RunnerProcessProbeTests must carry [ParallelLimiter<ProcessSpawnLimit>].");
        return WebTestAssemblyBootstrap.InitializeAsync(context);
    }

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();
}
