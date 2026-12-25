using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // The pin, reply style, policy refresh and web fixtures share a PostgreSQL server.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 1;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // The bundle tests start git themselves. Task creation starts it through DelegationWorkspaceResolver.
        // Check the limiter in the assembly that owns it.
        foreach (var type in new[]
        {
            typeof(DeliverableBundleServiceTests), typeof(AgentNamePinTests), typeof(RolePolicyInvalidValuesCreateTests),
        })
            if (!Attribute.IsDefined(type, typeof(ParallelLimiterAttribute<ProcessSpawnLimit>)))
                throw new InvalidOperationException($"{type.Name} must carry [ParallelLimiter<ProcessSpawnLimit>].");
        return WebTestAssemblyBootstrap.InitializeAsync(context, warmAdditionalModel: WebTestAssemblyBootstrap.WarmBridgeModel);
    }

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();
}
