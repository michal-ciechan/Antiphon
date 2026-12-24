using TUnit.Core.Interfaces;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// A lane for repository invariants (<c>Antiphon.Tests.Invariants</c>) whose children only read. Allowed children:
/// read-only git verbs (<c>ls-files</c>, <c>ls-tree</c>, <c>cat-file</c>, <c>grep</c>, <c>rev-parse</c>) in the shared
/// checkout; a <c>dotnet exec --list-tests</c> listing of a built assembly, or of a staged copy, whose results and
/// capture stay in a root the test owns; and a Linux shell whose script works under its own <c>mktemp</c> folder.
/// Apply <c>[ParallelLimiter&lt;RepositoryReaderSpawnLimit&gt;]</c> instead of <see cref="ProcessSpawnLimit"/> only
/// when no child writes the checkout, its build outputs, its git index or a fixed path under it (such as
/// <c>.antiphon/live-lane-capture</c>), and no pty, fake agent, session runtime, web host or port is involved.
/// The test process must not change an environment variable or its directory. Classify by what is spawned, never by name.
/// <para>
/// On the strict lane these readers ran one at a time and were most of the rc cut's <c>tests/Antiphon.Tests</c>
/// invariant row. Measured 2026-12-24 on the 20-logical laptop: 139 s warm, of which about 113 s was that chain;
/// the parallel phase was done in 20 s. The children are CPU-bound (a test listing keeps one to two logical
/// processors busy for several seconds), so the width is <c>Clamp(ProcessorCount / 4, 2, 4)</c>: 2 on the
/// 8-logical desktop, 4 from 16. <c>ANTIPHON_TEST_REPOSITORY_READER_SPAWN_LIMIT</c> (1-8) overrides it, read once
/// when this type initializes. <c>1</c> serialises this lane for bisecting, but it still runs beside the strict lane.
/// Assembly-local like <see cref="ProcessSpawnLimit"/>; it is not shared across test projects.
/// </para>
/// </summary>
public sealed class RepositoryReaderSpawnLimit : IParallelLimit
{
    public const string OverrideVariable = "ANTIPHON_TEST_REPOSITORY_READER_SPAWN_LIMIT";

    private static readonly int Resolved =
        Resolve(Environment.ProcessorCount, Environment.GetEnvironmentVariable(OverrideVariable));

    public int Limit => Resolved;

    internal static int Resolve(int processorCount, string? overrideValue) =>
        int.TryParse(overrideValue?.Trim(), out var requested)
            ? Math.Clamp(requested, 1, 8)
            : Math.Clamp(processorCount / 4, 2, 4);
}
