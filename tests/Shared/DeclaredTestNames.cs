using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Method names that carry a <c>Test</c> attribute, in ordinal order, repeats kept.
/// The attribute may share its list (<c>[Test, Timeout(...)]</c>, <c>[Test, Arguments(...)]</c>,
/// <c>[X, Test]</c>). Its name may be <c>Test</c>, <c>TestAttribute</c>, any qualified or
/// <c>global::</c> form of those, or a <c>using</c> alias whose target's last identifier is one of them.
/// A comment, a string or an inactive region is not an attribute.
/// </summary>
public static class DeclaredTestNames
{
    public static string[] From(IEnumerable<string> files)
    {
        var names = new List<string>();
        foreach (var file in files)
        {
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();
            var aliases = TestAliases(root);
            foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                if (method.AttributeLists.SelectMany(list => list.Attributes).Any(attribute => IsTest(attribute, aliases)))
                    names.Add(method.Identifier.ValueText);
            }
        }

        return names.Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>Aliases in this file whose target's last identifier is <c>Test</c> or <c>TestAttribute</c>.</summary>
    private static HashSet<string> TestAliases(SyntaxNode root)
    {
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var directive in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
        {
            if (directive.Alias is not { } alias || directive.NamespaceOrType is not { } target)
                continue;
            if (LastIdentifier(target) is "Test" or "TestAttribute")
                aliases.Add(alias.Name.Identifier.ValueText);
        }

        return aliases;
    }

    private static bool IsTest(AttributeSyntax attribute, HashSet<string> aliases)
    {
        var name = LastIdentifier(attribute.Name);
        return name is "Test" or "TestAttribute" || (name is not null && aliases.Contains(name));
    }

    private static string? LastIdentifier(SyntaxNode name) =>
        name.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().LastOrDefault()?.Identifier.ValueText;
}
