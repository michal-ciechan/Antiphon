using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context) =>
        WebTestAssemblyBootstrap.InitializeAsync(context, warmAdditionalModel: WebTestAssemblyBootstrap.WarmBridgeModel);

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();
}
