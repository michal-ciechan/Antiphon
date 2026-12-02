// The moved classes keep their source namespaces (Antiphon.SessionRunner.Tests, Antiphon.Agents.Pty.Tests,
// Antiphon.Tests.Agents), and each named its own assembly's limiter as ProcessSpawnLimit. This alias points every
// one of them at this assembly's single limiter.
global using ProcessSpawnLimit = Antiphon.Agents.Codex.Tests.ProcessSpawnLimit;

using TUnit.Core.Interfaces;

namespace Antiphon.Agents.Codex.Tests;

/// <summary>
/// CARD-0208: at most one process-spawning test runs at a time in this assembly.
/// Apply <c>[ParallelLimiter&lt;ProcessSpawnLimit&gt;]</c> to every class that starts a real
/// OS child or pty-host. Other tests are unaffected.
/// The limiter is assembly-local (one limiter per test project): it cannot cap a concurrent
/// Antiphon.SessionRunner.Tests, Antiphon.Agents.Pty.Tests or Antiphon.Tests.Tui run, which have their own.
/// </summary>
public sealed class ProcessSpawnLimit : IParallelLimit
{
    public int Limit => 1;
}
