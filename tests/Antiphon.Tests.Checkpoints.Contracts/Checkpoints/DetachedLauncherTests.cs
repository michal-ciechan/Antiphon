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
        if (!OperatingSystem.IsLinux())
        {
            Skip.Test("DetachedLauncher setsid proof runs on Linux; Review runs the Windows half.");
            return;
        }

        var dir = TempDir();
        var marker = Path.Combine(dir, "done");
        var dll = typeof(DetachedLauncher).Assembly.Location;
        using var starter = Process.Start(new ProcessStartInfo("setsid", $"dotnet \"{dll}\" smoke-detach \"{marker}\"")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            WorkingDirectory = dir,
        })!;
        RegisterCheckpointChild(starter);
        Process? executor = null;
        try
        {
        string? line = null;
        var read = Task.Run(async () =>
        {
            while (await starter.StandardOutput.ReadLineAsync() is string next)
            {
                if (next.StartsWith("executor=", StringComparison.Ordinal))
                {
                    line = next;
                    break;
                }
            }
        });
        var completed = await Task.WhenAny(read, Task.Delay(15000));
        completed.ShouldBe(read, "starter did not print the executor pid");
        line.ShouldNotBeNull();
        var executorPid = int.Parse(line!["executor=".Length..]);
        executor = Process.GetProcessById(executorPid);
        RegisterCheckpointChild(executor);
        sys_kill(-starter.Id, 15);
        sys_kill(executorPid, 0).ShouldBe(0);
        // CARD-2737: the marker follows the executor's own 1 s pause. 10 s expired once on a busy
        // server2 (release cut attempt 18). No product deadline waits on the marker. The bound only
        // stops a hung test; the printed time is the measurement.
        var markerWatch = Stopwatch.StartNew();
        while (!File.Exists(marker) && markerWatch.Elapsed < MarkerHangBound)
        {
            try
            {
                if (executor.HasExited)
                    break;
            }
            catch (InvalidOperationException)
            {
                break;
            }
            await Task.Delay(50);
        }
        Console.WriteLine($"C2737 detach marker ms={markerWatch.ElapsedMilliseconds}");
        File.Exists(marker).ShouldBeTrue(MarkerMiss(executor, executorPid, markerWatch.ElapsedMilliseconds));
        try { sys_kill(-starter.Id, 9); } catch { /* group already gone */ }
        }
        finally
        {
            if (executor is not null)
            {
                try
                {
                    if (!executor.HasExited) executor.Kill(entireProcessTree: true);
                    await executor.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
                executor.Dispose();
            }
            try
            {
                if (!starter.HasExited) starter.Kill(entireProcessTree: true);
                await starter.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
        }
    }

    // One sample at 10 s, so the hang bound matches the killed-probe join from the same card.
    private static readonly TimeSpan MarkerHangBound = TimeSpan.FromSeconds(60);

    private static string MarkerMiss(Process executor, int executorPid, long elapsedMs)
    {
        try
        {
            // The executor is not this process's child, so Linux cannot observe its exit code (ExitCode throws).
            return executor.HasExited
                ? $"C2737 executor {executorPid} exited (exit code not observable) after {elapsedMs} ms without the marker"
                : $"C2737 executor {executorPid} still alive after {elapsedMs} ms without the marker";
        }
        catch (InvalidOperationException ex)
        {
            return $"C2737 executor {executorPid} could not be queried ({ex.GetType().Name}) after {elapsedMs} ms";
        }
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "kill")]
    private static extern int sys_kill(int pid, int sig);
}
