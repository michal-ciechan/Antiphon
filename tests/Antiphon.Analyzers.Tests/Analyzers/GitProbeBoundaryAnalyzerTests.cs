using System.Collections.Immutable;
using Antiphon.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Analyzers;

/// <summary>
/// ANT1001/ANT1002 (<see cref="GitProbeBoundaryAnalyzer"/>) on small compilations: stub types under the real metadata
/// names, at their real paths under server/. The analysed projects' builds run the analyzer on the checkout.
/// </summary>
[Category("Unit")]
public sealed class GitProbeBoundaryAnalyzerTests
{
    // Mixed separators on purpose: the analyzer reports and matches paths with forward slashes.
    private const string Root = @"C:\repo\";

    private static readonly (string Path, string Source)[] Boundary =
    [
        ("server/Application/Services/GitRepositoryProbeCache.cs", """
            namespace Antiphon.Server.Application.Services;

            internal sealed class GitRepositoryProbeCache
            {
                internal static readonly System.TimeSpan Lifetime = System.TimeSpan.FromSeconds(5);
                internal sealed class Generation { }
                internal void Record() { }
            }
            """),
        ("server/Application/Interfaces/IGitWorkspace.cs", """
            using System.Threading;
            using System.Threading.Tasks;

            namespace Antiphon.Server.Application.Interfaces;

            public interface IGitWorkspace
            {
                Task<bool> DiscoverGitRepositoryAsync(string path, CancellationToken ct);
            }
            """),
        ("server/Application/Services/GitWorkspaceService.Discovery.cs", """
            using System.Threading;
            using System.Threading.Tasks;
            using Antiphon.Server.Application.Interfaces;

            namespace Antiphon.Server.Application.Services;

            public sealed class GitWorkspaceService : IGitWorkspace
            {
                public Task<bool> DiscoverGitRepositoryAsync(string path, CancellationToken ct) => Task.FromResult(true);
                public Task<string> DiscoverGitRootAsync(string path, CancellationToken ct) => Task.FromResult(path);
                public Task<string> DiscoverWorkspaceGitInfoAsync(string path, CancellationToken ct) => Task.FromResult(path);
                public Task<bool> ProbeDiscoveryAsync(string path, CancellationToken ct) => Task.FromResult(true);
            }
            """),
        ("server/Application/Interfaces/IWorktreeManager.cs", """
            using System.Threading;
            using System.Threading.Tasks;

            namespace Antiphon.Server.Application.Interfaces;

            public interface IWorktreeManager
            {
                Task<int> ScanDelegateWorktreesAsync(CancellationToken ct);
            }
            """),
        ("server/Infrastructure/Git/WorktreeManager.Discovery.cs", """
            using System.Threading;
            using System.Threading.Tasks;
            using Antiphon.Server.Application.Interfaces;

            namespace Antiphon.Server.Infrastructure.Git;

            public sealed class WorktreeManager : IWorktreeManager
            {
                public Task<int> ScanDelegateWorktreesAsync(CancellationToken ct) => Task.FromResult(0);
            }
            """),
    ];

