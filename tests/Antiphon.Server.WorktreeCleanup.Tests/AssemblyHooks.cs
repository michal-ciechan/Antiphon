using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

internal static class AssemblyHooks
{
    [Before(Assembly)]
    public static void Initialize() => PtyBackendEnvGuard.ClearInheritedPtyBackend();
}
