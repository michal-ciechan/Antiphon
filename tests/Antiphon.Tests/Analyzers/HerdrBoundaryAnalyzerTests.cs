using System.Collections.Immutable;
using Antiphon.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Analyzers;

/// <summary>
/// ANT1007 and ANT1008 (<see cref="HerdrBoundaryAnalyzer"/>, docs/herdr-sessions.md "Herdr boundary") on small compilations
/// with stub Herdr types. Ported from the scan vectors of HerdrBoundaryGuardTests.
/// </summary>
[Category("Unit")]
public sealed class HerdrBoundaryAnalyzerTests
{
    private const string Contracts = """
        namespace Antiphon.SessionRunner.Contracts;

        public static class RunnerCapabilityFeatures { public const string HerdrAttach = "a"; public const string HerdrNamedTabPlacement = "n"; public const string WorkspaceSlotV1 = "w"; }
        public static class HerdrProblemTypes { public const string Refused = "r"; }
        public static class HerdrPendingReasons { public const string Unreachable = "u"; }
        public sealed class HerdrLaunchOptions { }
        public sealed class HerdrAttachRequest { }
        public sealed class HerdrPaneInspectDto { }
        """;

    private const string Server = """
        using System.Threading.Tasks;
        using Antiphon.SessionRunner.Contracts;

        namespace Antiphon.Server.Application.Interfaces
        {
            public interface ISessionRunnerClient { Task<HerdrPaneInspectDto> InspectHerdrPaneAsync(string pane); }
            public interface IHerdrLane { }
        }

        namespace Antiphon.Server.Application.Services
        {
            public sealed class HerdrSupervisionStateService { public const string HeldCode = "held"; }
            public sealed class HerdrAgentKindMap { }
            public sealed class HerdrLane : Antiphon.Server.Application.Interfaces.IHerdrLane
            {
                public static HerdrLane PolicyOnly { get; } = new();
                public HerdrSupervisionStateService? State;
            }
            public static class Other { public const string HerdrAttach = "o"; }
        }
        """;

