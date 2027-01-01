using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // The launch, brief recovery and web fixtures share a PostgreSQL server; each test owns its schema or reads only its
    // own rows. Four at once gave the same results as one (2027-01-01).
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 4;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check the limiter in the assembly that owns it: this class runs git in a repository of its own.
        if (!Attribute.IsDefined(typeof(SourceBundleManifestTests), typeof(ParallelLimiterAttribute<GitProcessSpawnLimit>)))
            throw new InvalidOperationException($"{nameof(SourceBundleManifestTests)} must carry [ParallelLimiter<{nameof(GitProcessSpawnLimit)}>].");
        return WebTestAssemblyBootstrap.InitializeAsync(context, warmAdditionalModel: WebTestAssemblyBootstrap.WarmBridgeModel);
    }

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();
}
