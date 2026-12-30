using Antiphon.Checkpoints;
using Antiphon.Tests.Checkpoints;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

internal static class AssemblyHooks
{
    // Round 8a: the test host's dotnet children (fixture builds, msbuild graph evaluations, dotnet run, the fixture
    // test hosts) send no .NET CLI or Microsoft.Testing.Platform telemetry and print no first-run banner. Each telemetry
    // send costs about 100 ms per CLI start and is outbound HTTPS nothing asked for. Test-only: product defaults are
    // unchanged, and a value already set by the caller is kept.
    internal static readonly string[] QuietDotnetVariables =
        ["DOTNET_CLI_TELEMETRY_OPTOUT", "TESTINGPLATFORM_TELEMETRY_OPTOUT", "DOTNET_NOLOGO"];

    // Group-110 round 12: TUnit dispatches tests in class-name order into MaximumParallelTests workers (default
    // 4 x logical cores, 32 on the 8-logical desktop), and a test that waits for its ParallelLimiter lane keeps its
    // worker while it waits. With about 430 tests on the tool (3 wide), git (2) and process (1) lanes, those waiters
    // filled the 32 workers: the unlimited tests ran in the last 80 s instead of beside the lanes, the process lane
    // started only at 70 s and SafeDeleteTrackedPathDifferential at 171 s (the run's tail). 96 workers keep enough
    // free workers past the waiters (194 s -> 169 s measured, same peak free concurrency). The lanes still bound the
    // real work. A --maximum-parallel-tests flag or TUNIT_MAX_PARALLEL_TESTS still wins (TUnit precedence).
    internal const int MinimumParallelTests = 96;

    [Before(TestDiscovery)]
    public static void RaiseParallelTestCeiling(BeforeTestDiscoveryContext context)
    {
        context.Settings.Parallelism.MaximumParallelTests ??= Math.Max(MinimumParallelTests, Environment.ProcessorCount * 4);
    }

    [Before(Assembly)]
    public static void Initialize(AssemblyHookContext context)
    {
        // Exercise the default file cap in this host and its children, even when the enclosing
        // qualification run allows larger evidence files.
        Environment.SetEnvironmentVariable(EvidenceContentPolicy.FileLimitVariable, null);
        foreach (var name in QuietDotnetVariables)
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
                Environment.SetEnvironmentVariable(name, "1");
        // Round 41: the tool's own start setting (Program.Main), so the in-process git probes run as in the tool: they
        // share this host's console, no conhost.exe each.
        Antiphon.GitInProcess.GitProbeConsole.ShareHostConsole();
        CheckpointTempSweepAssemblyHook.Sweep();
        CheckpointTempSweepAssemblyHook.RecordSelectedRoster(context);
    }

    // Stops the session's warm compiler server(s) (CheckpointWarmCompiler) so no process outlives the run.
    [After(Assembly)]
    public static void StopWarmCompiler() => CheckpointWarmCompiler.Shutdown();
}
