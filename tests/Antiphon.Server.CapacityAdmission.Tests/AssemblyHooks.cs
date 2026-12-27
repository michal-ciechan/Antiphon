using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // Half of the classes run alone (NotInParallel), because a dispatcher tick reads every queued task of its database.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 1;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check the limiter in the assembly that owns it: these two cases run git in a repository of their own.
        foreach (var name in new[]
                 {
                     nameof(CapacityAdmissionLifecycleTests.C1593_rollback_exit_keeps_reservation),
                     nameof(CapacityAdmissionLifecycleTests.C1593_committed_non_launch_exit_releases_reservation),
                 })
            if (!Attribute.IsDefined(typeof(CapacityAdmissionLifecycleTests).GetMethod(name)!, typeof(ParallelLimiterAttribute<GitProcessSpawnLimit>)))
                throw new InvalidOperationException($"{name} must carry [ParallelLimiter<{nameof(GitProcessSpawnLimit)}>].");
        return WebTestAssemblyBootstrap.InitializeAsync(context, warmAdditionalModel: WebTestAssemblyBootstrap.WarmBridgeModel);
    }

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();
}
