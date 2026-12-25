using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // The parking classes run one at a time under their MessageQueue key, and the ceiling sweeps read every task of their database.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 1;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check the limiter in the assembly that owns it: these classes start git or share the process lane.
        RequireLimiter<ProcessSpawnLimit>(typeof(AgentTaskOverdueDeadlineTests), typeof(BlockedTaskParkDeliveryTests), typeof(BlockedTaskParkReclaimTests), typeof(BlockedTaskParkReleaseTests),
            typeof(BlockedTaskParkReplyAdmissionTests), typeof(BlockedTaskParkResumeTests), typeof(BlockedTaskSyncRecoveryTests),
            typeof(TaskParkPublicationTests), typeof(TaskParkRunnerIdentityTests), typeof(TaskSupervisionReceiptTests));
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
