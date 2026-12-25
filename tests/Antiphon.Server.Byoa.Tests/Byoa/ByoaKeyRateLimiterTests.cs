using Antiphon.Server.Application.Services;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Byoa;

/// <summary>GitHub #113: each BYOA key has its own per-minute window; a spent window answers with the seconds to wait.</summary>
[Category("Unit")]
public sealed class ByoaKeyRateLimiterTests
{
    [Test]
    public void A_key_is_refused_past_its_limit_until_the_window_turns_over()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero));
        var limiter = new ByoaKeyRateLimiter(time);
        var key = Guid.NewGuid();

        limiter.TryAcquire(key, 2).Allowed.ShouldBeTrue();
        limiter.TryAcquire(key, 2).Allowed.ShouldBeTrue();
        time.Advance(TimeSpan.FromSeconds(20));
        var refused = limiter.TryAcquire(key, 2);
        refused.Allowed.ShouldBeFalse();
        refused.RetryAfterSeconds.ShouldBe(40);

        time.Advance(TimeSpan.FromSeconds(40));
        limiter.TryAcquire(key, 2).Allowed.ShouldBeTrue();
    }

    [Test]
    public void Keys_do_not_share_a_window_and_clear_forgets_counts()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero));
        var limiter = new ByoaKeyRateLimiter(time);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        limiter.TryAcquire(first, 1).Allowed.ShouldBeTrue();
        limiter.TryAcquire(first, 1).Allowed.ShouldBeFalse();
        limiter.TryAcquire(second, 1).Allowed.ShouldBeTrue();

        limiter.Clear();
        limiter.TryAcquire(first, 1).Allowed.ShouldBeTrue();
    }
}
