using System.Diagnostics;
using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using System.Net;
using System.Text;
using System.Text.Json;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
public sealed class CheckpointTaskOwnershipTests : CheckpointTestBase
{
    [Test]
    public async Task settlement_cancels_two_drivers_and_skips_later_rows()
    {
        foreach (var terminal in new[] { "Succeeded", "Failed", "Canceled" })
        {
            using var abort = new CancellationTokenSource();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var poll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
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
            var manifest = new CheckpointManifest();
            for (var i = 1; i <= 3; i++)
                manifest.Checkpoints.Add(new CheckpointSpec { Id = $"CP-{i}", After = ["S1"], Command = "true", EstimatedMinutes = 1 });
            var repo = TempDir();
            var run = CreateFixtureRun(manifest, new RunRequest
            {
                Slots = "off", KeepOutputs = true, Parallel = 2,
                OwnerTaskId = TaskId.ToString(), OwnerSessionId = SessionId.ToString(),
            }, repo);
            var handler = new OwnerHandler();
            var slots = new BoundarySlots();
            var polls = 0;
            var execute = CheckpointApp.ExecuteAsync(run, abort.Token,
                Runtime(handler, driver, slots, (_, token) =>
                    Interlocked.Increment(ref polls) == 1 ? poll.Task.WaitAsync(token) : HoldDelay(TimeSpan.Zero, token)));
            try
            {
                await entered.Task.WaitAsync(HangGuard);
                handler.TaskStatus = terminal;
                poll.TrySetResult();
                // Signals, not wall budgets: HangGuard only bounds a hang (round 5; a 5 s budget on
                // the executor's completion timed out while all 44 tests of this class ran at once).
                await canceled.Task.WaitAsync(HangGuard);
                execute.IsCompleted.ShouldBeFalse();
                release.TrySetResult();
                (await execute.WaitAsync(HangGuard)).ShouldBe(ExitCodes.OwnerEnded);
                driver.Count(_ => true).ShouldBe(2);
                slots.Acquires.ShouldBe(2);
                slots.Releases.ShouldBe(2);
                var state = new RunStateStore().TryRead(Path.Combine(run, "state.json"))!;
                state.Rows.Single(row => row.Id == "CP-3").State.ShouldBe("owner-ended");
                state.Reason.ShouldBe("owner-ended");
                File.ReadAllText(Path.Combine(run, "report.md")).ShouldContain("exit=7");
                var dead = new ProcessIdentityProbe().Current() with { Pid = int.MaxValue, StartUtcTicks = 1 };
                ExecutorOwnershipStore.Write(run, dead);
                CheckpointFixtures.MarkRun(run, alive: false);
                (await new WaitCommand(liveness: new DeadLiveness()).WaitAsync(run, TimeSpan.FromSeconds(1),
                    TimeSpan.FromMinutes(1), TextWriter.Null, CancellationToken.None)).ShouldBe(ExitCodes.OwnerEnded);
            }
            finally
            {
                poll.TrySetResult();
                release.TrySetResult();
                try { await execute.WaitAsync(HangGuard); }
                catch (TimeoutException)
                {
                    abort.Cancel();
                    await execute.WaitAsync(HangGuard);
                }
            }
        }
    }

    private static readonly Guid TaskId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid SessionId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid OtherTaskId = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private const string Token = "C759-SYNTHETIC-SECRET-SENTINEL";

    private static Func<string, string?> OwnerEnvironment(string? taskId = null) => name => name switch
    {
        "ANTIPHON_TASK_ID" => taskId ?? TaskId.ToString(),
        "ANTIPHON_SESSION_ID" => SessionId.ToString(),
        "ANTIPHON_API" => "http://owner.invalid",
        "ANTIPHON_TASK_TOKEN" => Token,
        _ => null,
    };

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

    // Bounds a hang only. Every wait it guards completes on a signal; none asserts elapsed time.
    private static readonly TimeSpan HangGuard = TimeSpan.FromMinutes(2);

    // No test here reads host.txt or git.txt. Without these texts each executor admission captures them for real:
    // a `dotnet --version` child and, in a fixture repo that is not a Git checkout, four `git` children, which
    // a full parallel run turns into seconds per test.
    private const string FixtureSnapshot = "fixture";

    private static Task HoldDelay(TimeSpan _, CancellationToken token) => Task.Delay(Timeout.InfiniteTimeSpan, token);

    private static CheckpointManifest CommandManifest() => new()
    {
        Checkpoints = [new CheckpointSpec { Id = "CP-1", After = ["S1"], Command = "true", EstimatedMinutes = 1 }],
    };

    private static string CreateFixtureRun(CheckpointManifest manifest, RunRequest request, string repo) {
        foreach (var build in manifest.Builds) Directory.CreateDirectory(ProjectWriteRoots.DirectoryOf(Path.GetFullPath(Path.Combine(repo, build.Project))));
        return CheckpointApp.CreateRun(manifest, request, repo,
            new CheckpointApp.Runtime { SourceCapture = _ => CheckpointFixtures.CleanSource(), SourceBranch = FixtureSnapshot });
    }

    private string NewBoundRun(CheckpointManifest? manifest = null, int? attempt = null)
    {
        var repo = TempDir();
        return CreateFixtureRun(manifest ?? CommandManifest(), new RunRequest
        {
            Slots = "off", KeepOutputs = true, OwnerTaskId = TaskId.ToString(), OwnerSessionId = SessionId.ToString(),
            OwnerAttempt = attempt,
        }, repo);
    }

    private static CheckpointApp.Runtime Runtime(OwnerHandler handler, IDriver? driver = null, IBuildSlotClient? slots = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null) => new()
    {
        HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
        EnvironmentLookup = OwnerEnvironment(), OwnerHandler = handler, Delay = delay ?? HoldDelay,
        Driver = driver ?? new FakeDriver(), Slots = slots ?? new FixedSlotClient("off"),
        SourceCapture = _ => CheckpointFixtures.CleanSource(),
    };

