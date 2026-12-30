using Antiphon.Tests.Application;
using Antiphon.Tests.Infrastructure;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // Every case owns its repositories and its database. Four is the width of the git lane.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 4;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check each limiter in the assembly that owns it.
        RequireLimiter<ProcessSpawnLimit>(typeof(C1818RepositoryMaintenanceStatusTests), typeof(C2696BuildOutputPruneNativeTests), typeof(CardWorktreeMirrorCleanupTests),
            typeof(GitWorkspaceRepositoryProbeTests), typeof(RepositoryChildAdmissionTests), typeof(RepositoryChildRecoveryTests), typeof(RepositoryGitMaintenanceTests),
            typeof(RepositoryMutationLeaseTests), typeof(ScratchCheckoutTests), typeof(WorkerModeTests), typeof(WorktreeResidueRecoveryTests));
        RequireLimiter<GitProcessSpawnLimit>(typeof(C0824PublishedBranchDeletionTests), typeof(C2696BuildOutputPruneTests), typeof(CardDoneWorktreeCleanupTests),
            typeof(CardWorktreeCleanupRecoveryTests), typeof(CompletedCardWorktreeRemovalTests), typeof(RepoToplevelFidelityTests), typeof(RepositoryChildJournalInspectorTests), typeof(RepositoryMaintenanceTests),
            typeof(RepositoryMutationLeaseOwnerTests), typeof(SettledWorktreeRemovalTests), typeof(TaskWorktreeRetirementTests),
            typeof(WorktreeGuardedCleanupTests), typeof(WorktreeLandingCleanupRetryTests), typeof(WorktreeRemovalAuthorityTests),
            typeof(WorktreeResiduePublicationLaneTests), typeof(WorktreeResidueSweepTests));
        return WebTestAssemblyBootstrap.InitializeAsync(context, TestWorkerModes.Modes.RunRequestedAsync, WebTestAssemblyBootstrap.WarmBridgeModel);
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
