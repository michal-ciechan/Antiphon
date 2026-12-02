using Antiphon.Tests.TestHelpers;
using TUnit.Core;

namespace Antiphon.Agents.Codex.Tests;

/// <summary>
/// A <c>[Before(Assembly)]</c> in another assembly does not run here, so this assembly owns the hook its moved tests
/// relied on in Antiphon.SessionRunner.Tests, Antiphon.Agents.Pty.Tests, Antiphon.Tests.Tui and
/// Antiphon.Server.Runners.Tests: no inherited pty backend (CARD-0045). Nothing here boots the server Program, opens a
/// database, registers a pty-host log root or runs a checkpoint, so there is no ProductionRunnerGuard, TestDbFixture
/// lifecycle, PtyHostLeakSweep or checkpoint temp sweep.
/// </summary>
internal static class AssemblyHooks
{
    [Before(Assembly)]
    public static void Initialize() => PtyBackendEnvGuard.ClearInheritedPtyBackend();
}
