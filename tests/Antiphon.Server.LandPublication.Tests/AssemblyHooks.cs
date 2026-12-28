using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // Every case owns its repositories and its database. Four is the width of the git lane.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 4;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check each limiter in the assembly that owns it.
        RequireLimiter<ProcessSpawnLimit>(typeof(AgentTaskLandCheckpointWorkerTests), typeof(AgentTaskLandNotificationRecoveryTests),
            typeof(AgentTaskLandRecoveryTests), typeof(WorkerModeTests));
        RequireLimiter<GitProcessSpawnLimit>(typeof(AgentTaskLandActiveSourceClaimTests), typeof(AgentTaskLandAdoptionTests), typeof(AgentTaskLandPublicationTests),
            typeof(AgentTaskLandStageOutcomeTests), typeof(LandDispatchHandoffTests), typeof(LandRestartReplayTests),
            typeof(RepairSourceDispatchTests), typeof(RepairSourceLandRefusalTests), typeof(RepairSourceRecoveryLandingTests),
            typeof(RepairSourceSettlementTests), typeof(StartRefRepairAdoptionTests));
        return WebTestAssemblyBootstrap.InitializeAsync(context, TestWorkerModes.Modes.RunRequestedAsync, WebTestAssemblyBootstrap.WarmBridgeModel);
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
