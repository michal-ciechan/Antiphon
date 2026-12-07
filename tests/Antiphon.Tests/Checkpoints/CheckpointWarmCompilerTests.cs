using System.Diagnostics;
using Antiphon.Checkpoints;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// Operator decision 2026-12-06 (group-110): the warm compiler is a test-harness opt-in. The production driver
// keeps the cold Windows build policy, the hook runs only after that policy, and the harness touches nothing
// but a non-clean `dotnet build`.
[Category("Unit")]
public sealed class CheckpointWarmCompilerTests : CheckpointTestBase
{
    [Test]
    public async Task production_driver_keeps_the_cold_windows_build_policy()
    {
        if (!OperatingSystem.IsWindows()) Skip.Test("the cold build policy is the Windows driver policy");
        if (Environment.GetEnvironmentVariable("ANTIPHON_BUILD_MEMORY_POLICY_OPTOUT") == "1") Skip.Test("the invoking environment opted out of the build policy");
        var factory = new CapturingFactory();
        await new ProcessDriver(factory).RunAsync(new DriverRequest("dotnet", ["--version"], TempDir()), CancellationToken.None);

        var start = factory.Starts.Single();
        start.Environment["UseSharedCompilation"].ShouldBe("false");
        start.Environment["MSBUILDDISABLENODEREUSE"].ShouldBe("1");
        start.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"].ShouldBe("1");
        start.Environment.ContainsKey("SharedCompilationId").ShouldBeFalse();
    }

    [Test]
    public async Task test_start_override_runs_after_the_production_policy()
    {
        if (!OperatingSystem.IsWindows()) Skip.Test("the cold build policy is the Windows driver policy");
        if (Environment.GetEnvironmentVariable("ANTIPHON_BUILD_MEMORY_POLICY_OPTOUT") == "1") Skip.Test("the invoking environment opted out of the build policy");
        var factory = new CapturingFactory();
        string? seen = null;
        var driver = new ProcessDriver(factory)
        {
            TestStartOverride = (start, _) =>
            {
                seen = start.Environment["UseSharedCompilation"];
                start.Environment["UseSharedCompilation"] = "true";
                return Task.CompletedTask;
            },
        };
        await driver.RunAsync(new DriverRequest("dotnet", ["--version"], TempDir()), CancellationToken.None);

        seen.ShouldBe("false");
        factory.Starts.Single().Environment["UseSharedCompilation"].ShouldBe("true");
    }

    [Test]
    [Arguments("run")]
    [Arguments("msbuild")]
    [Arguments("restore")]
    public void warm_compiler_leaves_other_dotnet_verbs_untouched(string verb)
    {
        var start = new ProcessStartInfo("dotnet");
        start.ArgumentList.Add(verb);
        start.Environment["UseSharedCompilation"] = "false";
        var servers = CheckpointWarmCompiler.StartedServers;

        CheckpointWarmCompiler.Apply(start);

        start.Environment["UseSharedCompilation"].ShouldBe("false");
        start.Environment.ContainsKey("SharedCompilationId").ShouldBeFalse();
        CheckpointWarmCompiler.StartedServers.ShouldBe(servers);
    }

    private sealed class CapturingFactory : IProcessHandleFactory
    {
        public List<ProcessStartInfo> Starts { get; } = [];

        public IProcessHandle Create(ProcessStartInfo startInfo)
        {
            Starts.Add(startInfo);
            return new ImmediateHandle();
        }
    }

    private sealed class ImmediateHandle : IProcessHandle
    {
        public bool Start() => true;
        public void BeginRead(Action<string?> stdout, Action<string?> stderr) { }
        public Task WaitForExitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public bool HasExited => true;
        public int ExitCode => 0;
        public void Kill(bool entireProcessTree) { }
        public void Dispose() { }
    }
}
