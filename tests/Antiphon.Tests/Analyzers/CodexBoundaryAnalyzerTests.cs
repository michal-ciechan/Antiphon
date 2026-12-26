using System.Collections.Immutable;
using Antiphon.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Analyzers;

/// <summary>
/// ANT1009-ANT1011 (<see cref="CodexBoundaryAnalyzer"/>, docs/agent-kinds.md "Codex boundary") on small compilations with stub
/// Codex types. Ported from the scan vectors of CodexBoundaryGuardTests.
/// </summary>
[Category("Unit")]
public sealed class CodexBoundaryAnalyzerTests
{
    private const string Domain = """
        namespace Antiphon.Server.Domain.Enums
        {
            public enum AgentKind { ClaudeCode, Codex, Grok }
        }

        namespace Antiphon.Server.Domain
        {
            public sealed class Session { public Enums.AgentKind Kind { get; init; } }
        }
        """;

    private const string Codex = """
        namespace Antiphon.Server.Application.Core;

        public static class CodexLaunchArgs { public const string ConfigFlag = "-c"; }
        public static class CodexPointerComposerEvidence { public static bool IsComplete() => true; }
        public sealed class CodexSubmitOptions { }
        public sealed class CodexAdapter { }
        """;

    private static readonly MetadataReference[] Framework = [MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        MetadataReference.CreateFromFile(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll"))];

    private static async Task<string[]> Reported(string assembly, IEnumerable<(string Path, string Source)> files, params MetadataReference[] references)
    {
        var trees = files.Select(file => CSharpSyntaxTree.ParseText(file.Source, new CSharpParseOptions(LanguageVersion.Preview), @"C:\repo\" + file.Path));
        var compilation = CSharpCompilation.Create(assembly, trees, Framework.Concat(references), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty("the fixture compiles");
        var diagnostics = await compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new CodexBoundaryAnalyzer()))
            .GetAnalyzerDiagnosticsAsync();
        diagnostics.ShouldAllBe(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return diagnostics.OrderBy(diagnostic => diagnostic.Location.SourceTree?.FilePath, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Location.SourceSpan.Start)
            .Select(diagnostic => diagnostic.Id + " " + diagnostic.GetMessage()).ToArray();
    }

    private static Task<string[]> InServer(params (string Path, string Source)[] files) => Reported("Antiphon.Server",
        [("server/Domain/Enums/AgentKind.cs", Domain), ("server/Application/Core/CodexTypes.cs", Codex), .. files]);

    private static string Short(string message) => message.Split(':')[0];

    [Test]
    public async Task A_direct_reference_is_reported_and_codex_files_comments_strings_and_composition_are_not()
    {
        const string Usings = "using Antiphon.Server.Application.Core; using Antiphon.Server.Domain.Enums; ";
        (await InServer(
            ("server/Application/Services/Widget.cs", Usings + """
                class Widget { string a = CodexLaunchArgs.ConfigFlag; /* CodexSubmitOptions */ string s = "CodexAdapter"; AgentKind k = AgentKind.Codex; }
                """),
            ("server/Application/Services/Documented.cs", "/// <summary>CodexAdapter in prose.</summary>\nclass Documented { } // RunnerCodexAdapter"),
            ("server/Application/Services/CodexSomething.cs", Usings + "class CodexSomething { CodexSubmitOptions? m; }"),
            ("server/Infrastructure/Agents/SessionRunner/RunnerCodexAdapter.cs", Usings + "class RunnerCodexAdapter { CodexSubmitOptions? o; }"),
            ("server/Application/Services/SessionMessageQueueService.CodexPointers.cs", Usings + "partial class Q { bool b = CodexPointerComposerEvidence.IsComplete(); }"),
            ("server/Composition/AntiphonComposition.cs", Usings + "class C { CodexAdapter? a; }"),
            ("server/Application/Interfaces/IAgentKindIntegration.cs", Usings + "interface I { CodexAdapter? Adapter { get; } }"),
            ("server/Infrastructure/Agents/SessionRunner/PhoneHomeRunnerClient.cs", Usings + "class P { CodexAdapter? o; }")))
            .Select(Short).ShouldBe([
                "ANT1009 CodexPointerComposerEvidence in server/Application/Services/SessionMessageQueueService.CodexPointers.cs",
                "ANT1009 CodexLaunchArgs in server/Application/Services/Widget.cs",
            ]);
    }

    [Test]
    public async Task Branches_are_reported_by_member_and_codex_as_data_is_not()
    {
        (await InServer(
            ("server/Application/Services/Branches.cs", """
                using Antiphon.Server.Domain;
                using Antiphon.Server.Domain.Enums;
                using static Antiphon.Server.Domain.Enums.AgentKind;
                class Branches
                {
                    AgentKind[] kinds = [AgentKind.ClaudeCode, AgentKind.Codex];
                    bool Equal(AgentKind k) => k == AgentKind.Codex;
                    bool NotEqual(AgentKind k) => AgentKind.Codex != k;
                    bool Is(AgentKind k) => k is AgentKind.Codex or AgentKind.Grok;
                    bool IsNot(AgentKind k) => k is not (AgentKind.ClaudeCode or AgentKind.Codex);
                    bool IsSimple(AgentKind? k) => k is AgentKind.Codex;
                    bool IsNotSimple(AgentKind? k) => k is not AgentKind.Codex;
                    bool Guarded(AgentKind k, bool b) { switch (k) { case AgentKind.Codex when b: return true; default: return false; } }
                    string Arm(AgentKind k) => k switch { AgentKind.Codex => "c", _ => "" };
                    bool Property(Session s) => s is { Kind: Antiphon.Server.Domain.Enums.AgentKind.Codex };
                    string Case(AgentKind k) { switch (k) { case AgentKind.Codex: return "c"; default: return ""; } }
                    bool Static(AgentKind k) => k == Codex;
                    void Data() { Use(AgentKind.Codex); var x = AgentKind.Codex; string s = "k == AgentKind.Codex"; }
                    void Use(AgentKind k) { }
                    // if (k == AgentKind.Codex)
                }
                """),
            ("server/Application/Services/CodexBranches.cs", "using Antiphon.Server.Domain.Enums; class C { bool B(AgentKind k) => k == AgentKind.Codex; }"),
            ("server/Application/Core/AgentKindIntegrations.cs", "using Antiphon.Server.Domain.Enums; class R { bool B(AgentKind k) => k == AgentKind.Codex; }"),
            ("server/Application/Core/ProviderContractCatalog.cs", "using Antiphon.Server.Domain.Enums; class P { int F(AgentKind k) => k switch { AgentKind.Codex => 1, _ => 0 }; }")))
            .Select(message => message.Split(" (")[1].Split(')')[0]).ShouldBe([
                "AgentKind.Codex@Equal", "AgentKind.Codex@NotEqual", "AgentKind.Codex@Is", "AgentKind.Codex@IsNot",
                "AgentKind.Codex@IsSimple", "AgentKind.Codex@IsNotSimple", "AgentKind.Codex@Guarded", "AgentKind.Codex@Arm",
                "AgentKind.Codex@Property", "AgentKind.Codex@Case", "AgentKind.Codex@Static",
            ]);
    }

    [Test]
    public async Task An_allow_listed_branch_passes_and_a_stale_row_is_reported()
    {
        (await InServer(
            ("server/Application/Settings/OrchestratorSettingsValidator.cs",
                "using Antiphon.Server.Domain.Enums; class V { bool Validate(AgentKind k) => k == AgentKind.Codex; }"),
            ("server/Application/Services/GitHubReviewWorker.cs",
                "using Antiphon.Server.Domain.Enums; class W { bool Resolve(AgentKind k) => k == AgentKind.ClaudeCode; }")))
            .ShouldBe(["ANT1010 server/Application/Services/GitHubReviewWorker.cs no longer holds AgentKind.Codex@Resolve; delete its row from CodexBoundaryAnalyzer.Allowed"]);
    }

    [Test]
    public async Task Core_and_runners_compile_no_codex_file_and_reference_no_codex_project()
    {
        var codexProject = CSharpCompilation.Create("Antiphon.Server.Codex", [CSharpSyntaxTree.ParseText("public sealed class CodexThing { }")],
            Framework, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).ToMetadataReference();
        (await Reported("Antiphon.Server.Core",
            [("server/Domain/Enums/AgentKind.cs", Domain), ("server/Application/Core/CodexLaunchArgs.cs", "public static class Stray { }")],
            codexProject)).ShouldBe([
            "ANT1011 Antiphon.Server.Core references Antiphon.Server.Codex; Codex integration code belongs in src/Antiphon.Server.Codex",
            "ANT1011 server/Application/Core/CodexLaunchArgs.cs compiles in Antiphon.Server.Core; Codex integration code belongs in src/Antiphon.Server.Codex",
        ]);
        (await Reported("Antiphon.Server", [("server/Domain/Enums/AgentKind.cs", Domain), ("server/Application/Core/CodexLaunchArgs.cs", "public static class Linked { }")]))
            .ShouldBeEmpty("Antiphon.Server.Codex and the server may compile Codex files");
    }

    [Test]
    public async Task A_test_project_is_not_checked()
    {
        (await Reported("Antiphon.Agents.Codex.Tests", [("server/Domain/Enums/AgentKind.cs", Domain), ("server/Application/Core/CodexTypes.cs", Codex),
            ("tests/Antiphon.Agents.Codex.Tests/LaunchTests.cs", "using Antiphon.Server.Application.Core; class LaunchTests { string F = CodexLaunchArgs.ConfigFlag; }")]))
            .ShouldBeEmpty();
    }

    [Test]
    public void The_allow_list_rows_are_unique_grouped_and_name_a_codex_type_or_branch()
    {
        CodexBoundaryAnalyzer.Allowed.Select(row => row.Path + " | " + row.Name).ShouldBeUnique();
        CodexBoundaryAnalyzer.Allowed.Where(row => !(CodexBoundaryAnalyzer.Groups.Contains(row.Group.Split(' ', 2)[0])
                && row.Group.Contains(' ') && !CodexBoundaryAnalyzer.IsExempt(row.Path)
                && (CodexBoundaryAnalyzer.CodexTypes.Contains(row.Name)
                    || row.Name.StartsWith(CodexBoundaryAnalyzer.BranchName + "@", StringComparison.Ordinal) && row.Name.Length > CodexBoundaryAnalyzer.BranchName.Length + 1)))
            .Select(row => row.Path + " | " + row.Name).ShouldBeEmpty("a row needs a known group with its reason, a non-exempt path and a Codex type or branch");
    }
}
