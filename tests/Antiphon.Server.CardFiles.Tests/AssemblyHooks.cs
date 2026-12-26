using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // Most classes commit to a scratch repository and have a database schema of their own. The classes that sync every board of
    // the shared database are NotInParallel. Two runs each: 819 and 814 s at four, 1241 and 1066 s at one.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 4;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check each limiter in the assembly that owns it. These classes run git in their own repositories.
        RequireLimiter(typeof(ParallelLimiterAttribute<GitProcessSpawnLimit>),
            typeof(CardFileBoardLookupTests),
            typeof(CardFileGitFailureAcceptanceTests),
            typeof(CardFileIgnoreAcceptanceTests),
            typeof(CardFileIgnoreTests),
            typeof(CardFilePrivacyBoundaryAcceptanceTests),
            typeof(CardFilePrivacyConcurrencyTests),
            typeof(CardFilePrivacyHostedServiceTests),
            typeof(CardFilePrivacyOwnershipAcceptanceTests),
            typeof(CardFilePrivacyOwnershipTests),
            typeof(CardFilePrivacyPersistenceTests),
            typeof(CardFilePrivacyRecoveryTests),
            typeof(CardFilePrivacySyncAcceptanceTests),
            typeof(CardFilePrivacySyncTests),
            typeof(CardPrivateNotesBoundaryTests),
            typeof(CardTaskFilePostgresTests),
            typeof(CardTaskFileServiceTests));
        // These two also create junctions through cmd.
        RequireLimiter(typeof(ParallelLimiterAttribute<ProcessSpawnLimit>), typeof(CardFilePrivacyGitTests), typeof(CardFilePrivacyPathTests));
        return WebTestAssemblyBootstrap.InitializeAsync(context);
    }

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();

    private static void RequireLimiter(Type limiter, params Type[] types)
    {
        foreach (var type in types)
            if (!Attribute.IsDefined(type, limiter))
                throw new InvalidOperationException($"{type.Name} must carry {limiter.Name} for {limiter.GenericTypeArguments[0].Name}.");
    }
}
