#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Antiphon.Nightly;

internal sealed record PlacementSource(string[] Paths, PlacementClass Class);

internal static class ReleasePlacementSources
{
    private static readonly (string Label, string Pattern)[] WindowsPatterns =
    [
        ("Windows gate", @"\bNativeWindowsGate\b"),
        ("HasWindowsSpecifics", @"\bHasWindowsSpecifics(?:Attribute)?\b"),
        ("WindowsOnly", @"\bWindowsOnly(?:Attribute)?\b"),
        ("Windows test", @"\bIsWindows(?:VersionAtLeast)?\s*\(|\bOSPlatform\s*\.\s*Windows\b"),
        ("console", @"\bConsole\s*\.\s*(?:ReadKey|KeyAvailable|TreatControlCAsInput|CancelKeyPress|SetCursorPosition|SetWindowSize|SetBufferSize|WindowWidth|WindowHeight|BufferWidth|BufferHeight|CursorVisible)\b"),
        ("job object", @"\b(?:[A-Za-z]*JobObject[A-Za-z]*|JOB_OBJECT_[A-Za-z_]+|JOBOBJECT[A-Za-z_]+)\b"),
        ("Windows program", @"\b(?:cmd|powershell|conhost|wsl|robocopy|reg|taskkill|schtasks|where|takeown|icacls)\.exe\b|\bCOMSPEC\b|\.(?:bat|cmd)"""),
        ("Windows path", @"\b[A-Z]:(?:\\|/)|\\\\[A-Za-z0-9_.-]+\\"),
        ("file sharing", @"\bFileShare\b"),
        ("Windows native API", @"\b(?:[A-Za-z]*PseudoConsole|ConPTY|WinPTY|PtyHost|kernel32\.dll|user32\.dll|advapi32\.dll|ntdll\.dll|GetConsoleMode|SetConsoleMode|AttachConsole)\b"),
    ];

