using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;

namespace Antiphon.Tests.Analyzers;

/// <summary>Compiles a small fixture (files at repository paths under C:\repo\) and runs one analyzer over it.</summary>
internal static class AnalyzerRun
{
    internal static readonly MetadataReference[] Framework = [MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        MetadataReference.CreateFromFile(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll"))];

    internal static CSharpCompilation Compile(string assembly, IEnumerable<MetadataReference> references, params (string Path, string Source)[] files) =>
        CSharpCompilation.Create(assembly,
            files.Select(file => CSharpSyntaxTree.ParseText(file.Source, new CSharpParseOptions(LanguageVersion.Preview), @"C:\repo\" + file.Path)),
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

    /// <summary>A compiled fixture library to reference, for a rule that binds across assemblies.</summary>
    internal static MetadataReference Library(string assembly, params (string Path, string Source)[] files)
    {
        var compilation = Compile(assembly, Framework, files);
        compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty(assembly + " compiles");
        return compilation.ToMetadataReference();
    }

    /// <summary>
    /// The analyzer's diagnostics as "ID message", in file and position order. The fixture must compile unless
    /// <paramref name="mayNotCompile"/> (a syntax-only rule over fragments).
    /// </summary>
    internal static async Task<string[]> Reported(DiagnosticAnalyzer analyzer, string assembly, IEnumerable<MetadataReference> references,
        (string Path, string Source)[] files, bool mayNotCompile = false)
    {
        var compilation = Compile(assembly, references, files);
        if (!mayNotCompile)
            compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ShouldBeEmpty("the fixture compiles");
        var diagnostics = await compilation.WithAnalyzers(ImmutableArray.Create(analyzer)).GetAnalyzerDiagnosticsAsync();
        diagnostics.ShouldAllBe(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return diagnostics.OrderBy(diagnostic => diagnostic.Location.SourceTree?.FilePath, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Location.SourceSpan.Start)
            .ThenBy(diagnostic => diagnostic.GetMessage(), StringComparer.Ordinal)
            .Select(diagnostic => diagnostic.Id + " " + diagnostic.GetMessage()).ToArray();
    }
}
