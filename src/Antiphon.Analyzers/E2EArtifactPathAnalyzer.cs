using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Antiphon.Analyzers;

/// <summary>
/// E2E output (screenshots, traces, reports) belongs in the ignored TestOutput tree, not the checkout's docs/. ANT1031
/// reports, in a tests/Antiphon.E2E source, a writer (<c>ScreenshotAsync</c>, <c>Directory.CreateDirectory</c>,
/// <c>File.WriteAll*</c>) whose first argument is a path under the repository's docs/: a <c>Path.Combine</c>/<c>Join</c>
/// of the repository root (FindRepoRoot, FindRepositoryRoot, RepositoryRoot) whose first literal segment is docs. Locals,
/// fields and assignments carry a path's kind, and a wrapper (an options object, a nested call) carries its argument's,
/// so splitting the path across lines or variables does not hide it. A child of the root such as .antiphon/acceptance is
/// not the root, so its own docs folder is not the checkout's. Comments and strings are not code. Moved unchanged from
/// E2EArtifactPathGuardTests.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class E2EArtifactPathAnalyzer : DiagnosticAnalyzer
{
    public const string DocsWriteId = "ANT1031";
    private const string E2EProject = "tests/Antiphon.E2E/";

    private static readonly DiagnosticDescriptor DocsWrite = new(
        DocsWriteId,
        "E2E output written under docs/",
        "{0} writes under the repository's docs/; E2E output belongs in the ignored TestOutput tree (PlaywrightFixture.ScreenshotRoot)",
        "Antiphon.Tests",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(DocsWrite);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxTreeAction(tree =>
        {
            var path = RepositoryPath.UnderTests(tree.Tree.FilePath);
            if (path is null || !path.StartsWith(E2EProject, StringComparison.Ordinal)) return;
            foreach (var write in FindDocsWrites(tree.Tree.GetRoot(tree.CancellationToken)))
                tree.ReportDiagnostic(Diagnostic.Create(DocsWrite, write.GetLocation(), path));
        });
    }

    private enum PathKind { Other, Repository, Docs }

    /// <summary>The writer calls in <paramref name="root"/> whose first argument is a path under the repository's docs/.</summary>
    public static IReadOnlyList<InvocationExpressionSyntax> FindDocsWrites(SyntaxNode root)
    {
        var paths = new Dictionary<(int Scope, string Name), PathKind>();
        (int Scope, string Name) Key(SyntaxNode node, string name) =>
            (node.Ancestors().OfType<BaseMethodDeclarationSyntax>().FirstOrDefault()?.SpanStart ?? -1, name);
        PathKind Known((int Scope, string Name) key) => paths.TryGetValue(key, out var kind) ? kind : PathKind.Other;

        PathKind Kind(SyntaxNode node)
        {
            if (node is IdentifierNameSyntax identifier)
            {
                var own = Known(Key(node, identifier.Identifier.ValueText));
                return paths.ContainsKey(Key(node, identifier.Identifier.ValueText)) ? own : Known((-1, identifier.Identifier.ValueText));
            }

            if (node is InvocationExpressionSyntax call)
            {
                var name = call.Expression.ToString().Split('.').Last();
                if (name is "FindRepoRoot" or "FindRepositoryRoot" or "RepositoryRoot")
                    return PathKind.Repository;
                if (name is "Combine" or "Join")
                {
                    var args = call.ArgumentList.Arguments;
                    if (args.Count > 1 && Kind(args[0].Expression) == PathKind.Repository)
                    {
                        var firstSegment = args.Skip(1).Select(argument => argument.Expression).OfType<LiteralExpressionSyntax>()
                            .SelectMany(literal => literal.Token.ValueText.Replace('\\', '/').Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
                            .FirstOrDefault();
                        if (firstSegment is not null)
                            return firstSegment.Equals("docs", StringComparison.OrdinalIgnoreCase) ? PathKind.Docs : PathKind.Other;
                    }
                }
            }

            var children = node.ChildNodes().Select(Kind).ToArray();
            if (children.Contains(PathKind.Docs)) return PathKind.Docs;
            return children.Contains(PathKind.Repository) ? PathKind.Repository : PathKind.Other;
        }

        bool Raise((int Scope, string Name) key, PathKind kind)
        {
            if ((int)kind <= (int)Known(key)) return false;
            paths[key] = kind;
            return true;
        }

        bool changed;
        do
        {
            changed = false;
            foreach (var variable in root.DescendantNodes().OfType<VariableDeclaratorSyntax>())
            {
                if (variable.Initializer is null) continue;
                changed |= Raise(Key(variable, variable.Identifier.ValueText), Kind(variable.Initializer.Value));
            }

            foreach (var assignment in root.DescendantNodes().OfType<AssignmentExpressionSyntax>())
            {
                if (assignment.Left is not IdentifierNameSyntax name) continue;
                changed |= Raise(Key(name, name.Identifier.ValueText), Kind(assignment.Right));
            }
        } while (changed);

        return root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(call => call.Expression is MemberAccessExpressionSyntax member
                && (member.Name.Identifier.ValueText is "ScreenshotAsync" or "CreateDirectory"
                    || member.Name.Identifier.ValueText.StartsWith("WriteAll", StringComparison.Ordinal)))
            .Where(call => call.ArgumentList.Arguments.Count > 0 && Kind(call.ArgumentList.Arguments[0].Expression) == PathKind.Docs)
            .ToArray();
    }
}
