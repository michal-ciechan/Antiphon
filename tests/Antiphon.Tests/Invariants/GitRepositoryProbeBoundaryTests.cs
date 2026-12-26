using System.Text.RegularExpressions;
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
    private static readonly Lazy<(CSharpCompilation Compilation, List<(string Path, string Source)> Unparsed)> Server = new(() =>
    {
        // The migrations are three quarters of the source, nearly all designer models. FindViolations parses the ones that
        // could name a protected symbol; the others are searched as text.
        var sources = ReadServerSources().ToLookup(path => path.StartsWith("server/Migrations/", StringComparison.Ordinal));
        var migrations = sources[true].ToArray();
        return (CompileServer(CheckoutSnapshot.ParseAll(sources[false])), migrations
            .Zip(CheckoutText.ReadAll(migrations.Select(path => Path.Combine(DockerStackDocuments.RepoRoot, path)))).ToList());
    });

    [Test]
    public void Cached_git_probes_are_confined_to_discovery()
    {
        var (compilation, unparsed) = Server.Value;
        var (violations, seen) = FindViolations(compilation, compilation.SyntaxTrees, unparsed);
        seen.ShouldContain("DiscoverGitRepositoryAsync", "the compilation must bind existing workspace discovery calls");
        seen.ShouldContain(nameof(IWorktreeManager.ScanDelegateWorktreesAsync), "the compilation must bind existing worktree discovery calls");
        violations.ShouldBeEmpty(string.Join(Environment.NewLine, violations));
    }

    [Test]
    public void Escaped_cached_probe_outside_discovery_is_reported()
    {
        const string path = "Infrastructure/Files/CustodyProbeWitness.cs";
        var mutant = Parse("server/" + path, """
            using Antiphon.Server.Application.Services;

            namespace Antiphon.Server.Infrastructure.Files;

            internal static class CustodyProbeWitness
            {
                internal static Task<bool> Probe(GitWorkspaceService git, string path, CancellationToken ct) =>
                    git.\u0044iscoverGitRepositoryAsync(path, ct);
            }
            """);

        // Bind against the real server symbols and inspect the added tree. The checkout case audits the original trees.
        var (violations, _) = FindViolations(Server.Value.Compilation.AddSyntaxTrees(mutant), [mutant], []);
        violations.ShouldHaveSingleItem().ShouldBe(
            path + ":Probe: DiscoverGitRepositoryAsync");
    }

    [Test]
    [Arguments("var hit = git.DiscoverGitRepositoryAsync(path, ct);")]
    [Arguments("var hit = git.\\u0044iscoverGitRepositoryAsync(path, ct);")]
    [Arguments("using Probe = Antiphon.Server.Application.Services.GitWorkspaceService;")]
    public void Migration_text_that_could_name_a_probe_is_parsed(string line) =>
        CouldNameAProbe("// a migration\n" + line + "\n", Words(["DiscoverGitRepositoryAsync"])).ShouldBeTrue(line);

    [Test]
    public void Migration_text_names_a_cache_static_or_nested_type_only_through_the_cache()
    {
        var compilation = Server.Value.Compilation;
        var spelled = Words(SpelledNames(compilation, ProtectedSymbols(compilation), globalStatic: false));
        CouldNameAProbe("b.Property<long>(\"Generation\"); x.Lifetime = 1;", spelled).ShouldBeFalse();
        CouldNameAProbe("var lifetime = GitRepositoryProbeCache.Lifetime;", spelled).ShouldBeTrue();
        CouldNameAProbe("holder.Cache.Record(stamp);", spelled).ShouldBeTrue("an instance member is reached through a value");
        CouldNameAProbe("x.Generation = 1;", Words(SpelledNames(compilation, ProtectedSymbols(compilation), globalStatic: true)))
            .ShouldBeTrue("a global using static can import the nested type into every file");
    }

    [Test]
    public void Cached_probe_in_a_migration_is_reported()
    {
        const string path = "Migrations/20990101000000_ProbeWitness.cs";
        const string source = """
            using Antiphon.Server.Application.Services;

            namespace Antiphon.Server.Migrations;

            internal static class ProbeWitness
            {
                internal static Task<bool> Probe(GitWorkspaceService git, string path, CancellationToken ct) =>
                    git.DiscoverGitRepositoryAsync(path, ct);
            }
            """;
        var (violations, _) = FindViolations(Server.Value.Compilation, [], [("server/" + path, source)]);
        violations.ShouldHaveSingleItem().ShouldBe(path + ":Probe: DiscoverGitRepositoryAsync");
    }

    /// <summary>
    /// False only when no identifier of the source can be one of the names: none is spelled, no Unicode escape can spell
    /// one, and no alias can stand for one.
    /// </summary>
    private static bool CouldNameAProbe(string source, Regex names) =>
        source.Contains("\\u", StringComparison.OrdinalIgnoreCase)
        || Regex.IsMatch(source, @"\busing\s+(?:unsafe\s+)?@?\w+\s*=")
        || names.IsMatch(source);

    /// <summary>
    /// The names of <paramref name="symbols"/> a source must spell to name one of them. A static member or a nested type of
    /// the cache is named only through the cache: qualified, after <c>using static</c>, or by an alias, and the cache's
    /// own name and every alias are spelled. The cache is sealed and not partial, so no other type can name them unqualified.
    /// A <c>global using static</c> elsewhere could import them into every file, so then every name counts. Leaving them out
    /// keeps the designer models that store a <c>Generation</c> column out of the compilation.
    /// </summary>
    private static IEnumerable<string> SpelledNames(CSharpCompilation compilation, IEnumerable<ISymbol> symbols, bool globalStatic)
    {
        var cache = compilation.GetTypeByMetadataName(typeof(GitRepositoryProbeCache).FullName!).ShouldNotBeNull();
        cache.IsSealed.ShouldBeTrue("only a sealed cache keeps its static members and nested types behind its own name");
        cache.DeclaringSyntaxReferences.ShouldHaveSingleItem("a partial cache could name its members from another file");
        return symbols.Where(symbol => globalStatic
                || !SymbolEqualityComparer.Default.Equals(symbol.ContainingType, cache)
                || symbol is not ITypeSymbol && !symbol.IsStatic)
            .Select(symbol => symbol.Name);
    }

    private static Regex Words(IEnumerable<string> names) =>
        new(@"\b(?:" + string.Join('|', names.Select(Regex.Escape)) + @")\b", RegexOptions.CultureInvariant);

    private static SyntaxTree Parse(string path, string source) => CSharpSyntaxTree.ParseText(source, CheckoutSnapshot.Options, path);

    /// <summary>The project's sources, by path from the checkout root.</summary>
    private static List<string> ReadServerSources()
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
        return walked.Concat(linked.ToList())
            .Select(file => Path.GetRelativePath(DockerStackDocuments.RepoRoot, file.File).Replace('\\', '/')).ToList();
    }

    private static (List<string> Violations, HashSet<string> Seen) FindViolations(
        CSharpCompilation compilation, IEnumerable<SyntaxTree> trees, IReadOnlyList<(string Path, string Source)> unparsed)
    {
        using var phase = TestTiming.BeginPhase(TestPhaseKind.OurCode, "git-probe-bind-references");
        var symbols = ProtectedSymbols(compilation);
        var discovery = GitRepositoryProbeCache.DiscoverySources.ToHashSet(StringComparer.Ordinal);
        var names = symbols.Select(symbol => symbol.Name).ToHashSet(StringComparer.Ordinal);
        var roots = trees.AsParallel().AsOrdered().Select(tree => (Tree: tree, Root: tree.GetRoot())).ToArray();

        // Alias declarations may introduce a new spelling for a protected type.
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        var globalStatic = false;
        foreach (var (_, root) in roots)
        foreach (var usingDirective in root.DescendantNodes(node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
            .OfType<UsingDirectiveSyntax>())
        {
            if (usingDirective.Alias is { } alias)
                aliases.Add(alias.Name.Identifier.ValueText);
            globalStatic |= usingDirective.GlobalKeyword != default && usingDirective.StaticKeyword != default;
        }
        names.UnionWith(aliases);

        // Every alias is known now. A skipped source that could use one of the names joins the compilation.
        var spelled = Words(SpelledNames(compilation, symbols, globalStatic).Concat(aliases));
        var added = unparsed.AsParallel().AsOrdered().Where(file => CouldNameAProbe(file.Source, spelled))
            .Select(file => Parse(file.Path, file.Source)).ToArray();
        if (added.Length > 0)
        {
            // Source symbols belong to one compilation.
            compilation = compilation.AddSyntaxTrees(added);
            symbols = ProtectedSymbols(compilation);
        }

        var found = roots.Concat(added.Select(tree => (Tree: tree, Root: tree.GetRoot()))).AsParallel().AsOrdered().SelectMany(file =>
        {
            var (tree, root) = file;
            var hits = new List<(string Symbol, string? Violation)>();
            var candidates = root.DescendantNodes().OfType<SimpleNameSyntax>()
                .Where(name => names.Contains(name.Identifier.ValueText));
            SemanticModel? model = null;
            foreach (var candidate in candidates)
            {
                model ??= compilation.GetSemanticModel(tree);
                var symbol = model.GetSymbolInfo(candidate).Symbol;
                if (symbol is IAliasSymbol alias) symbol = alias.Target;
                if (symbol is null || !symbols.Contains(symbol.OriginalDefinition)) continue;

                var method = candidate.FirstAncestorOrSelf<MethodDeclarationSyntax>()?.Identifier.ValueText;
                var path = Path.GetRelativePath("server", tree.FilePath).Replace('\\', '/');
                hits.Add((symbol.Name, IsDiscoverySite(discovery, path, method) ? null : $"{path}:{method}: {symbol.Name}"));
            }
            return hits;
        }).ToArray();
        return (found.Select(hit => hit.Violation).OfType<string>().ToList(), found.Select(hit => hit.Symbol).ToHashSet(StringComparer.Ordinal));
    }

    private static HashSet<ISymbol> ProtectedSymbols(CSharpCompilation compilation)
    {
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
        return symbols;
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

    private static CSharpCompilation CompileServer(SyntaxTree[] sources)
    {
        using var phase = TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "git-probe-server-compilation");
        var serverAssembly = typeof(GitWorkspaceService).Assembly.Location;
        var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => !path.Equals(serverAssembly, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal);
        // Mirror the implicit imports of the server's Web SDK project.
        var globalUsings = Parse("<implicit global usings>", """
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
            """);
        return CSharpCompilation.Create(typeof(GitWorkspaceService).Assembly.GetName().Name,
            sources.Append(globalUsings),
            paths.Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.ConsoleApplication));
    }
}
