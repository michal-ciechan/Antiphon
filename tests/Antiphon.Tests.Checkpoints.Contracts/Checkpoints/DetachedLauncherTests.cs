using System.Diagnostics;
using System.Runtime.InteropServices;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using Antiphon.TestSupport;

namespace Antiphon.Tests.Checkpoints;

[NativeLinuxOnly("DetachedLauncher setsid proof runs on Linux; Review runs the Windows half.")]
[Category("Unit")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class DetachedLauncherTests : CheckpointTestBase
{
    [Test]
    public async Task executor_survives_its_starter()
    {
        var dir = TempDir();
        var marker = Path.Combine(dir, "done");
        // A non-parent Process cannot report ExitCode on Linux. The probe adopts just this
        // executor after the group signal, leaving the test host's other children alone.
        using var probe = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { TestHelperOutput.PathOf("Antiphon.ScriptHarnessHost"), "checkpoint-detach",
                typeof(DetachedLauncher).Assembly.Location, marker },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = dir,
        })!;
        RegisterCheckpointChild(probe);
        var stderr = probe.StandardError.ReadToEndAsync();
        try
        {
            var line = await probe.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            var fields = line?.Split(' ') ?? [];
            if (fields.Length != 2 || !fields[0].StartsWith("starter=", StringComparison.Ordinal)
                || !fields[1].StartsWith("executor=", StringComparison.Ordinal))
                throw new InvalidOperationException($"missing executor pid: {line} {await stderr.WaitAsync(TimeSpan.FromSeconds(10))}");
            var starter = int.Parse(fields[0]["starter=".Length..]);
            var executor = int.Parse(fields[1]["executor=".Length..]);
            starter.ShouldBeGreaterThan(1);
            var session = getsid(executor);
            var watch = Stopwatch.StartNew();
            // Stop the starter's CLR from reaping a group casualty before the probe
            // inherits it. Deliver the original group SIGTERM, then end the stopped starter.
            kill(starter, 19).ShouldBe(0); // SIGSTOP
            kill(-starter, 15).ShouldBe(0);
            kill(starter, 9).ShouldBe(0);
            // CARD-2737: the executor pauses 1 s before writing. Keep the 60 s hang bound
            // from the busy-host marker test, but join the executor for its actual status.
            await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            var result = $"session={session} elapsed={watch.ElapsedMilliseconds}ms {await stderr.WaitAsync(TimeSpan.FromSeconds(10))}";
            Console.WriteLine(result);
            session.ShouldBe(executor, result);
            probe.ExitCode.ShouldBe(0, result);
            File.ReadAllText(marker).ShouldBe("ok\n", result);
        }
        finally { await StopAsync(probe); }
    }

    [Test]
    public async Task starter_does_not_publish_a_pid_when_setsid_exits_before_detaching()
    {
        var dir = TempDir();
        // Force the failed side of the race independent of scheduling: an exec succeeds
        // but this child never leaves the starter's session. Only the starter sees this PATH.
        await FixtureExecutable.WriteAsync(Path.Combine(dir, "setsid"),
            "#!/bin/sh\necho before-detach >&2\nexit 42\n");
        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { typeof(DetachedLauncher).Assembly.Location, "smoke-detach", Path.Combine(dir, "done") },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = dir,
        };
        start.Environment["PATH"] = dir + Path.PathSeparator + start.Environment["PATH"];
        using var starter = Process.Start(start)!;
        RegisterCheckpointChild(starter);
        var stderr = starter.StandardError.ReadToEndAsync();
        try
        {
            var line = await starter.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            line.ShouldBeNull("a child still in the starter group must never be advertised as detached");
            await starter.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var error = await stderr.WaitAsync(TimeSpan.FromSeconds(10));
            starter.ExitCode.ShouldNotBe(0, error);
            error.ShouldContain("before-detach");
            error.ShouldContain("exit=42");
        }
        finally { await StopAsync(starter); }
    }

    // CARD-0774: the executor kept the starter's stdout, so a caller that piped the starter waited for the whole run.
    [Test]
    public async Task executor_holds_none_of_its_starters_streams()
    {
        var dir = TempDir();
        var streams = Path.Combine(dir, "streams");
        var pid = new DetachedLauncher(new FakePlatform { IsWindows = false }).Start(new LaunchRequest("/bin/sh",
            ["-c", "s=$(readlink /proc/$$/fd/0 /proc/$$/fd/1 /proc/$$/fd/2); echo \"$s\" > \"$1.part\"; mv \"$1.part\" \"$1\"; sleep 1", "sh", streams], dir));
        await JoinAsync(pid);
        (await File.ReadAllLinesAsync(streams)).ShouldBe(["/dev/null", "/dev/null", "/dev/null"]);
    }

    // An executor that cannot start at all has no executor.log yet; what the shell or the runtime said must survive.
    [Test]
    [Arguments("/bin/sh", "no runtime")]
    [Arguments("/nowhere/dotnet", "/nowhere/dotnet")]
    public async Task an_executor_that_cannot_start_leaves_its_message(string file, string message)
    {
        var dir = TempDir();
        var errors = Path.Combine(dir, "executor-start.log");
        try
        {
            var pid = new DetachedLauncher(new FakePlatform { IsWindows = false }).Start(new LaunchRequest(file,
                ["-c", "sleep 0.5; echo no runtime >&2; exit 131"], dir) { ErrorFile = errors });
            await JoinAsync(pid);
        }
        // It can be gone before the launcher sees its session; then the refusal names the file.
        catch (IOException ex) { ex.Message.ShouldContain(errors); }
        File.Exists(errors).ShouldBeTrue();
        (await File.ReadAllTextAsync(errors)).ShouldContain(message);
    }

    private static async Task JoinAsync(int pid)
    {
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return; } // The detached executor has already exited.
        using (process) await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task StopAsync(Process process)
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    [DllImport("libc")]
    private static extern int getsid(int pid);
}
