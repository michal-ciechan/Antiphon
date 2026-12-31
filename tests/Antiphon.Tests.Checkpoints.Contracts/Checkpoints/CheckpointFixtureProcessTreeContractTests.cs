using System.Diagnostics;
using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// CARD-1233: the fixtures' own process runner (<see cref="CheckpointFixtureProcess"/>) ends a call at its limit although a
/// real descendant still holds the pipe, and leaves nobody of the tree alive. Two processes start one after the other
/// against real limits of four and six seconds, so it runs here and not in the checkpoints project, where dozens of other
/// tests share the processors with it.
/// </summary>
[Category("Unit")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointFixtureProcessTreeContractTests : CheckpointTestBase
{
    [Test]
    [Arguments("LiveRoot")]
    [Arguments("ExitedStderr")]
    [Timeout(60_000)]
    public async Task C1233_FailurePaths(string scenario, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
            Skip.Test("The staged pipe fixture requires Linux process groups or Windows jobs.");

        static ProcessStartInfo Harness(string name, string directory)
        {
            var host = TestHelperOutput.PathOf("Antiphon.ScriptHarnessHost");
            // All control files are absolute. A Windows console host may retain the inherited
            // working directory briefly even after the three harness processes have exited.
            var start = new ProcessStartInfo("dotnet") { WorkingDirectory = Path.GetTempPath() };
            var nonce = Path.GetFileName(directory);
            File.WriteAllText(Path.Combine(directory, "nonce"), nonce);
            foreach (var arg in new[] { host, "-Case", name, "-ResultsDirectory", directory,
                         "-ObservationDirectory", directory, "-Nonce", nonce })
                start.ArgumentList.Add(arg);
            return start;
        }

        var control = await Child(Harness("Nonzero", TempDir())).WaitAsync(cancellationToken);
        control.Exit.ShouldBe(37, control.Output);
        control.Output.ShouldBe($"C806 stdout marker{Environment.NewLine}C806 stderr marker{Environment.NewLine}");

        var root = TempDir();
        var start = Harness(scenario, root);
        var nonce = Path.GetFileName(root);
        var probe = new ProcessIdentityProbe();
        var owner = probe.Current();
        // The harness renames each file into place, and the name is visible a moment before the rename's own handle is
        // closed. File.ReadAllText does not share deletion, so it is refused in that moment.
        string ReadPublished(string name)
        {
            using var stream = new FileStream(Path.Combine(root, name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        ProcessIdentity Identity(string role)
        {
            var fields = ReadPublished(role).Split(' ');
            if (OperatingSystem.IsWindows()) fields[0].ShouldBe(nonce);
            return owner with { Pid = int.Parse(fields[^3]), StartUtcTicks = long.Parse(OperatingSystem.IsLinux() ? fields[^1] : fields[^2]) };
        }

        bool StopIfAlive(ProcessIdentity id)
        {
            try
            {
                using var process = Process.GetProcessById(id.Pid);
                if (OperatingSystem.IsWindows()) _ = process.SafeHandle;
                if (probe.Observe(id).Verdict != ProcessVerdict.AliveSame) return false;
                process.Kill();
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
        }

        async Task AssertDeadAsync(ProcessIdentity[] identities, CancellationToken token)
        {
            var reap = Stopwatch.StartNew();
            foreach (var id in identities)
            {
                ProcessVerdict verdict;
                while ((verdict = probe.Observe(id).Verdict) == ProcessVerdict.AliveSame && reap.ElapsedMilliseconds < 30_000)
                    await Task.Delay(20, token);
                verdict.ShouldBeOneOf(ProcessVerdict.Dead, ProcessVerdict.ReusedPid);
            }
        }

        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        watchdog.CancelAfter(60_000);
        var clock = Stopwatch.StartNew();
        var call = Child(start);
        string[] roles = ["root", "child", "grandchild"];
        ProcessIdentity[] tree = [];
        try
        {
            var ready = Path.Combine(root, "ready");
            while (!File.Exists(ready) && !call.IsCompleted) await Task.Delay(20, watchdog.Token);
            ReadPublished("ready").ShouldBe(OperatingSystem.IsWindows() ? nonce + " " + scenario : scenario);
            var readyMs = clock.ElapsedMilliseconds;
            tree = roles.Select(Identity).ToArray();
            File.Move(Path.Combine(root, "nonce"), Path.Combine(root, "observed"));
            if (scenario == "LiveRoot")
            {
                // Orphan the pipe holder before the root times out so a tree walk misses it.
                StopIfAlive(tree[1]).ShouldBeTrue();
                await AssertDeadAsync([tree[1]], watchdog.Token);
                probe.Observe(tree[0]).Verdict.ShouldBe(ProcessVerdict.AliveSame);
            }
            else await AssertDeadAsync([tree[0]], watchdog.Token);
            probe.Observe(tree[2]).Verdict.ShouldBe(ProcessVerdict.AliveSame);

            var finished = await Task.WhenAny(call, Task.Delay(Timeout.Infinite, watchdog.Token));
            (finished == call).ShouldBeTrue(scenario + " waited for inherited EOF beyond the 60 s watchdog");
            var result = await call;
            var elapsedMs = clock.ElapsedMilliseconds;
            elapsedMs.ShouldBeLessThan(6_000);
            result.Exit.ShouldBe(-1, result.Output);
            result.Output.ShouldStartWith("HUNG:");
            if (OperatingSystem.IsWindows())
                foreach (var id in tree)
                    probe.Observe(id).Verdict.ShouldBeOneOf(ProcessVerdict.Dead, ProcessVerdict.ReusedPid);
            await AssertDeadAsync(tree, cancellationToken);
            Console.WriteLine($"{scenario} ready={readyMs}ms return={elapsedMs}ms deathCheck={clock.ElapsedMilliseconds - elapsedMs}ms");
        }
        catch
        {
            if (tree.Length == 0) tree = roles.Where(role => File.Exists(Path.Combine(root, role))).Select(Identity).ToArray();
            foreach (var id in tree) StopIfAlive(id);
            await call.WaitAsync(TimeSpan.FromSeconds(60));
            await AssertDeadAsync(tree, CancellationToken.None);
            throw;
        }
    }

    private static async Task<(int Exit, string Output)> Child(ProcessStartInfo start)
    {
        var launch = Stopwatch.StartNew();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            var result = await CheckpointFixtureProcess.RunAsync(start, deadline.Token);
            return (result.Exit, result.Stdout + result.Stderr);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return (-1, FormattableString.Invariant($"HUNG: four-second hard bound on exit and output drains (wall={launch.Elapsed.TotalSeconds:F3}s)"));
        }
    }
}
