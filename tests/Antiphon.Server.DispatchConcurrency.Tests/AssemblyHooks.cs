using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // The policy is read under one advisory lock, and the classes that create or dispatch tasks run one at a time under its key.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 1;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check each limiter in the assembly that owns it: these classes create tasks in a scratch repository or walk siblings.
        foreach (var type in new[] { typeof(DispatchConcurrencyAdmissionTests), typeof(DispatchConcurrencyDispatchTests), typeof(DispatchConcurrencyPipelineTests) })
            if (!Attribute.IsDefined(type, typeof(ParallelLimiterAttribute<GitProcessSpawnLimit>)))
                throw new InvalidOperationException($"{type.Name} must carry [ParallelLimiter<GitProcessSpawnLimit>].");
        return WebTestAssemblyBootstrap.InitializeAsync(context);
    }

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();
}
