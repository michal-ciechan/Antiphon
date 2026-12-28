using System.Diagnostics;
using Antiphon.Nightly;
using Antiphon.Tests.TestHelpers;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-2810: test-linux runs several build slot phases side by side, each with its own output file and time limit
/// (BuildSlotOptions.OutputFile and Timeout). The phase worker is the real CLI.
/// </summary>
[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class LinuxBuildSlotPhaseTests
{
    [Test]
    [NativeLinuxOnly("Requires the Linux build slot phase worker.")]
    public void A_phase_past_its_limit_is_killed_with_its_detached_child_and_its_output_is_in_its_file()
    {
        using var scratch = new Scratch();
        var log = scratch.File("output.log");
        var clock = Stopwatch.StartNew();

        Run("echo to stdout; echo to stderr >&2; setsid sleep 300 & echo $! > \"$0\"; sleep 300", scratch.File("child"), log, TimeSpan.FromSeconds(3))
            .ShouldBe(BuildSlot.TimedOut);

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(60));
        File.ReadAllLines(log).ShouldBe(["to stdout", "to stderr"]);
        var child = File.ReadAllText(scratch.File("child")).Trim();
        child.ShouldNotBeEmpty();
        Directory.Exists("/proc/" + child).ShouldBeFalse("the detached child must be gone when the phase ends");
    }

    [Test]
    [NativeLinuxOnly("Requires the Linux build slot phase worker.")]
    public async Task Phases_side_by_side_keep_their_output_and_exit_codes()
    {
        using var scratch = new Scratch();
        var phases = Enumerable.Range(1, 4).Select(i => Task.Factory.StartNew(
            () => Run("sleep 0.5; echo $0; exit $0", i.ToString(), scratch.File(i + ".log"), TimeSpan.FromSeconds(60)), TaskCreationOptions.LongRunning)).ToArray();

        (await Task.WhenAll(phases)).ShouldBe([1, 2, 3, 4]);

        foreach (var i in Enumerable.Range(1, 4)) File.ReadAllText(scratch.File(i + ".log")).ShouldBe(i + "\n");
    }

    [Test]
    [NativeLinuxOnly("Requires the Linux build slot phase worker.")]
    public void An_orphan_that_ends_during_the_phase_is_reaped_during_the_phase()
    {
        using var scratch = new Scratch();

        // The worker adopts it. Unreaped it stays a zombie, and a test that waits for its end waits for ever.
        Run("(setsid sleep 0.2 & echo $! > \"$0\"); child=$(cat \"$0\"); i=0; while [ -d /proc/$child ] && [ $i -lt 50 ]; do sleep 0.1; i=$((i+1)); done; [ ! -d /proc/$child ]",
            scratch.File("child"), scratch.File("output.log"), TimeSpan.FromSeconds(60)).ShouldBe(0);
    }

    private static int Run(string script, string argument, string log, TimeSpan limit)
    {
        var start = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        foreach (var part in new[] { "-c", script, argument }) start.ArgumentList.Add(part);
        return LinuxBuildSlotProcessOwner.Run(start, CancellationToken.None, log, limit, TestHelperOutput.PathOf("Antiphon.Scripts"));
    }

    private sealed class Scratch : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("slot-phase-");
        internal string File(string name) => Path.Combine(_directory.FullName, name);
        public void Dispose() => _directory.Delete(recursive: true);
    }
}
