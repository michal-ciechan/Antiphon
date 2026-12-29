using System.Collections.Concurrent;
using System.Diagnostics;
using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using System.Net;
using System.Text;
using System.Text.Json;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// The executor and starter obey the owner guard: each named check is consulted, and an
/// owner loss cancels drivers, skips later rows, rejects a late slot grant and publishes terminal
/// state only after drivers exit and leases are released. The decision rules themselves are
/// TaskOwnerGuardTests and the HTTP shape is HttpTaskOwnerReaderTests; owner_token_is_used_only_in_the_http_header
/// keeps one real starter-to-executor run over HTTP. The process-tree tests stay here.
/// </summary>
[Category("Unit")]
public sealed class CheckpointTaskOwnershipTests : CheckpointTestBase
{
    private static readonly Guid TaskId = FakeOwnerReader.TaskId;
    private static readonly Guid SessionId = FakeOwnerReader.SessionId;
    private static readonly Guid OtherTaskId = FakeOwnerReader.OtherTaskId;
    private const string Token = "C759-SYNTHETIC-SECRET-SENTINEL";

    private static Func<string, string?> OwnerEnvironment(string? taskId = null) => name => name switch
    {
        "ANTIPHON_TASK_ID" => taskId ?? TaskId.ToString(),
        "ANTIPHON_SESSION_ID" => SessionId.ToString(),
        "ANTIPHON_API" => "http://owner.invalid",
        "ANTIPHON_TASK_TOKEN" => Token,
        _ => null,
    };

    // Bounds a hang only. Every wait it guards completes on a signal; none asserts elapsed time.
    private static readonly TimeSpan HangGuard = TimeSpan.FromMinutes(2);

    // No test here reads host.txt or git.txt. Without these texts each executor admission captures them for real:
    // a `dotnet --version` child and, in a fixture repo that is not a Git checkout, four `git` children, which
    // a full parallel run turns into seconds per test.
    private const string FixtureSnapshot = "fixture";

    private static Task HoldDelay(TimeSpan _, CancellationToken token) => Task.Delay(Timeout.InfiniteTimeSpan, token);

    private static CheckpointManifest CommandManifest(int rows = 1)
    {
        var manifest = new CheckpointManifest();
        for (var i = 1; i <= rows; i++)
            manifest.Checkpoints.Add(new CheckpointSpec { Id = $"CP-{i}", After = ["S1"], Command = "true", EstimatedMinutes = 1 });
        return manifest;
    }

    private static string CreateFixtureRun(CheckpointManifest manifest, RunRequest request, string repo) {
        foreach (var build in manifest.Builds) Directory.CreateDirectory(ProjectWriteRoots.DirectoryOf(Path.GetFullPath(Path.Combine(repo, build.Project))));
        return CheckpointApp.CreateRun(manifest, request, repo,
            new CheckpointApp.Runtime { SourceCapture = _ => CheckpointFixtures.CleanSource(), SourceBranch = FixtureSnapshot });
    }

    private string NewBoundRun(CheckpointManifest? manifest = null, int? attempt = 1, int? parallel = null,
        bool assignmentNotApplicable = false)
    {
        var repo = TempDir();
        return CreateFixtureRun(manifest ?? CommandManifest(), new RunRequest
        {
            Slots = "off", Parallel = parallel, OwnerTaskId = TaskId.ToString(), OwnerSessionId = SessionId.ToString(),
            OwnerAttempt = attempt, OwnerAssignmentNotApplicable = assignmentNotApplicable,
        }, repo);
    }

    // The executor with a scripted owner guard in place of the HTTP guard.
    private static CheckpointApp.Runtime Scripted(ScriptedOwnerGuard guard, IDriver? driver = null, IBuildSlotClient? slots = null) => new()
    {
        HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
        EnvironmentLookup = _ => null, OwnerGuard = guard.Create,
        Driver = driver ?? new FakeDriver(), Slots = slots ?? new FixedSlotClient("off"),
        SourceCapture = _ => CheckpointFixtures.CleanSource(),
    };

    private static RunState ReadState(string run) => new RunStateStore().TryRead(Path.Combine(run, "state.json")).ShouldNotBeNull();

    private static ReportModel ReadExecutorReport(string run) =>
        JsonSerializer.Deserialize<ReportModel>(File.ReadAllText(Path.Combine(run, "report.json")), ReportWriter.Json)
            .ShouldNotBeNull();

    // ---- every named check, in order ------------------------------------------------------

