using System.Reflection;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// The commands under test change cards, delegates, routing and slots on the server that ANTIPHON_API names. Their tests must
/// not reach the live server from this machine, so this class checks what holds for the whole assembly: no server project is
/// built, each class that names a production door is listed with the reason that it is harmless, and each test that starts a
/// process carries a limiter.
/// </summary>
[Category("Unit")]
public sealed class OperatorCliIsolationTests
{
    private static Assembly Own => typeof(OperatorCliIsolationTests).Assembly;

    // Test class, door, reason. Everything else runs a command over RecordingOperatorHttp, ScriptedApi or a loopback stub.
    private static readonly (string Class, string Door, string Reason)[] Listed =
    [
        ("C1960WorkspaceSlotsScriptTests", "NightlyHost.Production", "supplies the output writers; the requests go to the test's transport"),
        ("C1960WorkspaceSlotsScriptTests", "NightlyReport.HttpTransport", "one case reads a loopback stub on a free port"),
        ("C2140WorkspaceSlotsDesktopVerbsTests", "NightlyHost.Production", "supplies the output writers; the requests are recorded"),
        ("C2503WorkspaceSlotsColdResetGateTests", "NightlyHost.Production", "supplies the output writers; the requests are recorded"),
        ("CardFileBootstrapCheckTests", "BootstrapCheckOs", "one GET to a loopback stub; the files are in memory and the stack check throws"),
        ("CardFileBootstrapCheckTests", "NightlyHost.Production", "supplies the output writers of that platform"),
        ("OrchestratorWorkspaceCommandTests", "NightlyHost.Create", "the junction command uses the launcher only, and it is recorded"),
    ];

    [Test]
    public void No_project_reference_leads_to_the_server() =>
        ServerFreeProjectRules.ShouldReferenceNoServerProject("tests/Antiphon.OperatorCli.Tests/Antiphon.OperatorCli.Tests.csproj");

    [Test]
    public Task The_built_assembly_depends_on_no_server_project() =>
        ServerFreeProjectRules.ShouldDependOnNoServerProjectAsync(Own, TestContext.Current!.Execution.CancellationToken);

    [Test]
    public void Only_listed_classes_name_a_production_door()
    {
        HostReachRules.MissingDoors().ShouldBeEmpty("the rule still knows the production types of Antiphon.Nightly");
        Listed.Where(row => row.Reason.Length == 0).ShouldBeEmpty("each entry states its reason");
        HostReachRules.Doors(Own).ToArray().ShouldBe(Listed.Select(row => row.Class + ": " + row.Door).Order(StringComparer.Ordinal).ToArray(),
            "run the command over a recording transport, or list the class with the reason that it cannot reach the live server");
    }

    // This walks every test method, so a new class cannot be forgotten.
    [Test]
    public void Methods_that_start_a_process_carry_a_limiter()
    {
        var misses = ScriptModelLaneRules.ProcessStartsWithoutLimiter(Own);
        misses.ShouldBeEmpty("give each [ParallelLimiter<ProcessSpawnLimit>]:" + Environment.NewLine + string.Join(Environment.NewLine, misses));
    }
}