    [Test]
    public async Task terminal_owner_refuses_start_without_creating_a_run()
    {
        foreach (var status in new[] { "Succeeded", "Failed", "Canceled" })
        {
            var root = TempDir();
            var handler = new OwnerHandler { TaskStatus = status };
            var launches = 0;
            var runtime = new CheckpointApp.Runtime
            {
                HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
                SourceCapture = _ => CheckpointFixtures.CleanSource(),
                EnvironmentLookup = OwnerEnvironment(), OwnerHandler = handler, Delay = HoldDelay,
                Launch = _ => { launches++; return 123; },
            };
            var started = await CheckpointApp.StartAsync(CommandManifest(), new RunRequest(), root, TextWriter.Null, runtime);
            started.ExitCode.ShouldBe(ExitCodes.OwnerEnded);
            launches.ShouldBe(0);
            Directory.Exists(Path.Combine(root, ".antiphon", "checkpoints")).ShouldBeFalse();
        }
    }

    [Test]
    [Arguments("stale", "Live", "Working", null, 1)]
    [Arguments("stale", "TimeoutOnce", "Working", null, 2)]
    [Arguments("stale", "ServerErrorOnce", "Working", null, 2)]
    [Arguments("stale", "ResetOnce", "Working", null, 2)]
    [Arguments("stale", "Timeout", "Working", "owner-unverified", 2)]
    [Arguments("current", "Live", "Succeeded", "owner-ended", 1)]
    [Arguments("forged", "Denied", "Working", "owner-unverified", 1)]
    [Arguments("forged", "Live", "Working", null, 1)]
    [Arguments("stale", "Unassigned", "Working", "owner-unverified", 1)]
    public async Task starter_pins_only_the_authoritative_assignment(
        string launchIdentity, string lookup, string taskStatus, string? failure, int attempts)
    {
        var envTask = launchIdentity == "current" ? TaskId : OtherTaskId;
        var handler = new OwnerHandler
        {
            TaskStatus = taskStatus,
            OtherTaskStatus = launchIdentity == "stale" ? "Succeeded" : "Working",
            Assignment = call => lookup switch
            {
                "Timeout" => throw new TaskCanceledException("synthetic assignment timeout"),
                "TimeoutOnce" when call == 1 => throw new TaskCanceledException("synthetic assignment timeout"),
                "ServerErrorOnce" when call == 1 => new(HttpStatusCode.InternalServerError),
                "ResetOnce" when call == 1 => throw new HttpRequestException("synthetic connection reset",
                    new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset)),
                "Denied" => new(HttpStatusCode.Forbidden),
                "Unassigned" => OwnerHandler.AssignmentResponse("unassigned"),
                _ => OwnerHandler.AssignmentResponse(taskStatus == "Succeeded" ? "ended" : taskStatus),
            },
        };
        var environment = OwnerEnvironment(envTask.ToString("D"));
        var clock = new FastUncertaintyClock();
        var launches = 0;
        var root = TempDir();
        using var output = new StringWriter();
        var started = await CheckpointApp.StartAsync(CommandManifest(), new RunRequest { Slots = "off" }, root, output,
            new CheckpointApp.Runtime
            {
                HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
                EnvironmentLookup = environment,
                OwnerHandler = handler,
                OwnerClock = clock.Now,
                OwnerUncertaintyBudget = TimeSpan.FromSeconds(6),
                Delay = clock.Delay,
                SourceCapture = _ => CheckpointFixtures.CleanSource(),
                ToolDirectory = TinyToolDirectory(),
                Launch = _ => { launches++; return Environment.ProcessId; },
            });

