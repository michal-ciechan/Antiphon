using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // Four, the width of TerminalSeatReleaseLimit: TerminalRunnerSeatReleaseTests held about half of the project's test
    // time (39 cases, each on its own database schema) and starts git under that limiter. Three runs each: 133 to 225 s at four,
    // 236 to 247 s at one, before the runner default, platform and alarm tests came. They own their schemas too.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 4;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check each limiter in the assembly that owns it. DefaultRunnerPinTests carries the strict one on two methods.
        RequireLimiter<ProcessSpawnLimit>(typeof(RunnerAlarmDeliveryTests), typeof(RunnerAlarmNotifierTests), typeof(RunnerAlarmWiringTests));
        RequireLimiter<GitProcessSpawnLimit>(typeof(RunnerAlarmCoordinatorTests), typeof(RunnerAlarmHostedServiceTests));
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
