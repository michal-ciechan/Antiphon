using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers;
using TUnit.Core;

namespace Antiphon.Tests.Runners;

/// <summary>
/// CARD-1729 decision 4. A <c>[Before(Assembly)]</c> in another assembly does not run here, so this assembly
/// owns the hook its tests relied on in Antiphon.Tests: no inherited pty backend. Nothing here boots the
/// server, touches the database, runs a checkpoint or relaunches this assembly as a worker, so there is no
/// ProductionRunnerGuard, TestDbFixture lifecycle, checkpoint temp sweep or TestWorkerModes.
/// </summary>
internal static class AssemblyHooks
{
    [Before(Assembly)]
    public static void Initialize() => PtyBackendEnvGuard.ClearInheritedPtyBackend();
}