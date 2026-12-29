using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // Every case owns its repositories and its schema; the rigs that share a phone-home host hold the strict lane. Four is
    // the width of the git lane.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 4;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check each limiter in the assembly that owns it. C0824TransportLimiterTests checks the slot rigs, whose methods
        // carry one of two lanes.
        RequireLimiter<ProcessSpawnLimit>(typeof(C0824RefOnlyCleanupTests), typeof(C0824RefOnlyConsumerTests), typeof(C0824RefOnlyContinuationTests),
            typeof(C0824RefOnlyLandingTests), typeof(C0824RefOnlyNativeTests), typeof(C0824RefOnlyPreparationTests), typeof(C0824RefOnlyProducerLifecycleTests),
            typeof(C0824RefOnlyProvisionTests), typeof(C0824RefOnlySyncTests), typeof(C0824TransportGitTests),
            typeof(C2546WorkspaceSlotObservationTests), typeof(C2549TerminalLeaseReleaseTests), typeof(Card1619ExitConsumerTests),
            typeof(DelegateBranchDeliveryTests));
        RequireLimiter<GitProcessSpawnLimit>(typeof(C0824RefOnlyBoundaryTests), typeof(C0824RefOnlyDebtTests), typeof(C0824RefOnlyDeliverableTests),
            typeof(C0824RefOnlyIdentityTests), typeof(C0824RefOnlyReadTests),
            typeof(C0824RefOnlyReceiptTests), typeof(C0824WorkspaceSlotRoleGateTests), typeof(PendingSettlementDeliveryTests),
            typeof(RunnerCompletionProgressTests), typeof(RunnerSettlementSyncTests), typeof(RunnerSyncLeaseFairnessTests),
            typeof(RunnerTaskSettlementTests), typeof(SettlementSyncRecoveryTests));
        return WebTestAssemblyBootstrap.InitializeAsync(context, warmAdditionalModel: WebTestAssemblyBootstrap.WarmBridgeModel);
    }

    [After(Assembly)]
    public static async Task DisposeAsync()
    {
        // The dispatch fixture shares one seed repository and one phone-home host for the whole run.
        try { await RefOnlyDispatchFixture.DisposeSharedAsync(); }
        finally { await WebTestAssemblyBootstrap.DisposeAsync(); }
    }

    private static void RequireLimiter<TLimit>(params Type[] types) where TLimit : TUnit.Core.Interfaces.IParallelLimit, new()
    {
        foreach (var type in types)
            if (!Attribute.IsDefined(type, typeof(ParallelLimiterAttribute<TLimit>)))
                throw new InvalidOperationException($"{type.Name} must carry [ParallelLimiter<{typeof(TLimit).Name}>].");
    }
}
