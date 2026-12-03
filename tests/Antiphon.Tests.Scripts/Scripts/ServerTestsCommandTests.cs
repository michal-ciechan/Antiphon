using System.Diagnostics;
using Antiphon.Nightly;
using Antiphon.Scripts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class ServerTestsCommandTests
{
    private const string ServerProject = "tests/Antiphon.Tests";
    private const string PtyProject = "tests/Antiphon.Agents.Pty.Tests";

    [Test]
    public async Task Test_server_help_is_available()
    {
        var scratch = Directory.CreateTempSubdirectory("server-test-help-");
        try
        {
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = scratch.FullName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.Environment.Remove("ANTIPHON_CLI_CHECK");
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "antiphon-scripts", "Antiphon.Scripts.dll"));
            start.ArgumentList.Add("test-server");
            start.ArgumentList.Add("--help");

            var clock = Stopwatch.StartNew();
            using var child = Process.Start(start) ?? throw new InvalidOperationException("The staged CLI did not start.");
            var started = clock.Elapsed;
            var stdout = child.StandardOutput.ReadToEndAsync();
            var stderr = child.StandardError.ReadToEndAsync();
            await child.WaitForExitAsync();
            var exited = clock.Elapsed;
            var output = await stdout;
            var errors = await stderr;
            Console.WriteLine($"test-server help timings: start={started.TotalMilliseconds:F1}ms "
                + $"exit={(exited - started).TotalMilliseconds:F1}ms drain={(clock.Elapsed - exited).TotalMilliseconds:F1}ms");

            child.ExitCode.ShouldBe(0);
            output.ShouldContain("test-server");
            output.ShouldContain("--server-filter");
            output.ShouldContain("--pty-filter");
            output.ShouldContain("--headed");
            errors.ShouldBeEmpty();
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void Builds_and_runs_in_order_with_literal_filters_and_explicit_headed_selection(bool headed)
    {
        const string serverFilter = "/*/*/(ServerBehaviorTests)|(OtherServerTests)/*";
        const string ptyFilter = "/*/*/PtyBehaviorTests/*[DisplayName=case with spaces]";
        string[] arguments = ["--server-filter", serverFilter, "--pty-filter", ptyFilter];
        if (headed) arguments = ["--headed", .. arguments];
        var checkout = Path.GetFullPath("checkout with spaces");
        var calls = new List<BuildSlotOptions>();
        using var error = new StringWriter();

        ServerTestsCommand.Run(arguments, checkout, Record(calls, 0, 0, 0, 0), TextWriter.Null,
            error, CancellationToken.None).ShouldBe(0);

        calls.Count.ShouldBe(4);
        calls.ShouldAllBe(call => call.WorkingDirectory == checkout && !call.NoSlot);
        calls[0].Command.ShouldBe(["dotnet", "build", ServerProject]);
        calls[1].Command.ShouldBe(["dotnet", "run", "--project", ServerProject, "--no-build", "--", "--treenode-filter", serverFilter]);
        calls[2].Command.ShouldBe(["dotnet", "build", PtyProject]);
        calls[3].Command.ShouldBe(["dotnet", "run", "--project", PtyProject, "--no-build", "--", "--treenode-filter", ptyFilter]);
        calls[0].Environment.ShouldBeNull();
        calls[2].Environment.ShouldBeNull();
        foreach (var host in new[] { calls[1], calls[3] })
        {
            host.Environment.Keys.ShouldBe(["ANTIPHON_HEADED_TESTS", "ANTIPHON_CODEX_HEADED_TESTS"], ignoreOrder: true);
            host.Environment["ANTIPHON_HEADED_TESTS"].ShouldBe(headed ? "1" : null);
            host.Environment["ANTIPHON_CODEX_HEADED_TESTS"].ShouldBeNull();
        }
        error.ToString().ShouldBeEmpty();
    }

    [Test]
    [Arguments(0, 0, 0)]
    [Arguments(17, 0, 17)]
    [Arguments(0, 23, 23)]
    [Arguments(17, 23, 17)]
    public void Unfiltered_hosts_return_the_first_failure_and_report_every_failed_phase(int serverExit, int ptyExit,
        int expectedExit)
    {
        var calls = new List<BuildSlotOptions>();
        using var error = new StringWriter();

        ServerTestsCommand.Run([], AppContext.BaseDirectory, Record(calls, 0, serverExit, 0, ptyExit),
            TextWriter.Null, error, CancellationToken.None).ShouldBe(expectedExit);

        calls.Count.ShouldBe(4);
        calls[1].Command.ShouldBe(["dotnet", "run", "--project", ServerProject, "--no-build"]);
        calls[3].Command.ShouldBe(["dotnet", "run", "--project", PtyProject, "--no-build"]);
        var expectedFailures = new[] { (ServerProject, serverExit), (PtyProject, ptyExit) }
            .Where(failure => failure.Item2 != 0).ToArray();
        var diagnostics = error.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        diagnostics.Length.ShouldBe(expectedFailures.Length);
        for (var index = 0; index < expectedFailures.Length; index++)
        {
            var (project, code) = expectedFailures[index];
            AssertFailure(diagnostics[index], project, "run", code);
        }
    }

    [Test]
    public void A_failed_build_skips_its_host_and_the_other_project_still_runs()
    {
        var calls = new List<BuildSlotOptions>();
        using var error = new StringWriter();

        ServerTestsCommand.Run([], AppContext.BaseDirectory, Record(calls, 4, 0, 23), TextWriter.Null, error,
            CancellationToken.None).ShouldBe(4);

        calls.Count.ShouldBe(3);
        calls[0].Command.ShouldBe(["dotnet", "build", ServerProject]);
        calls[1].Command.ShouldBe(["dotnet", "build", PtyProject]);
        calls[2].Command.ShouldBe(["dotnet", "run", "--project", PtyProject, "--no-build"]);
        var diagnostics = error.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        diagnostics.Length.ShouldBe(2);
        AssertFailure(diagnostics[0], ServerProject, "build", 4);
        AssertFailure(diagnostics[1], PtyProject, "run", 23);
    }

    [Test]
    public void Cancellation_takes_precedence_and_stops_later_phases()
    {
        var calls = new List<BuildSlotOptions>();
        using var cancellation = new CancellationTokenSource();
        var record = Record(calls, 0, 17, 0);

        var exit = ServerTestsCommand.Run([], AppContext.BaseDirectory, (options, capture) =>
        {
            var phaseExit = record(options, capture);
            if (calls.Count == 3) cancellation.Cancel();
            return phaseExit;
        }, TextWriter.Null, TextWriter.Null, cancellation.Token);

        exit.ShouldBe(130);
        calls.Count.ShouldBe(3);
        calls[2].Command.ShouldBe(["dotnet", "build", PtyProject]);
    }

    [Test]
    public void Invalid_arguments_return_usage_without_requesting_a_slot()
    {
        const string filter = "/*/*/SelectedTests/*";
        string[][] invalid =
        [
            ["--server-filter", filter],
            ["--pty-filter", filter],
            ["--server-filter"],
            ["--server-filter", filter, "--pty-filter", ""],
            ["--server-filter", "   ", "--pty-filter", filter],
            ["--server-filter", "--headed", "--pty-filter", filter],
            ["--server-filter", filter, "--server-filter", filter, "--pty-filter", filter],
            ["--headed", "--headed"],
            ["--server-filter", filter, "--pty-filter", filter, "--unexpected"],
            ["--help", "--headed"],
        ];
        var calls = new List<BuildSlotOptions>();
        var record = Record(calls);
        foreach (var arguments in invalid)
        {
            using var error = new StringWriter();
            ServerTestsCommand.Run(arguments, AppContext.BaseDirectory, record, TextWriter.Null, error,
                CancellationToken.None).ShouldBe(2, string.Join(' ', arguments));
            error.ToString().ShouldContain("--server-filter");
            error.ToString().ShouldContain("--pty-filter");
        }
        calls.ShouldBeEmpty();
    }

    private static BuildSlotRunner Record(List<BuildSlotOptions> calls, params int[] exits)
    {
        var pendingExits = new Queue<int>(exits);
        return (options, capture) =>
        {
            capture.ShouldBeNull();
            calls.Add(options);
            pendingExits.Count.ShouldBeGreaterThan(0, $"Unexpected slot request for {options.Label}");
            return pendingExits.Dequeue();
        };
    }

    private static void AssertFailure(string diagnostic, string project, string phase, int exitCode)
    {
        diagnostic.ShouldContain(project);
        diagnostic.ShouldContain($" {phase} ");
        diagnostic.ShouldContain($" {exitCode}");
    }
}
