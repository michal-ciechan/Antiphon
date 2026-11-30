using Antiphon.Tests.TestHelpers;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-1729 decision 4. A <c>[Before(Assembly)]</c> in another assembly does not run here, so this
/// assembly owns the hooks its tests relied on in Antiphon.Tests: no inherited pty backend here, and the
/// linked LibGit2ConfigIsolationAssemblyHook (libgit2 config isolation, GIT_CONFIG_NOSYSTEM for git
/// children). Nothing here boots the server, touches the database, runs a checkpoint or relaunches this
/// assembly as a worker, so there is no ProductionRunnerGuard, TestDbFixture lifecycle, checkpoint temp
/// sweep or TestWorkerModes.
/// </summary>
internal static class AssemblyHooks
{
    [Before(Assembly)]
    public static void Initialize() => PtyBackendEnvGuard.ClearInheritedPtyBackend();
}
