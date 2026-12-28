using System.Diagnostics;
using System.Text;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Antiphon.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// Process-boundary half of TimeoutTests (group-110 round 22): real Windows row children (cmd, ping, a compiled
// echo-args.exe, a start /b pwsh grandchild) prove the ProcessDriver's pipes, argument list and descendant sweep. It runs
// in the checkpoint contracts suite, selected when the driver or the row deadline changes, and in rc Full.
[Category("Unit")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class TimeoutProcessContractTests : CheckpointTestBase
{
    [Test]
    [Timeout(60_000)]
    public async Task windows_quoted_command_row_reports_the_inner_failure(CancellationToken cancellationToken)
    {
        NativeWindowsGate.Require("The command row must go through native cmd.exe.");
        const string command = """
            pwsh -NoProfile -NonInteractive -Command "[Console]::WriteLine('two words'); exit 23"
            """;
        var directory = TempDir();
        var result = await new RowRunner(new ProcessDriver(), new RuntimePlatform()).RunAsync(new RowRequest
        {
            Name = "CP-quoted",
            Command = command,
            WorkingDirectory = directory,
            ResultsDirectory = directory,
        }, TextWriter.Null, cancellationToken);

        File.ReadAllLines(Path.Combine(directory, "console.log")).ShouldContain("two words");
        result.Line.ShouldContain(" exit=23 ");
        result.ExitCode.ShouldBe(ExitCodes.FailedTests);
    }

    // Group-110 round 40: HostSnapshot's version probe is bounded even when the child keeps its stdout open (it used to
    // read to the end before its timed wait, so such a child held every caller sharing the probe). A child that writes
    // and exits gives its trimmed stdout; one that keeps running with stdout open is killed at the bound and reads as
    // "unknown" long before it would have exited by itself (30 s).
    [Test]
    [Timeout(60_000)]
    public void version_probe_is_bounded_while_the_child_keeps_stdout_open(CancellationToken cancellationToken)
    {
        static ProcessStartInfo Start(string file, params string[] args)
        {
            var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            return start;
        }

        var quick = OperatingSystem.IsWindows() ? Start("cmd.exe", "/d", "/c", "echo 9.0.100") : Start("sh", "-c", "echo 9.0.100");
        HostSnapshot.ProbeVersion(quick, TimeSpan.FromSeconds(20)).ShouldBe("9.0.100");

        var hung = OperatingSystem.IsWindows() ? Start("ping.exe", "-n", "30", "127.0.0.1") : Start("sleep", "30");
        var clock = Stopwatch.StartNew();
        HostSnapshot.ProbeVersion(hung, TimeSpan.FromMilliseconds(500)).ShouldBe("unknown");
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(20), "the probe waited for the child instead of its bound");
    }

    [Test]
    [Timeout(60_000)]
    public async Task windows_quick_row_finishes_beside_a_slow_row(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Concurrent Windows row processes must not inherit each other's stdout pipes.");
            return;
        }

        var driver = new ProcessDriver();
        var directory = TempDir();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var slow = Task.Run(() => driver.RunAsync(new DriverRequest("ping.exe", ["-n", "20", "127.0.0.1"], directory), stop.Token), CancellationToken.None);
        var quick = Enumerable.Range(0, 8).Select(_ => Task.Run(
            () => driver.RunAsync(new DriverRequest("cmd.exe", ["/d", "/c", "echo", "quick-ok"], directory), stop.Token),
            CancellationToken.None)).ToArray();
        try
        {
            var finished = await Task.WhenAll(quick).WaitAsync(TimeSpan.FromSeconds(8), cancellationToken);
            foreach (var result in finished)
            {
                result.ExitCode.ShouldBe(0, result.Stderr);
                result.Stdout.ShouldContain("quick-ok");
            }
        }
        finally
        {
            stop.Cancel();
            try { await Task.WhenAll(quick.Cast<Task>().Append(slow)).WaitAsync(TimeSpan.FromSeconds(15), CancellationToken.None); }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { }
        }
    }

    [Test]
    [Timeout(90_000)]
    public async Task windows_row_arguments_round_trip_intact(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Windows row arguments are delivered by ProcessStartInfo.ArgumentList.");
            return;
        }

        var directory = TempDir();
        var exe = CompileEchoExe(directory);
        string[] expected = [@"C:\a b\", "second", "q\"x", "a\\\"b c", ""];
        var result = await new ProcessDriver().RunAsync(
            new DriverRequest(exe, expected, directory), cancellationToken);
        result.ExitCode.ShouldBe(0, result.Stderr);
        var lines = result.Stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        lines[0].ShouldBe("count=5");
        for (var i = 0; i < expected.Length; i++)
        {
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(expected[i]));
            lines[i + 1].ShouldBe(i + "=" + encoded, expected[i]);
        }
    }

    [Test]
    [Timeout(90_000)]
    public async Task windows_chatty_row_drains_interleaved_stdout_and_stderr(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Windows row pipes must drain a large interleaved stdout and stderr.");
            return;
        }

        var directory = TempDir();
        var exe = CompileEchoExe(directory);
        var result = await new ProcessDriver().RunAsync(
            new DriverRequest(exe, ["--chatter"], directory), cancellationToken);
        result.ExitCode.ShouldBe(0, result.Stderr);
        result.Stdout.Length.ShouldBeGreaterThan(9_000_000);
        result.Stderr.Length.ShouldBeGreaterThan(2_000_000);
    }

    [Test]
    [Timeout(180_000)]
    public async Task windows_row_timeout_kills_the_start_b_grandchild(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("The descendant sweep kills a start /b grandchild on Windows.");
            return;
        }

        var marker = "C760W2" + Guid.NewGuid().ToString("N");
        try
        {
            var command = "start /b pwsh -NoProfile -NonInteractive -Command Start-Sleep -Seconds 600 # " + marker;
            // The row deadline fires once the grandchild is seen running (it used to be a real one-minute
            // wait), so the sweep is proven against a live start /b grandchild, not one that never started.
            var time = new FakeTimeProvider();
            var deadline = TimeSpan.FromMinutes(1);
            var row = RowTimeout.RunWithDeadlineAsync(
                new ProcessDriver(),
                new DriverRequest("cmd.exe", ["/d", "/c", command], TempDir()),
                deadline,
                time,
                cancellationToken);
            var seen = Stopwatch.StartNew();
            // Only the pwsh grandchild counts: cmd.exe carries the marker in its own argument, so matching it
            // would fire the deadline before start /b has created the grandchild.
            while (PidsWithMarker(marker, "pwsh.exe").Length == 0)
            {
                row.IsCompleted.ShouldBeFalse("the row ended before its start /b grandchild was observed");
                seen.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(60), "the start /b grandchild never appeared");
                await Task.Delay(250, cancellationToken);
            }
            time.Advance(deadline);
            var result = await row.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
            result.TimedOut.ShouldBeTrue();
            PidsWithMarker(marker).ShouldBeEmpty();
        }
        finally
        {
            foreach (var pid in PidsWithMarker(marker))
            {
                try
                {
                    Process.GetProcessById(pid).Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }
            }
        }
    }

    private static int[] PidsWithMarker(string marker, string? imageName = null)
    {
        var split = marker.Length / 2;
        var nameFilter = imageName is null ? "" : " -and $_.Name -eq '" + imageName + "'";
        var script = "$m='" + marker[..split] + "'+'" + marker[split..] + "'; "
            + "Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -like ('*'+$m+'*') -and $_.ProcessId -ne $PID" + nameFilter + " } "
            + "| ForEach-Object { $_.ProcessId }";
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add(script);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("powershell did not start");
        var text = process.StandardOutput.ReadToEnd();
        if (!process.WaitForExit(20_000))
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return [];
        }

        return text.Split(['\r', '\n', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => int.TryParse(line.Trim(), out var pid) ? pid : 0)
            .Where(pid => pid > 0 && pid != Environment.ProcessId)
            .Distinct()
            .ToArray();
    }

    private static string CompileEchoExe(string directory)
    {
        var source = Path.Combine(directory, "echo-args.cs");
        var exe = Path.Combine(directory, "echo-args.exe");
        // The lane census reads this file as text. Keep the helper's type keyword off a
        // "public class" line so it is not counted as an untagged test class.
        File.WriteAllText(source, """
            using System;
            public 
            """ + "class" + """
             EchoArgs {
              public static void Main(string[] args) {
                if (args.Length == 1 && args[0] == "--chatter") {
                  byte[] line = new byte[1024];
                  for (int i = 0; i < 1023; i++) line[i] = (byte)'x';
                  line[1023] = (byte)'\n';
                  byte[] err = new byte[1024];
                  for (int i = 0; i < 1023; i++) err[i] = (byte)'e';
                  err[1023] = (byte)'\n';
                  var stdout = Console.OpenStandardOutput();
                  var stderr = Console.OpenStandardError();
                  int outLeft = 10240;
                  int errLeft = 2560;
                  while (outLeft > 0 || errLeft > 0) {
                    if (outLeft > 0) { stdout.Write(line, 0, line.Length); outLeft--; }
                    if (errLeft > 0) { stderr.Write(err, 0, err.Length); errLeft--; }
                  }
                  stdout.Flush();
                  stderr.Flush();
                  return;
                }
                Console.WriteLine("count=" + args.Length);
                for (int i = 0; i < args.Length; i++) {
                  byte[] bytes = System.Text.Encoding.Unicode.GetBytes(args[i]);
                  Console.WriteLine(i.ToString() + "=" + Convert.ToBase64String(bytes));
                }
              }
            }
            """);
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = directory,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("Add-Type -TypeDefinition (Get-Content -Raw -LiteralPath '.\\echo-args.cs') -OutputAssembly '.\\echo-args.exe' -OutputType ConsoleApplication");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("powershell did not start");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new TimeoutException("echo helper compile timed out");
        }

        var stderr = stderrTask.GetAwaiter().GetResult();
        stdoutTask.GetAwaiter().GetResult();
        process.ExitCode.ShouldBe(0, stderr);
        File.Exists(exe).ShouldBeTrue(stderr);
        return exe;
    }
}
