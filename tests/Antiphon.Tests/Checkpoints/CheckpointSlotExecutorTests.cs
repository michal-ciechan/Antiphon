using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;

namespace Antiphon.Tests.Checkpoints;

[Category("Integration")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointSlotExecutorTests : CheckpointTestBase
{
    // About 2x the 94.8s max from run 28bbb58e. This class is on
    // CheckpointToolSpawnLimit (width 2). The same chunk includes
    // OutputCleanupTests (45 rows) and CheckpointTaskOwnershipTests (24),
    // which have no class limiter. One hung wait is 190s, under the 900s launch target.
    private static readonly TimeSpan SeatExecutorWallCap = TimeSpan.FromSeconds(190);

    private static readonly Guid TaskId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid SessionId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private const string Token = "C833-SYNTHETIC-OWNER";

    [Test]
    public async Task executor_reachable_broker_grants_build_and_rows()
    {
        await using var host = await BuildSlotBrokerFixture.StartAsync(budget: 2);
        var recorder = (BuildSlotBrokerFixture.Recorder)host.Recording();
        var driver = new FakeDriver();
        var entered = 0;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedOccupancy = 0;
        var siblingSurvivedFirstRelease = false;
        var holderStarts = new System.Collections.Concurrent.ConcurrentDictionary<int, DateTime>();
        driver.When(CheckpointFixtures.IsRun, async (request, _) =>
        {
            observedOccupancy = Math.Max(observedOccupancy, host.Broker.List().Occupied);
            var index = Interlocked.Increment(ref entered);
            if (index == 2) both.TrySetResult();
            await Task.WhenAny(both.Task, Task.Delay(3000));
            if (index == 2)
            {
                for (var attempt = 0; attempt < 100 && !siblingSurvivedFirstRelease; attempt++)
                {
                    siblingSurvivedFirstRelease = host.Broker.List().Occupied == 1;
                    if (!siblingSurvivedFirstRelease) await Task.Delay(10);
                }
            }
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("ExampleSurfaceTests.case", "Passed"));
            return new DriverResult(0, "", "");
        });
        var manifest = BuiltManifest(twoRows: true);
        var run = NewRun(manifest);
        var startUnavailable = 0;
        var exit = await CheckpointApp.ExecuteAsync(run, CancellationToken.None, Runtime(recorder, driver,
            startTimeReader: process =>
            {
                try
                {
                    var started = process.StartTime.ToUniversalTime();
                    holderStarts[process.Id] = started;
                    return started;
                }
                catch (Exception ex) when (IsStartIdentityUnavailable(ex))
                {
                    Interlocked.Increment(ref startUnavailable);
                    throw;
                }
            }));
        SkipWhenStartUnread(Volatile.Read(ref startUnavailable), exit);
        exit.ShouldBe(0);
        entered.ShouldBe(2, "actual driver roster: both row drivers must run");
        observedOccupancy.ShouldBe(2, "simultaneous-holder-roster: rows must have distinct held leases");
        siblingSurvivedFirstRelease.ShouldBeTrue("simultaneous-holder-roster: sibling survives first release");
        driver.Calls.Count(CheckpointFixtures.IsBuild).ShouldBe(1);
        driver.Calls.Single(CheckpointFixtures.IsBuild).Arguments.ShouldContain("-maxcpucount:6");
        var report = ReadReport(run);
        report.Rows.Count.ShouldBe(2);
        report.Rows.ShouldAllBe(row => row.Slot == "granted" && row.Line!.Contains("slot=granted"));
        report.Builds.Single().Slot.ShouldBe("granted");
        host.Broker.List().Occupied.ShouldBe(0);
        var posts = recorder.Calls.Where(call => call.Method == "POST" && call.Path == "/build-slots").ToList();
        // The first row runs on the build's lease and its holder; the second row takes its own.
        posts.Count.ShouldBeGreaterThanOrEqualTo(2);
        holderStarts.Count.ShouldBe(2, "simultaneous-holder-roster: the build with its first row and the second row need distinct children");
        report.Rows.Single(row => row.Id == "CP-1").WaitedSeconds.ShouldBe(0, "the first row waited for no slot of its own");
        foreach (var post in posts)
        {
            using var body = JsonDocument.Parse(post.Body);
            var pid = body.RootElement.GetProperty("pid").GetInt32();
            holderStarts.TryGetValue(pid, out var expected).ShouldBeTrue("outbound-start-equals-holder: actual child PID");
            var wireStart = DateTimeOffset.Parse(body.RootElement.GetProperty("processStartUtc").GetString()!,
                CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            wireStart.Offset.ShouldBe(TimeSpan.Zero, "outbound-start-equals-holder: UTC wire offset");
            wireStart.UtcDateTime.Kind.ShouldBe(DateTimeKind.Utc);
            wireStart.UtcDateTime.ShouldBe(expected,
                TimeSpan.FromMilliseconds(1), "outbound-start-equals-holder: actual child start");
        }
        await using var holder = ProcessLeaseHolder.Start(Environment.ProcessId);
        var first = holder.ProcessStartUtc;
        await Task.Delay(10);
        holder.ProcessStartUtc.ShouldBe(first, "cached-holder-start: repeated reads must be identical");
        AssertCachedHolderStart(first!, () =>
        {
            using var child = Process.GetProcessById(holder.Pid);
            if (child.HasExited)
                throw new InvalidOperationException("hold child exited");
            return child.StartTime;
        });
    }

    [Test]
    public async Task executor_renews_until_driver_finishes_then_releases()
    {
        await using var host = await BuildSlotBrokerFixture.StartAsync(renewEvery: 1);
        var recorder = (BuildSlotBrokerFixture.Recorder)host.Recording();
        var driver = new FakeDriver();
        driver.When(_ => true, async (_, token) =>
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int renews;
                lock (recorder.Calls)
                    renews = recorder.Calls.Count(call => call.Path.EndsWith("/renew", StringComparison.Ordinal));
                if (renews >= 2)
                    break;
                await Task.Delay(20, token);
            }
            return new DriverResult(0, "", "");
        });
        var run = NewRun(CommandManifest());
        Process? child = null;
        var startUnavailable = 0;
        try
        {
            using var wall = new CancellationTokenSource();
            var pending = CheckpointApp.ExecuteAsync(run, wall.Token, Runtime(recorder, driver,
                startTimeReader: process =>
                {
                    try
                    {
                        child = Process.GetProcessById(process.Id);
                        return process.StartTime;
                    }
                    catch (Exception ex) when (IsStartIdentityUnavailable(ex))
                    {
                        Interlocked.Increment(ref startUnavailable);
                        throw;
                    }
                }));
            int exit;
            try
            {
                exit = await pending.WaitAsync(SeatExecutorWallCap);
            }
            catch (System.TimeoutException)
            {
                wall.Cancel();
                throw new System.TimeoutException(
                    $"renew driver exceeded the {SeatExecutorWallCap.TotalSeconds:0}s wall cap.");
            }
            SkipWhenStartUnread(Volatile.Read(ref startUnavailable), exit);
            exit.ShouldBe(0);
            var calls = recorder.Calls.ToArray();
            calls.Count(call => call.Path.EndsWith("/renew", StringComparison.Ordinal)).ShouldBeGreaterThanOrEqualTo(2);
            calls.Last(call => call.Method == "DELETE").Path.ShouldNotBeNullOrWhiteSpace();
            calls.Last().Method.ShouldBe("DELETE", "renew-before-release: no renew after disposal");
            host.Broker.List().Occupied.ShouldBe(0);
            child.ShouldNotBeNull();
            child.HasExited.ShouldBeTrue("renew-before-release: holder exits after driver completion");
        }
        finally
        {
            if (child is not null)
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                child.Dispose();
            }
        }
    }

    [Test]
    public async Task executor_rejection_launches_no_build_or_rows_and_reports_reason()
    {
        await using var host = await BuildSlotBrokerFixture.StartAsync();
        var recorder = (BuildSlotBrokerFixture.Recorder)host.Recording(omitStart: true);
        var driver = new FakeDriver();
        var run = NewRun(BuiltManifest(twoRows: true));
        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, Runtime(recorder, driver))).ShouldBe(2);
        driver.Calls.ShouldBeEmpty("build-driver-count: refusal must precede all drivers");
        recorder.Calls.Count(call => call.Method == "POST" && call.Path == "/build-slots").ShouldBe(1);
        var log = File.ReadAllText(Path.Combine(run, "executor.log"));
        log.ShouldContain("operation=acquire status=400 reason=build_slot_invalid");
        log.ShouldContain("no processStartUtc was given");
        var report = ReadReport(run);
        report.Rows.Count.ShouldBe(2);
        report.Rows.ShouldAllBe(row => row.State == "slot-refused" && row.ExitCode == 2
            && row.Executed == 0 && row.SlotReason == "build_slot_invalid");
        Should.Throw<InvalidOperationException>(() => ReportMerger.Merge([report]),
            "unbuilt-row-source-cannot-be-merged-as-qualified");
        report.Rows.ShouldAllBe(row => row.SlotReason == "build_slot_invalid");
        File.ReadAllText(Path.Combine(run, "report.md")).ShouldContain("slot-reason=build_slot_invalid");
        var probe = new ScriptedHttpHandler();
        probe.Enqueue(HttpStatusCode.BadRequest, """{"type":"probe_denied","detail":"no listing"}""");
        var probeRun = NewRun(BuiltManifest(twoRows: false));
        (await CheckpointApp.ExecuteAsync(probeRun, CancellationToken.None, Runtime(probe, new FakeDriver()))).ShouldBe(2);
        var dependent = ReadReport(probeRun).Rows.Single();
        dependent.SlotReason.ShouldBe("probe_denied", "dependent-admission: probe refusal must reach dependent row");
        dependent.Executed.ShouldBe(0);
    }

    [Test]
    public async Task executor_busy_then_rejection_retains_exact_wait_in_state_report_and_merge()
    {
        var slots = new ScriptedHttpHandler();
        slots.Enqueue(HttpStatusCode.OK, """{"enabled":true,"budget":2,"maxCpuCount":6}""");
        slots.Enqueue(HttpStatusCode.Conflict, """{"type":"build_slot_busy","retryAfterMs":7000}""");
        slots.Enqueue(HttpStatusCode.BadRequest, """{"type":"build_slot_invalid","detail":"rejected after wait"}""");
        var started = DateTimeOffset.UtcNow;
        var now = started;
        Task Delay(TimeSpan span, CancellationToken _) { now += span; return Task.CompletedTask; }
        var driver = new FakeDriver();
        var manifest = BuiltManifest(twoRows: true);
        var run = NewRun(manifest);
        var runtime = Runtime(slots, driver, slotClock: () => now, slotDelay: Delay);
        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, runtime)).ShouldBe(2);
        driver.Calls.ShouldBeEmpty("busy-rejection-driver-count: refusal must precede all drivers");
        slots.Calls.Count(call => call.Method == "POST").ShouldBe(2);
        (now - started).ShouldBe(TimeSpan.FromSeconds(7));

        var state = new RunStateStore().TryRead(Path.Combine(run, "state.json"))!;
        state.Builds.Single().WaitedSeconds.ShouldBe(7, "busy-rejection-build-state-wait");
        state.Rows.ShouldAllBe(row => row.WaitedSeconds == 7, "busy-rejection-dependent-state-wait");
        var report = ReadReport(run);
        report.Builds.Single().WaitedSeconds.ShouldBe(7, "busy-rejection-build-report-wait");
        report.Rows.ShouldAllBe(row => row.WaitedSeconds == 7, "busy-rejection-report-json-wait");
        report.Rows.ShouldAllBe(row => row.Line!.Contains("waited=7s", StringComparison.Ordinal),
            "busy-rejection-dependent-line-wait");
        var markdown = File.ReadAllText(Path.Combine(run, "report.md"));
        markdown.Split("\n").Count(line => line.StartsWith("CHECKPOINT ", StringComparison.Ordinal)
            && line.Contains("waited=7s", StringComparison.Ordinal)).ShouldBe(2,
            "busy-rejection-report-markdown-wait");
        markdown.Split("\n").Count(line => line.StartsWith("CHECKPOINT-TIMING ", StringComparison.Ordinal)
            && line.Contains("waited=7s executed=0.000s wall=0.000s", StringComparison.Ordinal)).ShouldBe(2,
            "busy-rejection-report-markdown-additive-timing");
        Should.Throw<InvalidOperationException>(() => ReportMerger.Merge([report]),
            "unbuilt-row-source-cannot-be-merged-as-qualified");
        report.Rows.ShouldAllBe(row => row.WaitedSeconds == 7, "busy-rejection-report-wait");
    }

    [Test]
    public void report_fallback_line_retains_nonzero_wait_when_result_has_no_line()
    {
        var manifest = CommandManifest();
        var run = NewRun(manifest);
        var request = JsonSerializer.Deserialize<RunRequest>(
            File.ReadAllText(Path.Combine(run, "request.json")), CheckpointApp.Json)!;
        var result = new SchedulerResult
        {
            ExitCode = 2,
            Rows = [new RowRunResult
            {
                Id = "CP-1", State = "slot-refused", ExitCode = 2, Slot = "refused",
                SlotReason = "build_slot_invalid", WaitedSeconds = 7,
            }],
        };
        var report = CheckpointApp.BuildReport(run, TempDir(), request, manifest,
            new RunState { RunId = Path.GetFileName(run) }, result);
        report.Rows.Single().WaitedSeconds.ShouldBe(7, "fallback-report-json-wait");
        report.Rows.Single().Line.Contains("waited=7s", StringComparison.Ordinal)
            .ShouldBeTrue("fallback-report-line-wait");
        ReportWriter.Markdown(report).Contains("waited=7s", StringComparison.Ordinal)
            .ShouldBeTrue("fallback-report-markdown-wait");
    }

    [Test]
    public async Task executor_row_rejection_does_not_run_command()
    {
        await using var host = await BuildSlotBrokerFixture.StartAsync();
        var recorder = (BuildSlotBrokerFixture.Recorder)host.Recording(omitStart: true);
        var driver = new FakeDriver();
        var run = NewRun(CommandManifest());
        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, Runtime(recorder, driver))).ShouldBe(2);
        driver.Calls.ShouldBeEmpty("refused-row-driver-count: command must not launch");
        ReadReport(run).Rows.Single().SlotReason.ShouldBe("build_slot_invalid");
        var client = new BuildSlotClient(host.Recording(omitStart: true), "http://slots.test/build-slots",
            holders: new ProcessLeaseHolderSource());
        var comparer = new BaselineComparer(driver, client);
        await comparer.CompareAsync(TempDir(), TempDir(), "origin/master",
            [new ReportRow { Id = "CP-1", State = "red", Failures = [new ReportFailure { Name = "X.Y" }] }],
            [], CancellationToken.None);
        driver.Calls.ShouldBeEmpty("baseline-driver-count: refused fetch must stop before git");
        comparer.ToolRuns.ShouldContain(line => line.Contains("slot-reason=build_slot_invalid"));
        var builtRecorder = (BuildSlotBrokerFixture.Recorder)host.Recording(omitStartAfter: 1);
        var builtDriver = new FakeDriver();
        builtDriver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("ExampleSurfaceTests.case", "Passed"));
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        // The first row runs on the build's lease, so the refused request is the second row's.
        var builtRun = NewRun(BuiltManifest(twoRows: true));
        (await CheckpointApp.ExecuteAsync(builtRun, CancellationToken.None, Runtime(builtRecorder, builtDriver))).ShouldBe(2);
        builtDriver.Calls.Count(CheckpointFixtures.IsBuild).ShouldBe(1);
        builtDriver.Calls.Count(CheckpointFixtures.IsRun).ShouldBe(1, "refused-row-driver-count: the refused TUnit row must not launch");
        ReadReport(builtRun).Rows.Select(row => (row.Id, row.Slot, row.SlotReason))
            .ShouldBe([("CP-1", "granted", null), ("CP-2", "refused", "build_slot_invalid")], ignoreOrder: true);
    }

    [Test]
    public async Task executor_cancellation_releases_lease_and_holder()
    {
        await using var host = await BuildSlotBrokerFixture.StartAsync();
        var recorder = (BuildSlotBrokerFixture.Recorder)host.Recording();
        var driver = new FakeDriver();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        driver.When(_ => true, async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new DriverResult(0, "", "");
        });
        var run = NewRun(CommandManifest());
        using var cancel = new CancellationTokenSource();
        Process? child = null;
        try
        {
            var execute = CheckpointApp.ExecuteAsync(run, cancel.Token, Runtime(recorder, driver,
                startTimeReader: process =>
                {
                    child = Process.GetProcessById(process.Id);
                    return process.StartTime;
                }));
            await entered.Task.WaitAsync(SeatExecutorWallCap);
            host.Broker.List().Occupied.ShouldBe(1);
            cancel.Cancel();
            try { await execute.WaitAsync(SeatExecutorWallCap); }
            catch (OperationCanceledException) { }
            host.Broker.List().Occupied.ShouldBe(0);
            recorder.Calls.Count(call => call.Method == "DELETE").ShouldBe(1, "released-lease: exact DELETE");
            child.ShouldNotBeNull();
            child.HasExited.ShouldBeTrue("owned-holder-exited: child exits before fixture cleanup");
        }
        finally
        {
            if (child is not null)
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                child.Dispose();
            }
        }
    }

    [Test]
    public async Task executor_missing_owner_token_stops_before_slot_probe()
    {
        await using var host = await BuildSlotBrokerFixture.StartAsync();
        var recorder = (BuildSlotBrokerFixture.Recorder)host.Recording();
        var driver = new FakeDriver();
        var run = NewRun(CommandManifest());
        var runtime = Runtime(recorder, driver, missingToken: true);
        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, runtime)).ShouldBe(ExitCodes.OwnerUnverified);
        var state = new RunStateStore().TryRead(Path.Combine(run, "state.json")).ShouldNotBeNull();
        state.ExitCode.ShouldBe(ExitCodes.OwnerUnverified);
        state.Reason.ShouldBe("owner-unverified");
        File.Exists(Path.Combine(run, "host.txt")).ShouldBeFalse();
        File.ReadAllText(Path.Combine(run, "git.txt"))
            .ShouldContain("source=" + new string('a', 40), Case.Sensitive,
                "terminal-source-evidence-is-retained");
        recorder.Calls.ShouldBeEmpty();
        driver.Calls.ShouldBeEmpty();
    }

    [Test]
    public async Task row_entrypoint_rejection_invokes_no_driver()
    {
        await using var host = await BuildSlotBrokerFixture.StartAsync();
        var recorder = (BuildSlotBrokerFixture.Recorder)host.Recording(omitStart: true);
        var driver = new FakeDriver();
        using var output = new StringWriter();
        var runtime = Runtime(recorder, driver, output: output);
        var exit = await Antiphon.Checkpoints.Program.RunAsync(["row", "--repo-root", TempDir(), "--name", "CP-1",
                "--project", "tests/Antiphon.Tests", "--output-path", "bin-c833/",
                "--filter", "/*/*/ExampleSurfaceTests/*"], runtime);
        exit.ShouldBe(2);
        driver.Calls.ShouldBeEmpty("direct-driver-count: rejected row must not build or test");
        output.ToString().ShouldContain("slot=refused");
        output.ToString().ShouldContain("slot-reason=build_slot_invalid");
    }

    [Test]
    public void a_wrong_live_start_fails_the_cached_stamp()
    {
        var stamp = new DateTimeOffset(2026, 10, 28, 0, 0, 0, TimeSpan.Zero)
            .UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        var wrong = new DateTime(2026, 10, 28, 1, 0, 0, DateTimeKind.Utc);
        var failure = Should.Throw<ShouldAssertException>(() => AssertCachedHolderStart(stamp, () => wrong));
        failure.Message.ShouldContain("cached-holder-start: default reader must record the live process start");
    }

    [Test]
    public void a_thrown_start_time_does_not_fail_the_cached_stamp()
    {
        var stamp = new DateTimeOffset(2026, 10, 28, 0, 0, 0, TimeSpan.Zero)
            .UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        var threw = false;
        AssertCachedHolderStart(stamp, () =>
        {
            threw = true;
            throw new InvalidOperationException("synthetic start-time failure");
        });
        threw.ShouldBeTrue("injected StartTime failure");
    }

    [Test]
    public async Task an_exited_hold_child_does_not_fail_the_cached_stamp()
    {
        string? cached;
        int pid;
        await using (var holder = ProcessLeaseHolder.Start(Environment.ProcessId))
        {
            cached = holder.ProcessStartUtc;
            pid = holder.Pid;
            await Task.Delay(10);
            holder.ProcessStartUtc.ShouldBe(cached, "cached-holder-start: repeated reads must be identical");
        }

        var threw = false;
        AssertCachedHolderStart(cached!, () =>
        {
            try
            {
                using var child = Process.GetProcessById(pid);
                if (child.HasExited)
                    throw new InvalidOperationException("hold child exited");
                return child.StartTime;
            }
            catch (Exception ex) when (IsStartIdentityUnavailable(ex))
            {
                threw = true;
                throw;
            }
        });
        threw.ShouldBeTrue("the disposed hold child is no longer a live StartTime source");
    }

    [Test]
    public async Task failed_start_time_capture_disposes_new_holder()
    {
        await using var host = await BuildSlotBrokerFixture.StartAsync();
        var recorder = (BuildSlotBrokerFixture.Recorder)host.Recording();
        Process? child = null;
        DateTime Fail(Process process)
        {
            child = Process.GetProcessById(process.Id);
            throw new InvalidOperationException("synthetic start-time failure");
        }
        var driver = new FakeDriver();
        var run = NewRun(CommandManifest());
        try
        {
            var runtime = Runtime(recorder, driver, startTimeReader: Fail);
            (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, runtime)).ShouldBe(2);
            ReadReport(run).Rows.Single().SlotReason.ShouldBe("holder_identity_unavailable");
            child.ShouldNotBeNull();
            child.HasExited.ShouldBeTrue("failed-capture-child-exited: holder must be reaped before refusal returns");
            recorder.Calls.Count(call => call.Method == "POST").ShouldBe(0);
            driver.Calls.ShouldBeEmpty();
        }
        finally
        {
            if (child is not null)
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                child.Dispose();
            }
        }
    }

    private static void SkipWhenStartUnread(int unread, int exit)
    {
        if (unread == 0)
            return;
        throw new SkipTestException(
            $"StartTime was unreadable {unread} time(s) (executor exit {exit}); " +
            "skipped so an unread start cannot pass without the success-path assertions. " +
            "Fail-closed refusal stays on failed_start_time_capture_disposes_new_holder.");
    }

    private static void AssertCachedHolderStart(string cachedStamp, Func<DateTime> readLiveStart)
    {
        var captured = DateTimeOffset.Parse(cachedStamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        captured.Offset.ShouldBe(TimeSpan.Zero, "cached-holder-start: UTC wire offset");
        captured.UtcDateTime.Kind.ShouldBe(DateTimeKind.Utc);
        try
        {
            // 1ms is the previous live comparison. The same process start is one
            // clock tick, so a wider window can admit a reader that returns the
            // current time after the caller's 10ms delay. Skip only when the
            // read throws or the caller reports that the child has exited.
            var live = readLiveStart().ToUniversalTime();
            captured.UtcDateTime.ShouldBe(live, TimeSpan.FromMilliseconds(1),
                "cached-holder-start: default reader must record the live process start");
        }
        catch (Exception ex) when (IsStartIdentityUnavailable(ex))
        {
        }
    }

    private static bool IsStartIdentityUnavailable(Exception ex) =>
        ex is InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException;

    private static CheckpointManifest CommandManifest() => new()
    {
        Checkpoints = [new CheckpointSpec { Id = "CP-1", After = ["all"], Command = "true", EstimatedMinutes = 1 }],
    };

    private static CheckpointManifest BuiltManifest(bool twoRows)
    {
        var manifest = new CheckpointManifest
        {
            Builds = [new BuildSpec { Id = "bin-c833", Project = "tests/Antiphon.Tests", OutputPath = "bin-c833/" }],
        };
        for (var i = 1; i <= (twoRows ? 2 : 1); i++)
            manifest.Checkpoints.Add(new CheckpointSpec
            {
                Id = "CP-" + i, After = ["all"], Build = "bin-c833", Filter = "/*/*/ExampleSurfaceTests/*",
                MinExecuted = 1, EstimatedMinutes = 1,
            });
        return manifest;
    }

    private static SourceObservation FixtureSource() => new(new string('a', 40), 0, new string('1', 64),
        DateTimeOffset.UtcNow, "known");

    private string NewRun(CheckpointManifest manifest)
    {
        var repo = TempDir();
        foreach (var build in manifest.Builds)
        {
            var project = Path.Combine(repo, build.Project);
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(project, "fixture.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        }
        return CheckpointApp.CreateRun(manifest, new RunRequest
        {
            Parallel = 2, Commit = new string('a', 40), Branch = "test",
            OwnerTaskId = TaskId.ToString(), OwnerSessionId = SessionId.ToString(),
        }, repo, new CheckpointApp.Runtime { SourceCapture = _ => FixtureSource() });
    }

    private static ReportModel ReadReport(string run) =>
        JsonSerializer.Deserialize<ReportModel>(File.ReadAllText(Path.Combine(run, "report.json")), ReportWriter.Json)!;

    private static CheckpointApp.Runtime Runtime(HttpMessageHandler slots, FakeDriver driver, bool missingToken = false,
        Func<Process, DateTime>? startTimeReader = null, TextWriter? output = null,
        Func<DateTimeOffset>? slotClock = null, Func<TimeSpan, CancellationToken, Task>? slotDelay = null) => new()
    {
        EnvironmentLookup = name => name switch
        {
            "ANTIPHON_TASK_ID" => TaskId.ToString(),
            "ANTIPHON_SESSION_ID" => SessionId.ToString(),
            "ANTIPHON_API" => "http://owner.invalid",
            "ANTIPHON_TASK_TOKEN" => missingToken ? null : Token,
            _ => null,
        },
        OwnerHandler = new Owner(), SlotHandler = slots, Driver = driver,
        SlotStartTimeReader = startTimeReader,
        SlotClock = slotClock, SlotDelay = slotDelay,
        Output = output,
        SourceCapture = _ => FixtureSource(),
    };

    private sealed class Owner : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    summary = new { id = TaskId, agentSessionId = SessionId, status = "Working" },
                    session = new { sessionId = SessionId, status = "Running" },
                }), Encoding.UTF8, "application/json"),
            });
    }
}
