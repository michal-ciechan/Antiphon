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

    private static ReviewPoller CreatePoller(TimeProvider clock) => new(
        null!, new ReviewPollingState(), Options.Create(new ReviewPollingSettings()), clock, NullLogger<ReviewPoller>.Instance);

    private sealed class DebounceClock : FakeTimeProvider
    {
        public bool FailNextTimer { get; set; }
        public int TimerAttempts { get; private set; }
        public TimeSpan LastTimer { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            TimerAttempts++;
            if (FailNextTimer)
            {
                FailNextTimer = false;
                throw new InvalidOperationException("Test clock could not register the timer.");
            }

            LastTimer = dueTime;
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }
}
