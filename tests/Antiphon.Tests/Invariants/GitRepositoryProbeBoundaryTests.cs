using Antiphon.Server.Application.Services;
using Antiphon.Tests.Infrastructure;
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
    [Test]
    public void Cached_git_probes_are_confined_to_discovery()
    {
        var violations = FindViolations(ReadServerSources());
        violations.ShouldBeEmpty(string.Join(Environment.NewLine, violations));
    }

    [Test]
    public void Escaped_cached_probe_outside_discovery_is_reported()
    {
        const string path = "Infrastructure/Files/CustodyProbeWitness.cs";
        var sources = ReadServerSources();
        sources.Add((path, """
            using Antiphon.Server.Application.Services;

            namespace Antiphon.Server.Infrastructure.Files;

            internal static class CustodyProbeWitness
            {
                internal static Task<bool> Probe(GitWorkspaceService git, string path, CancellationToken ct) =>
                    git.\u0044iscoverGitRepositoryAsync(path, ct);
            }
            """));

        FindViolations(sources).ShouldHaveSingleItem().ShouldBe(
            path + ":Probe: DiscoverGitRepositoryAsync");
    }

    private static List<(string Path, string Source)> ReadServerSources()
    {
        var server = Path.Combine(DockerStackDocuments.RepoRoot, "server");
        var sources = new List<(string Path, string Source)>();
        foreach (var area in new[] { "Application", "Infrastructure", "Api" })
        foreach (var file in Directory.EnumerateFiles(Path.Combine(server, area), "*.cs", SearchOption.AllDirectories))
        {
            var path = Path.GetRelativePath(server, file).Replace('\\', '/');
            sources.Add((path, File.ReadAllText(file)));
        }

        return sources;
    }

    private static List<string> FindViolations(List<(string Path, string Source)> sources)
    {
        var discovery = GitRepositoryProbeCache.DiscoverySources.ToHashSet(StringComparer.Ordinal);
        var names = new[]
        {
            "GitRepositoryProbeCache", "DiscoverGitRepositoryAsync", "DiscoverGitRootAsync",
            "DiscoverWorkspaceGitInfoAsync", "ScanDelegateWorktreesAsync",
        }.ToHashSet(StringComparer.Ordinal);
        var violations = new List<string>();
        foreach (var (path, source) in sources)
        {
            if (!names.Any(name => source.Contains(name, StringComparison.Ordinal))) continue;

            foreach (var token in CSharpSyntaxTree.ParseText(source).GetRoot().DescendantTokens())
            {
                if (!token.IsKind(SyntaxKind.IdentifierToken) || !names.Contains(token.ValueText)) continue;
                // Files and project setup also have write paths.
                var method = token.Parent?.FirstAncestorOrSelf<MethodDeclarationSyntax>()?.Identifier.ValueText;
                var allowed = discovery.Contains(path) && (path switch
                {
                    "Application/Services/AgentFilesService.cs" => method is "ProbeProgressAsync" or "GetFilesAsync"
                        or "GetCommitsAsync" or "GetTreeAsync" or "PreviewIgnoreAsync" or "GetContentAsync" or "GetDiffAsync",
                    "Application/Services/ProjectSetupService.cs" => method == "GitRepositoryCheckAsync",
                    _ => true,
                });
                if (!allowed) violations.Add($"{path}:{method}: {token.ValueText}");
            }
        }

        return violations;
    }
}
