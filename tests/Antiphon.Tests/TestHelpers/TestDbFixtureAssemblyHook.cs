using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Worker dispatch and the assembly attributes stay in this project. The resilience
/// mirror links <see cref="TestDbFixture"/> and calls it from its own hook (CARD-1829).
/// </summary>
internal static class TestDbFixtureAssemblyHook
{
    public static Task InitializeAsync(AssemblyHookContext context) =>
        WebTestAssemblyBootstrap.InitializeAsync(context, RunWorkerAsync, WebTestAssemblyBootstrap.WarmBridgeModel);

    private static async Task RunWorkerAsync()
    {
        // CARD-0646: worker modes run on a parent-owned connection and exit before warm-up.
        await TestWorkerModes.Modes.RunRequestedAsync();
    }

    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync(RefOnlyDispatchFixture.DisposeSharedAsync);
}
