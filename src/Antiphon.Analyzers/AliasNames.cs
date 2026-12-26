using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Antiphon.Analyzers;

/// <summary>Alias names a project declares (a global using gives a type a new spelling in every file).</summary>
internal static class AliasNames
{
    /// <summary>The names of every using alias in the compilation, file-level, namespace-level and global.</summary>
    public static HashSet<string> Collect(Compilation compilation, CancellationToken cancellation)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tree in compilation.SyntaxTrees)
        {
            var root = tree.GetRoot(cancellation);
            foreach (var directive in root.DescendantNodes(node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                         .OfType<UsingDirectiveSyntax>())
            {
                if (directive.Alias is { } alias) names.Add(alias.Name.Identifier.ValueText);
            }
        }

        return names;
    }
}
