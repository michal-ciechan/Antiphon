using TUnit.Core.Interfaces;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// CARD-1747: a separate lane for checkpoint-tool test classes whose children are
/// <c>dotnet</c>, <c>pwsh</c>, <c>git</c> or <c>node</c> in a fixture-owned root, and never
/// ConPTY, a fake agent or a session runtime. Apply
/// <c>[ParallelLimiter&lt;CheckpointToolSpawnLimit&gt;]</c> instead of
/// <see cref="ProcessSpawnLimit"/>. A class that starts a child with the shared checkout as
/// its working directory stays on <see cref="ProcessSpawnLimit"/>, because that checkout's
/// build outputs and git index are process-wide. Assembly-local, like
/// <see cref="ProcessSpawnLimit"/>; it is not shared across test projects.
/// <para>
/// Width is <c>Clamp(ProcessorCount * 3 / 8, 2, 3)</c>: 2 up to 7 logical processors, 3 from 8 (the
/// 8-logical desktop that runs the Windows nightly and rc). What the width protects is CPU
/// and memory, not shared state: every occupant owns its root, outputs and git repository. An
/// occupant is mostly one real cold build of a one- or two-project fixture. Each slots-off build
/// passes <c>-maxcpucount:4</c> (<c>RowRunner</c> / the unleased slot fallback), but a fixture
/// that small starts one MSBuild node, plus its compiler, so an occupant keeps roughly two to three
/// logical processors busy. Measured 2026-12-07 on an 8-logical, 4-core host (whole
/// Antiphon.Tests.Checkpoints project, 421 tests on this lane): width 2 lane span 647 s, width 3
/// 422 s, width 4 495 s with the lane's summed test time up 53% (CPU saturation, so wider is slower
/// and timing-bound tests get closer to their budgets). The scale is therefore three occupants per
/// eight logical processors, capped at 3 by default (wider was slower once CPU saturated, and a shared
/// host such as server2 overlaps several checkpoint runs). Below 8 the width stays at the CARD-1747 value of 2.
/// The override can still ask for 4.
/// The nightly and rc run one native test chunk per host at a time (NightlyChunkRunner refuses a
/// native overlap), so this lane shares the host only with this process's other lanes. The lane
/// does not take the host build slot; an rc qualification holds one lease for its whole run.
/// </para>
/// <c>ANTIPHON_TEST_CHECKPOINT_TOOL_SPAWN_LIMIT</c> (1-4) overrides the width. <c>1</c> serialises
/// this lane for bisecting, but it still runs beside the strict lane. There is no cache: the value
/// is read once when this type initializes.
/// </summary>
public sealed class CheckpointToolSpawnLimit : IParallelLimit
{
    public const string OverrideVariable = "ANTIPHON_TEST_CHECKPOINT_TOOL_SPAWN_LIMIT";

    public const int MinimumLimit = 1;

    /// <summary>The narrowest default, used below eight logical processors (the CARD-1747 width).</summary>
    public const int DefaultMinimum = 2;

    /// <summary>The widest default, reached from eight logical processors.</summary>
    public const int DefaultMaximum = 3;

    public const int MaximumLimit = 4;

    private static readonly int Resolved =
        Resolve(Environment.ProcessorCount, Environment.GetEnvironmentVariable(OverrideVariable));

    public int Limit => Resolved;

    internal static int Default(int processorCount) =>
        Math.Clamp(Math.Max(processorCount, 0) * 3 / 8, DefaultMinimum, DefaultMaximum);

    internal static int Resolve(int processorCount, string? overrideValue) =>
        int.TryParse(overrideValue?.Trim(), out var requested)
            ? Math.Clamp(requested, MinimumLimit, MaximumLimit)
            : Default(processorCount);
}

/// <summary>
/// Group-110 round 7: a narrow lane beside <see cref="CheckpointToolSpawnLimit"/> for Checkpoints classes that run
/// no real build, no checkpoint tool process and no test host: their children are git on fixture-owned repositories,
/// short cmd/sh one-liners and <c>dotnet msbuild -getItem</c> graph evaluations. <c>ProcessSpawnLimitTests</c> refuses
/// it beside another lane or on a <c>[SharedCheckoutChild]</c> class; it does not check the children.
/// Queued in the tool lane they lengthened its critical path; unlimited they ran dozens of tests at once
/// and slowed the real builds more than they saved. Width 2; <c>ANTIPHON_TEST_CHECKPOINT_GIT_SPAWN_LIMIT</c> (1-4)
/// overrides it, read once when this type initializes.
/// </summary>
public sealed class CheckpointGitSpawnLimit : IParallelLimit
{
    public const string OverrideVariable = "ANTIPHON_TEST_CHECKPOINT_GIT_SPAWN_LIMIT";

    public const int DefaultLimit = 2;

    public const int MinimumLimit = 1;

    public const int MaximumLimit = 4;

    private static readonly int Resolved = Resolve(Environment.GetEnvironmentVariable(OverrideVariable));

    public int Limit => Resolved;

    internal static int Resolve(string? overrideValue) =>
        int.TryParse(overrideValue?.Trim(), out var requested)
            ? Math.Clamp(requested, MinimumLimit, MaximumLimit)
            : DefaultLimit;
}
