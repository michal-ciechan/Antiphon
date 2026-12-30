using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// CARD-1729 decision 4. A <c>[Before(Assembly)]</c> in another assembly does not run here, so this assembly owns
/// the hooks its tests relied on in Antiphon.Tests: no inherited pty backend, the boot guard that keeps every
/// Program boot away from the production runner, and the database lifecycle (the profile and discovery tests use
/// TestDbFixture). The libgit2 config isolation hook is linked. Nothing here runs a checkpoint or relaunches this
/// assembly as a worker, so there is no checkpoint temp sweep or roster record.
/// </summary>
internal static class AssemblyHooks
{
    [Before(Assembly)]
    public static async Task InitializeAsync(AssemblyHookContext context)
    {
        PtyBackendEnvGuard.ClearInheritedPtyBackend();
        ProductionRunnerGuard.PointEveryProgramBootAwayFromTheProductionRunner();
        await TestDbFixture.InitializeAsync(context);
    }

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();
}