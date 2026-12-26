using System;
using System.Collections.Generic;

namespace Antiphon.Analyzers;

/// <summary>Repository-relative spelling of a source path, for messages and path rules.</summary>
internal static class RepositoryPath
{
    /// <summary>
    /// The path from its last server/ segment (server/Api/...), else the whole path, with forward slashes and the . and ..
    /// segments resolved: a project compiles linked files as ..\..\server\... or ..\scripts\lib\..., and the compiler keeps
    /// that spelling.
    /// </summary>
    public static string Display(string file)
    {
        var normal = Normalize(file ?? "");
        var at = normal.LastIndexOf("/server/", StringComparison.Ordinal);
        return at >= 0 ? normal.Substring(at + 1) : normal;
    }

    /// <summary>The path from its last tests/ segment (tests/Antiphon.Tests/...), or null for a file outside tests/.</summary>
    public static string? UnderTests(string file)
    {
        var normal = Normalize(file ?? "");
        var at = normal.LastIndexOf("/tests/", StringComparison.Ordinal);
        return at >= 0 ? normal.Substring(at + 1) : normal.StartsWith("tests/", StringComparison.Ordinal) ? normal : null;
    }

    private static string Normalize(string file)
    {
        var parts = new List<string>();
        foreach (var part in file.Replace('\\', '/').Split('/'))
        {
            if (part == ".") continue;
            if (part == ".." && parts.Count > 0 && parts[parts.Count - 1] != ".." && parts[parts.Count - 1].Length > 0)
            {
                parts.RemoveAt(parts.Count - 1);
                continue;
            }

            parts.Add(part);
        }

        return string.Join("/", parts);
    }
}
