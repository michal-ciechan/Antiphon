using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // Measured 2026-12-27 on the HP laptop: 1350 s and 1395 s at four, 2814 s and 2771 s at one, with the same results.
    // Every world has a repository and a database of its own.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 4;

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check the limiters in the assembly that owns them: these classes start git, powershell and cmd.
        RequireLimiter<ProcessSpawnLimit>(typeof(C0824DesktopLegacyReleaseNativeTests));
        RequireLimiter<GitProcessSpawnLimit>(typeof(C0824DesktopLegacyReleasePolicyTests), typeof(C0824DesktopLegacyReleaseSwitchTests), typeof(C1708ReflogSalvageTests),
            typeof(ReportedWorktreeReleaseTests));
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