    private static readonly Regex WindowsPattern = new(string.Join("|", WindowsPatterns.Select((rule, index) =>
        $"(?<r{index}>{rule.Pattern})")), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));

    private sealed record Declaration(string Path, string Name, string SimpleName, string Namespace, string[] Imports,
        string[] References, string[] Bases,
        PlacementMethod[] Tests, string? Signal, bool Abstract, bool Inherits);

    internal static IEnumerable<PlacementSource> Scan(IReadOnlyDictionary<string, string> sources,
        IReadOnlyDictionary<string, List<string>> productEdges, Func<string, string, bool>? canReference = null)
    {
        var types = new List<Declaration>();
        var productSignals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, text) in sources.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (path.StartsWith("tests/", StringComparison.Ordinal))
            {
                types.AddRange(Declarations(path, text));
            }
            else if (productEdges.TryGetValue(path, out var linked) && Signal(path, SourceText(path, text)) is { } signal)
            {
                foreach (var type in linked)
                    productSignals.TryAdd(type, signal);
            }
        }

        var byName = types.ToLookup(type => type.Name, StringComparer.Ordinal);
        var bySimpleName = types.ToLookup(type => type.SimpleName, StringComparer.Ordinal);
        var references = types.SelectMany(type => type.References.Select(reference => (reference, type)))
            .ToLookup(pair => pair.reference, pair => pair.type, StringComparer.Ordinal);
        var signals = new Dictionary<string, string>(StringComparer.Ordinal);
        var queue = new Queue<Declaration>();
        foreach (var type in types)
        {
            if (type.Signal is { } signal && signals.TryAdd(type.Name, signal))
                queue.Enqueue(type);
        }

        // Follow dependencies among source types once. A reference to a sibling test class
        // (for example, in a test inventory) does not import that class's test behavior.
        while (queue.TryDequeue(out var type))
        {
            var parts = byName[type.Name];
            var testClass = parts.Any(part => part.Tests.Length != 0 && !part.Abstract);
            foreach (var dependent in references[type.SimpleName])
            {
                if (signals.ContainsKey(dependent.Name) ||
                    (testClass && !dependent.Bases.Contains(type.SimpleName, StringComparer.Ordinal)) ||
                    !parts.Any(part => Visible(dependent, part) && (canReference?.Invoke(dependent.Path, part.Path) ?? true)))
                    continue;
                signals.Add(dependent.Name, signals[type.Name]);
                queue.Enqueue(dependent);
            }
        }

        foreach (var group in byName)
        {
            if (group.Any(type => type.Abstract))
                continue;
            var declarations = group.ToArray();
            var methods = declarations.SelectMany(type => type.Tests).ToList();
            if (declarations.Any(type => type.Inherits))
            {
                var seen = new HashSet<string>(StringComparer.Ordinal) { group.Key };
                var bases = new Queue<string>(declarations.SelectMany(type => type.Bases));
                while (bases.TryDequeue(out var name))
                {
                    foreach (var inherited in bySimpleName[name].GroupBy(type => type.Name).Where(type => seen.Add(type.Key)))
                    {
                        methods.AddRange(inherited.SelectMany(type => type.Tests));
                        foreach (var next in inherited.SelectMany(type => type.Bases))
                            bases.Enqueue(next);
                    }
                }
            }
            if (methods.Count == 0)
                continue;
            var windows = signals.GetValueOrDefault(group.Key) ?? productSignals.GetValueOrDefault(group.Key)
                ?? productSignals.GetValueOrDefault(declarations[0].SimpleName);
            yield return new PlacementSource(declarations.Select(type => type.Path).Distinct(StringComparer.Ordinal).ToArray(),
                new PlacementClass(group.Key, methods.ToArray(), windows));
        }
    }

    private static bool Visible(Declaration caller, Declaration dependency)
    {
        var nested = dependency.Name.LastIndexOf('+');
        if (nested >= 0 && caller.Name != dependency.Name[..nested] &&
            !caller.Name.StartsWith(dependency.Name[..(nested + 1)], StringComparison.Ordinal))
            return false;
        return dependency.Namespace.Length == 0 || caller.Namespace == dependency.Namespace
            || caller.Namespace.StartsWith(dependency.Namespace + ".", StringComparison.Ordinal)
            || caller.Imports.Contains(dependency.Namespace, StringComparer.Ordinal);
    }

    private static IEnumerable<Declaration> Declarations(string path, string text)
    {
        var root = (CompilationUnitSyntax)CSharpSyntaxTree.ParseText(text).GetRoot();
        foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            var parents = type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().ToArray();
            var scope = string.Join(".", parents.Select(ns => ns.Name.ToString()));
            var typePath = string.Join("+", type.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().Reverse().Select(MetadataName));
            var name = scope.Length == 0 ? typePath : scope + "." + typePath;
            var imports = root.Usings.Concat(parents.SelectMany(ns => ns.Usings)).Select(usingDirective => usingDirective.Name?.ToString())
                .OfType<string>().ToArray();
            var attributes = Attributes(type.AttributeLists);
            var methods = new List<PlacementMethod>();
            foreach (var method in type.Members.OfType<MethodDeclarationSyntax>())
            {
                var markers = Attributes(method.AttributeLists);
                if (!markers.Contains("Test"))
                    continue;
                methods.Add(new PlacementMethod(method.Identifier.ValueText, Math.Max(1, markers.Count(marker => marker == "Arguments")),
                    markers.Contains("NativeLinuxOnly") || attributes.Contains("NativeLinuxOnly"),
                    markers.Contains("WindowsOnly") || attributes.Contains("WindowsOnly")));
            }

            var nodes = type.DescendantNodes(descendIntoChildren: node => node == type || node is not TypeDeclarationSyntax);
            var references = nodes.OfType<SimpleNameSyntax>()
                .Where(reference => reference.Parent is not MemberAccessExpressionSyntax member || member.Name != reference
                    || member.Parent is MemberAccessExpressionSyntax parent && parent.Expression == member)
                .Select(reference => reference.Identifier.ValueText)
                .Distinct(StringComparer.Ordinal).ToArray();
            var bases = type.BaseList?.Types.Select(parent => parent.Type.DescendantNodesAndSelf().OfType<SimpleNameSyntax>()
                .LastOrDefault()?.Identifier.ValueText).OfType<string>().ToArray() ?? [];
            var tokens = type.DescendantTokens(descendIntoChildren: node => node == type || node is not TypeDeclarationSyntax);
            yield return new Declaration(path, name, type.Identifier.ValueText, scope, imports, references, bases, methods.ToArray(),
                Signal(path, string.Join(" ", tokens.Select(token => token.Text))),
                type.Modifiers.Any(SyntaxKind.AbstractKeyword), attributes.Contains("InheritsTests"));
        }
    }

    private static string MetadataName(TypeDeclarationSyntax type) =>
        type.Arity == 0 ? type.Identifier.ValueText : FormattableString.Invariant($"{type.Identifier.ValueText}`{type.Arity}");

    private static string[] Attributes(SyntaxList<AttributeListSyntax> attributes) =>
        attributes.SelectMany(list => list.Attributes)
            .Select(attribute => attribute.Name.GetLastToken().ValueText)
            .Select(name => name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^9] : name).ToArray();

    private static string SourceText(string path, string text) => path.EndsWith(".cs", StringComparison.Ordinal)
        ? string.Join(" ", CSharpSyntaxTree.ParseText(text).GetRoot().DescendantTokens().Select(token => token.Text))
        : string.Join("\n", text.Split('\n').Where(line => !line.TrimStart().StartsWith('#')));

    private static string? Signal(string path, string text)
    {
        if (path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
            return "Windows script in " + path;
        var match = WindowsPattern.Match(text);
        if (!match.Success)
            return null;
        var index = Enumerable.Range(0, WindowsPatterns.Length).First(i => match.Groups["r" + i].Success);
        return WindowsPatterns[index].Label + " in " + path;
    }
}
