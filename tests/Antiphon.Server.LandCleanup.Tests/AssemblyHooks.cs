using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // Every test owns its schema and its temporary repositories. Four is the widest limiter these classes carry.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 4;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check each limiter in the assembly that owns it.
        RequireLimiter<ProcessSpawnLimit>(typeof(AgentTaskLandHalfResetWindowsTests), typeof(AgentTaskLandRegistrationSafetyWindowsTests),
            typeof(AgentTaskLandRemoteSourceRetentionDTests), typeof(AgentTaskWorktreeLockOutcomeTests));
        RequireLimiter<GitProcessSpawnLimit>(typeof(AgentTaskLandAdoptionConcurrencyTests), typeof(AgentTaskLandCheckpointMatrixTests),
            typeof(AgentTaskLandCleanupSafetyTests), typeof(AgentTaskLandHalfResetTests), typeof(AgentTaskLandPersistenceFailureTests),
            typeof(AgentTaskLandRegistrationSafetyTests), typeof(AgentTaskLandRemovalMatrixTests), typeof(AgentTaskLandRemoteSourceRetentionATests),
            typeof(AgentTaskLandRemoteSourceRetentionBTests), typeof(AgentTaskLandRemoteSourceRetentionCTests),
            typeof(AgentTaskLandBareRepositoryCleanupTests), typeof(AgentTaskLandNestedRepositoryCleanupTests), typeof(AgentTaskLandRefusedRetryTests),
            typeof(LandRefRetentionTests));
        // CARD-1514: the worker-death cases start a copy of their own test assembly, so they stay in the strict
        // AgentTaskLandCheckpointWorkerTests of Antiphon.Tests and not in this git-only matrix.
        if (typeof(AgentTaskLandCheckpointMatrixTests).GetMethod("C665_WorkerDeathKeepsRecordedTreeAcrossActualRegistrationDrop") is not null)
            throw new InvalidOperationException("The worker-death cases belong to AgentTaskLandCheckpointWorkerTests.");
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
