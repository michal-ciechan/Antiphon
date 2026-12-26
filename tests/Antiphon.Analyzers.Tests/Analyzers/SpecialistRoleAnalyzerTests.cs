using Antiphon.Analyzers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Analyzers;

/// <summary>
/// ANT1028 and ANT1029 (<see cref="SpecialistRoleAnalyzer"/>, CARD-0352 S1) on small server compilations with a stub
/// AgentTaskRole. Ported from the text scan of SpecialistRoleContractTests.
/// </summary>
[Category("Unit")]
public sealed class SpecialistRoleAnalyzerTests
{
    private const string Enums = """
        namespace Antiphon.Server.Domain.Enums;
        public enum AgentTaskRole { Lead, Check, Distill, Diagnose }
        public static class AgentTaskRoles
        {
            public static bool IsSpecialist(AgentTaskRole role) => role is AgentTaskRole.Check or AgentTaskRole.Distill or AgentTaskRole.Diagnose;
        }
        """;

    // Every allow-listed file naming the member once, so no row is stale.
    private static (string Path, string Source)[] Owners(params string[] except) => SpecialistRoleAnalyzer.Allowed
        .Where(row => row.Path != "server/Domain/Enums/AgentTaskEnums.cs" && !except.Contains(row.Path))
        .Select((row, index) => (row.Path, $$"""
            using Antiphon.Server.Domain.Enums;
            namespace Antiphon.Server.Owners;
            static class Owner{{index}} { public static bool Is(AgentTaskRole role) => role == AgentTaskRole.Check; }
            """))
        .Prepend(("server/Domain/Enums/AgentTaskEnums.cs", Enums)).ToArray();

    private static Task<string[]> Reported(string assembly, params (string Path, string Source)[] files) =>
        AnalyzerRun.Reported(new SpecialistRoleAnalyzer(), assembly, AnalyzerRun.Framework, files);

    [Test]
    public async Task A_check_reference_outside_the_owners_is_reported_in_server_and_carved_out_projects()
    {
        (await Reported("Antiphon.Server", [.. Owners(),
            ("server/Application/Services/AgentTaskDispatcher.cs", """
                using Antiphon.Server.Domain.Enums;
                using static Antiphon.Server.Domain.Enums.AgentTaskRole;
                namespace Antiphon.Server.Application.Services;
                sealed class AgentTaskDispatcher
                {
                    bool A(AgentTaskRole role) => role == AgentTaskRole.Check;
                    bool B(AgentTaskRole role) => role == Check;
                    string C() => nameof(AgentTaskRole.Check);
                }
                """)])).ShouldBe(
        [
            "ANT1028 server/Application/Services/AgentTaskDispatcher.cs names AgentTaskRole.Check; ask AgentTaskRoles (IsSpecialist and friends) so the next specialist is not forgotten here",
            "ANT1028 server/Application/Services/AgentTaskDispatcher.cs names AgentTaskRole.Check; ask AgentTaskRoles (IsSpecialist and friends) so the next specialist is not forgotten here",
            "ANT1028 server/Application/Services/AgentTaskDispatcher.cs names AgentTaskRole.Check; ask AgentTaskRoles (IsSpecialist and friends) so the next specialist is not forgotten here",
        ]);

        (await Reported("Antiphon.Server.Herdr",
            ("server/Domain/Enums/AgentTaskEnums.cs", Enums.Replace("AgentTaskRole.Check or ", "", StringComparison.Ordinal) + "\nstatic class Uses { static AgentTaskRole R = AgentTaskRole.Check; }"),
            ("src/Antiphon.Server.Herdr/Placement.cs", """
                using Antiphon.Server.Domain.Enums;
                namespace Antiphon.Server.Herdr;
                static class Placement { public static bool Seat(AgentTaskRole role) => role == AgentTaskRole.Check; }
                """))).ShouldBe(
        [
            "ANT1028 src/Antiphon.Server.Herdr/Placement.cs names AgentTaskRole.Check; ask AgentTaskRoles (IsSpecialist and friends) so the next specialist is not forgotten here",
        ]);
    }

    [Test]
    public async Task Comments_strings_documentation_and_another_types_check_are_not_reported()
    {
        (await Reported("Antiphon.Server", [.. Owners(),
            ("server/Application/Services/Widget.cs", """
                using Antiphon.Server.Domain.Enums;
                namespace Antiphon.Server.Application.Services;
                enum ReviewKind { Check }
                /// <summary>Unlike <see cref="AgentTaskRole.Check"/> tasks, widgets are counted.</summary>
                sealed class Widget
                {
                    // AgentTaskRole.Check used to be compared here.
                    const string Text = "AgentTaskRole.Check";
                    ReviewKind Kind = ReviewKind.Check;
                    bool Specialist(AgentTaskRole role) => AgentTaskRoles.IsSpecialist(role);
                    void Check() { }
                    void Run() => Check();
                }
                """)])).ShouldBeEmpty();
    }

    [Test]
    public async Task A_row_whose_file_no_longer_names_check_is_stale_and_test_projects_are_not_checked()
    {
        (await Reported("Antiphon.Server", [.. Owners(except: "server/Application/Services/CheckInterpreterProvisioner.cs"),
            ("server/Application/Services/CheckInterpreterProvisioner.cs", "namespace Antiphon.Server.Application.Services; sealed class CheckInterpreterProvisioner { }")]))
            .ShouldBe(["ANT1029 server/Application/Services/CheckInterpreterProvisioner.cs no longer names AgentTaskRole.Check; delete its row from SpecialistRoleAnalyzer.Allowed"]);

        (await Reported("Antiphon.Server.Herdr.Tests",
            ("server/Domain/Enums/AgentTaskEnums.cs", Enums),
            ("tests/Antiphon.Server.Herdr.Tests/PlacementTests.cs", """
                using Antiphon.Server.Domain.Enums;
                static class PlacementTests { static AgentTaskRole R = AgentTaskRole.Check; }
                """))).ShouldBeEmpty();
    }

    [Test]
    public void The_allow_list_names_server_sources()
    {
        SpecialistRoleAnalyzer.Allowed.ShouldAllBe(row => row.Path.StartsWith("server/", StringComparison.Ordinal) && row.Name == "AgentTaskRole.Check");
        SpecialistRoleAnalyzer.Allowed.Select(row => row.Path).ShouldBeUnique();
    }
}
