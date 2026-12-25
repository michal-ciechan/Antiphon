using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // The standing agent sweeps read every agent of their database, so most classes are NotInParallel.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 1;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check the limiter in the assembly that owns it: this class starts git.
        if (!Attribute.IsDefined(typeof(AgentTaskStandingAgentDispatchTests), typeof(ParallelLimiterAttribute<ProcessSpawnLimit>)))
            throw new InvalidOperationException($"{nameof(AgentTaskStandingAgentDispatchTests)} must carry [ParallelLimiter<ProcessSpawnLimit>].");
        return WebTestAssemblyBootstrap.InitializeAsync(context, warmAdditionalModel: WebTestAssemblyBootstrap.WarmBridgeModel);
    }

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();
}
