using System.Reflection;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// The commands under test restart the AppHost and the session runner, register scheduled tasks, deploy and query the production
/// PostgreSQL. Their tests must not reach any of it from this machine, so this class checks what holds for the whole assembly:
/// no server project is built, each class that names a production door is listed with the reason that it is harmless, and each
/// test that starts a process carries a limiter.
/// </summary>
[Category("Unit")]
public sealed class DesktopIsolationTests
{
    private static Assembly Own => typeof(DesktopIsolationTests).Assembly;

    // Test class, door, reason. Everything else runs over AppHostWorld, RunnerRestartWorld, OperatorToolWorld or the test's own fakes.
    private static readonly (string Class, string Door, string Reason)[] Listed =
    [
        ("AgentContextCheckTests", "NightlyHost.Production", "supplies the output writers; the check reads files and starts nothing"),
        ("AmServiceDeployReadinessTests", "WatchedLauncher", "archives this checkout's Dockerfile sources with the local tar into a temporary directory"),
        ("AppHostWatchdogStateObserverScriptTests", "AppHostTasks", "task names with a fresh GUID: one does not exist; one gets a start in 2099, never runs and is deleted"),
        ("AppHostWorktreeGuardTests", "NightlyNativeGit", "git in a fixture repository; the platform and the launcher stay fakes"),
        ("CodexTestResidueTests", "CodexTestResidue.Production", "reads one fixture database with python; the seams answer the command lines and the deletes"),
        ("CodexTestResidueTests", "NightlyHost.Production", "supplies the writers and the launcher of that python read"),
        ("DesktopSlotProvisionGitTests", "OperatorToolOs", "git in fixture repositories under a temporary root"),
        ("DesktopWinAclOsTests", "DesktopWinAclOs", "the rules of one file in a temporary root"),
        ("HangfireDashboardCommandTests", "NightlyHost.Production", "supplies the output writers; the transport, the browser and the token file are fakes"),
        ("PostgresSnapshotJobTests", "NightlyHostProbe", "the command gets this value; it reads the platform and environment of this test process"),
        ("PostgresSnapshotJobTests", "NightlyProcessTable", "the command gets this value and the fake launcher answers every call; it lists no process"),
        ("PostgresSnapshotTests", "PostgresSnapshotOs", "the owner, mode and ACL of directories in a temporary root"),
        ("RegisterPostgresSnapshotTests", "NightlyHostProbe", "the command gets this value; it reads the platform and environment of this test process"),
        ("RegisterPostgresSnapshotTests", "NightlyProcessTable", "the command gets this value and the fake launcher answers every call; it lists no process"),
        ("RunnerRestartOsTests", "RunnerProcesses", "reads the identity and the listener of this test process"),
        ("RunnerRestartOsTests", "RunnerRestartOs", "a temporary root and loopback stubs on free ports; the tree stop and the task start are recorded"),
        ("SnapshotWorld", "NightlyHostProbe", "the command gets this value; it reads the platform and environment of this test process"),
        ("SnapshotWorld", "NightlyProcessTable", "the command gets this value and the fake launcher answers every call; it lists no process"),
    ];

    [Test]
    public void No_project_reference_leads_to_the_server() =>
        ServerFreeProjectRules.ShouldReferenceNoServerProject("tests/Antiphon.Desktop.Tests/Antiphon.Desktop.Tests.csproj");

    [Test]
    public Task The_built_assembly_depends_on_no_server_project() =>
        ServerFreeProjectRules.ShouldDependOnNoServerProjectAsync(Own, TestContext.Current!.Execution.CancellationToken);

    [Test]
    public void Only_listed_classes_name_a_production_door()
    {
        HostReachRules.MissingDoors().ShouldBeEmpty("the rule still knows the production types of Antiphon.Nightly");
        Listed.Where(row => row.Reason.Length == 0).ShouldBeEmpty("each entry states its reason");
        HostReachRules.Doors(Own).ToArray().ShouldBe(Listed.Select(row => row.Class + ": " + row.Door).Order(StringComparer.Ordinal).ToArray(),
            "drive the command over fakes, or list the class with the reason that it cannot reach the live stack");
    }

    // This walks every test method, so a new class cannot be forgotten.
    [Test]
    public void Methods_that_start_a_process_carry_a_limiter()
    {
        var misses = ScriptModelLaneRules.ProcessStartsWithoutLimiter(Own);
        misses.ShouldBeEmpty("give each [ParallelLimiter<ProcessSpawnLimit>]:" + Environment.NewLine + string.Join(Environment.NewLine, misses));
    }
}
