using System.Collections;
using System.Text.RegularExpressions;
using Antiphon.Nightly;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Antiphon.Tests.Scripts;

/// <summary>What the Linux-only census found: its problems, the policy row keys, the marker keys and the marker files.</summary>
internal sealed record LinuxOnlyCensusResult(bool Ok, string[] Problems, string[] RowKeys, string[] MarkerKeys, string[] MarkerFiles);

/// <summary>
/// CARD-1686: the Linux-only census, in process since unit 18 of 2026-11-22-remaining-ps1-to-csharp.md (it was
/// Get-C1323LinuxOnlyCensus in scripts/test-rc-platform.ps1). The rc policy rows whose reason starts with
/// "Linux-only by construction:" are the only list. Each such row needs the Linux-only marker attribute under its
/// suite's project directory, and each marker needs a row. A marker file that a selection rule names must route to the
/// census set; an unnamed file already falls back to a full selection. The attribute's name is never spelled whole in
/// this file (Name joins two halves), so the census never reads its own source as a marker.
/// </summary>
internal static class LinuxOnlyCensus
{
    /// <summary>The marker attribute's name (without the Attribute suffix).</summary>
    public const string Name = "Native" + "LinuxOnly";

    /// <summary>The reason prefix of a Linux-only policy row.</summary>
    public const string Prefix = "Linux-only by construction:";

    /// <summary>This file: the census, which a selection rule must route to the census set.</summary>
    public const string SourcePath = "tests/Antiphon.Tests/Scripts/LinuxOnlyCensus.cs";

    /// <summary>The selection set that runs the census.</summary>
    public const string CensusSet = "release-gate.platform";

    /// <summary>Project directories the census skips (the native probe's deliberate fixture markers).</summary>
    public static readonly string[] FixtureProjects = ["tests/Antiphon.NativeLinuxPolicy.Probe/"];

    /// <summary>
    /// Files that name the type without marking a test: the definition (class and constructor declarations, an error
    /// string) and the witnesses that read, reflect over or construct it (typeof, new, a resource-name string). Only those
    /// reference forms are exempt; any other use in these files fails closed like anywhere else.
    /// </summary>
    public static readonly string[] ExemptFiles =
    [
        "tests/Shared/" + Name + "Attribute.cs",
        "tests/Shared/NativeLinuxPolicyWitness.cs",
        "tests/Shared/NativeLinuxPolicyWitnessTests.cs",
        "tests/Antiphon.Tests/Invariants/NativeLinuxPolicyWitnessMutationTests.cs",
        "tests/Antiphon.Tests/Scripts/WindowsUnitPlatformAdmissionTests.cs",
    ];

    /// <summary>The paths a selection rule must route to the census set explicitly: the policy and this census.</summary>
    public static readonly string[] RoutedPaths = ["tests/test-execution-policy.json", SourcePath];

    private const string Token = Name + "(?:Attribute)?";
    private const string Qualified = @"(?:global::)?(?:\w+\.)*" + Token;
    private static readonly Regex Word = new(@"\b" + Token + @"\b");
    private static readonly Regex References = new(@"\btypeof\(\s*" + Qualified + @"\s*\)|\bnew\s+" + Qualified + @"\s*\(|\bclass\s+" + Token + @"\b|\bpublic\s+"
        + Token + @"\s*\(|""[^""\\()\[\],/*]*\b" + Token + @"\b[^""\\()\[\],/*]*""");
    private static readonly Regex Owner = new("^CARD-[0-9]{4}$");
    private const int MaxConditionalSymbols = 8;

