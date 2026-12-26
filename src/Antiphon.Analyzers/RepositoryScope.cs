using System;
using Microsoft.CodeAnalysis;

namespace Antiphon.Analyzers;

/// <summary>
/// Which projects a rule holds in. The analyzer assembly is wired into the server projects and the test projects
/// (RepositoryAnalyzerWiringGuardTests); test projects see the server's types through their references, so the server
/// rules name the server's own assemblies.
/// </summary>
internal static class RepositoryScope
{
    /// <summary>Antiphon.Server and the Antiphon.Server.* projects carved out of it, not their test projects.</summary>
    public static bool IsServer(Compilation compilation)
    {
        var name = compilation.AssemblyName ?? "";
        return name == "Antiphon.Server"
            || name.StartsWith("Antiphon.Server.", StringComparison.Ordinal) && !name.EndsWith(".Tests", StringComparison.Ordinal);
    }
}
