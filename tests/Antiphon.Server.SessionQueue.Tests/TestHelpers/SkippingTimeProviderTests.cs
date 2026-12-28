using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

/// <summary>CARD-0745. The clock of the queue tests in which nobody waits.</summary>
[Category("Unit")]
[Timeout(20_000)]
public sealed class SkippingTimeProviderTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    // Real time counts too. A test host that stands still this long would have other failures.
    private static readonly TimeSpan Work = TimeSpan.FromSeconds(19);

    [Test]
    public async Task A_delay_is_over_at_once_and_moves_the_clock_by_its_time(CancellationToken ct)
    {
        var clock = new SkippingTimeProvider(Start);
        var stamp = clock.GetTimestamp();

        await Task.Delay(TimeSpan.FromMinutes(20), clock, ct);
        await Task.Delay(TimeSpan.FromMinutes(40), clock, ct);

        clock.GetUtcNow().ShouldBeInRange(Start.AddHours(1), Start.AddHours(1) + Work);
        clock.GetElapsedTime(stamp).ShouldBeInRange(TimeSpan.FromHours(1), TimeSpan.FromHours(1) + Work);
    }

    [Test]
    public async Task What_is_planned_happens_in_order_at_its_moment_and_before_the_delay_is_over(CancellationToken ct)
    {
        var clock = new SkippingTimeProvider(Start);
        var seen = new List<(string What, DateTimeOffset At)>();
        var late = clock.At(Start.AddMinutes(40), () => Note("late"));
        var early = clock.At(Start.AddMinutes(20), () => Note("early"));
        var never = clock.At(Start.AddMinutes(90), () => Note("never"));

        await Task.Delay(TimeSpan.FromMinutes(60), clock, ct);
        await Note("delay");

        seen.Select(s => s.What).ShouldBe(["early", "late", "delay"]);
        seen[0].At.ShouldBeInRange(Start.AddMinutes(20), Start.AddMinutes(20) + Work);
        seen[1].At.ShouldBeInRange(Start.AddMinutes(40), Start.AddMinutes(40) + Work);
        seen[2].At.ShouldBeInRange(Start.AddMinutes(60), Start.AddMinutes(60) + Work);
        await Task.WhenAll(early, late);
        never.IsCompleted.ShouldBeFalse();

        // A yield, so that a clock that does not wait for the act would be seen.
        async Task Note(string what)
        {
            await Task.Delay(20, ct);
            seen.Add((what, clock.GetUtcNow()));
        }
    }

    [Test]
    public async Task A_failure_of_what_is_planned_is_the_tests_and_not_the_delays(CancellationToken ct)
    {
        var clock = new SkippingTimeProvider(Start);
        var act = clock.At(Start.AddMinutes(1), () => throw new InvalidOperationException("planned"));

        await Task.Delay(TimeSpan.FromMinutes(2), clock, ct);

        (await Should.ThrowAsync<InvalidOperationException>(() => act)).Message.ShouldBe("planned");
    }

    [Test]
    public async Task A_deadline_skips_nothing_and_ends_when_a_delay_passes_it(CancellationToken ct)
    {
        var clock = new SkippingTimeProvider(Start);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(30), clock);
        using var disposed = new CancellationTokenSource(TimeSpan.FromMinutes(10), clock);
        disposed.Dispose();
        clock.GetUtcNow().ShouldBeInRange(Start, Start + Work);

        await Task.Delay(TimeSpan.FromMinutes(20), clock, ct);
        deadline.IsCancellationRequested.ShouldBeFalse();

        await Should.ThrowAsync<OperationCanceledException>(() => Task.Delay(TimeSpan.FromMinutes(20), clock, deadline.Token));
        clock.GetUtcNow().ShouldBeInRange(Start.AddMinutes(30), Start.AddMinutes(30) + Work);
        disposed.IsCancellationRequested.ShouldBeFalse();
    }

    [Test]
    public async Task A_deadline_ends_in_real_time_too(CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(50), new SkippingTimeProvider(Start));
        await Should.ThrowAsync<OperationCanceledException>(() => Task.Delay(Timeout.InfiniteTimeSpan, deadline.Token).WaitAsync(ct));
        ct.IsCancellationRequested.ShouldBeFalse();
    }

    [Test]
    public async Task A_second_delay_at_the_same_time_is_refused(CancellationToken ct)
    {
        var clock = new SkippingTimeProvider(Start);
        var second = clock.At(Start.AddMinutes(1), () => Task.Delay(TimeSpan.FromMinutes(5), clock, ct));

        await Task.Delay(TimeSpan.FromMinutes(2), clock, ct);

        (await Should.ThrowAsync<InvalidOperationException>(() => second)).Message.ShouldStartWith("Two flows");
        Should.Throw<InvalidOperationException>(clock.ThrowIfMisused).Message.ShouldStartWith("Two flows");
    }

    [Test]
    public async Task A_wait_that_never_ends_is_refused(CancellationToken ct)
    {
        var clock = new SkippingTimeProvider(Start);
        clock.ThrowIfMisused();

        await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            while (true)
                await Task.Delay(TimeSpan.FromMinutes(1), clock, ct);
        });

        clock.GetUtcNow().ShouldBeInRange(Start + SkippingTimeProvider.MostToSkip, Start + SkippingTimeProvider.MostToSkip + Work);
        Should.Throw<InvalidOperationException>(clock.ThrowIfMisused).Message.ShouldContain("does not seem to end");
    }

    /// <summary>A PeriodicTimer whose timer was never made ends the process when it is collected.</summary>
    [Test]
    public async Task A_periodic_timer_is_refused_without_an_exception()
    {
        var clock = new SkippingTimeProvider(Start);
        using (var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1), clock))
        {
            var tick = timer.WaitForNextTickAsync().AsTask();
            await Task.WhenAny(tick, Task.Delay(100));
            tick.IsCompleted.ShouldBeFalse();
        }

        Should.Throw<InvalidOperationException>(clock.ThrowIfMisused).Message.ShouldContain("knows Task.Delay");
    }

    [Test]
    public async Task The_limit_of_WaitAsync_is_refused_and_is_not_over_at_once(CancellationToken ct)
    {
        var clock = new SkippingTimeProvider(Start);
        var work = new TaskCompletionSource<int>();
        var waiting = work.Task.WaitAsync(TimeSpan.FromSeconds(30), clock, ct);
        await Task.WhenAny(waiting, Task.Delay(100, ct));
        waiting.IsCompleted.ShouldBeFalse();
        work.SetResult(1);

        (await waiting).ShouldBe(1);
        clock.GetUtcNow().ShouldBeInRange(Start, Start + Work);
        Should.Throw<InvalidOperationException>(clock.ThrowIfMisused).Message.ShouldContain("knows Task.Delay");
    }

    [Test]
    public void A_bare_timer_is_refused()
    {
        var clock = new SkippingTimeProvider(Start);
        using var timer = clock.CreateTimer(_ => { }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        Should.Throw<InvalidOperationException>(clock.ThrowIfMisused).Message.ShouldContain("a bare timer");
    }
}
