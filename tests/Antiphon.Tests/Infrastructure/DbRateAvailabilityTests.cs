using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Supervision;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>GitHub #83: a missing pg_stat_statements turns sampling off until an hourly recheck, not a failure a minute.</summary>
[Category("Unit")]
public class DbRateAvailabilityTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);

    [Test]
    public void The_first_tick_checks_then_a_missing_extension_skips_until_the_recheck()
    {
        var availability = new DbRateAvailability(TimeSpan.FromMinutes(60));
        availability.Next(Start).ShouldBe(DbRateTick.Probe);

        availability.TurnOff(Start).ShouldBeTrue("the first time off warns");
        availability.IsOff.ShouldBeTrue();
        availability.Next(Start.AddMinutes(1)).ShouldBe(DbRateTick.Skip);
        availability.Next(Start.AddMinutes(59)).ShouldBe(DbRateTick.Skip);
        availability.Next(Start.AddMinutes(60)).ShouldBe(DbRateTick.Probe);

        availability.TurnOff(Start.AddMinutes(60)).ShouldBeFalse("still missing: no second warning");
        availability.Next(Start.AddMinutes(61)).ShouldBe(DbRateTick.Skip);

        availability.TurnOn().ShouldBeTrue("installed since: sampling resumes");
        availability.Next(Start.AddMinutes(121)).ShouldBe(DbRateTick.Sample);
        availability.TurnOn().ShouldBeFalse();
    }

    [Test]
    public void An_installed_extension_samples_every_tick_after_the_first_check()
    {
        var availability = new DbRateAvailability(TimeSpan.FromMinutes(60));
        availability.TurnOn().ShouldBeFalse("it was never off");
        availability.Next(Start).ShouldBe(DbRateTick.Sample);
        availability.Next(Start.AddHours(5)).ShouldBe(DbRateTick.Sample);
    }

    [Test]
    public void The_report_says_rates_are_not_available_instead_of_listing_gaps()
    {
        var window = new DbRateWindow();
        window.Report(60, Start).Unavailable.ShouldBeNull();

        window.SetUnavailable(DbRateWindow.GapExtension);
        var report = window.Report(60, Start);
        report.Unavailable.ShouldBe(DbRateWindow.GapExtension);
        report.Gaps.ShouldBeEmpty();

        window.SetUnavailable(null);
        window.Report(60, Start).Unavailable.ShouldBeNull();
    }
}
