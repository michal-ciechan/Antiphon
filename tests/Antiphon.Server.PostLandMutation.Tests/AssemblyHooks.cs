using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // Every case owns its database and its repositories, and the cases on the shared web application run alone
    // ([NotInParallel]). Four is the width of the git lane.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 4;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check each limiter in the assembly that owns it.
        RequireLimiter<ProcessSpawnLimit>(typeof(PostLandMutationDeliveryWorkerTests), typeof(VerificationCleanupPostgresTests));
        RequireLimiter<GitProcessSpawnLimit>(typeof(DispatcherLeaseSpanTests), typeof(MutationDispatchTests), typeof(PostLandMutationCleanupTests),
            typeof(PostLandMutationCustodyTests), typeof(PostLandMutationDeliveryTests), typeof(PostLandMutationWorktreeTests),
            typeof(SourceLandingCapabilityDeferTests));
        return WebTestAssemblyBootstrap.InitializeAsync(context, RunWorkerAsync, WebTestAssemblyBootstrap.WarmBridgeModel);
    }

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();

    // CARD-0646: a child that PostLandMutationDeliveryWorker starts on this assembly works on the database of its parent and
    // exits here, before the shared store opens.
    private static async Task RunWorkerAsync()
    {
        if (Environment.GetEnvironmentVariable(PostLandMutationDeliveryWorker.Marker) is { } payload)
            await OwnedWorkerExit.RunAndExitAsync(PostLandMutationDeliveryWorker.Marker, PostLandMutationDeliveryWorker.RunAsync, payload);
    }

    private static void RequireLimiter<TLimit>(params Type[] types) where TLimit : TUnit.Core.Interfaces.IParallelLimit, new()
    {
        foreach (var type in types)
            if (!Attribute.IsDefined(type, typeof(ParallelLimiterAttribute<TLimit>)))
                throw new InvalidOperationException($"{type.Name} must carry [ParallelLimiter<{typeof(TLimit).Name}>].");
    }
}
