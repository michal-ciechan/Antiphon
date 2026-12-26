using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// The check-in backoff (CARD-0047 §1.5, re-decided CARD-0061), as arithmetic. A gap that is wrong
/// by a step or two is invisible in an integration test that only asserts "a later check was
/// scheduled", so the curve gets pinned directly, as a table rather than a re-derived formula — a
/// table beats a formula nobody re-checks.
/// </summary>
[Category("Unit")]
public class CheckScheduleBackoffTests
{
    private static readonly DelegationSettings Shipped = new();

    [Test]
    public void the_ramp_is_a_fibonacci_sequence_from_the_base_capped_at_the_ceiling()
    {
        // CARD-0061 DECIDED: 5, 10, 15, 25, 40, 60, 60 … — each interval is the sum of the previous
        // two until it reaches the 60-minute ceiling, then flat.
        var expected = new[] { 5, 10, 15, 25, 40, 60, 60 };

        for (var i = 0; i < expected.Length; i++)
        {
            var checkNumber = i + 1;
            CheckSchedule.NextInterval(Shipped, expectedDurationMinutes: 10, checkNumber)
                .ShouldBe(TimeSpan.FromMinutes(expected[i]), $"checkNumber {checkNumber}");
        }
    }

    [Test]
    public void the_ramp_does_not_scale_with_the_declared_duration()
    {
        // CARD-0061: ExpectedDurationMinutes schedules only the FIRST check (elsewhere, via
        // DispatchedAt + expected); it no longer feeds the ramp itself. A 4-minute task and a
        // 1440-minute task see the identical curve.
        foreach (var expectedDurationMinutes in new[] { 4, 10, 60, 1440 })
        {
            CheckSchedule.NextInterval(Shipped, expectedDurationMinutes, checkNumber: 1)
                .ShouldBe(TimeSpan.FromMinutes(5));
            CheckSchedule.NextInterval(Shipped, expectedDurationMinutes, checkNumber: 2)
                .ShouldBe(TimeSpan.FromMinutes(10));
        }
    }

    [Test]
    public void the_ramp_stops_climbing_at_the_ceiling()
    {
        // Otherwise a long-lived task's check-count budget runs out at ever-widening gaps instead of
        // settling into a heartbeat.
        CheckSchedule.NextInterval(Shipped, 10, 6).ShouldBe(TimeSpan.FromMinutes(Shipped.CheckMaxIntervalMinutes));
        CheckSchedule.NextInterval(Shipped, 10, 200)
            .ShouldBe(TimeSpan.FromMinutes(Shipped.CheckMaxIntervalMinutes),
                "a huge check number must clamp, not overflow into a negative TimeSpan");
    }

    [Test]
    public void a_degenerate_configuration_still_produces_a_positive_gap()
    {
        // A ceiling below the floor would otherwise schedule the next check in the past, and a
        // sweep that re-arms into the past checks on every tick forever.
        var upsideDown = new DelegationSettings { CheckMinIntervalMinutes = 20, CheckMaxIntervalMinutes = 5 };

        CheckSchedule.NextInterval(upsideDown, 10, 1).ShouldBe(TimeSpan.FromMinutes(20));
        CheckSchedule.NextInterval(new DelegationSettings { CheckMinIntervalMinutes = 0 }, 1, 1)
            .ShouldBeGreaterThan(TimeSpan.Zero);
    }
}
