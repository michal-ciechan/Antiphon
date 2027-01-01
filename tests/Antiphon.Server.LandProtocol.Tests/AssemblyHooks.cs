using Antiphon.Tests.Application;
using Antiphon.Tests.Infrastructure;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // Every test owns its schema and its temporary repositories. Four is the widest limiter these classes carry, and the
    // timeouts of AgentTaskLandSourcePersistenceTests were measured at four.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 4;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check each limiter in the assembly that owns it. AgentTaskLandIndexLockTests starts only git but stays strict (CARD-1421).
        RequireLimiter<ProcessSpawnLimit>(typeof(AgentTaskLandIndexLockTests), typeof(AgentTaskLandSourceFreshnessRealGitTests),
            typeof(AgentTaskLandVerifierTests), typeof(LandNonCodeSkipTests), typeof(LandWarmArtifactsTests), typeof(LandVerificationWindowTests),
            typeof(LandVerificationWindowNativeTests), typeof(LandVerificationLeaseWindowTests));
        RequireLimiter<GitProcessSpawnLimit>(typeof(AgentTaskLandAdmissionTests), typeof(AgentTaskLandBoundaryTests),
            typeof(AgentTaskLandConcurrencyTests), typeof(AgentTaskLandIdentityMatrixTests), typeof(AgentTaskLandLocalContainmentTests),
            typeof(AgentTaskLandTargetRaceTests), typeof(ControlledLandingRemovalReadTests),
            typeof(LandingGitBatchingTests), typeof(LandingSourceFreshnessTests), typeof(LandReplacementApprovalTests),
            typeof(LandRequestWriteDiagnosticTests), typeof(SettlementSyncDebtLandingTests), typeof(StartRefAvailabilityTests));
        RequireLimiter<LandSourcePersistenceLoadLimit>(typeof(AgentTaskLandSourcePersistenceTests));
        // CARD-1439: these classes only use the controlled harness, start no process and must not wait in a process lane.
        RequireNoLimiter(typeof(AgentTaskLandAdmissionControlledTests), typeof(AgentTaskLandConcurrencyControlledTests),
            typeof(AgentTaskLandSourceFreshnessTests), typeof(AgentTaskLandBoundaryControlledTests),
            typeof(AgentTaskLandIndexLockControlledTests), typeof(AgentTaskLandTargetRaceControlledTests),
            typeof(AgentTaskLandPreparationIdentityTests));
        // Its two cases build real repositories. The other cases of the class start no process and do not wait.
        RequireMethodLimiter<GitProcessSpawnLimit>(typeof(AgentTaskLandApprovalRecoveryTests),
            nameof(AgentTaskLandApprovalRecoveryTests.C494_GuardsAreScopedToTheirOwnOperation));
        RequireMethodLimiter<ProcessSpawnLimit>(typeof(LandBuildTargetTests),
            nameof(LandBuildTargetTests.Root_folder_matches_dotnet_build));
        return WebTestAssemblyBootstrap.InitializeAsync(context);
    }

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();

    private static void RequireLimiter<TLimit>(params Type[] types) where TLimit : TUnit.Core.Interfaces.IParallelLimit, new()
    {
        foreach (var type in types)
            if (!Attribute.IsDefined(type, typeof(ParallelLimiterAttribute<TLimit>)))
                throw new InvalidOperationException($"{type.Name} must carry [ParallelLimiter<{typeof(TLimit).Name}>].");
    }

    private static void RequireMethodLimiter<TLimit>(Type type, string method) where TLimit : TUnit.Core.Interfaces.IParallelLimit, new()
    {
        if (!Attribute.IsDefined(type.GetMethod(method)!, typeof(ParallelLimiterAttribute<TLimit>)))
            throw new InvalidOperationException($"{type.Name}.{method} must carry [ParallelLimiter<{typeof(TLimit).Name}>].");
    }

    private static void RequireNoLimiter(params Type[] types)
    {
        foreach (var type in types)
            if (type.GetCustomAttributes(inherit: false).Any(a => a.GetType() is { IsGenericType: true } t
                && t.GetGenericTypeDefinition() == typeof(ParallelLimiterAttribute<>)))
                throw new InvalidOperationException($"{type.Name} starts no process and must not carry [ParallelLimiter<>].");
    }
}
