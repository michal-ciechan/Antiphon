using System.Xml.Linq;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class GitRepositoryProbeBoundaryTests
{
    private static readonly Lazy<CSharpCompilation> ServerCompilation = new(() => CompileServer(ReadServerSources()));

    [Test]
    public void Cached_git_probes_are_confined_to_discovery()
    {
        var compilation = ServerCompilation.Value;
        var (violations, seen) = FindViolations(compilation, compilation.SyntaxTrees);
        seen.ShouldContain("DiscoverGitRepositoryAsync", "the compilation must bind existing workspace discovery calls");
        seen.ShouldContain(nameof(IWorktreeManager.ScanDelegateWorktreesAsync), "the compilation must bind existing worktree discovery calls");
        violations.ShouldBeEmpty(string.Join(Environment.NewLine, violations));
    }

    [Test]
    public void Escaped_cached_probe_outside_discovery_is_reported()
    {
        const string path = "Infrastructure/Files/CustodyProbeWitness.cs";
        var mutant = CSharpSyntaxTree.ParseText("""
            using Antiphon.Server.Application.Services;

            namespace Antiphon.Server.Infrastructure.Files;

            internal static class CustodyProbeWitness
            {
                internal static Task<bool> Probe(GitWorkspaceService git, string path, CancellationToken ct) =>
                    git.\u0044iscoverGitRepositoryAsync(path, ct);
            }
            """, path: path);

        // Bind against the real server symbols and inspect the added tree. The checkout case audits the original trees.
        var (violations, _) = FindViolations(ServerCompilation.Value.AddSyntaxTrees(mutant), [mutant]);
        violations.ShouldHaveSingleItem().ShouldBe(
            path + ":Probe: DiscoverGitRepositoryAsync");
    }

    private static List<(string Path, string Source)> ReadServerSources()
    {
        using var phase = TestTiming.BeginPhase(TestPhaseKind.Filesystem, "git-probe-server-sources");
        var server = Path.Combine(DockerStackDocuments.RepoRoot, "server");
        var files = Directory.EnumerateFiles(server, "*.cs", SearchOption.AllDirectories)
            .Select(file => (Path: Path.GetRelativePath(server, file).Replace('\\', '/'), File: file))
            .Where(file => !file.Path.Split('/').Any(part =>
                part is "bin" or "obj" || part.StartsWith("bin-", StringComparison.Ordinal) || part.StartsWith('.')));

        // An Include is a `;`-separated item list (CARD-1729 P7 re-includes LocalGitCodeHost.cs;ReviewIntakeGit.cs after
        // removing Infrastructure\Git\**). Each entry is one file; an entry under server/ is already walked, so it is read once.
        var walked = files.ToList();
        var seen = walked.Select(file => Path.GetFullPath(file.File)).ToHashSet(StringComparer.Ordinal);
        var project = XDocument.Load(Path.Combine(server, "Antiphon.Server.csproj"));
        var linked = project.Descendants("Compile").Select(item => item.Attribute("Include"))
            .OfType<XAttribute>()
            .SelectMany(include => include.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(entry => Path.GetFullPath(Path.Combine(server, entry.Replace('\\', Path.DirectorySeparatorChar))))
            .Where(seen.Add)
            .Select(file => (Path: Path.GetRelativePath(server, file).Replace('\\', '/'), File: file));
        return walked.Concat(linked.ToList()).Select(file => (file.Path, File.ReadAllText(file.File))).ToList();
    }

    private static (List<string> Violations, HashSet<string> Seen) FindViolations(
        CSharpCompilation compilation, IEnumerable<SyntaxTree> trees)
    {
        using var phase = TestTiming.BeginPhase(TestPhaseKind.OurCode, "git-probe-bind-references");
        var cache = compilation.GetTypeByMetadataName(typeof(GitRepositoryProbeCache).FullName!).ShouldNotBeNull();
        var workspace = compilation.GetTypeByMetadataName(typeof(GitWorkspaceService).FullName!).ShouldNotBeNull();
        var workspaceContract = compilation.GetTypeByMetadataName(typeof(IGitWorkspace).FullName!).ShouldNotBeNull();
        var worktree = compilation.GetTypeByMetadataName(typeof(WorktreeManager).FullName!).ShouldNotBeNull();
        var worktreeContract = compilation.GetTypeByMetadataName(typeof(IWorktreeManager).FullName!).ShouldNotBeNull();
        var symbols = new HashSet<ISymbol>(SymbolEqualityComparer.Default) { cache };
        string[] workspaceEntries =
        [
            "DiscoverGitRepositoryAsync", "DiscoverGitRootAsync", "DiscoverWorkspaceGitInfoAsync", "ProbeDiscoveryAsync",
        ];
        foreach (var entry in workspaceEntries)
        {
            var overloads = workspace.GetMembers(entry);
            overloads.ShouldNotBeEmpty(entry);
            symbols.UnionWith(overloads);
            symbols.UnionWith(workspaceContract.GetMembers(entry));
        }
        symbols.UnionWith(cache.GetMembers().Where(member => member.CanBeReferencedByName));
        var scan = worktreeContract.GetMembers(nameof(IWorktreeManager.ScanDelegateWorktreesAsync)).Single();
        symbols.Add(scan);
        symbols.Add(worktree.FindImplementationForInterfaceMember(scan).ShouldNotBeNull());

        var discovery = GitRepositoryProbeCache.DiscoverySources.ToHashSet(StringComparer.Ordinal);
        var names = symbols.Select(symbol => symbol.Name).ToHashSet(StringComparer.Ordinal);
        var violations = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var roots = trees.Select(tree => (Tree: tree, Root: tree.GetRoot())).ToArray();

        // Alias declarations may introduce a new spelling for a protected type.
        foreach (var (_, root) in roots)
        foreach (var usingDirective in root.DescendantNodes(node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
            .OfType<UsingDirectiveSyntax>())
        {
            if (usingDirective.Alias is { } alias)
                names.Add(alias.Name.Identifier.ValueText);
        }

        foreach (var (tree, root) in roots)
        {
            var candidates = root.DescendantNodes().OfType<SimpleNameSyntax>()
                .Where(name => names.Contains(name.Identifier.ValueText));
            SemanticModel? model = null;
            foreach (var candidate in candidates)
            {
                model ??= compilation.GetSemanticModel(tree);
                var symbol = model.GetSymbolInfo(candidate).Symbol;
                if (symbol is IAliasSymbol alias) symbol = alias.Target;
                if (symbol is null || !symbols.Contains(symbol.OriginalDefinition)) continue;

                seen.Add(symbol.Name);
                var method = candidate.FirstAncestorOrSelf<MethodDeclarationSyntax>()?.Identifier.ValueText;
                if (!IsDiscoverySite(discovery, tree.FilePath, method))
                    violations.Add($"{tree.FilePath}:{method}: {symbol.Name}");
            }
        }
        return (violations, seen);
    }

    private static bool IsDiscoverySite(HashSet<string> discovery, string path, string? method) =>
        discovery.Contains(path) && (path switch
        {
            "Application/Services/AgentFilesService.cs" => method is "ProbeProgressAsync" or "GetFilesAsync"
                or "GetCommitsAsync" or "GetTreeAsync" or "PreviewIgnoreAsync" or "GetContentAsync" or "GetDiffAsync",
            "Application/Services/DelegateCheckProbe.cs" => method == "GatherGitAsync",
            "Application/Services/ProjectSetupService.cs" => method == "GitRepositoryCheckAsync",
            "Application/Services/WorkspaceInfoService.cs" => method == "ComputeWorkspaceAsync",
            "Application/Services/WorktreeHealthService.cs" => method == "SweepAsync",
            "Infrastructure/ExternalChanges/ChangeDetectionService.cs" => method is null
                or "DetectExternalChangesForWorkflowAsync" or "RunGitCommandAsync",
            "Infrastructure/Git/OrchestratorWorkspaceFactGatherer.cs" => method is null or "GetGitToplevelAsync",
            _ => true,
        });

    private static CSharpCompilation CompileServer(List<(string Path, string Source)> sources)
    {
        using var phase = TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "git-probe-server-compilation");
        var serverAssembly = typeof(GitWorkspaceService).Assembly.Location;
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => !path.Equals(serverAssembly, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal);
        // Mirror the implicit imports of the server's Web SDK project.
        var globalUsings = CSharpSyntaxTree.ParseText("""
            global using System;
            global using System.Collections.Generic;
            global using System.IO;
            global using System.Linq;
            global using System.Net.Http;
            global using System.Net.Http.Json;
            global using System.Threading;
            global using System.Threading.Tasks;
            global using Microsoft.AspNetCore.Builder;
            global using Microsoft.AspNetCore.Hosting;
            global using Microsoft.AspNetCore.Http;
            global using Microsoft.AspNetCore.Routing;
            global using Microsoft.Extensions.Configuration;
            global using Microsoft.Extensions.DependencyInjection;
            global using Microsoft.Extensions.Hosting;
            global using Microsoft.Extensions.Logging;
            """, path: "<implicit global usings>");
        return CSharpCompilation.Create(typeof(GitWorkspaceService).Assembly.GetName().Name,
            sources.Select(file => CSharpSyntaxTree.ParseText(file.Source, path: file.Path)).Append(globalUsings),
            paths.Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.ConsoleApplication));
    }
}
