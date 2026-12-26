using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

internal static class AssemblyHooks
{
    // The compiler already uses several threads for one case. A wider run is possible once somebody measures it.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 1;
}