    [Test]
    public async Task the_executor_consults_the_guard_at_every_named_check_and_logs_through_executor_log()
    {
        var guard = new ScriptedOwnerGuard();
        guard.OnCheck = (check, _) =>
        {
            if (check == OwnerCheck.Launch)
                guard.Log("owner read failed: http 500");
            return null;
        };
        var driver = new FakeDriver();
        var run = NewBoundRun(assignmentNotApplicable: true);

        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, Scripted(guard, driver))).ShouldBe(ExitCodes.Green);

        driver.Count(_ => true).ShouldBe(1);
        guard.Checks.ShouldBe([OwnerCheck.Entry, OwnerCheck.Admission, OwnerCheck.Launch, OwnerCheck.Finishing,
            OwnerCheck.Publication]);
        guard.Watches.ShouldBe(1, "admitted rows run under the owner watch");
        guard.Disposed.ShouldBeTrue();
        var options = guard.Options.ShouldNotBeNull();
        options.ExpectedTaskId.ShouldBe(TaskId.ToString());
        options.ExpectedSessionId.ShouldBe(SessionId.ToString());
        options.ExpectedAttempt.ShouldBe(1);
        options.AssignmentNotApplicable.ShouldBeTrue();
        File.ReadAllText(Path.Combine(run, "executor.log")).ShouldContain("owner read failed: http 500");
    }

    [Test]
    [Arguments("Entry", "owner-unverified", ExitCodes.OwnerUnverified)]
    [Arguments("Admission", "owner-replaced", ExitCodes.OwnerReplaced)]
    public async Task an_owner_lost_at_entry_or_admission_runs_no_row(string lostAt, string reason, int exit)
    {
        var at = Enum.Parse<OwnerCheck>(lostAt);
        var guard = new ScriptedOwnerGuard { OnCheck = (check, _) => check == at ? reason : null };
        var driver = new FakeDriver();
        var run = NewBoundRun();

        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, Scripted(guard, driver))).ShouldBe(exit);

        driver.Count(_ => true).ShouldBe(0);
        guard.Checks.First().ShouldBe(OwnerCheck.Entry);
        guard.Checks.ShouldNotContain(OwnerCheck.Launch);
        guard.Watches.ShouldBe(0);
        File.Exists(Path.Combine(run, "host.txt")).ShouldBe(at != OwnerCheck.Entry, "the entry check precedes the host snapshot");
        var state = ReadState(run);
        state.Phase.ShouldBe("done");
        state.Reason.ShouldBe(reason);
        state.ExitCode.ShouldBe(exit);
        var row = state.Rows.ShouldHaveSingleItem();
        row.State.ShouldBe(reason);
        row.ExitCode.ShouldBe(exit);
        var receipt = ReadExecutorReport(run);
        receipt.ExitCode.ShouldBe(exit);
        receipt.Reason.ShouldBe(reason);
        var report = File.ReadAllText(Path.Combine(run, "report.md"));
        report.ShouldContain("exit=" + exit);
        report.ShouldContain("reason=" + reason);
    }

    // ---- launches ---------------------------------------------------------------------------

    [Test]
    public async Task each_build_rechecks_owner_immediately_before_launch()
    {
        var manifest = new CheckpointManifest();
        manifest.Builds.Add(new BuildSpec { Id = "bin-a", Project = "tests/Antiphon.Tests", OutputPath = "bin-a/" });
        manifest.Checkpoints.Add(CheckpointFixtures.Row("CP-1", "bin-a"));
        var order = new ConcurrentQueue<string>();
        var guard = new ScriptedOwnerGuard
        {
            OnCheck = (check, _) =>
            {
                order.Enqueue(check.ToString());
                return check == OwnerCheck.Launch ? "owner-ended" : null;
            },
        };
        var slots = new BoundarySlots { OnAcquire = _ => order.Enqueue("acquire") };
        var driver = new FakeDriver();
        var run = NewBoundRun(manifest);

        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, Scripted(guard, driver, slots))).ShouldBe(ExitCodes.OwnerEnded);

        slots.Acquires.ShouldBeGreaterThan(0);
        driver.Count(_ => true).ShouldBe(0);
        slots.Releases.ShouldBe(slots.Acquires);
        var sequence = order.ToList();
        sequence.IndexOf("acquire").ShouldBeLessThan(sequence.IndexOf(nameof(OwnerCheck.Launch)));
        ReadState(run).Reason.ShouldBe("owner-ended");
    }

    [Test]
    public async Task an_unverified_answer_at_launch_starts_no_row()
    {
        // owner-unverified ends the owner without settling it: no token is cancelled for the
        // launch, so only the launch check's own answer can stop the row.
        var guard = new ScriptedOwnerGuard { OnCheck = (check, _) => check == OwnerCheck.Launch ? "owner-unverified" : null };
        var driver = new FakeDriver();
        var run = NewBoundRun();

        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, Scripted(guard, driver))).ShouldBe(ExitCodes.OwnerUnverified);

        guard.Settled.IsCancellationRequested.ShouldBeFalse();
        driver.Count(_ => true).ShouldBe(0);
        var state = ReadState(run);
        state.Reason.ShouldBe("owner-unverified");
        state.Rows.ShouldHaveSingleItem().ExitCode.ShouldBe(ExitCodes.OwnerUnverified);
    }

    [Test]
    public async Task each_row_and_rerun_rechecks_owner_before_launch()
    {
        var guard = new ScriptedOwnerGuard { OnCheck = (check, _) => check == OwnerCheck.Launch ? "owner-ended" : null };
        var driver = new FakeDriver();
        var run = NewBoundRun();
        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, Scripted(guard, driver))).ShouldBe(ExitCodes.OwnerEnded);
        driver.Count(_ => true).ShouldBe(0);
        ReadState(run).Reason.ShouldBe("owner-ended");

        const string flaky = "Antiphon.Tests.FlakyTests.flaky";
        var retryDriver = new FakeDriver();
        var retryGuard = new ScriptedOwnerGuard
        {
            OnCheck = (check, _) => check == OwnerCheck.Launch && retryDriver.Count(CheckpointFixtures.IsRun) > 0 ? "owner-ended" : null,
        };
        retryDriver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(0, "", "")));
        retryDriver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), (flaky, "Failed"));
            // Only a zero exit still reaches a known-flaky rerun (CARD-2859).
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        var retryManifest = new CheckpointManifest();
        retryManifest.Builds.Add(new BuildSpec { Id = "bin-a", Project = "tests/Antiphon.Tests", OutputPath = "bin-a/" });
        retryManifest.Checkpoints.Add(new CheckpointSpec
        {
            Id = "CP-1", After = ["S1"], Build = "bin-a", Filter = "/*/*/FlakyTests/*",
            Expect = ["FlakyTests"], MinExecuted = 1, EstimatedMinutes = 1,
        });
        var retryRun = CreateFixtureRun(retryManifest, new RunRequest
        {
            Slots = "off", KnownFlaky = [flaky],
            OwnerTaskId = TaskId.ToString(), OwnerSessionId = SessionId.ToString(),
        }, TempDir());
        (await CheckpointApp.ExecuteAsync(retryRun, CancellationToken.None, Scripted(retryGuard, retryDriver))).ShouldBe(ExitCodes.OwnerEnded);
        retryDriver.Count(CheckpointFixtures.IsRun).ShouldBe(1, "the rerun's launch check stopped it");
        ReadState(retryRun).Reason.ShouldBe("owner-ended");
    }

    [Test]
    public async Task ownership_loss_cancels_slot_wait_and_rejects_a_late_grant(CancellationToken cancellationToken)
    {
        using var timing = new CheckpointTimingHarness(nameof(ownership_loss_cancels_slot_wait_and_rejects_a_late_grant), "CP-1", cancellationToken);
        foreach (var late in new[] { false, true })
        {
            var releases = 0;
            var guard = new ScriptedOwnerGuard();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var slots = new BoundarySlots
            {
                Acquire = async token =>
                {
                    entered.TrySetResult();
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                    catch (OperationCanceledException)
                    {
                        canceled.TrySetResult();
                        if (!late) throw;
                    }
                    // Deliberately return a lease despite the observed cancellation.
                    return new SlotLease { State = "granted", ReleaseAsync = _ =>
                    {
                        Interlocked.Increment(ref releases);
                        return Task.CompletedTask;
                    } };
                },
            };
            var run = NewBoundRun();
            var driver = new FakeDriver();
            var owner = new CheckpointExecutionOwner(timing,
                token => CheckpointApp.ExecuteAsync(run, token, Scripted(guard, driver, slots)),
                RegisterCheckpointWork, () => guard.End("owner-ended"));
            var execute = owner.Execution;
            await owner.VerifyAsync(async () =>
            {
                await timing.PhaseAsync("slot-entered", entered.Task, execute);
                guard.End("owner-ended");
                await timing.PhaseAsync("slot-canceled", canceled.Task, execute);
                await timing.PhaseAsync("execution-finished", execute);
                (await execute).ShouldBe(ExitCodes.OwnerEnded);
                driver.Count(_ => true).ShouldBe(0, "late-grant-no-launch");
                releases.ShouldBe(late ? 1 : 0, "late-grant-release-once");
                var state = ReadState(run);
                state.Phase.ShouldBe("done");
                state.Reason.ShouldBe("owner-ended");
                state.ExitCode.ShouldBe(ExitCodes.OwnerEnded);
                File.ReadAllText(Path.Combine(run, "report.md")).ShouldContain("exit=7");
            });
        }
    }

    // ---- settlement and uncertainty during rows --------------------------------------------

    [Test]
    public async Task settlement_cancels_two_drivers_and_skips_later_rows()
    {
        using var abort = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entries = 0;
        var cancellations = 0;
        var driver = new FakeDriver();
        driver.When(_ => true, async (_, token) =>
        {
            if (Interlocked.Increment(ref entries) == 2)
                entered.TrySetResult();
            var cancellation = Task.Delay(Timeout.InfiniteTimeSpan, token);
            if (await Task.WhenAny(cancellation, release.Task) == cancellation)
            {
                await Should.ThrowAsync<OperationCanceledException>(() => cancellation);
                if (Interlocked.Increment(ref cancellations) == 2)
                    canceled.TrySetResult();
                await release.Task;
                throw new OperationCanceledException(token);
            }
            return new DriverResult(0, "", "");
        });
        var run = NewBoundRun(CommandManifest(3), attempt: null, parallel: 2);
        var guard = new ScriptedOwnerGuard();
        var slots = new BoundarySlots();
        var execute = CheckpointApp.ExecuteAsync(run, abort.Token, Scripted(guard, driver, slots));
        try
        {
            await entered.Task.WaitAsync(HangGuard);
            guard.WatchStarted.Task.IsCompleted.ShouldBeTrue("running rows are watched");
            guard.End("owner-ended");
            // Signals, not wall budgets: HangGuard only bounds a hang.
            await canceled.Task.WaitAsync(HangGuard);
            execute.IsCompleted.ShouldBeFalse();
            release.TrySetResult();
            (await execute.WaitAsync(HangGuard)).ShouldBe(ExitCodes.OwnerEnded);
            driver.Count(_ => true).ShouldBe(2);
            slots.Acquires.ShouldBe(2);
            slots.Releases.ShouldBe(2);
            var state = ReadState(run);
            state.Rows.Single(row => row.Id == "CP-3").State.ShouldBe("owner-ended");
            state.Reason.ShouldBe("owner-ended");
            File.ReadAllText(Path.Combine(run, "report.md")).ShouldContain("exit=7");
            // The terminal receipt carries the owner exit to a later wait.
            var dead = new ProcessIdentityProbe().Current() with { Pid = int.MaxValue, StartUtcTicks = 1 };
            ExecutorOwnershipStore.Write(run, dead);
            CheckpointFixtures.MarkRun(run, alive: false);
            (await new WaitCommand(liveness: new DeadLiveness()).WaitAsync(run, TimeSpan.FromSeconds(30),
                TimeSpan.FromMinutes(1), TextWriter.Null, CancellationToken.None)).ShouldBe(ExitCodes.OwnerEnded);
        }
        finally
        {
            release.TrySetResult();
            try { await execute.WaitAsync(HangGuard); }
            catch (TimeoutException)
            {
                abort.Cancel();
                await execute.WaitAsync(HangGuard);
            }
        }
    }

    [Test]
    public async Task terminal_publication_waits_for_driver_exit_and_lease_disposal(CancellationToken cancellationToken)
    {
        using var timing = new CheckpointTimingHarness(nameof(terminal_publication_waits_for_driver_exit_and_lease_disposal), "CP-1", cancellationToken);
        var guard = new ScriptedOwnerGuard();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driverExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = new FakeDriver();
        driver.When(_ => true, async (_, token) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { observed.TrySetResult(); }
            await driverExit.Task;
            throw new OperationCanceledException(token);
        });
        var slots = new BoundarySlots { Release = _ => { releaseEntered.TrySetResult(); return release.Task; } };
        var run = NewBoundRun();
        var owner = new CheckpointExecutionOwner(timing,
            token => CheckpointApp.ExecuteAsync(run, token, Scripted(guard, driver, slots)),
            RegisterCheckpointWork, () => { guard.End("owner-ended"); driverExit.TrySetResult(); release.TrySetResult(); });
        var execute = owner.Execution;
        await owner.VerifyAsync(async () =>
        {
            await timing.PhaseAsync("driver-entered", entered.Task, execute);
            guard.End("owner-ended");
            await timing.PhaseAsync("driver-canceled", observed.Task, execute);
            execute.IsCompleted.ShouldBeFalse();
            ReadState(run).Phase.ShouldNotBe("done", "driver-exit-barrier");
            driverExit.TrySetResult();
            await timing.PhaseAsync("release-entered", releaseEntered.Task, execute);
            execute.IsCompleted.ShouldBeFalse();
            ReadState(run).Phase.ShouldNotBe("done", "lease-release-barrier");
            release.TrySetResult();
            await timing.PhaseAsync("execution-finished", execute);
            (await execute).ShouldBe(ExitCodes.OwnerEnded);
            slots.Releases.ShouldBe(1);
            var state = ReadState(run);
            state.Phase.ShouldBe("done");
            state.ExitCode.ShouldBe(ExitCodes.OwnerEnded);
            state.Reason.ShouldBe("owner-ended");
            File.ReadAllText(Path.Combine(run, "report.md")).ShouldContain("exit=7");
        });
    }

    [Test]
    public async Task uncertainty_lets_the_running_row_finish_and_marks_pending_owner_unverified(CancellationToken cancellationToken)
    {
        using var timing = new CheckpointTimingHarness(nameof(uncertainty_lets_the_running_row_finish_and_marks_pending_owner_unverified), "CP-1/CP-2", cancellationToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var driver = new FakeDriver();
        driver.When(_ => true, async (_, token) =>
        {
            Interlocked.Increment(ref calls);
            using var registration = token.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            var completed = await Task.WhenAny(release.Task, Task.Delay(Timeout.InfiniteTimeSpan, token));
            if (completed != release.Task)
                throw new OperationCanceledException(token);
            return new DriverResult(0, "finished", "");
        });
        var run = NewBoundRun(CommandManifest(2), attempt: null, parallel: 1);
        var guard = new ScriptedOwnerGuard();
        var slots = new BoundarySlots();
        var owner = new CheckpointExecutionOwner(timing, token => CheckpointApp.ExecuteAsync(run, token, Scripted(guard, driver, slots)),
            RegisterCheckpointWork, () => release.TrySetResult());
        var execute = owner.Execution;
        await owner.VerifyAsync(async () =>
        {
            await timing.PhaseAsync("driver-entered", entered.Task, execute);
            guard.WatchStarted.Task.IsCompleted.ShouldBeTrue("running rows are watched");
            // The guard's budget ran out: Ended without Settled. Cancellation would be synchronous here.
            guard.End("owner-unverified");
            cancelled.Task.IsCompleted.ShouldBeFalse("uncertainty-keeps-running");
            slots.Acquires.ShouldBe(1);
            slots.Releases.ShouldBe(0);
            driver.KillCount.ShouldBe(0);
            release.TrySetResult();
            await timing.PhaseAsync("execution-finished", execute);
            (await execute).ShouldBe(ExitCodes.OwnerUnverified);
            calls.ShouldBe(1);
            slots.Releases.ShouldBe(1);
            driver.KillCount.ShouldBe(0);
            var state = ReadState(run);
            state.ExitCode.ShouldBe(ExitCodes.OwnerUnverified);
            state.Reason.ShouldBe("owner-unverified");
            var running = state.Rows.Single(row => row.Id == "CP-1");
            running.State.ShouldBe("green");
            running.ExitCode.ShouldBe(0);
            var pending = state.Rows.Single(row => row.Id == "CP-2");
            pending.State.ShouldBe("owner-unverified", "pending-owner-unverified");
            pending.ExitCode.ShouldBe(ExitCodes.OwnerUnverified, "pending-owner-unverified");
            var report = File.ReadAllText(Path.Combine(run, "report.md"));
            report.ShouldContain("exit=10");
            report.ShouldContain("reason=owner-unverified");
        });
    }

    [Test]
    public async Task late_settlement_after_owner_unverified_cancels_the_running_row(CancellationToken cancellationToken)
    {
        using var timing = new CheckpointTimingHarness(nameof(late_settlement_after_owner_unverified_cancels_the_running_row), "CP-1/CP-2", cancellationToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var driver = new FakeDriver();
        driver.When(_ => true, async (_, token) =>
        {
            Interlocked.Increment(ref calls);
            using var registration = token.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            await cancelled.Task;
            throw new OperationCanceledException(token);
        });
        var run = NewBoundRun(CommandManifest(2), attempt: null, parallel: 1);
        var guard = new ScriptedOwnerGuard();
        var slots = new BoundarySlots();
        var owner = new CheckpointExecutionOwner(timing, token => CheckpointApp.ExecuteAsync(run, token, Scripted(guard, driver, slots)),
            RegisterCheckpointWork, () => guard.End("owner-ended"));
        var execute = owner.Execution;
        await owner.VerifyAsync(async () =>
        {
            await timing.PhaseAsync("driver-entered", entered.Task, execute);
            guard.End("owner-unverified");
            cancelled.Task.IsCompleted.ShouldBeFalse("uncertainty-keeps-running");
            slots.Acquires.ShouldBe(1);
            slots.Releases.ShouldBe(0);
            guard.End("owner-ended");
            await timing.PhaseAsync("driver-canceled", cancelled.Task, execute);
            await timing.PhaseAsync("execution-finished", execute);
            (await execute).ShouldBe(ExitCodes.OwnerEnded);
            calls.ShouldBe(1);
            slots.Releases.ShouldBe(1);
            var state = ReadState(run);
            state.ExitCode.ShouldBe(ExitCodes.OwnerEnded);
            state.Reason.ShouldBe("owner-ended");
            state.Rows.Single(row => row.Id == "CP-1").State.ShouldBe("owner-ended");
            driver.Count(_ => true).ShouldBe(1);
            File.ReadAllText(Path.Combine(run, "report.md")).ShouldContain("reason=owner-ended");
        });
    }

    // ---- after the rows ---------------------------------------------------------------------

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task report_merge_preserves_revocation_after_the_last_green_row(bool includeGreenRun)
    {
        var repo = TempDir();
        var manifest = CommandManifest();
        var request = new RunRequest
        {
            Slots = "off", OwnerTaskId = TaskId.ToString(),
            OwnerSessionId = SessionId.ToString(), OwnerAttempt = 1,
        };
        var run = CreateFixtureRun(manifest, request, repo);
        var statePath = Path.Combine(run, "state.json");
        var stateStore = new RunStateStore();
        RunState? finishing = null;
        var guard = new ScriptedOwnerGuard
        {
            // The revocation arrives at the finishing check, after the last row went green.
            OnCheck = (check, _) =>
            {
                if (check != OwnerCheck.Finishing)
                    return null;
                finishing = stateStore.TryRead(statePath);
                return "owner-replaced";
            },
        };
        var driver = new FakeDriver();

        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, Scripted(guard, driver)))
            .ShouldBe(ExitCodes.OwnerReplaced);
        driver.Count(_ => true).ShouldBe(1);
        finishing.ShouldNotBeNull().Phase.ShouldBe("finishing");
        finishing.Rows.ShouldHaveSingleItem().ExitCode.ShouldBe(ExitCodes.Green);
        var revokedReceipt = ReadExecutorReport(run);
        revokedReceipt.ExitCode.ShouldBe(ExitCodes.OwnerReplaced);
        revokedReceipt.Reason.ShouldBe("owner-replaced");
        revokedReceipt.Rows.ShouldHaveSingleItem().ExitCode.ShouldBe(ExitCodes.Green);

        if (includeGreenRun)
        {
            var greenRun = CreateFixtureRun(manifest, request, repo);
            (await CheckpointApp.ExecuteAsync(greenRun, CancellationToken.None, Scripted(new ScriptedOwnerGuard())))
                .ShouldBe(ExitCodes.Green);
        }

        using var output = new StringWriter();
        var reportExit = await Antiphon.Checkpoints.Program.RunAsync(
            ["report", "--merge", "--json", "--repo-root", repo, "--results-root", Path.GetDirectoryName(run)!],
            new CheckpointApp.Runtime { Output = output });
        reportExit.ShouldBe(ExitCodes.Green, output.ToString());
        var merged = JsonSerializer.Deserialize<ReportModel>(output.ToString(), ReportWriter.Json).ShouldNotBeNull();
        merged.Attempts.Count.ShouldBe(includeGreenRun ? 2 : 1);
        merged.Rows.ShouldHaveSingleItem().ExitCode.ShouldBe(ExitCodes.Green);
        merged.ExitCode.ShouldBe(ExitCodes.OwnerReplaced);
        merged.Reason.ShouldBe("owner-replaced");
        merged.Verdict.ShouldBe("RED");
    }

    // case: one schema-1 receipt and one dirty schema-2 head receipt, same manifest hash.
    // red: report --merge exits 2 without naming either run. Both stay refused.
    [Test]
    public async Task report_merge_names_the_legacy_and_dirty_runs_it_refuses()
    {
        var root = TempDir();
        WriteReceipt(root, "run-legacy", schema: 1, dirty: false);
        WriteReceipt(root, "run-dirty", schema: 2, dirty: true);
        using var output = new StringWriter();
        var exit = await Antiphon.Checkpoints.Program.RunAsync(
            ["report", "--merge", "--repo-root", root, "--results-root", root],
            new CheckpointApp.Runtime { Output = output });
        var text = output.ToString();
        exit.ShouldBe(ExitCodes.Invalid, text);
        text.ShouldContain("receipt-merge-ineligible", Case.Sensitive, text);
        text.ShouldContain("run-legacy=legacy", Case.Sensitive, text);
        text.ShouldContain("run-dirty=dirty", Case.Sensitive, text);

        static void WriteReceipt(string root, string runId, int schema, bool dirty)
        {
            var dir = Path.Combine(root, runId);
            Directory.CreateDirectory(dir);
            CheckpointFixtures.MarkRun(dir, alive: false);
            var observed = new SourceObservation(new string('a', 40), dirty ? 1 : 0, new string('1', 64),
                DateTimeOffset.UnixEpoch, "known");
            var source = new SourceEvidence
            {
                Start = observed, End = observed, State = dirty ? "dirty" : "clean",
                BuildSource = "verified", SourceMode = "head",
            };
            SafeWrite.Require(new RunStateStore().Write(Path.Combine(dir, "state.json"), new RunState
            {
                Source = source, RunId = runId, Phase = "done", ExitCode = 0,
            }));
            ReportWriter.WriteFiles(dir, new ReportModel
            {
                SchemaVersion = schema, Source = source, Commit = observed.Commit!, RunId = runId,
                ManifestHash = "same-manifest", ExitCode = 0, Verdict = "GREEN",
            });
        }
    }

    // ---- unbound runs and the starter --------------------------------------------------------

    // The default factory (CheckpointApp.CreateOwnerGuard) with the real HTTP guard. The scripted
    // factory cannot show that the defaults carry AssignmentNotApplicable and the executor log.

    [Test]
    public async Task a_session_credential_run_without_a_launch_task_is_allowed_by_the_real_guard()
    {
        // The starter's not-applicable admission pinned no task; the run carries only the session credential.
        var run = NewBoundRun(attempt: null, assignmentNotApplicable: true);
        var requestPath = Path.Combine(run, "request.json");
        var request = JsonSerializer.Deserialize<RunRequest>(File.ReadAllText(requestPath), CheckpointApp.Json)!;
        request.OwnerTaskId = null;
        File.WriteAllText(requestPath, JsonSerializer.Serialize(request, CheckpointApp.Json));
        var handler = new OwnerHandler();
        var driver = new FakeDriver();
        var environment = OwnerEnvironment();

        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, new CheckpointApp.Runtime
        {
            HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
            SourceCapture = _ => CheckpointFixtures.CleanSource(),
            EnvironmentLookup = name => name == "ANTIPHON_TASK_ID" ? null : environment(name),
            OwnerHandler = handler, Delay = HoldDelay, Driver = driver, Slots = new FixedSlotClient("off"),
        })).ShouldBe(ExitCodes.Green, "a dropped AssignmentNotApplicable would make this run owner-unverified (exit 10)");

        driver.Count(_ => true).ShouldBe(1);
        handler.AssignmentCalls.ShouldBe(0);
        handler.Calls.ShouldBe(0);
    }

    [Test]
    public async Task a_failed_owner_read_reaches_executor_log_and_the_run_recovers_with_the_real_guard()
    {
        var run = NewBoundRun(attempt: 1);
        var handler = new OwnerHandler();
        handler.AssignmentFailures.Enqueue(HttpStatusCode.InternalServerError);
        var driver = new FakeDriver();
        var delays = 0;

        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, new CheckpointApp.Runtime
        {
            HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
            SourceCapture = _ => CheckpointFixtures.CleanSource(),
            EnvironmentLookup = OwnerEnvironment(), OwnerHandler = handler, Driver = driver, Slots = new FixedSlotClient("off"),
            // The retry after the failed read completes at once; the watch's polls hold.
            Delay = (_, token) => Interlocked.Increment(ref delays) == 1 ? Task.CompletedTask : HoldDelay(TimeSpan.Zero, token),
        })).ShouldBe(ExitCodes.Green);

        driver.Count(_ => true).ShouldBe(1);
        handler.AssignmentCalls.ShouldBeGreaterThan(1);
        File.ReadAllText(Path.Combine(run, "executor.log")).ShouldContain("owner read failed: HTTP 500");
    }

    [Test]
    public async Task unbound_runs_remain_allowed_and_an_unbound_crash_still_crashes()
    {
        var unbound = CreateFixtureRun(CommandManifest(), new RunRequest { Slots = "off"}, TempDir());
        var handler = new OwnerHandler();
        var runtime = new CheckpointApp.Runtime
        {
            HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
            SourceCapture = _ => CheckpointFixtures.CleanSource(),
            EnvironmentLookup = _ => null, OwnerHandler = handler, Driver = new FakeDriver(), Slots = new FixedSlotClient("off"),
        };
        (await CheckpointApp.ExecuteAsync(unbound, CancellationToken.None, runtime)).ShouldBe(0);
        handler.Calls.ShouldBe(0);
        handler.AssignmentCalls.ShouldBe(0);

        var crashing = new FakeDriver();
        crashing.When(_ => true, (_, _) => throw new IOException("synthetic unbound crash"));
        var crashRun = CreateFixtureRun(CommandManifest(), new RunRequest { Slots = "off"}, TempDir());
        (await CheckpointApp.ExecuteAsync(crashRun, CancellationToken.None, new CheckpointApp.Runtime
        {
            HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
            SourceCapture = _ => CheckpointFixtures.CleanSource(),
            EnvironmentLookup = _ => null, Driver = crashing, Slots = new FixedSlotClient("off"),
        })).ShouldBe(ExitCodes.ExecutorCrashed);
    }

    [Test]
    [Arguments("owner-ended", ExitCodes.OwnerEnded)]
    [Arguments("owner-unverified", ExitCodes.OwnerUnverified)]
    public async Task a_refused_start_reports_the_owner_reason_and_creates_no_run(string reason, int exit)
    {
        var failure = reason == "owner-unverified" ? "current assignment could not be verified (credential has no current assignment)" : null;
        var guard = new ScriptedOwnerGuard { StarterRefusal = reason, AssignmentFailure = failure };
        var root = TempDir();
        var launches = 0;
        using var output = new StringWriter();
        var started = await CheckpointApp.StartAsync(CommandManifest(), new RunRequest { Slots = "off" }, root, output, new CheckpointApp.Runtime
        {
            HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
            SourceCapture = _ => CheckpointFixtures.CleanSource(),
            EnvironmentLookup = _ => null, OwnerGuard = guard.Create,
            Launch = _ => { launches++; return 123; },
        });

        started.ExitCode.ShouldBe(exit);
        started.RunDirectory.ShouldBeEmpty();
        launches.ShouldBe(0);
        Directory.Exists(Path.Combine(root, ".antiphon", "checkpoints")).ShouldBeFalse();
        output.ToString().ShouldContain("CHECKPOINT owner " + reason + (failure is null ? "" : ": " + failure));
        guard.Options.ShouldBe(new TaskOwnerGuardOptions(), "the starter knows only its launch environment");
        guard.Disposed.ShouldBeTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task an_admitted_start_pins_the_guard_identity_in_the_request(bool assignmentNotApplicable)
    {
        var guard = new ScriptedOwnerGuard
        {
            TaskId = assignmentNotApplicable ? null : TaskId.ToString("D"),
            Attempt = assignmentNotApplicable ? null : 2,
            AssignmentNotApplicable = assignmentNotApplicable,
        };
        var launches = 0;
        var started = await CheckpointApp.StartAsync(CommandManifest(), new RunRequest { Slots = "off" }, TempDir(), TextWriter.Null,
            new CheckpointApp.Runtime
            {
                HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
                SourceCapture = _ => CheckpointFixtures.CleanSource(),
                EnvironmentLookup = _ => null, OwnerGuard = guard.Create,
                ToolDirectory = TinyToolDirectory(),
                Launch = _ => { launches++; return Environment.ProcessId; },
            });

        started.ExitCode.ShouldBe(ExitCodes.Green);
        launches.ShouldBe(1);
        var pinned = JsonSerializer.Deserialize<RunRequest>(
            File.ReadAllText(Path.Combine(started.RunDirectory, "request.json")), CheckpointApp.Json)!;
        pinned.OwnerTaskId.ShouldBe(guard.TaskId);
        pinned.OwnerAttempt.ShouldBe(guard.Attempt);
        pinned.OwnerSessionId.ShouldBe(SessionId.ToString("D"));
        pinned.OwnerAssignmentNotApplicable.ShouldBe(assignmentNotApplicable);
    }

    [Test]
    public async Task owner_token_is_used_only_in_the_http_header()
    {
        var handler = new OwnerHandler();
        var root = TempDir();
        LaunchRequest? launch = null;
        var image = new LaunchedImageIo();
        var runtime = new CheckpointApp.Runtime
        {
            HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
            CleanupContext = image.Context,
            SourceCapture = _ => CheckpointFixtures.CleanSource(),
            EnvironmentLookup = OwnerEnvironment(), OwnerHandler = handler,
            ToolDirectory = TinyToolDirectory(),
            Launch = request => { launch = request; return Environment.ProcessId; },
        };
        var started = await CheckpointApp.StartAsync(CommandManifest(), new RunRequest(), root, TextWriter.Null, runtime);
        started.ExitCode.ShouldBe(0);
        handler.SeenToken.ShouldBe(Token);
        launch.ShouldNotBeNull();
        foreach (var name in new[] { "request.json", "manifest.resolved.yaml", "state.json" })
            File.ReadAllText(Path.Combine(started.RunDirectory, name)).ShouldNotContain(Token);
        string.Join(' ', launch.Arguments).ShouldNotContain(Token);
        var request = System.Text.Json.JsonSerializer.Deserialize<RunRequest>(File.ReadAllText(Path.Combine(started.RunDirectory, "request.json")), CheckpointApp.Json)!;
        request.OwnerTaskId.ShouldBe(TaskId.ToString());
        request.OwnerAttempt.ShouldBe(1);
        handler.AssignmentCalls.ShouldBe(1, "the starter pins from one authoritative assignment response");
        image.RunDirectory = started.RunDirectory;
        (await CheckpointApp.ExecuteAsync(started.RunDirectory, CancellationToken.None, new CheckpointApp.Runtime
        {
            HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
            CleanupContext = image.Context,
            SourceCapture = _ => CheckpointFixtures.CleanSource(),
            EnvironmentLookup = OwnerEnvironment(OtherTaskId.ToString("D")), OwnerHandler = handler, Delay = HoldDelay,
            Driver = new FakeDriver(), Slots = new FixedSlotClient("off"),
        })).ShouldBe(0);
        handler.AssignmentCalls.ShouldBeGreaterThan(1, "the executor checks that the pinned attempt stays current");
        handler.Calls.ShouldBe(0, "the executor does not ask the legacy task-detail route to authorize work");
        foreach (var name in new[] { "request.json", "manifest.resolved.yaml", "executor.log", "report.md", "report.json", "state.json" })
            File.ReadAllText(Path.Combine(started.RunDirectory, name)).ShouldNotContain(Token);
    }

    [Test]
    public async Task process_driver_cancellation_kills_each_local_tree()
    {
        var factory = new BlockingHandleFactory();
        var driver = new ProcessDriver(factory);
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        var a = driver.RunAsync(new DriverRequest("fake", [], TempDir()), first.Token);
        var b = driver.RunAsync(new DriverRequest("fake", [], TempDir()), second.Token);
        factory.Handles.Count.ShouldBe(2);
        first.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => a);
        factory.Handles[0].Kills.ShouldBe(1);
        factory.Handles[0].KilledTree.ShouldBeTrue();
        factory.Handles[1].Kills.ShouldBe(0);
        second.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => b);
        factory.Handles[1].Kills.ShouldBe(1);
        factory.Handles[1].KilledTree.ShouldBeTrue();
    }

    [Test]
    public async Task one_row_deadline_does_not_kill_its_sibling_handle()
    {
        var factory = new BlockingHandleFactory();
        var driver = new ProcessDriver(factory);
        using var keepRunning = new CancellationTokenSource();
        var timed = RowTimeout.RunWithDeadlineAsync(driver,
            new DriverRequest("fake", [], TempDir()), TimeSpan.FromMilliseconds(50), CancellationToken.None);
        var sibling = RowTimeout.RunWithDeadlineAsync(driver,
            new DriverRequest("fake", [], TempDir()), TimeSpan.FromMinutes(1), keepRunning.Token);
        try
        {
            factory.Handles.Count.ShouldBe(2);
            (await timed.WaitAsync(HangGuard)).TimedOut.ShouldBeTrue();
            factory.Handles[0].Kills.ShouldBe(1);
            factory.Handles[1].Kills.ShouldBe(0);
        }
        finally
        {
            keepRunning.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(() => sibling.WaitAsync(HangGuard));
        }
    }

    [Test]
    public async Task canceled_process_does_not_wait_forever_for_inherited_output_pipes()
    {
        // The 10 s drain bound runs on a controlled clock: once the post-kill wait is entered,
        // the clock is advanced past the bound instead of waiting it out.
        var factory = new StuckAfterKillFactory();
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var driver = new ProcessDriver(factory) { KillDrainClock = clock };
        using var cancel = new CancellationTokenSource();
        var root = TempDir();
        var log = Path.Combine(root, "console.log");
        var run = driver.RunAsync(new DriverRequest("fake", [], root, log), cancel.Token);
        cancel.Cancel();
        await factory.Handle.PostKillWaitEntered.Task.WaitAsync(HangGuard);
        run.IsCompleted.ShouldBeFalse("the drain waits for its bound while the pipes stay open");
        clock.Advance(TimeSpan.FromSeconds(10) - TimeSpan.FromTicks(1));
        run.IsCompleted.ShouldBeFalse("the drain bound is 10 s");
        clock.Advance(TimeSpan.FromTicks(1));
        await Should.ThrowAsync<OperationCanceledException>(() => run.WaitAsync(HangGuard));
        factory.Handle.Kills.ShouldBe(1);
        factory.Handle.PostKillWaits.ShouldBe(1);
        File.ReadAllText(log).ShouldContain("process kill drain timed out after 10s");
    }

    [Test]
    public async Task ownership_loss_prevents_new_baseline_processes()
    {
        var driver = new FakeDriver();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var comparer = new BaselineComparer(driver, new FixedSlotClient("off"), beforeLaunch: token =>
        {
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });
        await Should.ThrowAsync<OperationCanceledException>(() => comparer.CompareAsync(
            TempDir(), TempDir(), "origin/master",
            [new ReportRow { Id = "CP-1", Filter = "/*/*/ExampleTests/*", Failures = [new ReportFailure { Name = "ExampleTests.method" }] }],
            [new BuildSpec { Id = "bin-a", Project = "tests/Antiphon.Tests", OutputPath = "bin-a/" }], canceled.Token));
        driver.Count(_ => true).ShouldBe(0);
    }

    [Test]
    public async Task windows_estimate_selects_row_and_total_deadlines()
    {
        var markdown = """
            ### Checkpoints
            | CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | EstimatedMinutesWindows |
            |---|---|---|---|---|---|---|---:|---:|---:|
            | CP-1 | S1 | n/a | estimate | `true` | V-1 | exit 0 | n/a | 9 | 27 |
            """;
        var linux = PlanTableImporter.ImportMarkdown(markdown, isWindows: false).Manifest!.Checkpoints.Single();
        var windows = PlanTableImporter.ImportMarkdown(markdown, isWindows: true).Manifest!.Checkpoints.Single();
        linux.EstimatedMinutes.ShouldBe(9);
        linux.TimeoutMinutes.ShouldBe(27);
        windows.EstimatedMinutes.ShouldBe(27);
        windows.TimeoutMinutes.ShouldBe(81);
        RowTimeout.DeriveTotalMinutes([linux.EstimatedMinutes!.Value], null).ShouldBe(30);
        RowTimeout.DeriveTotalMinutes([windows.EstimatedMinutes!.Value], null).ShouldBe(64);
        PlanTableImporter.ImportMarkdown(markdown.Replace("| 9 | 27 |", "| 9 | n/a |"), isWindows: true)
            .Manifest!.Checkpoints.Single().EstimatedMinutes.ShouldBe(9);
        var manifest = new CheckpointManifest { Checkpoints = [windows] };
        var repo = TempDir();
        var run = CreateFixtureRun(manifest, new RunRequest { Slots = "off"}, repo);
        var runtime = new CheckpointApp.Runtime { EnvironmentLookup = _ => null, Driver = new FakeDriver(),
            HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
            SourceCapture = _ => CheckpointFixtures.CleanSource(),
            Slots = new FixedSlotClient("off"), Platform = new FakePlatform { IsWindows = true } };
        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, runtime)).ShouldBe(0);
        var state = new RunStateStore().TryRead(Path.Combine(run, "state.json"))!;
        (state.TotalTimeoutAt!.Value - state.StartedAt).TotalMinutes.ShouldBe(64);

        // The request's overrides through the executor's deciding function (round 28); the run above is the wiring from
        // that function to state.TotalTimeoutAt, and the plan-directive test keeps its own run.
        CheckpointApp.TotalMinutes(new RunRequest { Slots = "off"}, manifest, manifest.Checkpoints).ShouldBe(64);
        CheckpointApp.TotalMinutes(new RunRequest
        {
            Slots = "off", TotalTimeoutMinutes = 11,
        }, manifest, manifest.Checkpoints).ShouldBe(11);
        RowTimeout.DeriveRowMinutes(27, 7, 15).ShouldBe(7);
    }

    [Test]
    public async Task plan_total_directive_is_the_execution_allowance_until_the_request_overrides_it()
    {
        var markdown = """
            ### Checkpoints

            totalTimeoutMinutes: 30
            totalTimeoutOverrideReason: incident 20261105-013711-58df kept the 30 minute cap

            | CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
            |---|---|---|---|---|---|---|---:|---:|
            | CP-1 | S1 | n/a | a | `true` | V-1 | exit 0 | n/a | 11 |
            | CP-2 | S1 | n/a | b | `true` | V-1 | exit 0 | n/a | 11 |
            """;
        var imported = PlanTableImporter.ImportMarkdown(markdown);
        imported.ExitCode.ShouldBe(0, imported.Error);
        var manifest = imported.Manifest.ShouldNotBeNull();
        manifest.Timeouts.ExplicitTotalMinutes.ShouldBe(30);
        var repo = TempDir();
        var runtime = new CheckpointApp.Runtime
        {
            HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
            EnvironmentLookup = _ => null,
            Driver = new FakeDriver(),
            SourceCapture = _ => CheckpointFixtures.CleanSource(),
            Slots = new FixedSlotClient("off"),
        };
        var run = CreateFixtureRun(manifest, new RunRequest { Slots = "off"}, repo);
        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, runtime)).ShouldBe(0);
        var state = new RunStateStore().TryRead(Path.Combine(run, "state.json"))!;
        (state.TotalTimeoutAt!.Value - state.StartedAt).TotalMinutes.ShouldBe(30);

        // The request override through the executor's deciding function (round 28); the run above is the wiring.
        CheckpointApp.TotalMinutes(new RunRequest { Slots = "off"}, manifest, manifest.Checkpoints).ShouldBe(30);
        CheckpointApp.TotalMinutes(new RunRequest
        {
            Slots = "off", TotalTimeoutMinutes = 60,
        }, manifest, manifest.Checkpoints).ShouldBe(60);
    }

    [Test]
    public void invalid_estimates_are_refused_before_start()
    {
        const string head = "### Checkpoints\n| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | EstimatedMinutesWindows |\n|---|---|---|---|---|---|---|---:|---:|---:|\n";
        foreach (var cell in new[] { "0", "-1", "abc", "2147483648", "715827883" })
        {
            foreach (var row in new[]
            {
                $"| CP-1 | S1 | n/a | bad | `true` | V-1 | exit 0 | n/a | {cell} | 27 |",
                $"| CP-1 | S1 | n/a | bad | `true` | V-1 | exit 0 | n/a | 9 | {cell} |",
            })
            {
                var imported = PlanTableImporter.ImportMarkdown(head + row);
                imported.ExitCode.ShouldBe(2, cell);
                imported.Error.ShouldContain("EstimatedMinutes");
            }
        }
        PlanTableImporter.ImportMarkdown(head + "| CP-1 | S1 | n/a | good | `true` | V-1 | exit 0 | n/a | 9 | 27 |").ExitCode.ShouldBe(0);
    }

    [Test]
    public async Task aborted_phase_joins_execution_before_root_teardown(CancellationToken cancellationToken)
    {
        using var timing = new CheckpointTimingHarness(nameof(aborted_phase_joins_execution_before_root_teardown), "CP-1/abort", cancellationToken);
        foreach (var checkRegistration in new[] { false, true })
        {
            var cleanupClock = new Antiphon.Tests.TestHelpers.ControlledTimeProvider();
            var scope = new CheckpointTestScope(cleanupClock: cleanupClock);
            var roots = new[] { scope.TempDir(), scope.TempDir() };
            foreach (var root in roots) File.WriteAllText(Path.Combine(root, "payload"), "keep");
            var run = CreateFixtureRun(CommandManifest(), new RunRequest
            {
                Slots = "off",
            }, roots[0]);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var driver = new FakeDriver();
            driver.When(_ => true, async (_, token) =>
            {
                using var registration = token.Register(() => canceled.TrySetResult());
                entered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) { canceled.TrySetResult(); }
                await exit.Task;
                throw new OperationCanceledException(token);
            });
            var owner = new CheckpointExecutionOwner(timing,
                token => CheckpointApp.ExecuteAsync(run, token, new CheckpointApp.Runtime
                {
                    HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
                    EnvironmentLookup = _ => null, Driver = driver, Slots = new FixedSlotClient("off"),
                    SourceCapture = _ => CheckpointFixtures.CleanSource(),
                }), scope.Register, () => { });
            Task? verify = null;
            Task? scopeDisposal = null;
            try
            {
                await timing.PhaseAsync("driver-entered", entered.Task, owner.Execution);
                verify = owner.VerifyAsync(() => throw new ShouldAssertException("forced-fixture-abort"));
                await timing.PhaseAsync("abort-disposal-entered", owner.DisposalEntered.Task, owner.Execution);
                // The known abort boundary is synchronous: this assertion detects removing abort.Cancel.
                canceled.Task.IsCompleted.ShouldBeTrue("abort-token-observed");
                await timing.PhaseAsync("driver-canceled", canceled.Task, owner.Execution);
                verify.IsCompleted.ShouldBeFalse("abort-join-pending");
                owner.Execution.IsCompleted.ShouldBeFalse("abort-join-pending");
                if (checkRegistration)
                {
                    scopeDisposal = scope.DisposeAsync().AsTask();
                    cleanupClock.Advance(TimeSpan.FromSeconds(10));
                    // Root existence is the assertion before consuming the expected teardown failure.
                    using var cleanup = new CancellationTokenSource(CheckpointTimingHarness.CleanupBudget);
                    Exception? disposalFailure = null;
                    try { await scopeDisposal.WaitAsync(cleanup.Token); }
                    catch (IOException ex) { disposalFailure = ex; }
                    foreach (var root in roots)
                    {
                        Directory.Exists(root).ShouldBeTrue("registered-execution-retained");
                        File.Exists(Path.Combine(root, CheckpointTestScope.MarkerName)).ShouldBeTrue("registered-execution-retained");
                        File.Exists(Path.Combine(CheckpointTestTemp.Root, ".checkpoint-temp-roots", Path.GetFileName(root) + ".json"))
                            .ShouldBeTrue("registered-execution-retained");
                    }
                    disposalFailure.ShouldNotBeNull("registered-execution-retained");
                }
                exit.TrySetResult();
                await timing.PhaseAsync("execution-finished", owner.Execution);
                var failure = await CheckpointTimingAssertions.CaptureAsync(verify, "forced-abort-preserved", timing.Token);
                failure.Message.ShouldContain("forced-fixture-abort");
                await scope.DisposeAsync();
                foreach (var root in roots) Directory.Exists(root).ShouldBeFalse("joined-before-root-teardown");
            }
            finally
            {
                // Independent rescue owns the deliberately held exit gate in this negative proof.
                owner.RescueCancel();
                exit.TrySetResult();
                using var cleanup = new CancellationTokenSource(CheckpointTimingHarness.CleanupBudget);
                await owner.Execution.WaitAsync(cleanup.Token);
                if (verify is not null)
                {
                    try { await verify.WaitAsync(cleanup.Token); }
                    catch (ShouldAssertException) { }
                }
                if (scopeDisposal is not null)
                {
                    try { await scopeDisposal.WaitAsync(cleanup.Token); }
                    catch (IOException) { }
                }
                await scope.DisposeAsync();
            }
        }
    }

    // The owner endpoint for the real HTTP guard: the current-assignment route answers with an
    // owned assignment; the legacy task-detail route only counts calls.
    private sealed class OwnerHandler : HttpMessageHandler
    {
        private int _calls;
        private int _assignmentCalls;
        public int Calls => Volatile.Read(ref _calls);
        public int AssignmentCalls => Volatile.Read(ref _assignmentCalls);
        public string? SeenToken { get; private set; }
        // Answers the next assignment reads with these statuses before the owned assignment.
        public System.Collections.Concurrent.ConcurrentQueue<HttpStatusCode> AssignmentFailures { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Method.ShouldBe(HttpMethod.Get);
            SeenToken = request.Headers.GetValues("X-Antiphon-Task-Token").Single();
            SeenToken.ShouldBe(Token);
            if (request.RequestUri!.AbsoluteUri == "http://owner.invalid/api/agent-tasks/current-assignment")
            {
                Interlocked.Increment(ref _assignmentCalls);
                if (AssignmentFailures.TryDequeue(out var failure))
                    return Task.FromResult(new HttpResponseMessage(failure));
                var body = JsonSerializer.Serialize(new { taskId = TaskId, attempt = 1, state = "Working" });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                });
            }
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class BoundarySlots : IBuildSlotClient
    {
        public Action<string>? OnAcquire { get; init; }
        public Func<CancellationToken, Task<SlotLease>>? Acquire { get; init; }
        public Func<CancellationToken, Task>? Release { get; init; }
        private int _acquires;
        private int _releases;
        public int Acquires => Volatile.Read(ref _acquires);
        public int Releases => Volatile.Read(ref _releases);
        public Task<SlotSession> ProbeAsync(CancellationToken cancellationToken) => Task.FromResult(new SlotSession("enabled", 4));
        public async Task<SlotLease> AcquireAsync(SlotSession session, string label, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _acquires);
            OnAcquire?.Invoke(label);
            if (Acquire is not null)
                return await Acquire(cancellationToken);
            return new SlotLease
            {
                State = "granted", MaxCpuCount = 4,
                ReleaseAsync = async token =>
                {
                    if (Release is not null)
                        await Release(token);
                    Interlocked.Increment(ref _releases);
                },
            };
        }
    }

    private sealed class BlockingHandleFactory : IProcessHandleFactory
    {
        public List<BlockingHandle> Handles { get; } = [];
        public IProcessHandle Create(System.Diagnostics.ProcessStartInfo startInfo)
        {
            var handle = new BlockingHandle();
            Handles.Add(handle);
            return handle;
        }
    }

    private sealed class BlockingHandle : IProcessHandle
    {
        private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Kills { get; private set; }
        public bool KilledTree { get; private set; }
        public bool Start() => true;
        public void BeginRead(Action<string?> stdout, Action<string?> stderr) { }
        public Task WaitForExitAsync(CancellationToken cancellationToken) => _exit.Task.WaitAsync(cancellationToken);
        public bool HasExited => _exit.Task.IsCompleted;
        public int ExitCode => 137;
        public void Kill(bool entireProcessTree)
        {
            Kills++;
            KilledTree = entireProcessTree;
            _exit.TrySetResult();
        }
        public void Dispose() { }
    }

    private sealed class StuckAfterKillFactory : IProcessHandleFactory
    {
        public StuckAfterKillHandle Handle { get; } = new();
        public IProcessHandle Create(System.Diagnostics.ProcessStartInfo startInfo) => Handle;
    }

    private sealed class StuckAfterKillHandle : IProcessHandle
    {
        public int Kills { get; private set; }
        public int PostKillWaits { get; private set; }
        public TaskCompletionSource PostKillWaitEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Start() => true;
        public void BeginRead(Action<string?> stdout, Action<string?> stderr) { }
        public Task WaitForExitAsync(CancellationToken cancellationToken)
        {
            if (Kills == 0)
                return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            PostKillWaits++;
            var wait = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            PostKillWaitEntered.TrySetResult();
            return wait;
        }
        public bool HasExited => false;
        public int ExitCode => 137;
        public void Kill(bool entireProcessTree) => Kills++;
        public void Dispose() { }
    }

    private sealed class DeadLiveness : IProcessLiveness
    {
        public bool IsAlive(int pid) => false;
    }

    // Launch returns this process, so the in-process executor stands in for the launched
    // tool copy; like the real executor it must present the run's tool directory as its
    // image, or the evidence pack check refuses that copy as a foreign file.
    private sealed class LaunchedImageIo : ForwardingNativeIo, ICheckpointCleanupIo
    {
        public LaunchedImageIo() => Context = new CheckpointCleanupContext(this, new CheckpointNativeGitRunner());
        public CheckpointCleanupContext Context { get; }
        public string? RunDirectory { get; set; }
        string ICheckpointCleanupIo.ImageDirectory =>
            RunDirectory is null ? ImageDirectory : Path.Combine(RunDirectory, "tool") + Path.DirectorySeparatorChar;
    }
}
