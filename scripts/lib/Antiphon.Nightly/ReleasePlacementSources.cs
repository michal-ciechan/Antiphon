#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Antiphon.Nightly;

internal sealed record PlacementSource(string Path, PlacementClass Class);

internal static class ReleasePlacementSources
{
    internal static IEnumerable<PlacementSource> Scan(IReadOnlyDictionary<string, string> sources,
        IReadOnlyDictionary<string, List<string>> productEdges)
    {
        foreach (var (path, text) in sources)
        {
            if (!path.StartsWith("tests/", StringComparison.Ordinal))
                continue;
            var root = CSharpSyntaxTree.ParseText(text).GetRoot();
            foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                var tests = type.Members.OfType<MethodDeclarationSyntax>()
                    .Where(method => Attributes(method.AttributeLists).Contains("Test"))
                    .Select(method => new PlacementMethod(method.Identifier.ValueText, 1)).ToArray();
                if (tests.Length > 0)
                    yield return new PlacementSource(path, new PlacementClass(type.Identifier.ValueText, tests));
            }
        }
    }

    private static IEnumerable<string> Attributes(SyntaxList<AttributeListSyntax> attributes) =>
        attributes.SelectMany(list => list.Attributes).Select(attribute => attribute.Name.GetLastToken().ValueText);
}
