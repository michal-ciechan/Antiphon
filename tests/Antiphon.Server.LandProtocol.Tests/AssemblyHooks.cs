using Antiphon.Tests.Application;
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
        RequireLimiter<ProcessSpawnLimit>(typeof(AgentTaskLandIndexLockTests), typeof(AgentTaskLandSourceFreshnessTests),
            typeof(AgentTaskLandVerifierTests));
        RequireLimiter<GitProcessSpawnLimit>(typeof(AgentTaskLandAdmissionTests), typeof(AgentTaskLandApprovalRecoveryTests),
            typeof(AgentTaskLandBoundaryTests), typeof(AgentTaskLandConcurrencyTests), typeof(AgentTaskLandIdentityMatrixTests),
            typeof(AgentTaskLandLocalContainmentTests), typeof(AgentTaskLandPreparationIdentityTests), typeof(AgentTaskLandTargetRaceTests));
        RequireLimiter<LandSourcePersistenceLoadLimit>(typeof(AgentTaskLandSourcePersistenceTests));
        // CARD-1439: this class only calls the controlled harness, starts no process and must not wait in a process lane.
        RequireNoLimiter(typeof(Antiphon.Tests.Infrastructure.LandingAdmissionControlTests));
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

    private static void RequireNoLimiter(Type type)
    {
        if (type.GetCustomAttributes(inherit: false).Any(a => a.GetType() is { IsGenericType: true } t
            && t.GetGenericTypeDefinition() == typeof(ParallelLimiterAttribute<>)))
            throw new InvalidOperationException($"{type.Name} starts no process and must not carry [ParallelLimiter<>].");
    }
}
