using System.Diagnostics;
using System.Text;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class TimeoutTests : CheckpointTestBase
{
    // Bounds a hang only: each wait it guards completes on a signal and asserts no elapsed time
    // (round 5: short wall budgets on these signals could expire while the whole namespace runs).
    private static readonly TimeSpan HangGuard = TimeSpan.FromMinutes(2);

    [Test]
    public async Task budget_rearms_a_timer_that_fires_before_the_monotonic_deadline()
    {
        await using var budget = new RunBudgetClock(TimeSpan.FromMilliseconds(200), null, new EarlyTimerClock());
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = budget.Token.Register(() => canceled.TrySetResult());
        await canceled.Task.WaitAsync(HangGuard);
        budget.Reason.ShouldBe("execution-budget-exceeded");
    }

    private sealed class EarlyTimerClock : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            TimeProvider.System.CreateTimer(callback, state, TimeSpan.FromMilliseconds(10), period);
    }

    [Test]
    public async Task budget_expiry_can_join_its_timer_from_a_cancellation_continuation()
    {
        var budget = new RunBudgetClock(TimeSpan.FromMilliseconds(100), null);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = budget.Token.Register(() => { _ = DisposeFromCallback(); });
        async Task DisposeFromCallback()
        {
            try
            {
                if ((object)budget is IAsyncDisposable asyncBudget)
                    await asyncBudget.DisposeAsync();
                else
                    budget.Dispose();
                disposed.TrySetResult();
            }
            catch (Exception error) { disposed.TrySetException(error); }
        }

        // A synchronous join waits for the callback currently executing this continuation.
        // Bound the witness without disposing the registration on that failed path: that
        // would synchronously join the same stuck callback and hang the whole test host.
        await disposed.Task.WaitAsync(HangGuard);
        registration.Dispose();
    }

    [Test]
    public async Task total_deadline_skips_a_queued_build_without_starting_it()
    {
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new DriverResult(0, "", "");
        });
        var manifest = new CheckpointManifest();
        manifest.Builds.Add(new BuildSpec { Id = "bin-a", Project = "tests/Antiphon.Tests", OutputPath = "bin-a/" });
        manifest.Builds.Add(new BuildSpec { Id = "bin-b", Project = "tests/Antiphon.Tests", OutputPath = "bin-b/" });
        manifest.Checkpoints.Add(CheckpointFixtures.Row("CP-1", "bin-a"));
        // CARD-2378 aliases a same-project, same-After row onto the first bin; a second After keeps bin-b queued.
        var queued = CheckpointFixtures.Row("CP-2", "bin-b");
        queued.After = ["S2"];
        manifest.Checkpoints.Add(queued);
        var workingDirectory = ProjectDirectories(manifest);
        var result = await new RunScheduler(driver, new FakePlatform()).RunAsync(new SchedulerRequest
        {
            Manifest = manifest,
            Rows = manifest.Checkpoints,
            RunDirectory = TempDir(),
            WorkingDirectory = workingDirectory,
            State = new RunState { RunId = "t", StartedAt = DateTimeOffset.UtcNow },
            Slots = new FixedSlotClient("unavailable"),
            Width = 2,
            TotalTimeout = TimeSpan.FromMilliseconds(200),
        }, CancellationToken.None).WaitAsync(HangGuard);
        driver.Count(CheckpointFixtures.IsBuild).ShouldBe(1);
        result.State.Builds.Single(build => build.Id == "bin-a").State.ShouldBe("failed");
        result.State.Builds.Single(build => build.Id == "bin-b").State.ShouldBe("skipped");
        result.Rows.All(row => row.State == "skipped").ShouldBeTrue();
        result.ExitCode.ShouldBe(5);
    }

    [Test]
    public async Task row_deadline_marks_timeout_without_global_driver_kill()
    {
        var driver = new FakeDriver();
        driver.When(_ => true, (_, token) => Task.Delay(Timeout.Infinite, token).ContinueWith(
            _ => new DriverResult(0, "", ""), TaskScheduler.Default));
        var result = await RowTimeout.RunWithDeadlineAsync(
            driver,
            new DriverRequest("dotnet", ["run"], TempDir()),
            TimeSpan.FromMilliseconds(50),
            CancellationToken.None);
        result.TimedOut.ShouldBeTrue();
        result.ExitCode.ShouldBe(5);
        driver.KillCount.ShouldBe(0);
    }

    [Test]
    public async Task total_deadline_kills_running_and_skips_queued()
    {
        // CARD-1659. The deadline must expire while CP-1 runs, so it must outlast scheduler start-up.
        // At 200 ms, loaded server2 (load 24, 24 cores) started CP-1 too late in 2 of 5 runs alone and
        // 1 of 3 beside a 24-core burner (both rows "skipped"). CP-1 start latency is printed for the basis.
        var totalTimeout = TimeSpan.FromMilliseconds(2000);
        var clock = Stopwatch.StartNew();
        var started = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(0, "", "")));
        driver.When(CheckpointFixtures.IsRun, async (_, token) =>
        {
            started.TrySetResult(clock.Elapsed);
            await Task.Delay(Timeout.Infinite, token);
            return new DriverResult(0, "", "");
        });
        var manifest = new CheckpointManifest();
        manifest.Builds.Add(new BuildSpec { Id = "bin-a", Project = "tests/Antiphon.Tests", OutputPath = "bin-a/" });
        manifest.Checkpoints.Add(CheckpointFixtures.Row("CP-1", "bin-a"));
        manifest.Checkpoints.Add(CheckpointFixtures.Row("CP-2", "bin-a"));
        var workingDirectory = ProjectDirectories(manifest);
        var scheduler = new RunScheduler(driver, new FakePlatform());
        clock.Restart();
        var result = await scheduler.RunAsync(new SchedulerRequest
        {
            Manifest = manifest,
            Rows = manifest.Checkpoints,
            RunDirectory = TempDir(),
            WorkingDirectory = workingDirectory,
            State = new RunState { RunId = "t", StartedAt = DateTimeOffset.UtcNow },
            Slots = new FixedSlotClient("unavailable"),
            Commit = new string('b', 40),
            Width = 1,
            TotalTimeout = totalTimeout,
        }, CancellationToken.None).WaitAsync(totalTimeout + TimeSpan.FromSeconds(8));
        started.Task.IsCompleted.ShouldBeTrue("CP-1 must start before the " + totalTimeout.TotalMilliseconds + " ms deadline");
        Console.WriteLine("C1659_CP1_START_MS " + (await started.Task).TotalMilliseconds.ToString("F0", System.Globalization.CultureInfo.InvariantCulture));
        result.ExitCode.ShouldBe(ExitCodes.Timeout);
        result.State.Reason.ShouldBe("execution-budget-exceeded");
        result.Rows.Select(row => row.State).OrderBy(state => state).ShouldBe(["execution-budget-exceeded", "skipped"]);
    }

    [Test]
    public async Task unit_shards_keep_their_trx_when_the_total_budget_kills_a_later_shard()
    {
        var clock = new FakeTimeProvider();
        await using var budget = new RunBudgetClock(TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(60), clock);
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(0, "", "")));
        driver.When(CheckpointFixtures.IsRun, async (request, token) =>
        {
            var shard = Path.GetFileName(CheckpointFixtures.ResultsDirectory(request).TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            CheckpointFixtures.WriteResults(
                CheckpointFixtures.TrxFile(request), ($"{shard}Tests.KeepsTrx", "Passed"));
            if (shard == "CP-2")
            {
                written.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }

            return new DriverResult(0, "", "");
        });
        var manifest = new CheckpointManifest();
        manifest.Builds.Add(new BuildSpec { Id = "bin-a", Project = "tests/Antiphon.Tests", OutputPath = "bin-a/" });
        manifest.Checkpoints.Add(CheckpointFixtures.Row("CP-1", "bin-a"));
        var category = CheckpointFixtures.Row("CP-2", "bin-a");
        category.Filter = "/*/*/*/*[Category=Unit]";
        category.Expect = [];
        manifest.Checkpoints.Add(category);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = new RunScheduler(driver, new FakePlatform()).RunAsync(new SchedulerRequest
        {
            Manifest = manifest,
            Rows = manifest.Checkpoints,
            RunDirectory = TempDir(),
            WorkingDirectory = ProjectDirectories(manifest),
            State = new RunState { RunId = "shards", StartedAt = DateTimeOffset.UtcNow },
            Slots = new FixedSlotClient("unavailable"),
            Commit = new string('c', 40),
            Width = 1,
            Budget = budget,
        }, stop.Token);
        try
        {
            await written.Task.WaitAsync(TimeSpan.FromSeconds(10));
            clock.Advance(TimeSpan.FromMinutes(31));
            var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
            var first = result.Rows.Single(row => row.Id == "CP-1");
            var second = result.Rows.Single(row => row.Id == "CP-2");
            result.ExitCode.ShouldBe(ExitCodes.Timeout);
            second.State.ShouldBe("execution-budget-exceeded");
            first.Trx.ShouldNotBeNull().Passed.ShouldBe(1);
            second.Trx.ShouldNotBeNull().Passed.ShouldBe(1);
        }
        finally
        {
            stop.Cancel();
            try { await run.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { }
        }
    }

    // CARD-1269: a build is admitted only when its fresh output root can be created under an
    // existing project directory; without one it is refused before launch and no deadline is reached.
    private string ProjectDirectories(CheckpointManifest manifest)
    {
        var root = TempDir();
        foreach (var build in manifest.Builds)
            Directory.CreateDirectory(ProjectWriteRoots.DirectoryOf(Path.GetFullPath(Path.Combine(root, build.Project))));
        return root;
    }

    [Test]
    public void row_deadline_is_max_15_or_3x_estimate()
    {
        RowTimeout.DeriveRowMinutes(3, null, 15).ShouldBe(15);
        RowTimeout.DeriveRowMinutes(10, null, 15).ShouldBe(30);
        RowTimeout.DeriveRowMinutes(null, null, 15).ShouldBe(15);
        RowTimeout.DeriveRowMinutes(10, 7, 15).ShouldBe(7);
    }
}
