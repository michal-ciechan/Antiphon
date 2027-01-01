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
    public Task passing_test_runs_teardown() => VerifyShared("passing", 1, "Passed");

    [Test]
    public Task assertion_failure_runs_teardown() => VerifyShared("assertion_failure", 1, "Failed");

    [Test]
    public Task cancellation_runs_teardown() => VerifyShared("cancellation", 1, "Failed");

    [Test]
    public Task setup_failure_runs_teardown() => VerifyShared("setup_failure", 1, "Failed");

    [Test]
    public Task multiple_roots_run_teardown() => VerifyShared("multiple_roots", 2, "Passed");

    [Test]
    public async Task early_assertion_still_joins_owned_child()
    {
        (await SharedHost.Value).ChildJoined.ShouldBe(true, "fixture teardown must join the child");
        await VerifyShared("early_assertion_with_child", 1, "Failed");
    }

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
            var host = await RunHost("/*/*/LifecycleHostTests/passing", sandbox, scope.Register);
            host.ExitCode.ShouldBe(0, host.Output);
            host.Roots.Count.ShouldBe(1, host.Output);
            host.Remaining.ShouldBeEmpty(host.Output);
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

    private static async Task VerifyShared(string test, int expectedRoots, string outcome)
    {
        var host = await SharedHost.Value;
        host.ExitCode.ShouldNotBe(0, "the run holds failing tests");
        host.Outcomes.Single(result => result.Test == test).Outcome.ShouldBe(outcome, host.Output);
        host.Roots.Count(root => root.Test == test).ShouldBe(expectedRoots, host.Output);
        host.Remaining.Where(root => root.Test == test).ShouldBeEmpty(host.Output);
    }

    private sealed record HostRun(int ExitCode, string Output, IReadOnlyList<(string Test, string Path)> Roots,
        IReadOnlyList<(string Test, string Path)> Remaining, IReadOnlyList<(string Test, string Outcome)> Outcomes, bool? ChildJoined);

    // One host runs the six cases one after the other; each starting its own cost a second and a half of CPU apiece.
    private static readonly Lazy<Task<HostRun>> SharedHost = new(async () =>
    {
        var scope = new CheckpointTestScope();
        try
        {
            return await RunHost("/*/*/(LifecycleHostTests)|(LifecycleSetupFailureTests)/(passing)|(assertion_failure)|(cancellation)"
                + "|(setup_failure)|(multiple_roots)|(early_assertion_with_child)", scope.TempDir(), scope.Register, trx: true);
        }
        finally { await scope.DisposeAsync(); }
    });

    private static async Task<HostRun> RunHost(string filter, string sandbox, Action<Process> registerChild, bool trx = false)
    {
        var inventory = Path.Combine(sandbox, "roots.txt");
        var childPid = Path.Combine(sandbox, "child-pid.txt");
        var results = Path.Combine(sandbox, "TestResults");
        var hostDll = TestHelperOutput.PathOf("Antiphon.Checkpoints.LifecycleHost");
        File.Exists(hostDll).ShouldBeTrue("lifecycle host must be staged by the parent build");
        var psi = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { hostDll, "--treenode-filter", filter, "--results-directory", results },
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false,
        };
        if (trx)
            foreach (var argument in new[] { "--report-trx", "--report-trx-filename", "run.trx" }) psi.ArgumentList.Add(argument);
        psi.Environment["TMPDIR"] = sandbox;
        psi.Environment["TEMP"] = sandbox;
        psi.Environment["TMP"] = sandbox;
        using var sockets = SocketFolder.Create();
        if (sockets is not null) psi.Environment["TESTINGPLATFORM_PIPE_DIRECTORY"] = sockets.Path;
        psi.Environment["TUNIT_MAX_PARALLEL_TESTS"] = "1";
        psi.Environment["C804_LIFECYCLE_ROOTS"] = inventory;
        psi.Environment["C804_LIFECYCLE_CHILD_PID"] = childPid;
        psi.Environment.Remove("C804_ROSTER_FILE");
        using var process = Process.Start(psi)!;
        registerChild(process);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
        // Before the output: a child left running holds the host's handles, and reading to the end would wait for it to go.
        bool? childJoined = File.Exists(childPid) ? Gone(int.Parse(File.ReadAllText(childPid))) : null;
        var output = await stdout + "\n" + await stderr;
        File.Exists(inventory).ShouldBeTrue(output);
        var roots = File.ReadAllLines(inventory).Select(line => line.Split('\t')).Select(line => (Test: line[0], Path: line[1])).ToList();
        var outcomes = trx
            ? TrxReport.Parse(Path.Combine(results, "run.trx")).Results.Select(result => (result.Name.Split('.')[^1], result.Outcome)).ToList() : [];
        return new HostRun(process.ExitCode, output, roots, [.. roots.Where(root => Directory.Exists(root.Path))],
            outcomes, childJoined);
    }

    /// <summary>
    /// A short folder for the host's sockets, removed with the run. The path of a Unix socket has at most 103 bytes, and
    /// the one the TRX report opens in the sandbox of a build slot had 104; macOS' own temp folder is longer still.
    /// </summary>
    private sealed class SocketFolder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(OperatingSystem.IsMacOS() ? "/tmp" : System.IO.Path.GetTempPath(),
            "c804-" + Guid.NewGuid().ToString("N")[..8]);

        private SocketFolder() => Directory.CreateDirectory(Path);

        public static SocketFolder? Create() => OperatingSystem.IsWindows() ? null : new SocketFolder();

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private static bool Gone(int pid)
    {
        try
        {
            using var child = Process.GetProcessById(pid);
            return child.HasExited;
        }
        catch (ArgumentException) { return true; }
    }
}
