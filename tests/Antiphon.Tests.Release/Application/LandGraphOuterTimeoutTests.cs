using System.Diagnostics;
using System.IO.Abstractions;
using System.IO.Pipes;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class LandGraphOuterTimeoutTests
{
    [Test]
    public async Task OuterTimeoutRemovesOnlyTheCopyAlreadyInPassTwo()
    {
        using var fixture = NightlyFixture.Create("c2898");
        await using var source = await LandGraphEvaluationTests.AuditRepo.CreateAsync(new()
        {
            [LandGraphAuditRun.PinsRelative] = "",
            ["App/App.csproj"] = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup></Project>""",
        });
        var repo = fixture.PathOf("repo");
        Directory.Move(source.Root, repo);
        var sibling = Directory.CreateDirectory(fixture.PathOf("antiphon-landgraph-canary-" + Guid.NewGuid().ToString("N")));
        var sentinel = Path.Combine(sibling.FullName, "keep");
        File.WriteAllText(sentinel, "another run");
        // Unix resolves a relative pipe name under TMPDIR, which the children override.
        var name = OperatingSystem.IsWindows() ? "c2898-" + Guid.NewGuid().ToString("N") : fixture.PathOf("pass2");
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var options = new LandGraphAuditRunOptions
        {
            RepoRoot = repo, ToolPath = LandGraphEvaluationTests.ToolDll(), Update = true, LandRefresh = true,
            CaptureOutput = true, TimeoutMilliseconds = LandGraphLandRefresh.AuditTimeoutMilliseconds,
            Environment = LandGraphCommandHost.Environment(new Dictionary<string, string?>
            {
                ["DOTNET_STARTUP_HOOKS"] = TestHelperOutput.PathOf("Antiphon.CustodyTestChild"),
                ["ANTIPHON_TEST_HOLD_PASS2"] = "1", ["ANTIPHON_TEST_PASS2_PIPE"] = name,
                ["TMPDIR"] = fixture.Root, ["TMP"] = fixture.Root, ["TEMP"] = fixture.Root,
            }),
        };

        string? record = null;
        string? copy = null;
        var launcher = new RecordingLauncher(launch =>
        {
            if (launch.Arguments[1] != "audit") return new WatchedLauncher().Run(launch);

            // Trigger the launcher's tree kill at the pass-two signal instead of waiting for its wall clock.
            var start = new ProcessStartInfo(launch.FileName) { WorkingDirectory = repo, UseShellExecute = false };
            foreach (var arg in launch.Arguments) start.ArgumentList.Add(arg);
            WatchedLauncher.ApplyEnvironment(start, launch.Environment);
            using var gate = Process.Start(start)!;
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var connected = pipe.WaitForConnectionAsync(deadline.Token);
                Task.WhenAny(connected, gate.WaitForExitAsync(deadline.Token)).GetAwaiter().GetResult().ShouldBeSameAs(connected);
                connected.GetAwaiter().GetResult();
                using var reader = new StreamReader(pipe, leaveOpen: true);
                record = reader.ReadLineAsync(deadline.Token).AsTask().GetAwaiter().GetResult().ShouldNotBeNull();
                copy = File.ReadAllText(record);
                File.Exists(Path.Combine(copy, "App", "App.csproj")).ShouldBeTrue(copy);
                gate.HasExited.ShouldBeFalse();
            }
            finally
            {
                if (!gate.HasExited) gate.Kill(entireProcessTree: true);
                gate.WaitForExit();
            }
            Directory.Exists(copy).ShouldBeTrue("the kill must leave a copy for the supervisor");
            return new NightlyLaunchResult { TimedOut = true, ExitCode = 1 };
        });
        var host = fixture.Host(launcher: launcher, processes: new NightlyProcessTable());
        LandGraphAuditRun.Run(options, host, new FileSystem()).ShouldBe(new LandGraphAuditResult(1, true));
        fixture.Error.ToString().ShouldContain("could not evaluate (time), graph not judged:");
        copy.ShouldNotBeNull();
        Directory.Exists(copy).ShouldBeFalse(copy);
        File.Exists(record).ShouldBeFalse(record);
        File.ReadAllText(sentinel).ShouldBe("another run");
        File.Exists(Path.Combine(repo, "App", "App.csproj")).ShouldBeTrue();
    }
}
