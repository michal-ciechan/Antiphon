using System.Reflection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// The test kit is under test here, not the server, so this class checks what holds for the whole assembly: no server project is
/// built, each class that names a production door of Antiphon.Nightly is listed with the reason that it is harmless, and each
/// test that starts a process carries a limiter.
/// </summary>
[Category("Unit")]
public sealed class TestHarnessIsolationTests
{
    private static Assembly Own => typeof(TestHarnessIsolationTests).Assembly;

    // Test class, door, reason.
    private static readonly (string Class, string Door, string Reason)[] Listed =
    [
        ("OsWitnessCheckTests", "NightlyHost.Production", "supplies the output writers; the check reads a fixture repository"),
        ("OsWitnessCheckTests", "NightlyNativeGit", "git in a fixture repository under a temporary root"),
        ("TestDurationTripwireTests", "NightlyHost.Production", "supplies the output writers; the command reads a temporary TRX and allowlist"),
        ("TestPhaseSupervisorTests", "OwnedLauncher", "builds the start information of the timing probe; the test starts and joins it"),
    ];

    [Test]
    public void No_project_reference_leads_to_the_server() =>
        ServerFreeProjectRules.ShouldReferenceNoServerProject("tests/Antiphon.TestHarness.Tests/Antiphon.TestHarness.Tests.csproj");

    [Test]
    public Task The_built_assembly_depends_on_no_server_project() =>
        ServerFreeProjectRules.ShouldDependOnNoServerProjectAsync(Own, TestContext.Current!.Execution.CancellationToken);

    [Test]
    public void Only_listed_classes_name_a_production_door()
    {
        HostReachRules.MissingDoors().ShouldBeEmpty("the rule still knows the production types of Antiphon.Nightly");
        Listed.Where(row => row.Reason.Length == 0).ShouldBeEmpty("each entry states its reason");
        HostReachRules.Doors(Own).ToArray().ShouldBe(Listed.Select(row => row.Class + ": " + row.Door).Order(StringComparer.Ordinal).ToArray(),
            "run the command over fakes, or list the class with the reason that it cannot reach this machine's stack");
    }

    // This walks every test method, so a new class cannot be forgotten.
    [Test]
    public void Methods_that_start_a_process_carry_a_limiter()
    {
        var misses = ScriptModelLaneRules.ProcessStartsWithoutLimiter(Own);
        misses.ShouldBeEmpty("give each [ParallelLimiter<ProcessSpawnLimit>]:" + Environment.NewLine + string.Join(Environment.NewLine, misses));
    }
}
