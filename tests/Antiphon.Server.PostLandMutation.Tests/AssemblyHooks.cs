using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // The tests own their databases and repositories. The git lane of PostLandMutationDeliveryTests could use two to four.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 1;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check each limiter in the assembly that owns it.
        RequireLimiter<ProcessSpawnLimit>(typeof(DispatcherLeaseSpanTests), typeof(MutationDispatchTests), typeof(PostLandMutationCleanupTests),
            typeof(PostLandMutationCustodyTests), typeof(PostLandMutationDeliveryWorkerTests), typeof(PostLandMutationWorktreeTests),
            typeof(SourceLandingCapabilityDeferTests), typeof(VerificationCleanupPostgresTests));
        RequireLimiter<GitProcessSpawnLimit>(typeof(PostLandMutationDeliveryTests));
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
