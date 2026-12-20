using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Web test assemblies link ProductionRunnerGuardAssemblyHook at order 0, then call this
/// from their order 1 assembly hook. TUnit discovers assembly hooks in the consumer only.
/// </summary>
public static class WebTestAssemblyBootstrap
{
    public static async Task InitializeAsync(AssemblyHookContext context,
        Func<Task>? beforeDatabase = null, Action? warmAdditionalModel = null)
    {
        PtyBackendEnvGuard.ClearInheritedPtyBackend();
        if (beforeDatabase is not null)
            await beforeDatabase();
        await TestDbFixture.InitializeAsync(context, warmAdditionalModel);
    }

    public static Task DisposeAsync() => TestDbFixture.DisposeAsync();
}
