using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Antiphon.Analyzers;

/// <summary>
/// One compilation's use of an allow-list (rows of group, repository path and guarded name). A row that matches a reference
/// is marked used; at the end of the compilation a row whose file the project compiles but that matched nothing is stale.
/// A row whose file no project compiles is RepositoryAnalyzerTableGuardTests' to catch.
/// </summary>
internal sealed class AllowListUse
{
    private readonly ImmutableArray<(string Group, string Path, string Name)> _rows;
    private readonly ConcurrentDictionary<(string Path, string Name), bool> _used = new();
    private readonly Func<string, string> _path;

    /// <param name="rows">The allow-list rows.</param>
    /// <param name="path">How a row spells a source path; <see cref="RepositoryPath.Display"/> (server/...) unless given.</param>
    public AllowListUse(ImmutableArray<(string Group, string Path, string Name)> rows, Func<string, string>? path = null)
    {
        _rows = rows;
        _path = path ?? RepositoryPath.Display;
    }

    /// <summary>Whether a row allows the name in the file; marks the row used.</summary>
    public bool Allows(string path, string name)
    {
        foreach (var row in _rows)
        {
            if (row.Path != path || row.Name != name) continue;
            _used[(path, name)] = true;
            return true;
        }

        return false;
    }

    /// <summary>Reports each row whose file is in the compilation and that allowed nothing, at the top of that file.</summary>
    public void ReportStale(CompilationAnalysisContext context, DiagnosticDescriptor stale)
    {
        var trees = new Dictionary<string, SyntaxTree>(StringComparer.Ordinal);
        foreach (var tree in context.Compilation.SyntaxTrees)
            trees[_path(tree.FilePath)] = tree;
        foreach (var row in _rows)
        {
            if (!trees.TryGetValue(row.Path, out var tree) || _used.ContainsKey((row.Path, row.Name))) continue;
            context.ReportDiagnostic(Diagnostic.Create(stale, Location.Create(tree, new TextSpan(0, 0)), row.Path, row.Name));
        }
    }
}
