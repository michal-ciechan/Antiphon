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

    [Before(Assembly)]
    public static void Initialize(AssemblyHookContext context)
    {
        foreach (var name in QuietDotnetVariables)
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
                Environment.SetEnvironmentVariable(name, "1");
        CheckpointTempSweepAssemblyHook.Sweep();
        CheckpointTempSweepAssemblyHook.RecordSelectedRoster(context);
    }

    // Stops the session's warm compiler server(s) (CheckpointWarmCompiler) so no process outlives the run.
    [After(Assembly)]
    public static void StopWarmCompiler() => CheckpointWarmCompiler.Shutdown();
}