    /// <summary>
    /// The census of root's tests tree against the policy's rc rows. catalog: the selection catalog (the -AsHashtable
    /// reading, or a fixture's dictionary); null skips the routing check.
    /// </summary>
    public static LinuxOnlyCensusResult Run(string root, ExecutionPolicy policy, IDictionary? catalog, string censusSet = CensusSet,
        string[]? fixtureProjects = null, string[]? exemptFiles = null, string[]? routedPaths = null)
    {
        fixtureProjects ??= FixtureProjects;
        exemptFiles ??= ExemptFiles;
        routedPaths ??= RoutedPaths;
        var problems = new List<string>();
        var suiteDirs = new List<(string Id, string Dir)>();
        foreach (var suite in policy.Suites.Values)
        {
            var project = suite.Project ?? "";
            if (project.Length > 0) suiteDirs.Add((suite.Id, project.Substring(0, project.LastIndexOf('/') + 1)));
        }
        bool KnownSuite(string id) => suiteDirs.Any(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));

        var rowKeys = new List<string>();
        var classRows = new HashSet<string>(StringComparer.Ordinal);
        var rowMethods = new HashSet<(string Id, string Method)>();
        var rows = policy.Profiles != null && policy.Profiles.TryGetValue("rc", out var rc) ? rc.Exclusions : [];
        foreach (var row in rows.Where(r => (r.Reason ?? "").StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)))
        {
            var id = row.Suite + "|" + row.Class;
            var methods = row.Methods.Where(m => !string.IsNullOrWhiteSpace(m)).Distinct(StringComparer.Ordinal).OrderBy(m => m, StringComparer.Ordinal).ToArray();
            var key = id + "|" + string.Join(",", methods);
            rowKeys.Add(key);
            if (methods.Length == 0) classRows.Add(id);
            foreach (var method in methods) rowMethods.Add((id, method));
            if (row.Platform != "windows") problems.Add("row-platform:" + key);
            if (!Owner.IsMatch(row.Owner ?? "")) problems.Add("row-owner:" + key);
            if (!KnownSuite(row.Suite ?? "")) problems.Add("row-suite:" + key);
        }

        var files = new List<string>();
        var pending = new Stack<string>();
        pending.Push(Path.Combine(root, "tests"));
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var child in Directory.EnumerateDirectories(dir))
                if (Path.GetFileName(child) is not ("bin" or "obj" or "node_modules" or ".git")) pending.Push(child);
            files.AddRange(Directory.EnumerateFiles(dir, "*.cs"));
        }

        var classMarkers = new List<string>();
        var classSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var methodMarkers = new List<(string Id, SortedSet<string> Methods)>();
        var markerFiles = new List<string>();
        var rootPrefix = Path.GetFullPath(root).TrimEnd('/', '\\').Length + 1;
        foreach (var file in files.OrderBy(f => f, StringComparer.Ordinal))
        {
            var text = File.ReadAllText(file);
            if (!text.Contains(Name, StringComparison.Ordinal)) continue;
            var rel = Path.GetFullPath(file).Substring(rootPrefix).Replace('\\', '/');
            if (fixtureProjects.Any(p => rel.StartsWith(p, StringComparison.Ordinal))) continue;
            var hits = ReadMarkers(text, rel, exemptFiles.Contains(rel, StringComparer.Ordinal), problems);
            if (hits.Length == 0) continue;
            var suitePath = KnownSuite("checkpoints") && rel.StartsWith("tests/Antiphon.Tests/Checkpoints/", StringComparison.Ordinal)
                ? "tests/Antiphon.Tests.Checkpoints/" + rel["tests/Antiphon.Tests/Checkpoints/".Length..]
                : rel;
            var suites = suiteDirs.Where(s => suitePath.StartsWith(s.Dir, StringComparison.Ordinal)).Select(s => s.Id).ToArray();
            if (suites.Length != 1)
            {
                problems.Add("marker-outside-suite:" + rel);
                continue;
            }
            markerFiles.Add(rel);
            foreach (var (_, type, method) in hits)
            {
                var id = suites[0] + "|" + type;
                if (method == null)
                {
                    if (classSeen.Add(id)) classMarkers.Add(id);
                    continue;
                }

                var at = methodMarkers.FindIndex(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
                if (at < 0)
                {
                    methodMarkers.Add((id, new SortedSet<string>(StringComparer.Ordinal)));
                    at = methodMarkers.Count - 1;
                }
                methodMarkers[at].Methods.Add(method);
            }
        }

        // A class row is satisfied by a class marker or by method markers: the compiled witness then proves every case of
        // the class is marked. Compare method rows by coverage across all rows so frozen rows can have supplemental rows.
        var markerKeys = classMarkers.Select(k => k + "|").ToList();
        var markedMethods = new HashSet<(string Id, string Method)>();
        foreach (var (id, methods) in methodMarkers)
        {
            if (classSeen.Contains(id)) continue;
            markerKeys.Add(id + "|" + string.Join(",", methods));
            foreach (var method in methods) markedMethods.Add((id, method));
        }

        var markersWithoutRows = classMarkers.Where(id => !classRows.Contains(id)).Select(id => id + "|")
            .Concat(markedMethods.Except(rowMethods).Where(m => !classRows.Contains(m.Id)).Select(m => m.Id + "|" + m.Method));
        problems.AddRange(markersWithoutRows.OrderBy(k => k, StringComparer.Ordinal).Select(k => "marker-without-row:" + k));

        var rowsWithoutMarkers = classRows.Where(id => !classSeen.Contains(id)
                && !methodMarkers.Any(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))).Select(id => id + "|")
            .Concat(rowMethods.Except(markedMethods).Select(m => m.Id + "|" + m.Method));
        problems.AddRange(rowsWithoutMarkers.OrderBy(k => k, StringComparer.Ordinal).Select(k => "row-without-marker:" + k));

        if (catalog != null)
        {
            foreach (var path in routedPaths.Concat(markerFiles))
            {
                var sets = new List<string>();
                var full = false;
                var named = false;
                foreach (var rule in Items(catalog["rules"]))
                {
                    var match = Items(Field(rule, "paths")).Any(p => Text(p) == path);
                    var pattern = Text(Field(rule, "pattern"));
                    if (!match && pattern.Length > 0) match = Regex.IsMatch(path, pattern, RegexOptions.CultureInvariant);
                    if (!match) continue;
                    named = true;
                    sets.AddRange(Items(Field(rule, "sets")).Select(Text));
                    if (PsValue.IsTrue(Field(rule, "full"))) full = true;
                }
                foreach (var edge in Items(catalog["edges"]))
                {
                    if (Text(Field(edge, "path")) != path) continue;
                    named = true;
                    sets.AddRange(Items(Field(edge, "sets")).Select(Text));
                }
                var isExplicit = sets.Contains(censusSet, StringComparer.Ordinal);
                var ok = routedPaths.Contains(path, StringComparer.Ordinal) ? isExplicit : isExplicit || full || !named;
                if (!ok) problems.Add("marker-file-unrouted:" + path);
            }
        }
        return new LinuxOnlyCensusResult(problems.Count == 0, problems.ToArray(), rowKeys.ToArray(), markerKeys.ToArray(), markerFiles.ToArray());
    }

    private static (int Position, string Type, string? Method)[] ReadMarkers(
        string text, string path, bool exempt, List<string> problems)
    {
        var source = SourceText.From(text);
        var symbols = new List<string>();
        var seenSymbols = new HashSet<string>(StringComparer.Ordinal);
        var hits = new HashSet<(int Position, string Type, string? Method)>();
        var issues = new SortedSet<(int Line, string Code)>();
        var commonErrors = new List<(int Position, string Id)>();

        // Every build's symbols project onto one of these assignments. Include mixed assignments for nested and
        // mutually exclusive conditions. When a parse exposes a new directive, extend the masks with its symbol.
        for (var mask = 0; mask < (1 << symbols.Count); mask++)
        {
            var options = CSharpParseOptions.Default.WithPreprocessorSymbols(
                symbols.Where((_, index) => (mask & (1 << index)) != 0));
            var syntax = CSharpSyntaxTree.ParseText(source, options).GetRoot();
            var dormantConditions = new List<TextChange>();
            foreach (var trivia in syntax.DescendantTrivia(descendIntoChildren: node => node.ContainsDirectives))
            {
                if (trivia.GetStructure() is not ConditionalDirectiveTriviaSyntax directive) continue;
                var condition = directive.Condition;
                foreach (var name in condition.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                {
                    var symbol = name.Identifier.ValueText;
                    if (!seenSymbols.Add(symbol)) continue;
                    if (symbols.Count == MaxConditionalSymbols)
                    {
                        problems.Add($"lexer-failure:{path}:{source.Lines.IndexOf(name.SpanStart) + 1}:conditional-symbol-cap");
                        return [];
                    }
                    symbols.Add(symbol);
                }

                // The policy also inventories explicitly dormant #if false markers. Activate the literal with
                // a same-width edit so Roslyn can parse that code and all locations still refer to the real file.
                if (condition.IsKind(SyntaxKind.FalseLiteralExpression))
                    dormantConditions.Add(new TextChange(condition.Span, "true".PadRight(condition.Span.Length)));
            }

            // Diagnostic                 Census failure                    Marker scan
            // #error / #warning          Ignored                           Entire parse
            // Syntax error in some sets  Ignored                           Up to each parse's first error
            // Syntax error in every set  First shared (same ID and offset) Up to each parse's first error
            // Literal-false probe error  Ignored                           Up to the probe's first error
            var errors = SyntaxErrors(syntax);
            if (mask == 0)
                commonErrors.AddRange(errors);
            else if (commonErrors.Count > 0)
            {
                var reported = errors.ToHashSet();
                commonErrors.RemoveAll(error => !reported.Contains(error));
            }
            ScanMarkerLines(syntax, source.Lines, errors, exempt, hits, issues);

            if (dormantConditions.Count > 0)
            {
                var probe = CSharpSyntaxTree.ParseText(source.WithChanges(dormantConditions), options).GetRoot();
                ScanMarkerLines(probe, source.Lines, SyntaxErrors(probe), exempt, hits, issues, original: syntax);
            }
        }

        if (commonErrors.Count > 0)
        {
            var (position, id) = commonErrors[0];
            problems.Add($"lexer-failure:{path}:{source.Lines.IndexOf(position) + 1}:{id}");
        }
        problems.AddRange(issues.Select(issue => $"{issue.Code}:{path}:{issue.Line}"));
        return hits.OrderBy(hit => hit.Position).ThenBy(hit => hit.Type, StringComparer.Ordinal)
            .ThenBy(hit => hit.Method, StringComparer.Ordinal).ToArray();
    }

    private static (int Position, string Id)[] SyntaxErrors(SyntaxNode syntax) =>
        syntax.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error && d.Id is not ("CS1029" or "CS1030"))
            .Select(d =>
            {
                var position = d.Location.SourceSpan.Start;
                // Roslyn can report an unterminated raw string at EOF. Point at the literal's opening line.
                if (d.Id == "CS8997" && position > 0)
                {
                    var token = syntax.FindToken(position - 1, findInsideTrivia: true);
                    if (token.Kind() is SyntaxKind.MultiLineRawStringLiteralToken or SyntaxKind.SingleLineRawStringLiteralToken)
                        position = token.SpanStart;
                }
                return (Position: position, d.Id);
            })
            .OrderBy(error => error.Position)
            .ToArray();

    private static void ScanMarkerLines(SyntaxNode syntax, TextLineCollection lines,
        (int Position, string Id)[] errors, bool exempt, HashSet<(int Position, string Type, string? Method)> hits,
        SortedSet<(int Line, string Code)> issues, SyntaxNode? original = null)
    {
        var limit = errors.Length == 0 ? lines.Count : lines.IndexOf(errors[0].Position);
        for (var i = 0; i < limit; i++)
        {
            var line = lines[i].ToString();
            if (!Word.IsMatch(line)) continue;
            var trimmed = line.TrimStart();
            var lineStart = lines[i].Start;
            var firstText = lineStart + line.Length - trimmed.Length;
            if (original != null && !original.FindTrivia(firstText).IsKind(SyntaxKind.DisabledTextTrivia)) continue;

            var trivia = syntax.FindTrivia(firstText);
            if (trivia.Kind() is SyntaxKind.DisabledTextTrivia or SyntaxKind.SingleLineCommentTrivia
                or SyntaxKind.SingleLineDocumentationCommentTrivia) continue;

            // Keep the canonical spelling check separate from recognition. Only a parsed attribute list can
            // contribute a marker, even if a literal or comment contains a line with the canonical spelling.
            var scan = line;
            if (IsInsideMultilineLiteral(syntax, lineStart, firstText))
            {
                if (exempt) scan = References.Replace(line, "");
            }
            else if (trivia.Kind() is SyntaxKind.MultiLineCommentTrivia or SyntaxKind.MultiLineDocumentationCommentTrivia)
            {
                var commentStart = trivia.FullSpan.Start;
                var commentLine = lines.GetLineFromPosition(commentStart);
                var afterComment = trivia.FullSpan.End - lineStart;
                if (afterComment >= line.Length || !Word.IsMatch(line, afterComment))
                {
                    var opensAtStart = commentLine.ToString().AsSpan(0, commentStart - commentLine.Start).Trim().IsEmpty;
                    if (!opensAtStart || !(trimmed.StartsWith('*') || trimmed.StartsWith("/*", StringComparison.Ordinal)))
                        issues.Add((i + 1, "marker-noncanonical"));
                    continue;
                }
                if (exempt) scan = References.Replace(line, "");
            }
            else if (trimmed.StartsWith("[" + Name + "(", StringComparison.Ordinal)
                && syntax.FindToken(firstText).Parent is AttributeListSyntax list
                && list.SpanStart == firstText && list.Span.End <= lines[i].End && !list.CloseBracketToken.IsMissing
                && list.Attributes is [{ Name: IdentifierNameSyntax name, ArgumentList.CloseParenToken.IsMissing: false }]
                && name.Identifier.Text == Name)
            {
                scan = line[(list.Span.End - lineStart)..];
                switch (list.Parent)
                {
                    case TypeDeclarationSyntax type when type is not InterfaceDeclarationSyntax:
                        hits.Add((firstText, type.Identifier.ValueText, null));
                        break;
                    case MethodDeclarationSyntax { Parent: TypeDeclarationSyntax owner } method:
                        hits.Add((firstText, owner.Identifier.ValueText, method.Identifier.ValueText));
                        break;
                    default:
                        issues.Add((i + 1, "marker-unparsed"));
                        break;
                }
            }
            else if (exempt)
            {
                scan = References.Replace(line, "");
            }
            if (Word.IsMatch(scan)) issues.Add((i + 1, "marker-noncanonical"));
        }
    }

    // Interpolation holes belong to the surrounding string for the line-based marker policy.
    private static bool IsInsideMultilineLiteral(SyntaxNode syntax, int lineStart, int firstText)
    {
        var token = syntax.FindToken(firstText, findInsideTrivia: true);
        if (token.SpanStart < lineStart && token.Span.Contains(firstText))
            return true;

        return token.Parent?.AncestorsAndSelf().OfType<InterpolatedStringExpressionSyntax>()
            .Any(s => s.SpanStart < lineStart && s.Span.Contains(firstText)) == true;
    }

    // A catalog value as foreach enumerates it: null is none, a string or dictionary one item, another enumerable its items.
    private static IEnumerable<object?> Items(object? value)
    {
        if (value == null) yield break;
        if (value is string || value is IDictionary || value is not IEnumerable items)
        {
            yield return value;
            yield break;
        }
        foreach (var item in items) yield return item;
    }

    private static object? Field(object? o, string name) => o is IDictionary d && d.Contains(name) ? d[name] : null;

    private static string Text(object? o) => o as string ?? (o == null ? "" : Convert.ToString(o, System.Globalization.CultureInfo.InvariantCulture) ?? "");
}
