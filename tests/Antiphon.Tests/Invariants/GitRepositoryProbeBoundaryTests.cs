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
        var server = Path.Combine(DockerStackDocuments.RepoRoot, "server");
        var discovery = GitRepositoryProbeCache.DiscoverySources.ToHashSet(StringComparer.Ordinal);
        var names = new[]
        {
            "GitRepositoryProbeCache", "DiscoverGitRepositoryAsync", "DiscoverGitRootAsync",
            "DiscoverWorkspaceGitInfoAsync", "ScanDelegateWorktreesAsync",
        }.ToHashSet(StringComparer.Ordinal);
        var violations = new List<string>();
        foreach (var area in new[] { "Application", "Infrastructure", "Api" })
        foreach (var file in Directory.EnumerateFiles(Path.Combine(server, area), "*.cs", SearchOption.AllDirectories))
        {
            var path = Path.GetRelativePath(server, file).Replace('\\', '/');
            var text = File.ReadAllText(file);
            if (!names.Any(name => text.Contains(name, StringComparison.Ordinal))) continue;

            foreach (var token in CSharpSyntaxTree.ParseText(text).GetRoot().DescendantTokens())
            {
                if (!token.IsKind(SyntaxKind.IdentifierToken) || !names.Contains(token.ValueText)) continue;
                // Files and project setup also have write paths.
                var method = token.Parent?.FirstAncestorOrSelf<MethodDeclarationSyntax>()?.Identifier.ValueText;
                var allowed = discovery.Contains(path) && (path switch
                {
                    "Application/Services/AgentFilesService.cs" => method is "ProbeProgressAsync" or "GetChangesAsync"
                        or "GetCommitsAsync" or "GetCommitDiffAsync" or "PreviewIgnoreAsync" or "GetDirectoryTreeAsync"
                        or "ResolveBaselineForFilesAsync",
                    "Application/Services/AgentTaskService.cs" => method == "ListAreasAsync",
                    "Application/Services/ProjectSetupService.cs" => method == "GitRepositoryCheckAsync",
                    _ => true,
                });
                if (!allowed) violations.Add($"{path}:{method}: {token.ValueText}");
            }
        }
        violations.ShouldBeEmpty(string.Join(Environment.NewLine, violations));
    }
}
