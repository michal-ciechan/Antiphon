using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Method names that carry a <c>Test</c> attribute, in ordinal order, repeats kept.
/// The attribute may share its list (<c>[Test, Timeout(...)]</c>, <c>[Test, Arguments(...)]</c>,
/// <c>[X, Test]</c>). A comment or a string is not an attribute.
/// </summary>
public static class DeclaredTestNames
{
    public static string[] From(IEnumerable<string> files)
    {
        var names = new List<string>();
        foreach (var file in files)
        {
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();
            foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                if (method.AttributeLists.SelectMany(list => list.Attributes)
                    .Any(attribute => attribute.Name.ToString() is "Test" or "TestAttribute"))
                    names.Add(method.Identifier.ValueText);
            }
        }

        return names.Order(StringComparer.Ordinal).ToArray();
    }
}
