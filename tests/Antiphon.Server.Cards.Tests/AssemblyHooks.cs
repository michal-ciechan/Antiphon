using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // The card and board service and API fixtures share a PostgreSQL server.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 1;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Two classes run git in repositories of their own, the others reach it through the server's own services. Check the
        // limiter in the assembly that owns it.
        foreach (var type in new[]
                 {
                     typeof(CardCorrectionIntegrationTests), typeof(CardIdentifierResolutionTests),
                     typeof(CardThreadServiceTests), typeof(PlanCatalogServiceTests),
                 })
            if (!Attribute.IsDefined(type, typeof(ParallelLimiterAttribute<ProcessSpawnLimit>)))
                throw new InvalidOperationException($"{type.Name} must carry [ParallelLimiter<ProcessSpawnLimit>].");
        return WebTestAssemblyBootstrap.InitializeAsync(context);
    }

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();
}
