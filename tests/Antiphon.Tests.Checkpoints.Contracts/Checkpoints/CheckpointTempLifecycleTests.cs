using System.Diagnostics;
using Antiphon.Checkpoints;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointTempLifecycleTests : CheckpointTestBase
{
    [Test]
    [Arguments("exit")]
    [Arguments("deadline")]
    [Arguments("cancel")]
    [Timeout(60_000)]
    public async Task Controller_reaches_the_test_host(string end, CancellationToken cancellationToken)
    {
        var directory = TempDir();
        var ready = Path.Combine(directory, "ready");
        var request = new DriverRequest("dotnet", [TestHelperOutput.PathOf("Antiphon.Checkpoints.LifecycleHost"),
            "--treenode-filter", "/*/*/LifecycleHostTests/controlled_host", "--report-trx", "--results-directory", directory],
            directory, Environment: new Dictionary<string, string> { ["C2859_READY"] = ready, ["C2859_END"] = end });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var deadline = TimeSpan.FromMinutes(1);
        var run = RowTimeout.RunWithDeadlineAsync(new ProcessDriver(), request, deadline, clock, stop.Token);
        try
        {
            while (!File.Exists(ready) && !run.IsCompleted) await Task.Delay(25, cancellationToken);
            if (!File.Exists(ready)) throw new InvalidOperationException("host never started: " + await run);
            var marker = File.ReadAllLines(ready);
            if (end == "exit")
            {
                var result = await run;
                result.ExitCode.ShouldBe(7, result.Stdout + result.Stderr);
            }
            else
            {
                using var host = Process.GetProcessById(int.Parse(marker[0]));
                host.HasExited.ShouldBeFalse();
                if (end == "deadline")
                {
                    clock.Advance(deadline);
                    (await run).TimedOut.ShouldBeTrue();
                }
                else
                {
                    stop.Cancel();
                    await Should.ThrowAsync<OperationCanceledException>(async () => await run);
                }
                host.WaitForExit(5000).ShouldBeTrue("the test host survived its controller");
            }
            if (OperatingSystem.IsLinux())
            {
                marker[1].ShouldStartWith("/tmp/aslot-");
                Directory.Exists(marker[1]).ShouldBeFalse("the row retained the host lease");
            }
        }
        finally
        {
            stop.Cancel();
            try { await run; } catch (OperationCanceledException) { }
        }
    }

    [Test]
    public Task passing_test_runs_teardown() => Verify("LifecycleHostTests", "passing", 1, success: true);

    [Test]
    public Task assertion_failure_runs_teardown() => Verify("LifecycleHostTests", "assertion_failure", 1);

    [Test]
    public Task cancellation_runs_teardown() => Verify("LifecycleHostTests", "cancellation", 1);

    [Test]
    public Task setup_failure_runs_teardown() => Verify("LifecycleSetupFailureTests", "setup_failure", 1);

    [Test]
    public Task multiple_roots_run_teardown() => Verify("LifecycleHostTests", "multiple_roots", 2, success: true);

    [Test]
    public Task early_assertion_still_joins_owned_child() => Verify("LifecycleHostTests", "early_assertion_with_child", 1,
        verifyChild: true);

    [Test]
    public async Task passing_host_reports_are_removed_with_the_owned_sandbox()
    {
        var scope = new CheckpointTestScope();
        var sandbox = scope.TempDir();
        // The helper's folder is its own build output: whoever ran the host by hand may have left reports there.
        var own = TestHelperOutput.PathOf("Antiphon.Checkpoints.LifecycleHost", "TestResults");
        var before = Reports(own);
        try
        {
            await Verify("LifecycleHostTests", "passing", 1, success: true,
                sandbox: sandbox, registerChild: scope.Register);
            var reports = Path.Combine(sandbox, "TestResults");
            Directory.Exists(reports).ShouldBeTrue("the child must write reports inside its owned sandbox");
            Directory.GetFiles(reports, "*.html", SearchOption.AllDirectories).Length.ShouldBe(1);
            Reports(own).ShouldBe(before, "the helper's build output must remain unchanged");
        }
        finally
        {
            await scope.DisposeAsync();
        }
        Directory.Exists(sandbox).ShouldBeFalse("scope disposal must reclaim the child report too");
    }

    private static string[] Reports(string directory) =>
        Directory.Exists(directory) ? Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray() : [];

    private async Task Verify(string className, string method, int expectedRoots, bool success = false,
        bool verifyChild = false, string? sandbox = null, Action<Process>? registerChild = null)
    {
        sandbox ??= TempDir();
        var inventory = Path.Combine(sandbox, "roots.txt");
        var childPid = Path.Combine(sandbox, "child-pid.txt");
        var hostDll = TestHelperOutput.PathOf("Antiphon.Checkpoints.LifecycleHost");
        File.Exists(hostDll).ShouldBeTrue("lifecycle host must be staged by the parent build");
        var psi = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { hostDll, "--treenode-filter", $"/*/*/{className}/{method}",
                "--results-directory", Path.Combine(sandbox, "TestResults") },
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.Environment["TMPDIR"] = sandbox;
        psi.Environment["TEMP"] = sandbox;
        psi.Environment["TMP"] = sandbox;
        // The host puts a socket into its temp directory, and on macOS the path of a socket has at most 103 bytes.
        if (OperatingSystem.IsMacOS()) psi.Environment["TESTINGPLATFORM_PIPE_DIRECTORY"] = "/tmp";
        psi.Environment["C804_LIFECYCLE_ROOTS"] = inventory;
        psi.Environment["C804_LIFECYCLE_CHILD_PID"] = childPid;
        psi.Environment.Remove("C804_ROSTER_FILE");
        using var process = Process.Start(psi)!;
        (registerChild ?? RegisterCheckpointChild)(process);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
        var output = await stdout + "\n" + await stderr;
        (process.ExitCode == 0).ShouldBe(success, output);
        File.Exists(inventory).ShouldBeTrue(output);
        var roots = File.ReadAllLines(inventory);
        roots.Length.ShouldBe(expectedRoots, output);
        foreach (var root in roots) Directory.Exists(root).ShouldBeFalse(output);
        if (verifyChild)
        {
            File.Exists(childPid).ShouldBeTrue(output);
            var pid = int.Parse(File.ReadAllText(childPid));
            try
            {
                using var child = Process.GetProcessById(pid);
                child.HasExited.ShouldBeTrue("fixture teardown must join the child");
            }
            catch (ArgumentException) { }
        }
    }
}