    private static readonly MetadataReference[] Framework = [MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        MetadataReference.CreateFromFile(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll"))];

    private static async Task<string[]> Reported(string assembly, params (string Path, string Source)[] files)
    {
        var trees = files.Select(file => CSharpSyntaxTree.ParseText(file.Source, new CSharpParseOptions(LanguageVersion.Preview), @"C:\repo\" + file.Path));
        var compilation = CSharpCompilation.Create(assembly, trees, Framework, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty("the fixture compiles");
        var diagnostics = await compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new HerdrBoundaryAnalyzer()))
            .GetAnalyzerDiagnosticsAsync();
        diagnostics.ShouldAllBe(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return diagnostics.OrderBy(diagnostic => diagnostic.Location.SourceTree?.FilePath, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Location.SourceSpan.Start)
            .Select(diagnostic => diagnostic.Id + " " + diagnostic.GetMessage()).ToArray();
    }

    private static Task<string[]> InServer(params (string Path, string Source)[] files) => Reported("Antiphon.Server",
        [("src/Antiphon.SessionRunner.Contracts/SessionRunnerContracts.cs", Contracts),
            ("server/Application/Services/HerdrLane.cs", Server), .. files]);

    [Test]
    public async Task A_direct_reference_is_reported_and_herdr_files_comments_strings_and_composition_are_not()
    {
        (await InServer(
            ("server/Application/Services/Widget.cs", """
                using Antiphon.Server.Application.Services;
                class Widget { const string C = HerdrSupervisionStateService.HeldCode; /* HerdrAgentKindMap */ string s = "HerdrAgentKindMap"; }
                """),
            ("server/Application/Services/Documented.cs", """
                /// <summary>Mentions HerdrAgentKindMap in prose only.</summary>
                class Documented { } // HerdrAgentKindMap
                """),
            ("server/Application/Services/HerdrSomething.cs", "using Antiphon.Server.Application.Services; class HerdrSomething { HerdrAgentKindMap? m; }"),
            ("server/Composition/AntiphonComposition.cs", "using Antiphon.Server.Application.Services; class C { HerdrAgentKindMap? s; }")))
            .ShouldBe(["ANT1007 HerdrSupervisionStateService is named in server/Application/Services/Widget.cs; non-Herdr server code reaches Herdr through IHerdrLane"]);
    }

    [Test]
    public async Task Wire_types_runner_client_methods_and_capability_flags_are_reported()
    {
        var reported = await InServer(
            ("server/Application/Services/Wire.cs", """
                using System.Threading.Tasks;
                using Antiphon.Server.Application.Interfaces;
                using Antiphon.SessionRunner.Contracts;
                class Wire
                {
                    async Task M(ISessionRunnerClient r)
                    {
                        var c = HerdrProblemTypes.Refused;
                        await r.InspectHerdrPaneAsync("p");
                        var f = RunnerCapabilityFeatures.HerdrAttach;
                        var g = RunnerCapabilityFeatures.WorkspaceSlotV1;
                        var h = global::Antiphon.SessionRunner.Contracts.RunnerCapabilityFeatures.HerdrNamedTabPlacement;
                        global::Antiphon.SessionRunner.Contracts.HerdrLaunchOptions? o = null;
                    }
                }
                """),
            ("server/Application/Services/NotAFlag.cs", "using Antiphon.Server.Application.Services; class NotAFlag { string HerdrAttach = Other.HerdrAttach; }"),
            ("server/Application/Interfaces/ISessionRunnerClient.cs", "using Antiphon.SessionRunner.Contracts; class Mapper { HerdrPaneInspectDto? d; }"),
            ("server/Application/Dtos/AgentLaunchSpec.cs", "using Antiphon.SessionRunner.Contracts; record AgentLaunchSpec(HerdrLaunchOptions? Herdr);"),
            ("server/Infrastructure/Agents/SessionRunner/PhoneHomeRunnerClient.cs", "using Antiphon.SessionRunner.Contracts; class P { HerdrAttachRequest? r; }"),
            ("server/Infrastructure/Agents/SessionRunner/Nested/PhoneHomeRunnerClient.cs", "using Antiphon.SessionRunner.Contracts; class Q { HerdrAttachRequest? r; }"),
            ("server/Infrastructure/Agents/SessionRunner/PendingRunnerSessionInventory.cs", "using Antiphon.SessionRunner.Contracts; class R { string p = HerdrPendingReasons.Unreachable; }"));
        reported.Select(message => message.Split(" is named in ")[0] + " @ " + message.Split(" is named in ")[1].Split(';')[0]).ShouldBe([
            "ANT1007 HerdrProblemTypes @ server/Application/Services/Wire.cs",
            "ANT1007 InspectHerdrPaneAsync @ server/Application/Services/Wire.cs",
            "ANT1007 RunnerCapabilityFeatures.HerdrAttach @ server/Application/Services/Wire.cs",
            "ANT1007 RunnerCapabilityFeatures.HerdrNamedTabPlacement @ server/Application/Services/Wire.cs",
            "ANT1007 HerdrLaunchOptions @ server/Application/Services/Wire.cs",
            "ANT1007 HerdrAttachRequest @ server/Infrastructure/Agents/SessionRunner/Nested/PhoneHomeRunnerClient.cs",
            "ANT1007 HerdrPendingReasons @ server/Infrastructure/Agents/SessionRunner/PendingRunnerSessionInventory.cs",
        ]);
    }

    [Test]
    public async Task A_local_that_shares_a_guarded_name_and_an_alias_are_told_apart()
    {
        // The token scan this replaced counted any identifier spelled like a guarded name.
        (await InServer(("server/Application/Services/Shadow.cs", """
            using Lane = Antiphon.Server.Application.Services.HerdrLane;
            class Shadow
            {
                int Count(int HerdrLane) => HerdrLane + 1;
                object Fallback() => Lane.PolicyOnly;
            }
            """))).ShouldBe([
            "ANT1007 HerdrLane is named in server/Application/Services/Shadow.cs; non-Herdr server code reaches Herdr through IHerdrLane",
            "ANT1007 HerdrLane is named in server/Application/Services/Shadow.cs; non-Herdr server code reaches Herdr through IHerdrLane",
        ], "the alias's declaration and its use");
    }

    [Test]
    public async Task An_allow_listed_fallback_passes_and_a_stale_row_is_reported()
    {
        (await InServer(
            ("server/Application/Services/AttentionService.cs", """
                using Antiphon.Server.Application.Interfaces;
                using Antiphon.Server.Application.Services;
                class AttentionService { IHerdrLane Lane(IHerdrLane? lane) => lane ?? HerdrLane.PolicyOnly; }
                """),
            ("server/Application/Services/AgentService.cs", "class AgentService { }")))
            .ShouldBe(["ANT1008 server/Application/Services/AgentService.cs no longer names HerdrLane; delete its row from HerdrBoundaryAnalyzer.Allowed"]);
    }

    [Test]
    public async Task A_test_project_is_not_checked()
    {
        (await Reported("Antiphon.Server.Herdr.Tests",
            ("src/Antiphon.SessionRunner.Contracts/SessionRunnerContracts.cs", Contracts),
            ("server/Application/Services/HerdrLane.cs", Server),
            ("tests/Antiphon.Server.Herdr.Tests/LaneTests.cs", "using Antiphon.Server.Application.Services; class LaneTests { object L = HerdrLane.PolicyOnly; }")))
            .ShouldBeEmpty();
    }

    [Test]
    public void The_allow_list_has_no_duplicate_rows_and_names_only_guarded_names()
    {
        HerdrBoundaryAnalyzer.Allowed.Select(row => row.Path + " | " + row.Name).ShouldBeUnique();
        HerdrBoundaryAnalyzer.Allowed.ShouldAllBe(row => row.Group.Length > 0 && row.Path.StartsWith("server/", StringComparison.Ordinal)
            && !HerdrBoundaryAnalyzer.IsExempt(row.Path)
            && (HerdrBoundaryAnalyzer.HerdrTypes.Contains(row.Name) || HerdrBoundaryAnalyzer.HerdrRunnerClientMembers.Contains(row.Name)
                || row.Name.StartsWith("RunnerCapabilityFeatures.Herdr", StringComparison.Ordinal)));
    }
}
