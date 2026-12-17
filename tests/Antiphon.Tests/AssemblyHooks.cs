using Antiphon.Tests.Checkpoints;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

internal static partial class AssemblyHooks
{
    // Keep dotnet children quiet unless the caller has already chosen a value.
    internal static readonly string[] QuietDotnetVariables =
        ["DOTNET_CLI_TELEMETRY_OPTOUT", "TESTINGPLATFORM_TELEMETRY_OPTOUT", "DOTNET_NOLOGO"];

    // Tests waiting for a ParallelLimiter keep their TUnit workers. Leave room for other
    // tests without changing the lane limits or overriding an explicit worker count.
    internal const int MinimumParallelTests = 96;

    [Before(TestDiscovery)]
    public static void RaiseParallelTestCeiling(BeforeTestDiscoveryContext context)
    {
        context.Settings.Parallelism.MaximumParallelTests ??= Math.Max(MinimumParallelTests, Environment.ProcessorCount * 4);
    }

    [Before(Assembly, Order = 1)]
    public static async Task InitializeAsync(AssemblyHookContext context)
    {
        foreach (var name in QuietDotnetVariables)
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
                Environment.SetEnvironmentVariable(name, "1");

        PtyBackendEnvGuard.ClearInheritedPtyBackend();
        await TestDbFixtureAssemblyHook.InitializeAsync(context);
        CheckpointTempSweepAssemblyHook.Sweep();
        CheckpointTempSweepAssemblyHook.RecordSelectedRoster(context);
    }

    [After(Assembly)]
    public static Task DisposeAsync() => TestDbFixtureAssemblyHook.DisposeAsync();
}
