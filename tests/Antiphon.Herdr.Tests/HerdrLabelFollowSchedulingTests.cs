using System.Diagnostics;
using System.Runtime.CompilerServices;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Antiphon.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public class HerdrLabelFollowSchedulingTests
{
    [Test]
    public async Task Concurrent_triggers_share_one_persisted_attempt()
    {
        await using var f = new HerdrLabelFollowFixture(); await f.StartAsync();
        await using var runtime = await f.AdoptRuntimeAsync();
        using var pump = new HerdrEventPumpService(runtime, f.Client, Options.Create(f.HerdrSettings), NullLogger<HerdrEventPumpService>.Instance, f.Clock);
        await pump.StartAsync(CancellationToken.None);
        await CheckAndStopPumpAsync(pump, async () =>
        {
            await f.WaitForLabelPumpAsync(pump);
            var gate = f.Fake.GateMethod("tab.get");
            Task? baseline = null;
            try
            {
                f.Tab.Label = "Later"; f.Clock.Advance(TimeSpan.FromHours(1));
                await HerdrLabelFollowFixture.WaitAsync(() => f.GetterCount == 3); // Timer owns this attempt.
                baseline = pump.BaselineSweepAsync(CancellationToken.None);
                (await runtime.GetAsync(f.Binding.SessionId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30))).LabelObservation.ShouldBeNull();
                f.Saved.LabelFollow!.Sequence.ShouldBe(2);
            }
            finally
            {
                gate.Release();
                if (baseline is not null) await baseline;
            }
            await HerdrLabelFollowFixture.WaitAsync(remaining => f.TryReadSaved(remaining)?.TabLabel == "Later");
        });
        f.GetterCount.ShouldBe(4); // One baseline batch and one timer batch, despite all three callers.
        f.Saved.TabLabel.ShouldBe("Later");
    }

    [Test]
    public async Task Inflight_triggers_return_without_waiting() => await Concurrent_triggers_share_one_persisted_attempt();

    [Test]
    public async Task Attempt_claim_is_durable_before_io()
    {
        await using var f = new HerdrLabelFollowFixture(); await f.StartAsync();
        var gate = f.Fake.GateMethod("tab.get"); using var abort = new CancellationTokenSource();
        var run = f.FollowAsync(abort.Token);
        try
        {
            await HerdrLabelFollowFixture.WaitAsync(() => f.GetterCount == 1);
            f.Saved.LabelFollow!.Sequence.ShouldBe(1);
            f.Saved.LabelFollow.NextDueAtUtc.ShouldBe(f.Clock.GetUtcNow().UtcDateTime.AddHours(1));
            f.Saved.LabelFollow.Observation.ShouldBeNull();
            abort.Cancel(); await run;
        }
        finally { gate.Drop(); await run; }
        await f.RecreateChildAsync(); await f.FollowAsync(); f.GetterCount.ShouldBe(1);
        f.Clock.Advance(TimeSpan.FromHours(1)); await f.FollowAsync(); f.Saved.TabLabel.ShouldBe("New");
    }

    [Test][Arguments("success")][Arguments("equal")][Arguments("refused")][Arguments("failed")]
    public async Task Boundary_and_failure_attempts_obey_the_same_hour(string arm)
    {
        await using var f = new HerdrLabelFollowFixture(); await f.StartAsync();
        if (arm == "equal") { f.Tab.Label = "Old"; f.Workspace.Label = "Old workspace"; }
        if (arm == "refused") f.Tab.ReportedPaneCount = 2;
        if (arm == "failed") f.Fake.FailMethod("tab.get", "unavailable");
        await f.FollowAsync(); var reads = f.GetterCount;
        f.Tab.Label = "intermediate"; f.Clock.Advance(TimeSpan.FromMinutes(30)); await f.FollowAsync();
        f.Tab.Label = "Latest"; f.Tab.ReportedPaneCount = null;
        f.Clock.Advance(TimeSpan.FromMinutes(30) - TimeSpan.FromTicks(1)); await f.FollowAsync();
        f.GetterCount.ShouldBe(reads);
        f.Clock.Advance(TimeSpan.FromTicks(1)); await f.FollowAsync();
        f.GetterCount.ShouldBe(reads + 2); f.Saved.TabLabel.ShouldBe("Latest"); f.Saved.LabelFollow!.Sequence.ShouldBe(2);
    }

    [Test]
    public async Task New_attempt_clears_old_candidate_before_io()
    {
        await using var f = new HerdrLabelFollowFixture(); await f.StartAsync(); await f.FollowAsync();
        (await f.ReadAsync()).ShouldNotBeNull(); f.Clock.Advance(TimeSpan.FromHours(1));
        var gate = f.Fake.GateMethod("tab.get"); var task = f.FollowAsync();
        try
        {
            await HerdrLabelFollowFixture.WaitAsync(() => f.GetterCount == 3);
            f.Saved.LabelFollow!.Observation.ShouldBeNull(); (await f.ReadAsync()).ShouldBeNull();
        }
        finally { gate.Release(); await task; }
    }

    [Test]
    public async Task Restart_preserves_cooldown_and_requires_fresh_validation()
    {
        await using var f = new HerdrLabelFollowFixture(); await f.StartAsync(); await f.FollowAsync();
        var due = f.Saved.LabelFollow!.NextDueAtUtc; f.Clock.Advance(TimeSpan.FromMinutes(30));
        await f.RecreateChildAsync(); (await f.ReadAsync()).ShouldBeNull(); await f.FollowAsync();
        f.GetterCount.ShouldBe(2); f.Saved.LabelFollow!.NextDueAtUtc.ShouldBe(due);
        f.Clock.Advance(TimeSpan.FromMinutes(30)); await f.FollowAsync();
        (await f.ReadAsync())!.TabLabel.ShouldBe("New"); f.Saved.LabelFollow.Sequence.ShouldBe(2);
    }

    [Test]
    public async Task New_generation_is_immediately_eligible()
    {
        await using var f = new HerdrLabelFollowFixture(); await f.StartAsync(); await f.FollowAsync();
        f.Clock.Advance(TimeSpan.FromMinutes(30)); await f.Child.DisposeAsync();
        (f.Binding with { AcceptedStartedAt = f.Clock.GetUtcNow().UtcDateTime }).SaveAtomic(f.Path);
        await f.RecreateChildAsync(); await f.FollowAsync(); f.GetterCount.ShouldBe(4); f.Saved.LabelFollow!.Sequence.ShouldBe(1);
    }

    [Test][Arguments("cooldown", 0)][Arguments("cooldown", -1)][Arguments("timeout", 0)][Arguments("timeout", -1)]
    public void Invalid_settings_refuse_startup(string setting, int value)
    {
        var s = new HerdrSettings(); s.LabelFollowCooldownMinutes.ShouldBe(60); s.LabelFollowObservationTimeoutSeconds.ShouldBe(10);
        if (setting == "cooldown") s.LabelFollowCooldownMinutes = value; else s.LabelFollowObservationTimeoutSeconds = value;
        Should.Throw<OptionsValidationException>(s.ValidateLabelFollow);
    }

    [Test][Arguments("lease")][Arguments("getter")]
    public async Task Stalled_getter_times_out_and_releases_the_pane_lease(string arm)
    {
        await using var f = new HerdrLabelFollowFixture(); await f.StartAsync();
        var lease = arm == "lease" ? await f.Coordinator.LockPaneAsync(f.Binding.PaneId, CancellationToken.None) : null;
        var gate = arm == "getter" ? f.Fake.GateMethod("tab.get") : null;
        var task = f.FollowAsync();
        try
        {
            await HerdrLabelFollowFixture.WaitAsync(remaining => arm == "lease" ? f.TryReadSaved(remaining)?.LabelFollow!.Sequence == 1 : f.GetterCount == 1);
            f.Clock.Advance(TimeSpan.FromSeconds(10)); await task.WaitAsync(TimeSpan.FromSeconds(30));
            f.Saved.LabelFollow!.Observation!.ResultCode.ShouldBe("timeout"); f.Saved.TabLabel.ShouldBe("Old");
        }
        finally { gate?.Drop(); if (lease is not null) await lease.DisposeAsync(); await task; }
        await using var next = await f.Coordinator.LockPaneAsync(f.Binding.PaneId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Test][Arguments("unreachable")][Arguments("missing-child")]
    public async Task Cached_candidate_requires_positive_current_get(string arm)
    {
        await using var f = new HerdrLabelFollowFixture(); await f.StartAsync(); await f.FollowAsync();
        if (arm == "unreachable") f.Fake.FailMethod("pane.get", "unavailable");
        else f.Fake.SetPaneProcessInfo(f.Binding.PaneId, 4242, Array.Empty<(int, string)>());
        // The coherence checks above issue their own tab.get; the cached GET must add none.
        var getters = f.GetterCount;
        (await f.ReadAsync()).ShouldBeNull(); f.GetterCount.ShouldBe(getters);
    }

    [Test][Arguments("pane")][Arguments("tab")][Arguments("workspace")]
    public async Task Cached_candidate_is_suppressed_after_move(string arm)
    {
        await using var f = new HerdrLabelFollowFixture(); await f.StartAsync(); await f.FollowAsync();
        f.GetterCount.ShouldBe(2);
        if (arm == "tab")
        {
            var target = f.Fake.SeedTab(f.Workspace.WorkspaceId, "Moved and renamed", paneCount: 0);
            f.Fake.MovePane(f.Binding.PaneId, target.TabId);
            (await f.Client.PaneListAsync(f.Workspace.WorkspaceId, CancellationToken.None)).Single(p => p.TabId == target.TabId).PaneId.ShouldBe(f.Binding.PaneId);
            (await f.Client.TabGetAsync(target.TabId, CancellationToken.None)).PaneCount.ShouldBe(1);
        }
        else f.Fake.TransformResult = (method, json) =>
        {
            if (method != "pane.get") return json;
            var node = System.Text.Json.Nodes.JsonNode.Parse(json)!; node["pane"]![arm + "_id"] = "moved"; return node.ToJsonString();
        };
        // The coherence checks above issue their own tab.get; the cached GET must add none.
        var getters = f.GetterCount;
        (await f.ReadAsync()).ShouldBeNull(); f.GetterCount.ShouldBe(getters);
    }

    [Test]
    public async Task Saved_snapshot_reads_while_writer_holds_mutex_on_unix()
    {
        Skip.Unless(!OperatingSystem.IsWindows(), "Unix snapshot replacement permits a concurrent unlocked read.");
        await using var f = new HerdrLabelFollowFixture();
        f.Binding.SaveAtomic(f.Path);

        using var writer = HerdrSnapshotFile.Acquire(f.Path);
        // A different thread must read while this thread still owns the mutex.
        var saved = Task.Run(f.TryReadSaved).WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
        saved.ShouldNotBeNull().TabLabel.ShouldBe("Old");
    }

    [Test]
    public async Task Saved_snapshot_read_times_out_while_writer_holds_mutex()
    {
        NativeWindowsGate.Require("Windows snapshot replacement sharing requires a bounded writer mutex wait in the reader.");
        await using var f = new HerdrLabelFollowFixture();
        f.Binding.SaveAtomic(f.Path);
        var deadline = TimeSpan.FromSeconds(30);
        var writerHasLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWriter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = Task.Factory.StartNew(() =>
        {
            using var lease = HerdrSnapshotFile.Acquire(f.Path);
            writerHasLock.SetResult();
            releaseWriter.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        Task<HerdrPaneSidecar?>? read = null;
        try
        {
            await writerHasLock.Task.WaitAsync(deadline);
            read = Task.Run(f.TryReadSaved);
            (await read.WaitAsync(deadline)).ShouldBeNull();
        }
        finally
        {
            releaseWriter.SetResult();
            await writer.WaitAsync(deadline);
            if (read is not null) await read.WaitAsync(deadline);
        }

        f.Saved.TabLabel.ShouldBe("Old");
    }

    [Test]
    public async Task Saved_snapshot_poll_expires_under_contention_and_rejects_late_success()
    {
        NativeWindowsGate.Require("Only the Windows snapshot poll waits for the writer mutex within its deadline.");
        await using var f = new HerdrLabelFollowFixture();
        f.Binding.SaveAtomic(f.Path);
        var handoff = TimeSpan.FromSeconds(30);
        var pollWindow = TimeSpan.FromSeconds(2);
        var writerHasLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWriter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = Task.Factory.StartNew(() =>
        {
            using var lease = HerdrSnapshotFile.Acquire(f.Path);
            writerHasLock.SetResult();
            releaseWriter.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        Task? poll = null;
        try
        {
            await writerHasLock.Task.WaitAsync(handoff);
            var elapsed = Stopwatch.StartNew();
            poll = Task.Run(() => HerdrLabelFollowFixture.WaitAsync(remaining => f.TryReadSaved(remaining) is not null));
            await Should.ThrowAsync<OperationCanceledException>(() => poll.WaitAsync(pollWindow + TimeSpan.FromMilliseconds(500)));
            elapsed.Elapsed.ShouldBeGreaterThanOrEqualTo(pollWindow);
            writer.IsCompleted.ShouldBeFalse();

            var clock = new FakeTimeProvider();
            HerdrPaneSidecar? observed = null;
            // Release the real writer only after this attempt crosses the deadline.
            var latePoll = HerdrLabelFollowFixture.WaitAsync(_ =>
            {
                clock.Advance(pollWindow);
                releaseWriter.SetResult();
                writer.WaitAsync(handoff).GetAwaiter().GetResult();
                observed = f.Saved;
                return observed.TabLabel == "Old";
            }, clock);
            await Should.ThrowAsync<OperationCanceledException>(() => latePoll);
            observed.ShouldNotBeNull().TabLabel.ShouldBe("Old");
        }
        finally
        {
            releaseWriter.TrySetResult();
            await writer.WaitAsync(handoff);
            if (poll is not null)
            {
                try { await poll.WaitAsync(handoff); }
                catch (OperationCanceledException) { }
            }
        }
    }

    [Test]
    public async Task Saved_snapshot_mutex_name_matches_production_writer()
    {
        NativeWindowsGate.Require("Only the Windows fixture opens the writer's named snapshot mutex.");
        await using var f = new HerdrLabelFollowFixture();
        var alias = Path.Combine(Path.GetDirectoryName(f.Path)!, ".", Path.GetFileName(f.Path));
        using var writer = HerdrSnapshotFile.Acquire(f.Path);
        var opened = Mutex.TryOpenExisting(HerdrLabelFollowFixture.SnapshotMutexName(alias), out var fixtureMutex);
        using (fixtureMutex)
        {
            opened.ShouldBeTrue("the fixture name must identify the mutex created by the production writer");
        }
    }

    [Test]
    public async Task Subscription_recorded_before_deadline_survives_a_delayed_waiter()
    {
        await using var f = new HerdrLabelFollowFixture();
        await f.StartAsync();
        await using var runtime = await f.AdoptRuntimeAsync();
        using var pump = new HerdrEventPumpService(runtime, f.Client, Options.Create(f.HerdrSettings), NullLogger<HerdrEventPumpService>.Instance, f.Clock);
        var readinessClock = new FakeTimeProvider();
        var readiness = f.WaitForSubscriptionAsync(readinessClock);
        await pump.StartAsync(CancellationToken.None);

        async Task AdvanceAfterRegistrationAsync()
        {
            try { await f.Fake.FirstSubscriptionRecorded.WaitAsync(TimeSpan.FromSeconds(30)); }
            finally { readinessClock.Advance(TimeSpan.FromSeconds(2)); }
        }

        await CheckAndStopPumpAsync(pump, () => Task.WhenAll(readiness, AdvanceAfterRegistrationAsync()));
    }

    [Test]
    public async Task Label_pump_readiness_waits_for_the_sweep_timer_on_unix()
    {
        Skip.Unless(!OperatingSystem.IsWindows(), "The Unix fixture requires the label sweep timer before advancing fake time.");
        await using var f = new HerdrLabelFollowFixture();
        await f.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var stream = f.Client.SubscribeEventsAsync(
            [new HerdrSubscription(HerdrEventTypes.PaneClosedSubscribe)], deadline.Token).GetAsyncEnumerator();
        var reading = stream.MoveNextAsync().AsTask();
        try
        {
            await f.Fake.FirstSubscriptionRecorded.WaitAsync(deadline.Token);
            var ready = f.WaitForLabelPumpAsync();
            ready.IsCompleted.ShouldBeFalse("the event stream is ready while the timer is still unregistered");

            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), f.Clock);
            await ready;
        }
        finally
        {
            await deadline.CancelAsync();
            try { await reading; }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        }
    }

    [Test]
    public async Task Idle_healthy_stream_checks_without_turns_or_gets()
    {
        await using var f = new HerdrLabelFollowFixture(); await f.StartAsync(); await using var runtime = await f.AdoptRuntimeAsync();
        using var pump = new HerdrEventPumpService(runtime, f.Client, Options.Create(f.HerdrSettings), NullLogger<HerdrEventPumpService>.Instance, f.Clock);
        await pump.StartAsync(CancellationToken.None);
        await CheckAndStopPumpAsync(pump, async () =>
        {
            await f.WaitForLabelPumpAsync(pump);
            f.Saved.TabLabel.ShouldBe("New"); f.Tab.Label = "Later";
            f.Clock.Advance(TimeSpan.FromHours(1));
            HerdrPaneSidecar? saved = null;
            await HerdrLabelFollowFixture.WaitAsync(remaining => (saved = f.TryReadSaved(remaining))?.TabLabel == "Later");
            var follow = saved.ShouldNotBeNull().LabelFollow.ShouldNotBeNull();
            follow.Sequence.ShouldBe(2);
            follow.Observation.ShouldNotBeNull().ResultCode.ShouldBe("validated");
            f.GetterCount.ShouldBe(4);
            runtime.Get(f.Binding.SessionId).Status.ShouldBe("Running");
        });
    }

    [Test][Arguments(false)][Arguments(true)]
    public async Task Disabled_or_stopped_pump_does_no_label_work(bool enabled)
    {
        await using var f = new HerdrLabelFollowFixture(); await f.StartAsync(); await using var runtime = await f.AdoptRuntimeAsync();
        var settings = new HerdrSettings { Enabled = enabled };
        using var pump = new HerdrEventPumpService(runtime, f.Client, Options.Create(settings), NullLogger<HerdrEventPumpService>.Instance, f.Clock);
        await pump.StartAsync(CancellationToken.None);
        if (enabled) await f.WaitForSubscriptionAsync();
        await pump.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        var count = f.GetterCount; f.Clock.Advance(TimeSpan.FromHours(2)); await Task.Yield(); f.GetterCount.ShouldBe(count);
        if (!enabled) count.ShouldBe(0);
    }

    [Test]
    public async Task Stop_joins_stream_and_timer()
    {
        await using var f = new HerdrLabelFollowFixture(); await f.StartAsync(); await using var runtime = await f.AdoptRuntimeAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pump = new HerdrEventPumpService(runtime, f.Client, Options.Create(f.HerdrSettings), NullLogger<HerdrEventPumpService>.Instance, f.Clock)
        { TimerFinalizing = async () => { entered.TrySetResult(); await release.Task; } };
        await pump.StartAsync(CancellationToken.None);
        await f.WaitForSubscriptionAsync();
        var stopping = pump.StopAsync(CancellationToken.None);
        try { await entered.Task.WaitAsync(TimeSpan.FromSeconds(30)); stopping.IsCompleted.ShouldBeFalse(); }
        finally { release.TrySetResult(); await stopping.WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    private static async Task CheckAndStopPumpAsync(HerdrEventPumpService pump, Func<Task> check,
        [CallerMemberName] string testMethod = "")
    {
        Exception? bodyFailure = null;
        try
        {
            await check();
        }
        catch (Exception error)
        {
            bodyFailure = error;
            throw;
        }
        finally
        {
            try
            {
                using var shutdownDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                using (TestTrace.Span("Herdr pump StopAsync", "test.method", testMethod))
                    await pump.StopAsync(shutdownDeadline.Token);
                // StopAsync can return on cancellation with the stream or timer still running.
                var execution = pump.ExecuteTask;
                if (execution is null || !execution.IsCompleted)
                    throw new TimeoutException("The Herdr pump did not join its stream and timer within 30 seconds.");
                if (execution.IsFaulted)
                    await execution;
            }
            catch (Exception shutdownFailure) when (bodyFailure is not null)
            {
                throw new AggregateException("The Herdr scheduling check and pump shutdown both failed.", bodyFailure, shutdownFailure);
            }
        }
    }
}
