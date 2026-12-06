using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public sealed class ReviewPollerDebounceTests
{
    [Test]
    [Arguments(50 * 24 * 60 * 60)]
    [Arguments(int.MaxValue)]
    public async Task Long_debounce_refreshes_once_after_the_due_time(int debounceSeconds)
    {
        var clock = new DebounceClock();
        using var poller = CreatePoller(clock);
        var refreshed = 0;
        var worker = poller.QueueRefresh(Guid.NewGuid(), "new-head", debounceSeconds, fromEvent: true, _ =>
        {
            refreshed++;
            return Task.CompletedTask;
        }).ShouldNotBeNull();

        refreshed.ShouldBe(0);
        clock.Advance(TimeSpan.FromSeconds(debounceSeconds) + TimeSpan.FromSeconds(1));
        await worker;

        refreshed.ShouldBe(1, "the worker must refresh after the deadline even when the debounce exceeds the timer range");
        clock.LastTimer.ShouldBeLessThanOrEqualTo(TimeSpan.FromDays(7));
    }

    [Test]
    public async Task Timer_registration_failure_leaves_the_same_head_eligible_for_reconciliation()
    {
        var clock = new DebounceClock { FailNextTimer = true };
        using var poller = CreatePoller(clock);
        var run = Guid.NewGuid();
        var refreshed = 0;

        await poller.QueueRefresh(run, "new-head", 10, fromEvent: true, Refresh).ShouldNotBeNull();
        clock.TimerAttempts.ShouldBe(1);
        refreshed.ShouldBe(0);

        var retry = poller.QueueRefresh(run, "new-head", 10, fromEvent: false, Refresh)
            .ShouldNotBeNull("reconciliation must be able to start a new worker after the failed wait");
        clock.Advance(TimeSpan.FromSeconds(10));
        await retry;
        refreshed.ShouldBe(1);

        Task Refresh(CancellationToken _)
        {
            refreshed++;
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
                _ => Refresh(replacement)));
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
            _ => Refresh(0)).ShouldNotBeNull();
        if (firstFailedAttempt == 2)
            clock.Advance(TimeSpan.FromDays(7));

        await Task.WhenAny(worker, finalTimer.Task);
        if (finalTimer.Task.IsCompletedSuccessfully)
            (await finalTimer.Task).ShouldBe(TimeSpan.FromSeconds(8), "the replacement keeps its original deadline");

        clock.Advance(TimeSpan.FromSeconds(7));
        refreshed.ShouldBeEmpty("no event can refresh before the replacement deadline");
        clock.Advance(TimeSpan.FromSeconds(1));
        await worker;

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
    public async Task Disposing_during_a_wait_cancels_the_pending_replacement()
    {
        var clock = new DebounceClock();
        var poller = CreatePoller(clock);
        var run = Guid.NewGuid();
        var refreshed = 0;
        var worker = poller.QueueRefresh(run, "old-head", 10, fromEvent: true, Refresh).ShouldNotBeNull();
        poller.QueueRefresh(run, "new-head", 20, fromEvent: true, Refresh).ShouldBeNull();

        poller.Dispose();
        await worker;
        clock.Advance(TimeSpan.FromSeconds(20));

        refreshed.ShouldBe(0);
        clock.TimerAttempts.ShouldBe(1);

        Task Refresh(CancellationToken _)
        {
            refreshed++;
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task Refresh_failure_leaves_a_newly_admitted_worker_alone()
    {
        var clock = new DebounceClock();
        using var poller = CreatePoller(clock);
        var run = Guid.NewGuid();
        var refreshed = 0;
        Task? replacement = null;
        var worker = poller.QueueRefresh(run, "old-head", 10, fromEvent: true, _ =>
        {
            replacement = poller.QueueRefresh(run, "new-head", 20, fromEvent: true, _ =>
            {
                refreshed++;
                return Task.CompletedTask;
            });
            throw new InvalidOperationException("Test refresh failed after admitting the replacement.");
        }).ShouldNotBeNull();

        clock.Advance(TimeSpan.FromSeconds(10));
        await worker;
        refreshed.ShouldBe(0);
        var replacementWorker = replacement.ShouldNotBeNull();
        clock.Advance(TimeSpan.FromSeconds(20));
        await replacementWorker;

        refreshed.ShouldBe(1);
        clock.TimerAttempts.ShouldBe(2);
    }

    private static ReviewPoller CreatePoller(TimeProvider clock) => new(
        null!, new ReviewPollingState(), Options.Create(new ReviewPollingSettings()), clock, NullLogger<ReviewPoller>.Instance);

    private sealed class DebounceClock : FakeTimeProvider
    {
        public bool FailNextTimer { get; set; }
        public int TimerAttempts { get; private set; }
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
            var timer = base.CreateTimer(callback, state, dueTime, period);
            TimerRegistered?.Invoke(dueTime);
            return timer;
        }
    }
}
