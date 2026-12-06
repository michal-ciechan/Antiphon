using System.Collections;
using System.Text.RegularExpressions;
using Antiphon.Nightly;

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

    // CARD-1711 A-2: C# lines end at CR LF, CR, LF, U+2028, U+2029 or U+0085.
    private static readonly Regex LineEnd = new("\r\n|[\r\n\u2028\u2029\u0085]");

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
            // Line-based and fail closed. A line whose trimmed text starts with the canonical marker is a marker; a line
            // that starts with // is a comment line, and so is one that starts with /* unless a */ precedes the token (the
            // comment closed and code follows). CARD-1707: the block-comment state is carried across lines (strings and
            // char literals skipped), so a line that starts with * is a comment line only inside a block comment that
            // opened at the start of its line; any other line inside an open block comment, or inside a multi-line string,
            // that names the token fails closed instead of counting. Any other line (and any second use on a marker line)
            // that names the whole-word token fails closed; an exempt file strips its reference forms first.
            // A lexical failure is reported at its source. Only lines before the incomplete token can supply markers.
            var lines = LineEnd.Split(text);
            var exempt = exemptFiles.Contains(rel, StringComparer.Ordinal);
            var hits = new List<int>();
            var states = LineStates(string.Join("\n", lines));
            if (states.Failure is { } failure)
                problems.Add($"lexer-failure:{rel}:{failure.Line}:{failure.Construct}");
            for (var i = 0; i < states.ScannableLineCount; i++)
            {
                var line = lines[i];
                var trimmed = line.Trim();
                var scan = line;
                if (states.Modes[i] == Mode.Block)
                {
                    var close = line.IndexOf("*/", StringComparison.Ordinal);
                    if (close < 0 || !Word.IsMatch(line.Substring(close + 2)))
                    {
                        if (Word.IsMatch(line) && !(states.AtStart[i] && (trimmed.StartsWith('*') || trimmed.StartsWith("/*", StringComparison.Ordinal))))
                            problems.Add("marker-noncanonical:" + rel + ":" + (i + 1));
                        continue;
                    }
                    if (exempt) scan = References.Replace(line, "");
                }
                else if (states.Modes[i] != Mode.Code)
                {
                    if (exempt) scan = References.Replace(line, "");
                }
                else if (trimmed.StartsWith("[" + Name + "(", StringComparison.Ordinal))
                {
                    hits.Add(i);
                    scan = Marker.Replace(line, "");
                    if (scan == line) scan = trimmed.Substring(("[" + Name).Length);
                }
                else if (trimmed.StartsWith("//", StringComparison.Ordinal) || (trimmed.StartsWith("/*", StringComparison.Ordinal) && !ClosedThenToken.IsMatch(trimmed)))
                {
                    continue;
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

    /// <summary>The lexical state at the start of a line.</summary>
    internal enum Mode { Code, String, Block }

    internal sealed record ScanFailure(int Line, string Construct);
    internal sealed record States(Mode[] Modes, bool[] AtStart, int ScannableLineCount, ScanFailure? Failure);

    // The census reads all preprocessor branches. It skips directive text but still visits the source between directives.
    // Callers normalize line endings to LF. A complete token owns every line start it spans, including its holes.
    internal static States LineStates(string text)
    {
        var starts = new List<int> { 0 };
        for (var offset = text.IndexOf('\n'); offset >= 0; offset = text.IndexOf('\n', offset + 1))
            starts.Add(offset + 1);

        var modes = new Mode[starts.Count];
        var atStart = new bool[starts.Count];
        var lexer = new Lexer(text);
        var line = 0;
        while (lexer.Offset < text.Length)
        {
            var start = lexer.Offset;
            while (line + 1 < starts.Count && starts[line + 1] <= start)
                line++;

            Mode mode;
            try
            {
                mode = lexer.ReadCodeToken();
            }
            catch (LexicalException error)
            {
                var failureLine = starts.BinarySearch(error.Offset);
                if (failureLine < 0)
                    failureLine = ~failureLine - 1;
                return new States(modes, atStart, line, new ScanFailure(failureLine + 1, error.Construct));
            }

            if (mode == Mode.Code || line + 1 == starts.Count || starts[line + 1] >= lexer.Offset)
                continue;

            var firstText = text.AsSpan(starts[line], start - starts[line]).Trim().IsEmpty;
            while (line + 1 < starts.Count && starts[line + 1] < lexer.Offset)
            {
                line++;
                modes[line] = mode;
                atStart[line] = firstText;
            }
        }
        return new States(modes, atStart, starts.Count, null);
    }

    private enum LiteralKind { Regular, Verbatim, Raw, Character }

    private sealed class LexicalException(int offset, string construct) : Exception
    {
        public int Offset { get; } = offset;
        public string Construct { get; } = construct;
    }

    // Only lexical boundaries are relevant. Expressions inside holes need delimiter balance, not a C# syntax tree.
    private sealed class Lexer(string text)
    {
        public int Offset { get; private set; }

        private bool AtEnd => Offset == text.Length;
        private char Current => text[Offset];
        private char Next => Offset + 1 < text.Length ? text[Offset + 1] : '\0';

        public Mode ReadCodeToken()
        {
            var start = Offset;
            switch (Current)
            {
                case '/' when Next == '/':
                case '#' when StartsDirective():
                    var newline = text.IndexOf('\n', Offset);
                    Offset = newline < 0 ? text.Length : newline;
                    return Mode.Code;

                case '/' when Next == '*':
                    var close = text.IndexOf("*/", Offset + 2, StringComparison.Ordinal);
                    if (close < 0)
                        throw new LexicalException(start, "block comment");
                    Offset = close + 2;
                    return Mode.Block;

                case '\'':
                    Offset++;
                    ReadLiteralText(start, LiteralKind.Character, 1, 0);
                    return Mode.String;

                case '"':
                case '$':
                case '@':
                    return ReadString();

                default:
                    Offset++;
                    return Mode.Code;
            }
        }

        private bool StartsDirective()
        {
            var previous = Offset - 1;
            while (previous >= 0 && text[previous] != '\n' && char.IsWhiteSpace(text[previous]))
                previous--;
            return previous < 0 || text[previous] == '\n';
        }

        private Mode ReadString()
        {
            var start = Offset;
            var verbatim = Current == '@';
            if (verbatim)
                Offset++;

            // Consume a dollar run once even when it does not introduce a literal.
            var dollars = Count('$');
            Offset += dollars;
            if (!verbatim && dollars > 0 && !AtEnd && Current == '@' && Next == '"')
            {
                verbatim = true;
                Offset++;
            }
            if (AtEnd || Current != '"')
                return Mode.Code;

            var quotes = verbatim ? 1 : Count('"');
            var kind = verbatim ? LiteralKind.Verbatim : quotes >= 3 ? LiteralKind.Raw : LiteralKind.Regular;
            if (kind != LiteralKind.Raw)
            {
                if (dollars > 1)
                    throw new LexicalException(start, "string delimiter");
                quotes = 1;
            }

            Offset += quotes;
            ReadLiteralText(start, kind, quotes, dollars);
            return Mode.String;
        }

        private void ReadLiteralText(int start, LiteralKind kind, int quotes, int dollars, bool format = false)
        {
            var quote = kind == LiteralKind.Character ? '\'' : '"';
            var singleLine = kind is LiteralKind.Regular or LiteralKind.Character;
            var construct = format ? "interpolation format" : kind switch
            {
                LiteralKind.Character => "character literal",
                LiteralKind.Verbatim => "verbatim string",
                LiteralKind.Raw => "raw string",
                _ => "string",
            };

            while (!AtEnd)
            {
                var current = Current;
                if (singleLine && current == '\\')
                {
                    Offset++;
                    if (AtEnd || Current == '\n')
                        break;
                    Offset++;
                }
                else if (singleLine && current == '\n')
                {
                    break;
                }
                else if (current == quote)
                {
                    if (kind == LiteralKind.Raw)
                    {
                        var count = Count(quote);
                        Offset += count;
                        if (count < quotes)
                            continue;
                        if (count > quotes)
                            break;
                    }
                    else
                    {
                        Offset++;
                        if (kind == LiteralKind.Verbatim && !AtEnd && Current == quote)
                        {
                            Offset++;
                            continue;
                        }
                    }
                    if (format)
                        break;
                    return;
                }
                else if (dollars > 0 && current is '{' or '}')
                {
                    if (format)
                    {
                        var count = Count(current);
                        if (current == '}' && count >= dollars)
                        {
                            Offset += dollars;
                            return;
                        }
                        if (count >= dollars)
                            break;
                        Offset += count;
                    }
                    else
                    {
                        ReadBraces(kind, quotes, dollars);
                    }
                }
                else
                {
                    Offset++;
                }
            }
            throw new LexicalException(start, construct);
        }

        private void ReadBraces(LiteralKind kind, int quotes, int dollars)
        {
            var open = Current == '{';
            var count = Count(Current);
            if (kind == LiteralKind.Raw)
            {
                // When a raw opening run is longer than the delimiter, its leading braces are literal.
                if (count < dollars)
                {
                    Offset += count;
                    return;
                }
                if (!open || count - dollars >= dollars)
                    throw new LexicalException(Offset, "raw interpolation delimiter");
                Offset += count - dollars;
            }
            else
            {
                Offset += count - count % 2;
                if (count % 2 == 0)
                    return;
                if (!open)
                    throw new LexicalException(Offset, "interpolation delimiter");
            }

            var holeStart = Offset;
            Offset += dollars;
            ReadHole(holeStart, kind, quotes, dollars);
        }

        private void ReadHole(int start, LiteralKind kind, int quotes, int dollars)
        {
            if (!System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
                throw new LexicalException(start, "interpolation nesting");

            Stack<char>? closers = null;
            while (!AtEnd)
            {
                switch (Current)
                {
                    case '{':
                    case '(':
                    case '[':
                        (closers ??= new()).Push(Current switch { '{' => '}', '(' => ')', _ => ']' });
                        Offset++;
                        break;

                    case '}' when closers is null || closers.Count == 0:
                        if (Count('}') < dollars)
                            throw new LexicalException(start, "interpolation hole");
                        Offset += dollars;
                        return;

                    case '}':
                    case ')':
                    case ']':
                        if (closers == null || !closers.TryPop(out var closer) || closer != Current)
                            throw new LexicalException(start, "interpolation hole");
                        Offset++;
                        break;

                    case ':' when closers is null || closers.Count == 0:
                        Offset++;
                        ReadLiteralText(start, kind, quotes, dollars, format: true);
                        return;

                    default:
                        ReadCodeToken();
                        break;
                }
            }
            throw new LexicalException(start, "interpolation hole");
        }

        private int Count(char value)
        {
            var end = Offset;
            while (end < text.Length && text[end] == value)
                end++;
            return end - Offset;
        }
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