        started.ExitCode.ShouldBe(failure switch
        {
            null => ExitCodes.Green,
            "owner-ended" => ExitCodes.OwnerEnded,
            _ => ExitCodes.OwnerUnverified,
        }, output.ToString());
        if (failure is null)
        {
            var pinned = System.Text.Json.JsonSerializer.Deserialize<RunRequest>(
                File.ReadAllText(Path.Combine(started.RunDirectory, "request.json")), CheckpointApp.Json)!;
            pinned.OwnerTaskId.ShouldBe(TaskId.ToString("D"));
            pinned.OwnerAttempt.ShouldBe(1);
            pinned.OwnerSessionId.ShouldBe(SessionId.ToString("D"));
            launches.ShouldBe(1);
        }
        else
        {
            output.ToString().ShouldContain("CHECKPOINT owner " + failure);
            if (failure == "owner-unverified")
                output.ToString().ShouldContain("current assignment");
            started.RunDirectory.ShouldBeEmpty();
            launches.ShouldBe(0);
            Directory.Exists(Path.Combine(root, ".antiphon", "checkpoints")).ShouldBeFalse();
        }
        handler.AssignmentCalls.ShouldBe(attempts);
        handler.OtherTaskCalls.ShouldBe(0);
        handler.Calls.ShouldBe(0, "one assignment read supplies both identity and state");
    }

    [Test]
    [Arguments("unassigned")]
    [Arguments("not-applicable")]
    [Arguments("forbidden")]
    [Arguments("unauthorized")]
    public async Task executor_reports_unverified_admission_without_running_a_row(string response)
    {
        var handler = new OwnerHandler
        {
            Assignment = _ => response switch
            {
                "forbidden" => new(HttpStatusCode.Forbidden),
                "unauthorized" => new(HttpStatusCode.Unauthorized),
                _ => OwnerHandler.AssignmentResponse(response),
            },
        };
        var clock = new FastUncertaintyClock();
        var driver = new FakeDriver();
        var run = NewBoundRun(attempt: 1);
        var exit = await CheckpointApp.ExecuteAsync(run, CancellationToken.None, new CheckpointApp.Runtime
        {
            HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
            EnvironmentLookup = OwnerEnvironment(),
            OwnerHandler = handler,
            Driver = driver,
            SourceCapture = _ => CheckpointFixtures.CleanSource(),
            Delay = clock.Delay,
            OwnerClock = clock.Now,
            OwnerUncertaintyBudget = TimeSpan.FromSeconds(6),
        });

        driver.Count(_ => true).ShouldBe(0);
        var state = new RunStateStore().TryRead(Path.Combine(run, "state.json")).ShouldNotBeNull();
        state.Reason.ShouldBe("owner-unverified");
        exit.ShouldBe(ExitCodes.OwnerUnverified, "an executor that could not verify its credential must report unverified admission");
        state.ExitCode.ShouldBe(ExitCodes.OwnerUnverified);
        state.Rows.ShouldHaveSingleItem().ExitCode.ShouldBe(ExitCodes.OwnerUnverified);
        handler.AssignmentCalls.ShouldBe(1);
        var receipt = ReadExecutorReport(run);
        receipt.ExitCode.ShouldBe(ExitCodes.OwnerUnverified);
        receipt.Reason.ShouldBe("owner-unverified");
    }

    [Test]
    [Arguments("successor")]
    [Arguments("new-attempt")]
    public async Task executor_stops_when_its_pinned_assignment_is_replaced(string transition)
    {
        var handler = new OwnerHandler
        {
            Assignment = _ => transition == "successor"
                ? OwnerHandler.AssignmentResponse(ownerId: OtherTaskId)
                : OwnerHandler.AssignmentResponse(attempt: 2),
        };
        var driver = new FakeDriver();
        var run = NewBoundRun(attempt: 1);

        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, Runtime(handler, driver))).ShouldBe(ExitCodes.OwnerReplaced);

        handler.AssignmentCalls.ShouldBe(1);
        handler.Calls.ShouldBe(0);
        driver.Count(_ => true).ShouldBe(0);
        new RunStateStore().TryRead(Path.Combine(run, "state.json")).ShouldNotBeNull().Reason.ShouldBe("owner-replaced");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task report_merge_preserves_revocation_after_the_last_green_row(bool includeGreenRun)
    {
        var repo = TempDir();
        var manifest = CommandManifest();
        var request = new RunRequest
        {
            Slots = "off", KeepOutputs = true, OwnerTaskId = TaskId.ToString(),
            OwnerSessionId = SessionId.ToString(), OwnerAttempt = 1,
        };
        var run = CreateFixtureRun(manifest, request, repo);
        var statePath = Path.Combine(run, "state.json");
        var stateStore = new RunStateStore();
        var driver = new FakeDriver();
        var revoked = false;
        var handler = new OwnerHandler
        {
            Assignment = _ =>
            {
                if (!revoked)
                    return OwnerHandler.AssignmentResponse();
                var finishing = stateStore.TryRead(statePath).ShouldNotBeNull();
                finishing.Phase.ShouldBe("finishing");
                finishing.Rows.ShouldHaveSingleItem().ExitCode.ShouldBe(ExitCodes.Green);
                return OwnerHandler.AssignmentResponse("unassigned");
            },
        };
        driver.When(_ => true, (_, _) =>
        {
            revoked = true;
            return Task.FromResult(new DriverResult(0, "", ""));
        });

        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, Runtime(handler, driver)))
            .ShouldBe(ExitCodes.OwnerReplaced);
        driver.Count(_ => true).ShouldBe(1);
        var revokedReceipt = ReadExecutorReport(run);
        revokedReceipt.ExitCode.ShouldBe(ExitCodes.OwnerReplaced);
        revokedReceipt.Reason.ShouldBe("owner-replaced");
        revokedReceipt.Rows.ShouldHaveSingleItem().ExitCode.ShouldBe(ExitCodes.Green);

        if (includeGreenRun)
        {
            var greenRun = CreateFixtureRun(manifest, request, repo);
            (await CheckpointApp.ExecuteAsync(greenRun, CancellationToken.None, Runtime(new OwnerHandler())))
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

    private static ReportModel ReadExecutorReport(string run) =>
        JsonSerializer.Deserialize<ReportModel>(File.ReadAllText(Path.Combine(run, "report.json")), ReportWriter.Json)
            .ShouldNotBeNull();

    [Test]
    public async Task executor_rechecks_owner_after_start_admission()
    {
        var handler = new OwnerHandler { TaskStatus = "Succeeded" };
        var driver = new FakeDriver();
        var run = NewBoundRun();
        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, Runtime(handler, driver))).ShouldBe(ExitCodes.OwnerEnded);
        driver.Count(_ => true).ShouldBe(0);
        var state = new RunStateStore().TryRead(Path.Combine(run, "state.json"))!;
        state.Phase.ShouldBe("done");
        state.Reason.ShouldBe("owner-ended");
        File.ReadAllText(Path.Combine(run, "report.md")).ShouldContain("reason=owner-ended");
    }

    [Test]
    public async Task each_build_rechecks_owner_immediately_before_launch()
    {
        var manifest = new CheckpointManifest();
        manifest.Builds.Add(new BuildSpec { Id = "bin-a", Project = "tests/Antiphon.Tests", OutputPath = "bin-a/" });
        manifest.Checkpoints.Add(CheckpointFixtures.Row("CP-1", "bin-a"));
        var handler = new OwnerHandler();
        var slots = new BoundarySlots { OnAcquire = _ => handler.TaskStatus = "Succeeded" };
        var driver = new FakeDriver();
        var run = NewBoundRun(manifest);
        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, Runtime(handler, driver, slots))).ShouldBe(ExitCodes.OwnerEnded);
        slots.Acquires.ShouldBeGreaterThan(0);
        driver.Count(_ => true).ShouldBe(0);
        slots.Releases.ShouldBe(slots.Acquires);
    }

    [Test]
    public async Task each_row_and_rerun_rechecks_owner_before_launch()
    {
        var handler = new OwnerHandler();
        var slots = new BoundarySlots { OnAcquire = _ => handler.TaskStatus = "Succeeded" };
        var driver = new FakeDriver();
        var run = NewBoundRun();
        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, Runtime(handler, driver, slots))).ShouldBe(ExitCodes.OwnerEnded);
        driver.Count(_ => true).ShouldBe(0);
        new RunStateStore().TryRead(Path.Combine(run, "state.json"))!.Reason.ShouldBe("owner-ended");

        const string flaky = "Antiphon.Tests.FlakyTests.flaky";
        var retryHandler = new OwnerHandler();
        var retryDriver = new FakeDriver();
        retryDriver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(0, "", "")));
        retryDriver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), (flaky, "Failed"));
            retryHandler.TaskStatus = "Succeeded";
            return Task.FromResult(new DriverResult(1, "", ""));
        });
        var retryManifest = new CheckpointManifest();
        retryManifest.Builds.Add(new BuildSpec { Id = "bin-a", Project = "tests/Antiphon.Tests", OutputPath = "bin-a/" });
        retryManifest.Checkpoints.Add(new CheckpointSpec
        {
            Id = "CP-1", After = ["S1"], Build = "bin-a", Filter = "/*/*/FlakyTests/*",
            Expect = ["FlakyTests"], MinExecuted = 1, EstimatedMinutes = 1,
        });
        var repo = TempDir();
        var retryRun = CreateFixtureRun(retryManifest, new RunRequest
        {
            Slots = "off", KeepOutputs = true, KnownFlaky = [flaky],
            OwnerTaskId = TaskId.ToString(), OwnerSessionId = SessionId.ToString(),
        }, repo);
        (await CheckpointApp.ExecuteAsync(retryRun, CancellationToken.None, Runtime(retryHandler, retryDriver))).ShouldBe(ExitCodes.OwnerEnded);
        retryDriver.Count(CheckpointFixtures.IsRun).ShouldBe(1);
        new RunStateStore().TryRead(Path.Combine(retryRun, "state.json"))!.Reason.ShouldBe("owner-ended");
    }

    [Test]
    public async Task ownership_loss_cancels_slot_wait_and_rejects_a_late_grant(CancellationToken cancellationToken)
    {
        using var timing = new CheckpointTimingHarness(nameof(ownership_loss_cancels_slot_wait_and_rejects_a_late_grant), "CP-1", cancellationToken);
        foreach (var late in new[] { false, true })
        {
            var releases = 0;
            var handler = new OwnerHandler();
            var poll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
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
                token => CheckpointApp.ExecuteAsync(run, token, Runtime(handler, driver, slots, (_, ct) => poll.Task.WaitAsync(ct))),
                RegisterCheckpointWork, () => poll.TrySetResult());
            var execute = owner.Execution;
            await owner.VerifyAsync(async () =>
            {
                await timing.PhaseAsync("slot-entered", entered.Task, execute);
                handler.TaskStatus = "Succeeded";
                poll.TrySetResult();
                await timing.PhaseAsync("slot-canceled", canceled.Task, execute);
                await timing.PhaseAsync("execution-finished", execute);
                (await execute).ShouldBe(ExitCodes.OwnerEnded);
                driver.Count(_ => true).ShouldBe(0, "late-grant-no-launch");
                releases.ShouldBe(late ? 1 : 0, "late-grant-release-once");
                var state = new RunStateStore().TryRead(Path.Combine(run, "state.json"))!;
                state.Phase.ShouldBe("done");
                state.Reason.ShouldBe("owner-ended");
                state.ExitCode.ShouldBe(ExitCodes.OwnerEnded);
                File.ReadAllText(Path.Combine(run, "report.md")).ShouldContain("exit=7");
            });
        }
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
    public async Task owner_read_allows_slow_recovery_and_uses_twelve_second_deadline()
    {
        var handler = new OwnerHandler();
        for (var i = 0; i < 4; i++) handler.Next.Enqueue("HTTP500");
        handler.Next.Enqueue("Working");
        using var owner = new TaskOwnerGuard(OwnerEnvironment(), handler, (_, _) => Task.CompletedTask,
            expectedTaskId: TaskId.ToString("D"),
            deadline: (span, token) =>
            {
                span.ShouldBe(TimeSpan.FromSeconds(12));
                return CancellationTokenSource.CreateLinkedTokenSource(token);
            });
        (await owner.EnsureLiveAsync(CancellationToken.None)).ShouldBeTrue();
        handler.Calls.ShouldBe(5);
        owner.Reason.ShouldBeNull();
    }

    [Test]
    public async Task executor_log_records_each_failed_owner_read_without_stopping_work()
    {
        var handler = new OwnerHandler();
        handler.Next.Enqueue("Working");
        handler.Next.Enqueue("HTTP500");
        handler.Next.Enqueue("Working");
        var driver = new FakeDriver();
        var run = NewBoundRun();
        var delays = 0;
        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None,
            Runtime(handler, driver, delay: (_, token) =>
                Interlocked.Increment(ref delays) == 1 ? Task.CompletedTask : HoldDelay(TimeSpan.Zero, token)))).ShouldBe(0);
        driver.Count(_ => true).ShouldBe(1);
        File.ReadAllText(Path.Combine(run, "executor.log")).ShouldContain("owner read failed: http 500");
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
    public async Task terminal_publication_waits_for_driver_exit_and_lease_disposal(CancellationToken cancellationToken)
    {
        using var timing = new CheckpointTimingHarness(nameof(terminal_publication_waits_for_driver_exit_and_lease_disposal), "CP-1", cancellationToken);
        var handler = new OwnerHandler();
        var poll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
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
            token => CheckpointApp.ExecuteAsync(run, token, Runtime(handler, driver, slots, (_, ct) => poll.Task.WaitAsync(ct))),
            RegisterCheckpointWork, () => { poll.TrySetResult(); driverExit.TrySetResult(); release.TrySetResult(); });
        var execute = owner.Execution;
        await owner.VerifyAsync(async () =>
        {
            await timing.PhaseAsync("driver-entered", entered.Task, execute);
            handler.TaskStatus = "Succeeded";
            poll.TrySetResult();
            await timing.PhaseAsync("driver-canceled", observed.Task, execute);
            execute.IsCompleted.ShouldBeFalse();
            new RunStateStore().TryRead(Path.Combine(run, "state.json"))!.Phase.ShouldNotBe("done", "driver-exit-barrier");
            driverExit.TrySetResult();
            await timing.PhaseAsync("release-entered", releaseEntered.Task, execute);
            execute.IsCompleted.ShouldBeFalse();
            new RunStateStore().TryRead(Path.Combine(run, "state.json"))!.Phase.ShouldNotBe("done", "lease-release-barrier");
            release.TrySetResult();
            await timing.PhaseAsync("execution-finished", execute);
            (await execute).ShouldBe(ExitCodes.OwnerEnded);
            slots.Releases.ShouldBe(1);
            var state = new RunStateStore().TryRead(Path.Combine(run, "state.json"))!;
            state.Phase.ShouldBe("done");
            state.ExitCode.ShouldBe(ExitCodes.OwnerEnded);
            state.Reason.ShouldBe("owner-ended");
            File.ReadAllText(Path.Combine(run, "report.md")).ShouldContain("exit=7");
        });
    }

    [Test]
    public async Task stopped_bound_session_ends_an_unsettled_task()
    {
        foreach (var status in new[] { "Stopped", "Failed", "Stopping" })
        {
            var handler = new OwnerHandler { SessionStatus = status };
            using var owner = new TaskOwnerGuard(OwnerEnvironment(), handler, (_, _) => Task.CompletedTask,
                expectedTaskId: TaskId.ToString("D"));
            (await owner.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();
            owner.Reason.ShouldBe("owner-ended");
            handler.Calls.ShouldBe(1);
        }
        foreach (var status in new[] { "Dispatched", "Working", "Blocked" })
        {
            var handler = new OwnerHandler { TaskStatus = status };
            using var owner = new TaskOwnerGuard(OwnerEnvironment(), handler, expectedTaskId: TaskId.ToString("D"));
            (await owner.EnsureLiveAsync(CancellationToken.None)).ShouldBeTrue();
        }
    }

    [Test]
    public async Task mismatched_task_or_session_is_unverified()
    {
        foreach (var (wrongTask, wrongSession) in new[] { (true, false), (false, true) })
        {
            var handler = new OwnerHandler { WrongTask = wrongTask, WrongSession = wrongSession };
            var clock = new FastUncertaintyClock();
            using var owner = new TaskOwnerGuard(OwnerEnvironment(), handler, clock.Delay,
                expectedTaskId: TaskId.ToString("D"),
                now: clock.Now, uncertaintyBudget: TimeSpan.FromSeconds(6));
            (await owner.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();
            owner.Reason.ShouldBe("owner-unverified");
            handler.Calls.ShouldBe(3);
        }
    }

    [Test]
    public async Task unbound_runs_and_normal_starter_exit_remain_allowed()
    {
        var unbound = NewBoundRun();
        var requestPath = Path.Combine(unbound, "request.json");
        var request = System.Text.Json.JsonSerializer.Deserialize<RunRequest>(File.ReadAllText(requestPath), CheckpointApp.Json)!;
        request.OwnerTaskId = null;
        request.OwnerSessionId = null;
        File.WriteAllText(requestPath, System.Text.Json.JsonSerializer.Serialize(request, CheckpointApp.Json));
        var handler = new OwnerHandler();
        var runtime = new CheckpointApp.Runtime
        {
            HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
            SourceCapture = _ => CheckpointFixtures.CleanSource(),
            EnvironmentLookup = _ => null, OwnerHandler = handler, Driver = new FakeDriver(), Slots = new FixedSlotClient("off"),
        };
        (await CheckpointApp.ExecuteAsync(unbound, CancellationToken.None, runtime)).ShouldBe(0);
        handler.Calls.ShouldBe(0);

        var bound = NewBoundRun();
        (await CheckpointApp.ExecuteAsync(bound, CancellationToken.None, Runtime(handler))).ShouldBe(0);
        handler.Calls.ShouldBeGreaterThan(0);

        var starterRoot = TempDir();
        var starterHandler = new OwnerHandler();
        var starterImage = new LaunchedImageIo();
        var starterRuntime = new CheckpointApp.Runtime
        {
            HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
            CleanupContext = starterImage.Context,
            SourceCapture = _ => CheckpointFixtures.CleanSource(),
            EnvironmentLookup = OwnerEnvironment(), OwnerHandler = starterHandler,
            Delay = HoldDelay, Driver = new FakeDriver(), Slots = new FixedSlotClient("off"),
            ToolDirectory = TinyToolDirectory(),
            Launch = _ => Environment.ProcessId,
        };
        var started = await CheckpointApp.StartAsync(CommandManifest(), new RunRequest { Slots = "off", KeepOutputs = true },
            starterRoot, TextWriter.Null, starterRuntime);
        started.ExitCode.ShouldBe(0);
        starterImage.RunDirectory = started.RunDirectory;
        (await CheckpointApp.ExecuteAsync(started.RunDirectory, CancellationToken.None, starterRuntime)).ShouldBe(0);

        var crashing = new FakeDriver();
        crashing.When(_ => true, (_, _) => throw new IOException("synthetic unbound crash"));
        var crashRun = NewBoundRun();
        var crashRequestPath = Path.Combine(crashRun, "request.json");
        var crashRequest = System.Text.Json.JsonSerializer.Deserialize<RunRequest>(File.ReadAllText(crashRequestPath), CheckpointApp.Json)!;
        crashRequest.OwnerTaskId = null;
        crashRequest.OwnerSessionId = null;
        File.WriteAllText(crashRequestPath, System.Text.Json.JsonSerializer.Serialize(crashRequest, CheckpointApp.Json));
        (await CheckpointApp.ExecuteAsync(crashRun, CancellationToken.None, new CheckpointApp.Runtime
        {
            HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
            SourceCapture = _ => CheckpointFixtures.CleanSource(),
            EnvironmentLookup = _ => null, Driver = crashing, Slots = new FixedSlotClient("off"),
        })).ShouldBe(ExitCodes.ExecutorCrashed);
    }

    [Test]
    public async Task transient_owner_errors_recover_and_persistent_errors_stop()
    {
        var handler = new OwnerHandler();
        handler.Next.Enqueue("HTTP500");
        handler.Next.Enqueue("Working");
        var clock = new FastUncertaintyClock();
        using var owner = new TaskOwnerGuard(OwnerEnvironment(), handler, clock.Delay,
            expectedTaskId: TaskId.ToString("D"),
            now: clock.Now, uncertaintyBudget: TimeSpan.FromSeconds(6));
        (await owner.EnsureLiveAsync(CancellationToken.None)).ShouldBeTrue();
        handler.Next.Enqueue("HTTP500");
        handler.Next.Enqueue("HTTP500");
        handler.Next.Enqueue("HTTP500");
        (await owner.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();
        owner.Reason.ShouldBe("owner-unverified");
        handler.Calls.ShouldBe(5);

        using var incomplete = new TaskOwnerGuard(name => name == "ANTIPHON_TASK_ID" ? TaskId.ToString() : null,
            new OwnerHandler(), (_, _) => Task.CompletedTask);
        (await incomplete.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();
        incomplete.Reason.ShouldBe("owner-unverified");

        var held = new OwnerHandler();
        for (var i = 0; i < 3; i++) held.Next.Enqueue("HOLD");
        var deadlines = Enumerable.Range(0, 3)
            .Select(_ => new TaskCompletionSource<CancellationTokenSource>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var index = 0;
        var timedClock = new FastUncertaintyClock();
        using var timed = new TaskOwnerGuard(OwnerEnvironment(), held, timedClock.Delay,
            expectedTaskId: TaskId.ToString("D"),
            deadline: (span, token) =>
            {
                span.ShouldBe(TimeSpan.FromSeconds(12));
                var source = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadlines[index++].TrySetResult(source);
                return source;
            }, now: timedClock.Now, uncertaintyBudget: TimeSpan.FromSeconds(6));
        var observation = timed.EnsureLiveAsync(CancellationToken.None);
        foreach (var gate in deadlines)
            (await gate.Task.WaitAsync(HangGuard)).Cancel();
        (await observation).ShouldBeFalse();
        held.HeldCanceled.Count.ShouldBe(3);
        held.HeldCanceled.All(receipt => receipt.Task.IsCompleted).ShouldBeTrue();

        var brokenBody = new OwnerHandler();
        for (var i = 0; i < 3; i++) brokenBody.Next.Enqueue("IO");
        var brokenClock = new FastUncertaintyClock();
        using var unreadable = new TaskOwnerGuard(OwnerEnvironment(), brokenBody, brokenClock.Delay,
            expectedTaskId: TaskId.ToString("D"),
            now: brokenClock.Now, uncertaintyBudget: TimeSpan.FromSeconds(6));
        (await unreadable.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();
        unreadable.Reason.ShouldBe("owner-unverified");
        brokenBody.Calls.ShouldBe(3);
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
        var manifest = new CheckpointManifest();
        manifest.Checkpoints.Add(new CheckpointSpec { Id = "CP-1", After = ["S1"], Command = "true", EstimatedMinutes = 1 });
        manifest.Checkpoints.Add(new CheckpointSpec { Id = "CP-2", After = ["S1"], Command = "true", EstimatedMinutes = 1 });
        var repo = TempDir();
        var run = CreateFixtureRun(manifest, new RunRequest
        {
            Slots = "off", KeepOutputs = true, Parallel = 1,
            OwnerTaskId = TaskId.ToString(), OwnerSessionId = SessionId.ToString(),
        }, repo);
        var handler = new OwnerHandler();
        var slots = new BoundarySlots();
        var clock = new CheckpointStepClock();
        var sink = new OwnerLineSink();
        var owner = new CheckpointExecutionOwner(timing, token => CheckpointApp.ExecuteAsync(run, token, new CheckpointApp.Runtime
        {
            HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
            SourceCapture = _ => CheckpointFixtures.CleanSource(),
            EnvironmentLookup = OwnerEnvironment(), OwnerHandler = handler, Delay = clock.Delay, OwnerClock = clock.Now,
            Driver = driver, Slots = slots, LogSinkFactory = _ => sink,
        }), RegisterCheckpointWork, () => release.TrySetResult());
        var execute = owner.Execution;
        await owner.VerifyAsync(async () =>
        {
            await timing.PhaseAsync("driver-entered", entered.Task, execute);
            handler.TaskStatus = "HTTP500";
            await ReachUnverifiedAsync(timing, clock, sink, execute, TimeSpan.FromMinutes(3));
            await NextOwnerDelayAsync(timing, clock, execute); // End has returned; future delay is closed.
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
            var state = new RunStateStore().TryRead(Path.Combine(run, "state.json"))!;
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
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new DriverResult(0, "finished", "");
        });
        var manifest = new CheckpointManifest();
        manifest.Checkpoints.Add(new CheckpointSpec { Id = "CP-1", After = ["S1"], Command = "true", EstimatedMinutes = 1 });
        manifest.Checkpoints.Add(new CheckpointSpec { Id = "CP-2", After = ["S1"], Command = "true", EstimatedMinutes = 1 });
        var repo = TempDir();
        var run = CreateFixtureRun(manifest, new RunRequest
        {
            Slots = "off", KeepOutputs = true, Parallel = 1,
            OwnerTaskId = TaskId.ToString(), OwnerSessionId = SessionId.ToString(),
        }, repo);
        var handler = new OwnerHandler();
        var slots = new BoundarySlots();
        var clock = new CheckpointStepClock();
        var sink = new OwnerLineSink();
        var owner = new CheckpointExecutionOwner(timing, token => CheckpointApp.ExecuteAsync(run, token, new CheckpointApp.Runtime
        {
            HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
            SourceCapture = _ => CheckpointFixtures.CleanSource(),
            EnvironmentLookup = OwnerEnvironment(), OwnerHandler = handler, Delay = clock.Delay, OwnerClock = clock.Now,
            OwnerUncertaintyBudget = TimeSpan.FromSeconds(6),
            Driver = driver, Slots = slots, LogSinkFactory = _ => sink,
        }), RegisterCheckpointWork, () => { });
        var execute = owner.Execution;
        await owner.VerifyAsync(async () =>
        {
            await timing.PhaseAsync("driver-entered", entered.Task, execute);
            handler.TaskStatus = "HTTP500";
            await ReachUnverifiedAsync(timing, clock, sink, execute, TimeSpan.FromSeconds(6));
            var next = await NextOwnerDelayAsync(timing, clock, execute);
            cancelled.Task.IsCompleted.ShouldBeFalse("uncertainty-keeps-running");
            slots.Acquires.ShouldBe(1);
            slots.Releases.ShouldBe(0);
            handler.TaskStatus = "Canceled";
            next.Advance();
            await timing.PhaseAsync("driver-canceled", cancelled.Task, execute);
            await timing.PhaseAsync("execution-finished", execute);
            (await execute).ShouldBe(ExitCodes.OwnerEnded);
            calls.ShouldBe(1);
            slots.Releases.ShouldBe(1);
            var state = new RunStateStore().TryRead(Path.Combine(run, "state.json"))!;
            state.ExitCode.ShouldBe(ExitCodes.OwnerEnded);
            state.Reason.ShouldBe("owner-ended");
            state.Rows.Single(row => row.Id == "CP-1").State.ShouldBe("owner-ended");
            driver.Count(_ => true).ShouldBe(1);
            File.ReadAllText(Path.Combine(run, "report.md")).ShouldContain("reason=owner-ended");
        });
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task session_credential_preserves_the_launch_time_checkpoint_behavior(bool hasLaunchId)
    {
        var environment = OwnerEnvironment();
        var handler = new OwnerHandler { Assignment = _ => OwnerHandler.AssignmentResponse("not-applicable") };
        var image = new LaunchedImageIo();
        var driver = new FakeDriver();
        var runtime = new CheckpointApp.Runtime
        {
            HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
            CleanupContext = image.Context,
            SourceCapture = _ => CheckpointFixtures.CleanSource(),
            EnvironmentLookup = name => !hasLaunchId && name == "ANTIPHON_TASK_ID" ? null : environment(name),
            OwnerHandler = handler,
            ToolDirectory = TinyToolDirectory(),
            Driver = driver,
            Delay = HoldDelay,
            Launch = _ => Environment.ProcessId,
        };
        var started = await CheckpointApp.StartAsync(CommandManifest(), new RunRequest { Slots = "off" },
            TempDir(), TextWriter.Null, runtime);
        started.ExitCode.ShouldBe(ExitCodes.Green);
        var pinned = System.Text.Json.JsonSerializer.Deserialize<RunRequest>(
            File.ReadAllText(Path.Combine(started.RunDirectory, "request.json")), CheckpointApp.Json)!;
        pinned.OwnerTaskId.ShouldBe(hasLaunchId ? TaskId.ToString("D") : null);
        pinned.OwnerAttempt.ShouldBeNull();
        pinned.OwnerAssignmentNotApplicable.ShouldBeTrue();
        image.RunDirectory = started.RunDirectory;
        (await CheckpointApp.ExecuteAsync(started.RunDirectory, CancellationToken.None, runtime)).ShouldBe(ExitCodes.Green);
        driver.Count(_ => true).ShouldBe(1);
        handler.AssignmentCalls.ShouldBe(1);
        (handler.Calls > 0).ShouldBe(hasLaunchId);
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
    public void ownership_loss_keeps_outputs_and_stops_new_cleanup()
    {
        var repo = TempDir();
        CheckpointFixtureProcess.Git(repo, "init", "-q", "-b", "card1199");
        var output = Path.Combine(repo, "bin-owned");
        SafeWrite.Require(SafeWrite.CreateFreshDirectory(output, SafeWrite.Under(repo)));
        var marker = Path.Combine(output, "marker.txt");
        // Reach the deletion boundary with a genuinely tool-created payload;
        // an unrecorded external file correctly refuses before this callback.
        SafeWrite.Require(SafeWrite.Text(marker, "owned", SafeWrite.Under(output)));
        SafeWrite.Require(OwnedOutputLedger.Seal(output));
        var checks = 0;
        Should.Throw<OperationCanceledException>(() => OutputCleanup.CleanOwnedOutputs(repo, ["bin-owned"], 0, false, false,
            beforeDelete: () => { checks++; throw new OperationCanceledException("owner-ended"); },
            createdPaths: [output]));
        checks.ShouldBe(1);
        File.Exists(marker).ShouldBeTrue();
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
        var run = CreateFixtureRun(manifest, new RunRequest { Slots = "off", KeepOutputs = true }, repo);
        var runtime = new CheckpointApp.Runtime { EnvironmentLookup = _ => null, Driver = new FakeDriver(),
            HostSnapshotText = FixtureSnapshot, GitSnapshotText = FixtureSnapshot, SourceBranch = FixtureSnapshot,
            SourceCapture = _ => CheckpointFixtures.CleanSource(),
            Slots = new FixedSlotClient("off"), Platform = new FakePlatform { IsWindows = true } };
        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, runtime)).ShouldBe(0);
        var state = new RunStateStore().TryRead(Path.Combine(run, "state.json"))!;
        (state.TotalTimeoutAt!.Value - state.StartedAt).TotalMinutes.ShouldBe(64);

        var overridden = CreateFixtureRun(manifest, new RunRequest
        {
            Slots = "off", KeepOutputs = true, RowTimeoutMinutes = 7, TotalTimeoutMinutes = 11,
        }, repo);
        (await CheckpointApp.ExecuteAsync(overridden, CancellationToken.None, runtime)).ShouldBe(0);
        var overrideState = new RunStateStore().TryRead(Path.Combine(overridden, "state.json"))!;
        (overrideState.TotalTimeoutAt!.Value - overrideState.StartedAt).TotalMinutes.ShouldBe(11);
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
        var run = CreateFixtureRun(manifest, new RunRequest { Slots = "off", KeepOutputs = true }, repo);
        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, runtime)).ShouldBe(0);
        var state = new RunStateStore().TryRead(Path.Combine(run, "state.json"))!;
        (state.TotalTimeoutAt!.Value - state.StartedAt).TotalMinutes.ShouldBe(30);

        var overridden = CreateFixtureRun(manifest, new RunRequest
        {
            Slots = "off", KeepOutputs = true, TotalTimeoutMinutes = 60,
        }, repo);
        (await CheckpointApp.ExecuteAsync(overridden, CancellationToken.None, runtime)).ShouldBe(0);
        var overrideState = new RunStateStore().TryRead(Path.Combine(overridden, "state.json"))!;
        (overrideState.TotalTimeoutAt!.Value - overrideState.StartedAt).TotalMinutes.ShouldBe(60);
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
                Slots = "off", KeepOutputs = true,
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
                        File.Exists(Path.Combine(Path.GetTempPath(), ".checkpoint-temp-roots", Path.GetFileName(root) + ".json"))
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

    private static async Task<CheckpointStepClock.DelayRequest> NextOwnerDelayAsync(
        CheckpointTimingHarness timing, CheckpointStepClock clock, Task execute)
    {
        var next = clock.NextAsync(timing.Token);
        await timing.PhaseAsync("owner-delay", next, execute);
        return await next;
    }

    private static async Task ReachUnverifiedAsync(CheckpointTimingHarness timing, CheckpointStepClock clock,
        OwnerLineSink sink, Task execute, TimeSpan uncertaintyBudget)
    {
        // First watch step causes the first failed read, then exactly budget/3 failed-read steps.
        for (var i = 0; i <= uncertaintyBudget.TotalSeconds / 3; i++)
        {
            var next = await NextOwnerDelayAsync(timing, clock, execute);
            next.Span.ShouldBe(TimeSpan.FromSeconds(3));
            next.Advance();
            await timing.PhaseAsync("owner-delay", next.Completed.Task, execute);
        }
        await timing.PhaseAsync("owner-unverified", sink.Unverified.Task, execute);
        sink.Lines.ShouldContain(line => line.Contains("owner-unverified", StringComparison.Ordinal));
    }

    private sealed class OwnerHandler : HttpMessageHandler
    {
        private string _taskStatus = "Working";
        private string _sessionStatus = "Running";
        private int _calls;
        public string TaskStatus { get => Volatile.Read(ref _taskStatus); set => Volatile.Write(ref _taskStatus, value); }
        public string SessionStatus { get => Volatile.Read(ref _sessionStatus); set => Volatile.Write(ref _sessionStatus, value); }
        public bool WrongTask { get; set; }
        public bool WrongSession { get; set; }
        public string? OtherTaskStatus { get; init; }
        public Func<int, HttpResponseMessage>? Assignment { get; init; }
        public System.Collections.Concurrent.ConcurrentQueue<string> Next { get; } = new();
        public List<TaskCompletionSource> HeldCanceled { get; } = [];
        public int Calls => Volatile.Read(ref _calls);
        public int AssignmentCalls { get; private set; }
        public int OtherTaskCalls { get; private set; }
        public string? SeenToken { get; private set; }

        public static HttpResponseMessage AssignmentResponse(string state = "Working", int attempt = 1, Guid? ownerId = null)
        {
            var assigned = state is not ("ended" or "unassigned" or "not-applicable");
            var body = System.Text.Json.JsonSerializer.Serialize(new
            {
                taskId = assigned ? ownerId ?? TaskId : (Guid?)null,
                attempt = assigned ? attempt : (int?)null,
                state,
            });
            return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Method.ShouldBe(HttpMethod.Get);
            SeenToken = request.Headers.GetValues("X-Antiphon-Task-Token").Single();
            SeenToken.ShouldBe(Token);
            if (request.RequestUri!.AbsoluteUri == "http://owner.invalid/api/agent-tasks/current-assignment")
            {
                AssignmentCalls++;
                var state = TaskStatus is "Succeeded" or "Failed" or "Canceled" ? "ended" : TaskStatus;
                return Task.FromResult(Assignment?.Invoke(AssignmentCalls) ?? AssignmentResponse(state));
            }

            var id = Guid.Parse(request.RequestUri.Segments[^1]);
            request.RequestUri.AbsoluteUri.ShouldBe("http://owner.invalid/api/agent-tasks/" + id);
            if (id == TaskId)
                Interlocked.Increment(ref _calls);
            else
            {
                id.ShouldBe(OtherTaskId);
                OtherTaskStatus.ShouldNotBeNull();
                OtherTaskCalls++;
            }
            var status = Next.TryDequeue(out var queued) ? queued : TaskStatus;
            if (id == OtherTaskId)
                status = OtherTaskStatus!;
            if (status == "HTTP500")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            if (status == "IO")
                throw new IOException("synthetic owner response read failed");
            if (status == "HOLD")
            {
                var receipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                HeldCanceled.Add(receipt);
                return WaitForCancellation(cancellationToken, receipt);
            }
            var body = System.Text.Json.JsonSerializer.Serialize(new
            {
                summary = new { id = WrongTask ? Guid.Empty : id, agentSessionId = SessionId, status },
                session = new { sessionId = WrongSession ? Guid.Empty : SessionId, status = SessionStatus },
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }

        private static async Task<HttpResponseMessage> WaitForCancellation(CancellationToken token, TaskCompletionSource receipt)
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { receipt.TrySetResult(); throw; }
            throw new InvalidOperationException("held request unexpectedly completed");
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

    private sealed class FastUncertaintyClock
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public DateTimeOffset Now() => _now;
        public Task Delay(TimeSpan span, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _now += span;
            return Task.CompletedTask;
        }
    }

    private sealed class OwnerLineSink : IExecutorLogSink
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();
        public TaskCompletionSource Unverified { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task AppendAsync(string line, CancellationToken cancellationToken)
        {
            Lines.Enqueue(line);
            if (line.Contains("owner-unverified", StringComparison.Ordinal))
                Unverified.TrySetResult();
            return Task.CompletedTask;
        }
        public Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
