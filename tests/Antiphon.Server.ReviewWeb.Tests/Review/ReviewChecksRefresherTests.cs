using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2535: the checks refresher's slice over the runs waiting on checks, its cadence and its loop. Pure: no host, no store; the loop
/// runs on a fake clock and is waited for with bounded wait-until loops, never a fixed sleep.
/// </summary>
[Category("Unit")]
public class ReviewChecksRefresherTests
{
    /// <summary>A refresh pass is well under a second; 30 s is over 10x.</summary>
    internal static readonly TimeSpan PassTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Polls <paramref name="done"/> every 20 ms of real time up to <see cref="PassTimeout"/>, then throws.</summary>
    internal static async Task WaitUntilAsync(Func<bool> done, string what)
    {
        var deadline = DateTime.UtcNow + PassTimeout;
        while (!done())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Not reached within {PassTimeout}: {what}");
            await Task.Delay(20);
        }
    }

    [Test]
    public void C2535_next_slice_takes_at_most_the_bound_after_the_cursor_and_wraps()
    {
        var ids = Enumerable.Range(1, 25).Select(i => new Guid(i, 0, 0, new byte[8])).ToArray();
        ReviewPoller.NextChecksSlice(ids, null, 10).ShouldBe(ids[..10], "a null cursor starts at the first id");
        ReviewPoller.NextChecksSlice(ids, ids[9], 10).ShouldBe(ids[10..20], "the slice starts after the cursor");
        ReviewPoller.NextChecksSlice(ids, ids[19], 10).ShouldBe(ids[20..].Concat(ids[..5]).ToArray(), "the slice wraps to the start");
        ReviewPoller.NextChecksSlice(ids, ids[4], 10).ShouldBe(ids[5..15]);
        ReviewPoller.NextChecksSlice(ids, Guid.NewGuid(), 10).ShouldBe(ids[..10], "an unknown cursor starts at the first id");
        ReviewPoller.NextChecksSlice(ids[..3], ids[0], 10).ShouldBe(new[] { ids[1], ids[2], ids[0] }, "every id at most once");
        ReviewPoller.NextChecksSlice([], ids[0], 10).ShouldBeEmpty();
    }

    [Test]
    public void C2535_cadence_is_off_at_zero_and_never_below_the_floor()
    {
        ReviewChecksRefresher.Cadence(new ReviewPollingSettings { ChecksRefreshSeconds = 0 }).ShouldBeNull("0 turns the refresh off");
        ReviewChecksRefresher.Cadence(new ReviewPollingSettings { ChecksRefreshSeconds = -5 }).ShouldBeNull();
        ReviewChecksRefresher.Cadence(new ReviewPollingSettings { ChecksRefreshSeconds = 10 }).ShouldBe(TimeSpan.FromSeconds(30), "the floor");
        ReviewChecksRefresher.Cadence(new ReviewPollingSettings { ChecksRefreshSeconds = 30 }).ShouldBe(TimeSpan.FromSeconds(30));
        ReviewChecksRefresher.Cadence(new ReviewPollingSettings { ChecksRefreshSeconds = 120 }).ShouldBe(TimeSpan.FromSeconds(120));
    }

    [Test]
    public async Task C2535_a_failed_pass_is_logged_and_the_next_cadence_runs_again()
    {
        // An empty container: the pass cannot build its review service or read the trigger snapshot, so every pass throws.
        using var provider = new ServiceCollection().BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var polling = Options.Create(new ReviewPollingSettings());
        using var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()), clock,
            NullLogger<ReviewTriggerSnapshot>.Instance);
        using var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, policy: snapshot);
        await Should.ThrowAsync<Exception>(poller.RefreshAwaitingChecksAsync(CancellationToken.None), "non-vacuity: the pass itself fails");

        using var refresher = new ReviewChecksRefresher(poller, Options.Create(new ReviewPollingSettings { ChecksRefreshSeconds = 120 }), clock,
            NullLogger<ReviewChecksRefresher>.Instance);
        try
        {
            await refresher.StartAsync(CancellationToken.None);
            await WaitUntilAsync(() => refresher.Passes >= 1, "the first pass");
            clock.Advance(TimeSpan.FromSeconds(120));
            await WaitUntilAsync(() => refresher.Passes >= 2, "a second pass one cadence after a failed one");
            refresher.ExecuteTask.ShouldNotBeNull().IsCompleted.ShouldBeFalse("a failed pass does not end the loop");
        }
        finally
        {
            await refresher.StopAsync(CancellationToken.None);
        }
    }
}
