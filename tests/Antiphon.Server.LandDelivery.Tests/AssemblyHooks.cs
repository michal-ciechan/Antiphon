using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // The landing harnesses and the bridge harness share a PostgreSQL server; each test owns its schema. Four at
    // once take half the time of one and gave the same results (2027-01-01).
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 4;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check each limiter in the assembly that owns it.
        RequireLimiter<ProcessSpawnLimit>(typeof(AgentTaskLandHoldVisibilityTests), typeof(AgentTaskLandNotificationPersistenceTests),
            typeof(AgentTaskLandNotificationParkFollowUpTests), typeof(AgentTaskLandNotificationReconcileLoadTests),
            typeof(AgentTaskLandNotificationRescanTests));
        RequireLimiter<GitProcessSpawnLimit>(typeof(AgentTaskLandDispatchYieldTests), typeof(AgentTaskLandHeldNotificationTests));
        return WebTestAssemblyBootstrap.InitializeAsync(context, warmAdditionalModel: WebTestAssemblyBootstrap.WarmBridgeModel);
    }

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();

    private static void RequireLimiter<TLimit>(params Type[] types) where TLimit : TUnit.Core.Interfaces.IParallelLimit, new()
    {
        foreach (var type in types)
            if (!Attribute.IsDefined(type, typeof(ParallelLimiterAttribute<TLimit>)))
                throw new InvalidOperationException($"{type.Name} must carry [ParallelLimiter<{typeof(TLimit).Name}>].");
    }
}
