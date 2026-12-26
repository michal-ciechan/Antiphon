using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

internal static class AssemblyHooks
{
    // Several cases time a wait or own child processes. A wider run is possible once somebody measures it.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 1;
}
