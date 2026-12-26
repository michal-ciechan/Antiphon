using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // The classes on the shared load server, most of the time here, run one at a time under their NotInParallel key.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 1;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check the limiter in the assembly that owns it: the crash cases of these classes start the host load probe.
        foreach (var type in new[] { typeof(C1514HostLoadHistoryTests), typeof(HostTopConsumerUpgradeReplayTests) })
            if (!Attribute.IsDefined(type, typeof(ParallelLimiterAttribute<ProcessSpawnLimit>)))
                throw new InvalidOperationException($"{type.Name} must carry [ParallelLimiter<ProcessSpawnLimit>].");
        return WebTestAssemblyBootstrap.InitializeAsync(context);
    }

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();
}
