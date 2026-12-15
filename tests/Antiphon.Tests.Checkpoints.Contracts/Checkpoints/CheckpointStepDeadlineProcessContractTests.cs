using System.Diagnostics;
using Shouldly;
using TUnit.Core;
using Antiphon.Tests.TestHelpers;

namespace Antiphon.Tests.Checkpoints;

// Process-boundary half of CheckpointStepDeadlineTests (group-110 round 22): a real pwsh step child is cancelled at
// the startup budget and leaves its fixture tree removable. The deadline logic stays in CheckpointStepDeadlineTests.
// It runs in the checkpoint contracts suite, selected when the fixture process helpers change, and in rc Full.
[Category("Unit")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointStepDeadlineProcessContractTests : CheckpointTestBase
{
    // Real child, any platform: a pwsh that never finishes a step is cancelled at the startup budget and
    // the failure says so, instead of a bare OperationCanceledException from the runner.
    [Test]
    [Timeout(60_000)]
    public async Task step_child_that_never_finishes_a_step_times_out_naming_startup(CancellationToken cancellationToken)
    {
        _ = cancellationToken.CanBeCanceled;
        var work = Directory.CreateDirectory(Path.Combine(TempDir(), "step-child")).FullName;
        // rc run 34d41b7e g111: the child's working directory stays outside the fixture tree. Windows
        // keeps a process's current directory open until the process and its console host are gone,
        // and a cancelled child's conhost.exe outlives it. The system temp directory is never removed
        // and is not the shared checkout (C1810).
        var start = new ProcessStartInfo("pwsh") { WorkingDirectory = Path.GetTempPath() };
        foreach (var token in new[] { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 600" })
            start.ArgumentList.Add(token);
        var clock = Stopwatch.StartNew();
        var error = await Thrown(CheckpointFixtureProcess.RunStepsAsync(start, Path.Combine(work, "progress"), ["first", "second"],
            TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3)));
        error.ShouldBeOfType<TimeoutException>(error?.ToString());
        error!.Message.ShouldContain("before the first step finished", Case.Sensitive);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30), "cancelled near the 3-s startup budget, not after the child's 600 s");
        // rc run 34d41b7e g111: the fixture tree is removable as soon as the cancelled run returns. With
        // the child's working directory inside it, the scope teardown failed "being used by another
        // process" on a loaded Windows host while the killed child's console host was still exiting.
        Should.NotThrow(() => Directory.Delete(work, recursive: true), "the cancelled step child holds nothing under its fixture directory");
    }

    private static async Task<Exception?> Thrown(Task call)
    {
        try { await call; return null; }
        catch (Exception ex) { return ex; }
    }
}
