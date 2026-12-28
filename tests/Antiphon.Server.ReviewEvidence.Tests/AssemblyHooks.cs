using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // Every case owns its repository and its database. Four is the width of the git lane.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 4;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check each limiter in the assembly that owns it.
        RequireLimiter<ProcessSpawnLimit>(typeof(AdvisoryChangePolicyTests), typeof(C2441ReviewRebindAfterLeaseBusyTests), typeof(CardReviewServiceIntegrationTests),
            typeof(LandEvidenceWarningDeliveryTests), typeof(ReviewEvidenceConsistencyTests), typeof(ReviewEvidenceDeliveryTests),
            typeof(ReviewEvidenceRecoveryEndpointTests), typeof(ReviewEvidenceRecoveryTests), typeof(ReviewEvidenceResettlementTests));
        RequireLimiter<GitProcessSpawnLimit>(typeof(C2526ReviewSubjectTests), typeof(CheckpointSourceApprovalTests), typeof(InterimVerificationLandGitTests),
            typeof(InterimVerificationLandGuardTests), typeof(InterimVerificationPolicyTests), typeof(ReviewEvidenceRebindingTests),
            typeof(ReviewEvidenceSettlementTests), typeof(VerificationRoundDeliveryTests), typeof(VerificationRoundDispatchTests),
            typeof(VerificationRoundSettlementTests));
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