    private static readonly MetadataReference[] Framework = [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)];

    private static CSharpCompilation Compile(string assembly, IEnumerable<(string Path, string Source)> files, params MetadataReference[] references)
    {
        var trees = files.Select(file => CSharpSyntaxTree.ParseText(file.Source, new CSharpParseOptions(LanguageVersion.Preview), Root + file.Path));
        var compilation = CSharpCompilation.Create(assembly, trees, Framework.Concat(references),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ShouldBeEmpty("the fixture compiles");
        return compilation;
    }

    private static async Task<Diagnostic[]> Analyze(CSharpCompilation compilation)
    {
        var diagnostics = await compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new GitProbeBoundaryAnalyzer()))
            .GetAnalyzerDiagnosticsAsync();
        return diagnostics.OrderBy(diagnostic => diagnostic.Location.SourceTree?.FilePath, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Location.SourceSpan.Start).ToArray();
    }

    /// <summary>The boundary and the given files in the anchor assembly, Antiphon.Server.Git.</summary>
    private static Task<Diagnostic[]> Analyze(params (string Path, string Source)[] files) =>
        Analyze(Compile(GitProbeBoundaryAnalyzer.AnchorAssembly, Boundary.Concat(files)));

    private static string Messages(IEnumerable<Diagnostic> diagnostics) =>
        string.Join(Environment.NewLine, diagnostics.Select(diagnostic => diagnostic.Id + " " + diagnostic.GetMessage()));

    [Test]
    public async Task The_boundary_compiles_clean()
    {
        (await Analyze()).ShouldBeEmpty();
    }

    [Test]
    public async Task An_escaped_discovery_call_outside_a_discovery_site_is_reported()
    {
        var diagnostics = await Analyze(("server/Infrastructure/Files/CustodyProbeWitness.cs", """
            using System.Threading;
            using System.Threading.Tasks;
            using Antiphon.Server.Application.Services;

            namespace Antiphon.Server.Infrastructure.Files;

            internal static class CustodyProbeWitness
            {
                internal static Task<bool> Probe(GitWorkspaceService git, string path, CancellationToken ct) =>
                    git.\u0044iscoverGitRepositoryAsync(path, ct);
            }
            """));

        var diagnostic = diagnostics.ShouldHaveSingleItem(Messages(diagnostics));
        diagnostic.Id.ShouldBe(GitProbeBoundaryAnalyzer.ProbeOutsideDiscoveryId);
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.GetMessage().ShouldBe(
            "DiscoverGitRepositoryAsync is named in server/Infrastructure/Files/CustodyProbeWitness.cs:Probe, which is not a git discovery site");
    }

    [Test]
    public async Task A_test_project_is_not_checked()
    {
        // The analyzer assembly is wired into test projects too (ANT1004), and they see the server's types.
        var diagnostics = await Analyze(Compile("Antiphon.Server.Git.Tests", [("tests/Antiphon.Server.Git.Tests/ProbeTests.cs", """
            using System.Threading;
            using System.Threading.Tasks;
            using Antiphon.Server.Application.Services;

            namespace Antiphon.Server.Git.Tests;

            internal static class ProbeTests
            {
                internal static Task<bool> Probe(GitWorkspaceService git, string path, CancellationToken ct) =>
                    git.DiscoverGitRepositoryAsync(path, ct);
            }
            """)], Compile(GitProbeBoundaryAnalyzer.AnchorAssembly, Boundary).ToMetadataReference()));
        diagnostics.ShouldBeEmpty(Messages(diagnostics));
    }

    [Test]
    public async Task A_generated_migration_naming_a_probe_is_reported()
    {
        var diagnostics = await Analyze(("server/Migrations/20990101000000_ProbeWitness.cs", """
            // <auto-generated />
            using System.Threading;
            using System.Threading.Tasks;
            using Antiphon.Server.Application.Interfaces;

            namespace Antiphon.Server.Migrations;

            internal static class ProbeWitness
            {
                internal static Task<bool> Probe(IGitWorkspace git, string path, CancellationToken ct) =>
                    git.DiscoverGitRepositoryAsync(path, ct);
            }
            """));

        diagnostics.ShouldHaveSingleItem(Messages(diagnostics)).GetMessage()
            .ShouldBe("DiscoverGitRepositoryAsync is named in server/Migrations/20990101000000_ProbeWitness.cs:Probe, which is not a git discovery site");
    }

    [Test]
    public async Task A_discovery_site_names_the_probes_only_in_its_listed_methods()
    {
        var diagnostics = await Analyze(("server/Application/Services/AgentFilesService.cs", """
            using System.Threading;
            using System.Threading.Tasks;
            using Antiphon.Server.Application.Interfaces;

            namespace Antiphon.Server.Application.Services;

            internal sealed class AgentFilesService(IGitWorkspace git, IWorktreeManager worktrees)
            {
                internal Task<bool> GetFilesAsync(string path, CancellationToken ct) => git.DiscoverGitRepositoryAsync(path, ct);
                internal Task<int> RefreshAsync(CancellationToken ct) => worktrees.ScanDelegateWorktreesAsync(ct);
            }
            """));

        diagnostics.ShouldHaveSingleItem(Messages(diagnostics)).GetMessage()
            .ShouldBe("ScanDelegateWorktreesAsync is named in server/Application/Services/AgentFilesService.cs:RefreshAsync, which is not a git discovery site");
    }

    [Test]
    public async Task Code_outside_a_method_is_a_discovery_site_only_where_listed()
    {
        const string body = """
            namespace Antiphon.Server.{0};

            internal sealed class Holder
            {{
                private readonly System.TimeSpan lifetime = Antiphon.Server.Application.Services.GitRepositoryProbeCache.Lifetime;
            }}
            """;

        (await Analyze(("server/Infrastructure/ExternalChanges/ChangeDetectionService.cs", string.Format(body, "Infrastructure.ExternalChanges"))))
            .ShouldBeEmpty("ChangeDetectionService may name the cache outside a method");
        var diagnostics = await Analyze(("server/Application/Services/AgentFilesService.cs", string.Format(body, "Application.Services")));
        diagnostics.Select(diagnostic => diagnostic.GetMessage()).ShouldBe(
        [
            "GitRepositoryProbeCache is named in server/Application/Services/AgentFilesService.cs:(no method), which is not a git discovery site",
            "Lifetime is named in server/Application/Services/AgentFilesService.cs:(no method), which is not a git discovery site",
        ]);
    }

    [Test]
    public async Task A_global_alias_or_using_static_is_followed_into_other_files()
    {
        var files = Boundary.Select(file => file.Path.EndsWith("/GitRepositoryProbeCache.cs", StringComparison.Ordinal)
            ? (file.Path, "global using Probe = Antiphon.Server.Application.Services.GitRepositoryProbeCache;\n"
                + "global using static Antiphon.Server.Application.Services.GitRepositoryProbeCache;\n" + file.Source)
            : file).Append(("server/Infrastructure/Files/Holder.cs", """
            namespace Antiphon.Server.Infrastructure.Files;

            internal static class Holder
            {
                internal static System.TimeSpan Aliased() => Probe.Lifetime;
                internal static object Imported() => new Generation();
            }
            """));

        var diagnostics = await Analyze(Compile(GitProbeBoundaryAnalyzer.AnchorAssembly, files));
        // The alias Probe binds to the cache type, so the cache is what is named.
        diagnostics.Select(diagnostic => diagnostic.GetMessage().Split(' ')[0])
            .ShouldBe(["GitRepositoryProbeCache", "Lifetime", "Generation"], Messages(diagnostics));
        diagnostics.ShouldAllBe(diagnostic => diagnostic.Id == GitProbeBoundaryAnalyzer.ProbeOutsideDiscoveryId);
    }

    [Test]
    public async Task A_project_that_references_the_boundary_checks_its_own_files()
    {
        // The server and the other split projects see the boundary as a compiled reference.
        var boundary = Compile(GitProbeBoundaryAnalyzer.AnchorAssembly, Boundary);
        using var image = new MemoryStream();
        boundary.Emit(image).Success.ShouldBeTrue();
        var consumer = Compile("Antiphon.Server", [
            ("server/Application/Services/WorkspaceInfoService.cs", """
                using System.Threading;
                using System.Threading.Tasks;
                using Antiphon.Server.Application.Interfaces;

                namespace Antiphon.Server.Application.Services;

                internal sealed class WorkspaceInfoService(IGitWorkspace git)
                {
                    internal Task<bool> ComputeWorkspaceAsync(string path, CancellationToken ct) => git.DiscoverGitRepositoryAsync(path, ct);
                }
                """),
            ("server/Application/Services/Elsewhere.cs", """
                using System.Threading;
                using System.Threading.Tasks;
                using Antiphon.Server.Application.Services;

                namespace Antiphon.Server.Application.Services;

                internal sealed class Elsewhere(GitWorkspaceService git)
                {
                    internal Task<string> RootAsync(string path, CancellationToken ct) => git.DiscoverGitRootAsync(path, ct);
                }
                """),
        ], MetadataReference.CreateFromImage(image.ToArray()));

        var diagnostics = await Analyze(consumer);
        diagnostics.ShouldHaveSingleItem(Messages(diagnostics)).GetMessage()
            .ShouldBe("DiscoverGitRootAsync is named in server/Application/Services/Elsewhere.cs:RootAsync, which is not a git discovery site");
    }

    [Test]
    public async Task A_missing_boundary_type_is_an_error_only_in_the_anchor_assembly()
    {
        var withoutWorktrees = Boundary.Where(file => !file.Path.StartsWith("server/Infrastructure/Git/", StringComparison.Ordinal)).ToArray();

        var diagnostics = await Analyze(Compile(GitProbeBoundaryAnalyzer.AnchorAssembly, withoutWorktrees));
        var diagnostic = diagnostics.ShouldHaveSingleItem(Messages(diagnostics));
        diagnostic.Id.ShouldBe(GitProbeBoundaryAnalyzer.BoundaryTypeMissingId);
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.GetMessage().ShouldContain("Antiphon.Server.Infrastructure.Git.WorktreeManager");

        (await Analyze(Compile("Antiphon.Server.Core", withoutWorktrees))).ShouldBeEmpty("another project may see part of the boundary");
    }

    [Test]
    public async Task A_project_that_sees_no_boundary_type_reports_nothing()
    {
        var unrelated = Compile("Antiphon.Server.Herdr", [("server/Application/Services/HerdrLane.cs", """
            namespace Antiphon.Server.Application.Services;

            internal static class HerdrLane
            {
                internal static string DiscoverGitRepositoryAsync() => "a method of the same name elsewhere";
            }
            """)]);

        (await Analyze(unrelated)).ShouldBeEmpty();
    }
}
