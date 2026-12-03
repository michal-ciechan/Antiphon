using System.Diagnostics;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class ServerTestsCommandTests
{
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
}
