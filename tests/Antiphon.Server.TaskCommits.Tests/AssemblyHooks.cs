using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // Every case owns its repositories and its schema; the endpoint cases run one at a time in their class. Four is the
    // width of the git lane.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 4;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check each limiter in the assembly that owns it.
        RequireLimiter<ProcessSpawnLimit>(typeof(AgentReportStoreBudgetTests), typeof(AgentReportStoreLoadTests), typeof(AgentTaskCommitEndpointTests),
            typeof(DelegationWorktreeTests), typeof(LandGeneratedArtifactTests));
        RequireLimiter<GitProcessSpawnLimit>(typeof(AgentReportStoreTests), typeof(AgentTaskLocalMergeSafetyTests), typeof(CommitOnSettlePolicyTests),
            typeof(GatedCommitServiceTests), typeof(LandConflictResolverSpawnTests), typeof(LandMergeBranchWitnessTests),
            typeof(MatrixChildReceiptTests));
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
