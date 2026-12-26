using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// The caller-visible consequence of <see cref="CheckScheduleBackoffTests"/>: not the interval
/// function in isolation, but the elapsed clock time each check actually lands at, given the first
/// check is <c>DispatchedAt + ExpectedDurationMinutes</c> and every check after it adds
/// <see cref="CheckSchedule.NextInterval"/> for the next check number.
/// </summary>
[Category("Unit")]
public class CheckScheduleElapsedTimesTests
{
    [Test]
    public void a_ten_minute_task_checks_at_the_decided_elapsed_times()
    {
        // CARD-0061 DECIDED table, expected = 10m (the default): 10, 15, 25, 40, 65, 105 …
        AssertElapsedSequence(expectedDurationMinutes: 10, new[] { 10, 15, 25, 40, 65, 105 });
    }

    [Test]
    public void a_twenty_five_minute_task_checks_at_the_decided_elapsed_times()
    {
        // CARD-0061 DECIDED table, expected = 25m: 25, 30, 40, 55, 80, 120 …
        AssertElapsedSequence(expectedDurationMinutes: 25, new[] { 25, 30, 40, 55, 80, 120 });
    }

    [Test]
    public void a_sixty_minute_task_checks_at_the_decided_elapsed_times()
    {
        // CARD-0061 DECIDED table, expected = 60m: 60, 65, 75, 90, 115, 155 …
        AssertElapsedSequence(expectedDurationMinutes: 60, new[] { 60, 65, 75, 90, 115, 155 });
    }

    private static void AssertElapsedSequence(int expectedDurationMinutes, int[] elapsedMinutesAtEachCheck)
    {
        var settings = new DelegationSettings();
        var elapsed = expectedDurationMinutes; // the first check: DispatchedAt + expected

        for (var i = 0; i < elapsedMinutesAtEachCheck.Length; i++)
        {
            elapsed.ShouldBe(elapsedMinutesAtEachCheck[i], $"check #{i + 1}");
            var checkNumber = i + 1;
            elapsed += (int)CheckSchedule.NextInterval(settings, expectedDurationMinutes, checkNumber).TotalMinutes;
        }
    }
}
