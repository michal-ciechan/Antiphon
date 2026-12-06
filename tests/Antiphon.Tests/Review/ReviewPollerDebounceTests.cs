using System.Diagnostics;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public sealed class ReviewPollerDebounceTests
{
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments(50 * 24 * 60 * 60)]
    [Arguments(100 * 24 * 60 * 60)]
    [Arguments(int.MaxValue)]
    public async Task Long_debounce_refreshes_once_after_the_due_time(int debounceSeconds)
    {
        var clock = new DebounceClock();
        using var poller = CreatePoller(clock);
        var refreshed = 0;
        var secondSlice = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalSlice = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        clock.TimerRegistered = delay =>
        {
            if (clock.TimerAttempts == 2)
                secondSlice.TrySetResult(delay);
            if (clock.TimerAttempts == 3)
                finalSlice.TrySetResult(delay);
        };
        var worker = poller.QueueRefresh(Guid.NewGuid(), "new-head", debounceSeconds, fromEvent: true, _ =>
        {
            refreshed++;
            return Task.CompletedTask;
        }).Worker.ShouldNotBeNull();

        clock.LastTimer.ShouldBe(TimeSpan.FromDays(7));
        clock.Advance(TimeSpan.FromDays(7));
        (await secondSlice.Task.WaitAsync(SignalTimeout)).ShouldBe(TimeSpan.FromDays(7));
        clock.Advance(TimeSpan.FromSeconds(debounceSeconds - 1) - TimeSpan.FromDays(7));
        (await finalSlice.Task.WaitAsync(SignalTimeout)).ShouldBe(TimeSpan.FromSeconds(1));
        refreshed.ShouldBe(0);
        clock.Advance(TimeSpan.FromSeconds(1));
        await worker.WaitAsync(SignalTimeout);

        refreshed.ShouldBe(1, "the worker must refresh after the deadline even when the debounce exceeds the timer range");
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task Timer_registration_failure_leaves_the_same_head_eligible_for_reconciliation(int failures)
    {
        var clock = new DebounceClock();
        var logger = new RecordingLogger<ReviewPoller>();
        using var poller = CreatePoller(clock, logger);
        var run = Guid.NewGuid();
        var refreshed = 0;
        var duplicateRefreshes = 0;
        var started = Stopwatch.GetTimestamp();
        var registered = new TaskCompletionSource<(TimeSpan Delay, TimeSpan Elapsed)>(TaskCreationOptions.RunContinuationsAsynchronously);
        clock.RegisteringTimer = attempt =>
        {
            if (attempt == 1)
                clock.Advance(TimeSpan.FromSeconds(3));
            clock.FailNextTimer = attempt <= failures;
        };
        clock.TimerRegistered = delay => registered.TrySetResult((delay, Stopwatch.GetElapsedTime(started)));

        var worker = poller.QueueRefresh(run, "new-head", 10, fromEvent: true, _ =>
        {
            refreshed++;
            return Task.CompletedTask;
        }).Worker.ShouldNotBeNull();
        poller.QueueRefresh(run, "NEW-HEAD", 10, fromEvent: false, _ =>
        {
            duplicateRefreshes++;
            return Task.CompletedTask;
        }).Worker.ShouldBeNull("same-head reconciliation keeps the accepted request and its worker");

        var retry = await registered.Task.WaitAsync(SignalTimeout);
        retry.Delay.ShouldBe(TimeSpan.FromSeconds(7));
        retry.Elapsed.ShouldBeGreaterThan(TimeSpan.FromMilliseconds(500 * failures), "failed registrations must not spin");
        refreshed.ShouldBe(0);
        clock.Advance(TimeSpan.FromSeconds(7));
        await worker.WaitAsync(SignalTimeout);

        refreshed.ShouldBe(1);
        duplicateRefreshes.ShouldBe(0);
        clock.TimerAttempts.ShouldBe(failures + 1);
        logger.Entries.Count(entry => entry.Level == LogLevel.Warning && entry.Exception is InvalidOperationException
            && entry.State.TryGetValue("RunId", out var id) && Equals(id, run)).ShouldBe(failures);
    }

    [Test]
    [Arguments(8 * 24 * 60 * 60, 1, 11)]
    [Arguments(10, 5, 20)]
    public async Task A_replacement_wakes_the_only_worker_and_cancels_its_old_timer(
        int firstDelay, int replacementAfter, int replacementDelay)
    {
        var clock = new DebounceClock();
        using var poller = CreatePoller(clock);
        var run = Guid.NewGuid();
        var refreshed = new List<(string Head, DateTimeOffset At)>();
        var replacementTimer = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        clock.TimerRegistered = delay =>
        {
            if (clock.TimerAttempts == 2)
                replacementTimer.TrySetResult(delay);
        };

        var worker = poller.QueueRefresh(run, "old-head", firstDelay, fromEvent: true,
            _ => Refresh("old-head")).Worker.ShouldNotBeNull();
        clock.TimerAttempts.ShouldBe(1);
        clock.Advance(TimeSpan.FromSeconds(replacementAfter));
        var deadline = clock.GetUtcNow().AddSeconds(replacementDelay);
        poller.QueueRefresh(run, "new-head", replacementDelay, fromEvent: true, _ => Refresh("new-head")).Worker.ShouldBeNull();
        (await replacementTimer.Task.WaitAsync(SignalTimeout)).ShouldBe(TimeSpan.FromSeconds(replacementDelay));

        clock.Advance(TimeSpan.FromSeconds(replacementDelay - 1));
        clock.TimerFires.ShouldBe(0, "the superseded timer cannot wake the worker");
        clock.Advance(TimeSpan.FromSeconds(1));
        await worker.WaitAsync(SignalTimeout);
        clock.Advance(TimeSpan.FromDays(7));

        refreshed.ShouldBe([("new-head", deadline)]);
        clock.TimerAttempts.ShouldBe(2);
        clock.TimerFires.ShouldBe(1);
        poller.HasDebouncedRefresh(run).ShouldBeFalse();

        Task Refresh(string head)
        {
            refreshed.Add((head, clock.GetUtcNow()));
            return Task.CompletedTask;
        }
    }

    [Test]
    [Arguments(2, 1)]
    [Arguments(1, 1)]
    [Arguments(2, 2)]
    public async Task Timer_registration_failure_preserves_the_latest_replacement_deadline(
        int firstFailedAttempt, int replacementCount)
    {
        const int replacementSeconds = 11;
        var clock = new DebounceClock();
        using var poller = CreatePoller(clock);
        var run = Guid.NewGuid();
        var replacementWorkers = new List<Task?>();
        var refreshed = new List<(int Event, DateTimeOffset At)>();
        DateTimeOffset deadline = default;
        var finalTimer = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);

        clock.RegisteringTimer = attempt =>
        {
            var replacement = attempt - firstFailedAttempt + 1;
            if (replacement < 1 || replacement > replacementCount)
                return;

            deadline = clock.GetUtcNow().AddSeconds(replacementSeconds);
            replacementWorkers.Add(poller.QueueRefresh(run, "new-head", replacementSeconds, fromEvent: true,
                _ => Refresh(replacement)).Worker);
            // Registration fails after some of the replacement's debounce has already elapsed.
            clock.Advance(TimeSpan.FromSeconds(3));
            clock.FailNextTimer = true;
        };
        clock.TimerRegistered = dueTime =>
        {
            if (clock.TimerAttempts == firstFailedAttempt + replacementCount)
                finalTimer.TrySetResult(dueTime);
        };

        var worker = poller.QueueRefresh(run, "old-head", 8 * 24 * 60 * 60, fromEvent: true,
            _ => Refresh(0)).Worker.ShouldNotBeNull();
        if (firstFailedAttempt == 2)
            clock.Advance(TimeSpan.FromDays(7));

        await Task.WhenAny(worker, finalTimer.Task).WaitAsync(SignalTimeout);
        if (finalTimer.Task.IsCompletedSuccessfully)
            (await finalTimer.Task).ShouldBe(TimeSpan.FromSeconds(8), "the replacement keeps its original deadline");

        clock.Advance(TimeSpan.FromSeconds(7));
        refreshed.ShouldBeEmpty("no event can refresh before the replacement deadline");
        clock.Advance(TimeSpan.FromSeconds(1));
        await worker.WaitAsync(SignalTimeout);

        refreshed.ShouldBe([(replacementCount, deadline)], "only the latest accepted event must refresh, once at its deadline");
        replacementWorkers.Count.ShouldBe(replacementCount);
        replacementWorkers.ShouldAllBe(task => task == null);
        clock.TimerAttempts.ShouldBe(firstFailedAttempt + replacementCount);

        Task Refresh(int @event)
        {
            refreshed.Add((@event, clock.GetUtcNow()));
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task Rapid_replacements_do_not_accelerate_registration_attempts_or_warnings()
    {
        var clock = new DebounceClock();
        var logger = new RecordingLogger<ReviewPoller>();
        using var poller = CreatePoller(clock, logger);
        var run = Guid.NewGuid();
        var attempts = new List<long>();
        var refreshed = new List<int>();
        var recovered = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        DateTimeOffset deadline = default;
        clock.RegisteringTimer = attempt =>
        {
            attempts.Add(Stopwatch.GetTimestamp());
            if (attempt > 3)
                return;

            for (var i = 1; i <= 50; i++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(1));
                var replacement = (attempt - 1) * 50 + i;
                deadline = clock.GetUtcNow().AddSeconds(10);
                poller.QueueRefresh(run, $"head-{replacement}", 10, fromEvent: true, _ => Refresh(replacement));
            }
            clock.FailNextTimer = true;
        };
        clock.TimerRegistered = delay => recovered.TrySetResult(delay);

        var worker = poller.QueueRefresh(run, "initial-head", 10, fromEvent: true, _ => Refresh(0)).Worker.ShouldNotBeNull();
        (await recovered.Task.WaitAsync(SignalTimeout)).ShouldBe(TimeSpan.FromSeconds(10));
        attempts.Count.ShouldBe(4);
        for (var i = 1; i < attempts.Count; i++)
            Stopwatch.GetElapsedTime(attempts[i - 1], attempts[i]).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1),
                "replacement traffic must not accelerate registration retries");
        logger.Entries.Count(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("timer registration failed"))
            .ShouldBe(3, "each failed registration emits one warning");

        clock.Advance(deadline - clock.GetUtcNow() - TimeSpan.FromMilliseconds(1));
        refreshed.ShouldBeEmpty();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await worker.WaitAsync(SignalTimeout);
        refreshed.ShouldBe([150], "only the final replacement refreshes at its deadline");

        Task Refresh(int number)
        {
            refreshed.Add(number);
            return Task.CompletedTask;
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Disposing_or_stopping_during_a_wait_cancels_the_pending_replacement(bool stop)
    {
        var clock = new DebounceClock();
        using var poller = CreatePoller(clock);
        var run = Guid.NewGuid();
        var refreshed = 0;
        var worker = poller.QueueRefresh(run, "old-head", 10, fromEvent: true, Refresh).Worker.ShouldNotBeNull();
        poller.QueueRefresh(run, "new-head", 20, fromEvent: true, Refresh).Worker.ShouldBeNull();
        poller.HasDebouncedRefresh(run).ShouldBeTrue();

        if (stop)
            await poller.StopAsync(default).WaitAsync(SignalTimeout);
        else
            poller.Dispose();
        await worker.WaitAsync(SignalTimeout);
        clock.Advance(TimeSpan.FromSeconds(20));

        refreshed.ShouldBe(0);
        clock.TimerFires.ShouldBe(0);
        poller.HasDebouncedRefresh(run).ShouldBeFalse();
        var rejected = poller.QueueRefresh(run, "after-shutdown", 10, fromEvent: true, Refresh);
        rejected.Admission.ShouldBe(ReviewPoller.RefreshAdmission.Closed);
        rejected.Worker.ShouldBeNull();

        Task Refresh(CancellationToken _)
        {
            refreshed++;
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task Refresh_failure_keeps_a_new_admission_on_the_same_worker()
    {
        var clock = new DebounceClock();
        using var poller = CreatePoller(clock);
        var run = Guid.NewGuid();
        var refreshed = 0;
        var admission = new TaskCompletionSource<Task?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = poller.QueueRefresh(run, "old-head", 10, fromEvent: true, async token =>
        {
            var replacement = poller.QueueRefresh(run, "new-head", 20, fromEvent: true, _ =>
            {
                Interlocked.Increment(ref refreshed);
                return Task.CompletedTask;
            });
            admission.TrySetResult(replacement.Worker);
            await finish.Task.WaitAsync(token);
            throw new InvalidOperationException("Test refresh failed after admitting the replacement.");
        }).Worker.ShouldNotBeNull();

        clock.Advance(TimeSpan.FromSeconds(10));
        try
        {
            (await admission.Task.WaitAsync(SignalTimeout)).ShouldBeNull("the firing worker owns the queued replacement");
            clock.Advance(TimeSpan.FromSeconds(20));
            Volatile.Read(ref refreshed).ShouldBe(0, "the replacement cannot fire concurrently with its predecessor");
        }
        finally
        {
            finish.TrySetResult();
        }
        await worker.WaitAsync(SignalTimeout);

        refreshed.ShouldBe(1);
        clock.TimerAttempts.ShouldBe(1);
        poller.HasDebouncedRefresh(run).ShouldBeFalse();
    }

    [Test]
    public async Task Reconciliation_can_retry_the_same_head_after_a_refresh_fails()
    {
        var clock = new DebounceClock();
        using var poller = CreatePoller(clock);
        var run = Guid.NewGuid();
        var refreshed = 0;
        var worker = poller.QueueRefresh(run, "new-head", 10, fromEvent: true, _ =>
            throw new InvalidOperationException("Test refresh failed.")).Worker.ShouldNotBeNull();

        clock.Advance(TimeSpan.FromSeconds(10));
        await worker.WaitAsync(SignalTimeout);
        poller.HasDebouncedRefresh(run).ShouldBeFalse();

        var retry = poller.QueueRefresh(run, "new-head", 10, fromEvent: false, _ =>
        {
            refreshed++;
            return Task.CompletedTask;
        }).Worker.ShouldNotBeNull();
        clock.Advance(TimeSpan.FromSeconds(10));
        await retry.WaitAsync(SignalTimeout);

        refreshed.ShouldBe(1);
    }

    private static ReviewPoller CreatePoller(TimeProvider clock, ILogger<ReviewPoller>? logger = null) => new(
        null!, new ReviewPollingState(), Options.Create(new ReviewPollingSettings()), clock, logger ?? NullLogger<ReviewPoller>.Instance);

    private sealed class DebounceClock : FakeTimeProvider
    {
        private int _timerFires;

        public bool FailNextTimer { get; set; }
        public int TimerAttempts { get; private set; }
        public int TimerFires => Volatile.Read(ref _timerFires);
        public TimeSpan LastTimer { get; private set; }
        public Action<int>? RegisteringTimer { get; set; }
        public Action<TimeSpan>? TimerRegistered { get; set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            TimerAttempts++;
            RegisteringTimer?.Invoke(TimerAttempts);
            if (FailNextTimer)
            {
                FailNextTimer = false;
                throw new InvalidOperationException("Test clock could not register the timer.");
            }

            LastTimer = dueTime;
            var timer = base.CreateTimer(value =>
            {
                Interlocked.Increment(ref _timerFires);
                callback(value);
            }, state, dueTime, period);
            TimerRegistered?.Invoke(dueTime);
            return timer;
        }
    }
}
