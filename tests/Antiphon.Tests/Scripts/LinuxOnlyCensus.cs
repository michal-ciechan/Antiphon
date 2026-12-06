using System.Collections;
using System.Text.RegularExpressions;
using Antiphon.Nightly;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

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
    private static readonly Regex Marker = new(@"^\s*\[" + Name + @"\((?:""(?:[^""\\]|\\.)*""|[^)""])*\)\]");
    private static readonly Regex ClosedThenToken = new(@"\*/.*\b" + Token + @"\b");
    private static readonly Regex LeadingAttributes = new(@"^\s*(?:\[(?:[^\[\]]|\[[^\[\]]*\])*\]\s*)*");
    private static readonly Regex ClassDeclaration = new(@"^(?:(?:public|internal|private|protected|sealed|static|abstract|partial|file)\s+)*(?:class|record|struct)\s+(\w+)");
    private static readonly Regex MethodDeclaration = new(@"^(?:(?:public|internal|private|protected|static|async|override|virtual|new)\s+)+[\w<>\[\],.? ]+?\s(\w+)\s*(?:<[^>]*>)?\s*\(");
    private static readonly Regex OwnerDeclaration = new(@"^(\s*)(?:(?:public|internal|private|protected|sealed|static|abstract|partial|file)\s+)*(?:class|record|struct)\s+(\w+)");
    private static readonly Regex Owner = new("^CARD-[0-9]{4}$");
    private static readonly Regex Indent = new(@"^\s*");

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
            // Roslyn supplies physical lines and the active code's comment and literal boundaries. DisabledTextTrivia
            // stays opaque to the parser. The policy still inventories canonical marker lines across all branches.
            var tree = CSharpSyntaxTree.ParseText(text);
            var syntax = tree.GetRoot();
            var sourceLines = tree.GetText().Lines;
            var lines = sourceLines.Select(line => line.ToString()).ToArray();
            var scannableLines = lines.Length;
            var error = tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)
                .MinBy(d => d.Location.SourceSpan.Start);
            if (error is not null)
            {
                var position = error.Location.SourceSpan.Start;
                // Roslyn can place an unterminated raw string error at EOF. Point at the literal's opening line.
                if (error.Id == "CS8997" && position > 0)
                {
                    var token = syntax.FindToken(position - 1, findInsideTrivia: true);
                    if (token.Kind() is SyntaxKind.MultiLineRawStringLiteralToken or SyntaxKind.SingleLineRawStringLiteralToken)
                        position = token.SpanStart;
                }
                scannableLines = sourceLines.IndexOf(position);
                problems.Add($"lexer-failure:{rel}:{scannableLines + 1}:{error.Id}");
            }

            var exempt = exemptFiles.Contains(rel, StringComparer.Ordinal);
            var hits = new List<int>();
            for (var i = 0; i < scannableLines; i++)
            {
                var line = lines[i];
                if (!Word.IsMatch(line)) continue;
                var trimmed = line.TrimStart();
                var lineStart = sourceLines[i].Start;
                var firstText = lineStart + line.Length - trimmed.Length;
                var trivia = syntax.FindTrivia(firstText);
                var scan = line;
                if (IsInsideMultilineLiteral(syntax, lineStart, firstText))
                {
                    if (exempt) scan = References.Replace(line, "");
                }
                else if (trivia.Kind() is SyntaxKind.MultiLineCommentTrivia or SyntaxKind.MultiLineDocumentationCommentTrivia)
                {
                    var commentStart = trivia.FullSpan.Start;
                    var commentLineStart = sourceLines.GetLineFromPosition(commentStart).Start;
                    var afterComment = trivia.FullSpan.End - lineStart;
                    if (afterComment >= line.Length || !Word.IsMatch(line, afterComment))
                    {
                        var opensAtStart = text.AsSpan(commentLineStart, commentStart - commentLineStart).Trim().IsEmpty;
                        if (!opensAtStart || !(trimmed.StartsWith('*') || trimmed.StartsWith("/*", StringComparison.Ordinal)))
                            problems.Add("marker-noncanonical:" + rel + ":" + (i + 1));
                        continue;
                    }
                    if (exempt) scan = References.Replace(line, "");
                }
                else if (trivia.Kind() is SyntaxKind.SingleLineCommentTrivia or SyntaxKind.SingleLineDocumentationCommentTrivia)
                {
                    continue;
                }
                else if (trivia.IsKind(SyntaxKind.DisabledTextTrivia) && (trimmed.StartsWith("//", StringComparison.Ordinal)
                    || (trimmed.StartsWith("/*", StringComparison.Ordinal) && !ClosedThenToken.IsMatch(trimmed))))
                {
                    continue;
                }
                else if (trimmed.StartsWith("[" + Name + "(", StringComparison.Ordinal))
                {
                    hits.Add(i);
                    scan = Marker.Replace(line, "");
                    if (scan == line) scan = trimmed.Substring(("[" + Name).Length);
                }
                else if (exempt)
                {
                    scan = References.Replace(line, "");
                }
                if (Word.IsMatch(scan)) problems.Add("marker-noncanonical:" + rel + ":" + (i + 1));
            }
            if (hits.Count == 0) continue;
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
            foreach (var i in hits)
            {
                var indent = Indent.Match(lines[i]).Length;
                var decl = Marker.Replace(lines[i], "");
                var j = i;
                while (true)
                {
                    decl = LeadingAttributes.Replace(decl, "");
                    if (decl.Length > 0 && !decl.StartsWith("//", StringComparison.Ordinal)) break;
                    j++;
                    if (j >= lines.Length)
                    {
                        decl = "";
                        break;
                    }
                    decl = lines[j];
                }
                var cls = ClassDeclaration.Match(decl);
                var method = MethodDeclaration.Match(decl);
                if (cls.Success)
                {
                    var key = suites[0] + "|" + cls.Groups[1].Value;
                    if (classSeen.Add(key)) classMarkers.Add(key);
                }
                else if (method.Success)
                {
                    string? owner = null;
                    for (var k = i - 1; k >= 0; k--)
                    {
                        var c = OwnerDeclaration.Match(lines[k]);
                        if (c.Success && c.Groups[1].Length < indent)
                        {
                            owner = c.Groups[2].Value;
                            break;
                        }
                    }
                    if (owner == null)
                    {
                        problems.Add("marker-unparsed:" + rel + ":" + (i + 1));
                        continue;
                    }
                    var id = suites[0] + "|" + owner;
                    var at = methodMarkers.FindIndex(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
                    if (at < 0)
                    {
                        methodMarkers.Add((id, new SortedSet<string>(StringComparer.Ordinal)));
                        at = methodMarkers.Count - 1;
                    }
                    methodMarkers[at].Methods.Add(method.Groups[1].Value);
                }
                else
                {
                    problems.Add("marker-unparsed:" + rel + ":" + (i + 1));
                }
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
