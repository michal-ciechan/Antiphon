using System.Collections;
using System.Text;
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
    public const string SourcePath = "tests/Antiphon.Tests.Scripts/Scripts/LinuxOnlyCensus.cs";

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

    // Portable net9.0 Release, default native platforms. Keep in sync with the test project (CARD-2300).
    private static readonly CSharpParseOptions Release = new(LanguageVersion.CSharp13, preprocessorSymbols:
    [
        "TRACE", "RELEASE", "ANTIPHON_NATIVE_WINDOWS", "ANTIPHON_NATIVE_LINUX", "ANTIPHON_NATIVE_MACOS",
        "NET", "NET9_0", "NETCOREAPP", "NET5_0_OR_GREATER", "NET6_0_OR_GREATER", "NET7_0_OR_GREATER",
        "NET8_0_OR_GREATER", "NET9_0_OR_GREATER", "NETCOREAPP1_0_OR_GREATER", "NETCOREAPP1_1_OR_GREATER",
        "NETCOREAPP2_0_OR_GREATER", "NETCOREAPP2_1_OR_GREATER", "NETCOREAPP2_2_OR_GREATER",
        "NETCOREAPP3_0_OR_GREATER", "NETCOREAPP3_1_OR_GREATER",
    ]);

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
            foreach (var hit in hits)
            {
                var id = suites[0] + "|" + hit.Type;
                if (hit.Method == null)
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
                methodMarkers[at].Methods.Add(hit.Method);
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

    private sealed record Hit(string Type, string? Method);

    // Each physical line belongs to one innermost arm. Parent links identify its path, and Previous
    // links give exactly the earlier siblings that must yield to a selected elif or else.
    private sealed class Arm(BranchingDirectiveTriviaSyntax header, int line, Arm? parent, Arm? previous)
    {
        public BranchingDirectiveTriviaSyntax Header { get; } = header;
        public int Line { get; } = line;
        public Arm? Parent { get; } = parent;
        public Arm? Previous { get; } = previous;

        public SourceText Select(SourceText source)
        {
            var changes = new List<TextChange>();
            for (Arm? target = this; target != null; target = target.Parent)
                for (var arm = target; arm != null; arm = arm.Previous)
                    if (arm.Header is ConditionalDirectiveTriviaSyntax test)
                        changes.Add(new TextChange(test.Condition.Span, arm == target ? "true" : "false"));
            changes.Reverse();
            return source.WithChanges(changes);
        }

        public bool ActiveIn(Arm? actual)
        {
            for (Arm? expected = this; expected != null; expected = expected.Parent)
            {
                if (actual == null || !actual.Header.BranchTaken || actual.Line != expected.Line
                    || actual.Header.Kind() != expected.Header.Kind()) return false;
                actual = actual.Parent;
            }
            return actual == null;
        }
    }

    private readonly record struct Region(Arm? Arm, int LastJoin);

    private static Region[] IndexArms(SyntaxNode root, TextLineCollection lines)
    {
        var arms = new Region[lines.Count];
        if (!root.ContainsDirectives) return arms;
        Arm? current = null;
        var lastJoin = 0;
        var start = 0;
        foreach (var trivia in root.DescendantTrivia(node => node.ContainsDirectives))
        {
            if (!trivia.IsDirective) continue;
            var directive = trivia.GetStructure();
            if (directive is not (BranchingDirectiveTriviaSyntax or EndIfDirectiveTriviaSyntax)) continue;
            var line = lines.IndexOf(trivia.SpanStart);
            Array.Fill(arms, new Region(current, lastJoin), start, line - start);
            start = line;
            current = directive switch
            {
                IfDirectiveTriviaSyntax first => new Arm(first, line, current, null),
                BranchingDirectiveTriviaSyntax next => new Arm(next, line, current?.Parent, current),
                _ => current?.Parent,
            };
            // Nested groups in an inactive sibling cannot affect the selected arm.
            if (directive is EndIfDirectiveTriviaSyntax && (current == null || current.Header.BranchTaken))
                lastJoin = line + 1;
        }
        Array.Fill(arms, new Region(current, lastJoin), start, lines.Count - start);
        return arms;
    }

    // Disabled text recognizes directives even inside what would be a comment or string in
    // active code. Lex every arm together, replacing every possible directive line (including
    // ones hidden in Release) with a non-branching directive. If Roslyn sees each at its exact
    // offset, every arm starts and ends in ordinary code. Skipping any arm then preserves
    // the same boundaries. Otherwise no projection can establish ownership across this file.
    private static bool HasStableBoundaries(SourceText source, Region[] regions, int first)
    {
        var flat = new StringBuilder();
        var boundaries = new List<int>();
        for (var i = first; i < regions.Length; i++)
        {
            // Include each outer #endif, but omit unconditional code between groups.
            if (i > first && regions[i].Arm == null && regions[i - 1].Arm == null) continue;
            var line = source.Lines[i];
            var start = line.Start;
            while (start < line.End && SyntaxFacts.IsWhitespace(source[start])) start++;
            if (start < line.End && source[start] == '#')
            {
                boundaries.Add(flat.Length);
                flat.AppendLine("#warning");
            }
            else flat.Append(source.ToString(line.SpanIncludingLineBreak));
        }
        var seen = SyntaxFactory.ParseTokens(flat.ToString(), options: Release)
            .SelectMany(token => token.LeadingTrivia)
            .Where(trivia => trivia.IsKind(SyntaxKind.WarningDirectiveTrivia))
            .Select(trivia => trivia.SpanStart);
        return boundaries.SequenceEqual(seen);
    }

    private static (int Line, string Id)? FirstError(SyntaxNode root, TextLineCollection lines)
    {
        var error = root.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error && d.Id is not ("CS1029" or "CS1030"))
            .OrderBy(d => d.Location.SourceSpan.Start).FirstOrDefault();
        if (error == null) return null;
        var position = error.Location.SourceSpan.Start;
        // Roslyn places an unterminated raw string's diagnostic at EOF, possibly many lines after the opener.
        if (error.Id == "CS8997" && position > 0)
        {
            var token = root.FindToken(position - 1);
            position = token.Parent is InterpolatedStringTextSyntax { Parent: InterpolatedStringExpressionSyntax s }
                ? s.StringStartToken.SpanStart : token.SpanStart;
        }
        return (lines.IndexOf(position), error.Id);
    }

    private sealed record Candidate(int Line, int[] Columns);

    private static IReadOnlyCollection<Hit> ReadMarkers(string text, string path, bool exempt, List<string> problems)
    {
        const int maxPaths = 256;
        var source = SourceText.From(text);
        var root = CSharpSyntaxTree.ParseText(source, Release).GetRoot();
        var error = FirstError(root, source.Lines);
        var cutoff = error?.Line ?? source.Lines.Count;
        var arms = IndexArms(root, source.Lines);
        var pending = new Dictionary<Arm, List<Candidate>>();
        var hits = new SortedDictionary<int, Hit>();
        var issues = new List<(int Line, string Message)>();
        void Refuse(int line) => issues.Add((line, $"unsupported-conditional-marker:{path}:{line + 1}"));
        void Fail((int Line, string Id) bad) => issues.Add((bad.Line, $"lexer-failure:{path}:{bad.Line + 1}:{bad.Id}"));
        if (error is { } failure) Fail(failure);

        // Inventory once. A condition edit can move absolute offsets, but never a candidate's line or column.
        var inventory = Word.Matches(text).ToLookup(m => source.Lines.IndexOf(m.Index));
        var first = Array.FindIndex(arms, region => region.Arm != null);
        if (first >= 0 && first < cutoff && !HasStableBoundaries(source, arms, first))
        {
            Refuse(inventory.FirstOrDefault(words => words.Key >= first)?.Key ?? first);
            cutoff = first; // Only independently complete declarations before any conditional can count.
        }
        foreach (var words in inventory)
        {
            var line = words.Key;
            if (line >= cutoff) break;
            var start = source.Lines[line].Start;
            var candidate = new Candidate(line, words.Select(m => m.Index - start).ToArray());
            if (TryInspect(root, source, arms, candidate)) continue;
            if (arms[line].Arm is not { } arm)
            {
                Refuse(line);
                continue;
            }
            if (!pending.TryGetValue(arm, out var group))
            {
                if (pending.Count == maxPaths)
                {
                    Refuse(line);
                    pending.Clear();
                    break;
                }
                pending.Add(arm, group = []);
            }
            group.Add(candidate);
        }

        foreach (var (arm, candidates) in pending)
        {
            var view = arm.Select(source);
            var projected = CSharpSyntaxTree.ParseText(view, Release).GetRoot();
            if (FirstError(projected, view.Lines) is { } bad)
            {
                Fail(bad);
                continue;
            }
            var selected = IndexArms(projected, view.Lines);
            foreach (var candidate in candidates)
            {
                if (!arm.ActiveIn(selected[candidate.Line].Arm) || !TryInspect(projected, view, selected, candidate))
                    Refuse(candidate.Line);
            }
        }
        problems.AddRange(issues.OrderBy(i => i.Line).Select(i => i.Message).Distinct(StringComparer.Ordinal));
        return hits.Values;

        // False means the line is still disabled. Every active use is a hit, an exemption or a problem.
        bool TryInspect(SyntaxNode syntax, SourceText view, Region[] byLine, Candidate candidate)
        {
            var number = candidate.Line;
            var line = view.Lines[number];
            var raw = line.ToString();
            var trimmed = raw.TrimStart();
            var scan = exempt ? References.Replace(raw, m => new string(' ', m.Length)) : raw;
            foreach (var column in candidate.Columns)
            {
                var position = line.Start + column;
                var trivia = syntax.FindTrivia(position);
                if (trivia.IsKind(SyntaxKind.DisabledTextTrivia)) return false;
                if (scan[column] == ' ' || CommentLine(view, trivia, trimmed)) continue;

                // Match the actual name token. ContainsSkippedText on the whole list also sees
                // leading directive messages such as #error, outside the attribute's span.
                if (column != raw.Length - trimmed.Length + 1 || !trimmed.StartsWith("[" + Name + "(", StringComparison.Ordinal)
                    || syntax.FindToken(position).Parent is not IdentifierNameSyntax
                        { Parent: AttributeSyntax { Parent: AttributeListSyntax list } }
                    || list.Attributes.Count != 1 || list.Attributes[0].Name.SpanStart != position
                    || list.SpanStart != position - 1 || list.Span.End > line.End)
                {
                    issues.Add((number, $"marker-noncanonical:{path}:{number + 1}"));
                    break;
                }

                if (cutoff < view.Lines.Count && list.Parent!.Span.End >= view.Lines[cutoff].Start) continue;
                var method = list.Parent as MethodDeclarationSyntax;
                var owner = (method == null ? list.Parent : method.Parent) as TypeDeclarationSyntax;
                if (owner is not (ClassDeclarationSyntax or StructDeclarationSyntax or RecordDeclarationSyntax))
                {
                    issues.Add((number, $"marker-unparsed:{path}:{number + 1}"));
                    continue;
                }
                // A method needs a fixed prefix: every earlier choice must still enclose
                // the marker, so every view reaching it has the same containing types.
                // Keep the entire method in that region (a property can share its name).
                // A type marker needs only its own name in the same region as the list.
                var region = byLine[number];
                var end = method?.Span.End ?? owner.Identifier.Span.End;
                if ((method != null && region.LastJoin != 0) || region != byLine[view.Lines.IndexOf(end - 1)])
                {
                    Refuse(number);
                    continue;
                }
                hits[source.Lines[number].Start + column] = new Hit(owner.Identifier.ValueText, method?.Identifier.ValueText);
            }
            return true;
        }
    }

    private static bool CommentLine(SourceText source, SyntaxTrivia trivia, string trimmed)
    {
        if (trivia.Kind() is SyntaxKind.SingleLineCommentTrivia or SyntaxKind.SingleLineDocumentationCommentTrivia)
            return trimmed.StartsWith("//", StringComparison.Ordinal);
        if (trivia.Kind() is not (SyntaxKind.MultiLineCommentTrivia or SyntaxKind.MultiLineDocumentationCommentTrivia))
            return false;
        var start = trivia.FullSpan.Start;
        var line = source.Lines.GetLineFromPosition(start);
        return (trimmed.StartsWith('*') || trimmed.StartsWith("/*", StringComparison.Ordinal))
            && source.ToString(TextSpan.FromBounds(line.Start, start)).AsSpan().Trim().IsEmpty;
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
