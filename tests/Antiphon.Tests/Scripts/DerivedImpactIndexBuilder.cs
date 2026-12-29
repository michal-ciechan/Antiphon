using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Antiphon.TestSupport;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-1820. Committed reverse-reference index for the impacted-classes selector.
/// The selector reads the file. This builder parses tracked C# with no compilation.
/// </summary>
internal static class DerivedImpactIndexBuilder
{
    internal const int Cap = 25;
    // Grows with the test tree (2.0 MB at CARD-1729 Phase 9 batch z16; 2.5 MB at the 2026-12-27
    // merge of the release stamp, baseline, queue and publisher; 2.6 MB on 2026-12-29). The cap guards runaway growth.
    internal const int ByteLimit = 3_000_000;
    internal const int OwedFirstNames = 8;

    // A direct type use outranks a path or dotted script literal, which outranks a one-hop project reference.
    // Object creation is the strongest type use. Hand-listed classes yield cap slots to the others.
    private const int RankHop = 1;
    private const int RankPath = 2;
    private const int RankType = 3;
    private const int RankSpecific = 4;

    internal static readonly string[] Allowlist =
    [
        "Antiphon.sln",
        "Directory.Build.targets",
        "Directory.Build.props",
        "global.json",
    ];

    // Tests inject CRLF here. Serialization still writes LF; the value is only observed.
    internal static Func<string> NewLineSource { get; set; } = static () => Environment.NewLine;

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview, DocumentationMode.None);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        NewLine = "\n",
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly Regex DottedToken = new(
        @"[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)+",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal const string OverrideRelativePath = "tests/derived-impact-index-known-os-gated.txt";

    // CARD-1832. Lanes come from these declarations. A class attribute is shorthand for every
    // test method. A method attribute beside a class attribute does not override it.
    private static readonly Dictionary<string, PlatformDeclaration> PlatformNames = new(StringComparer.Ordinal)
    {
        ["LinuxOnly"] = PlatformDeclaration.LinuxOnly,
        ["LinuxOnlyAttribute"] = PlatformDeclaration.LinuxOnly,
        ["WindowsOnly"] = PlatformDeclaration.WindowsOnly,
        ["WindowsOnlyAttribute"] = PlatformDeclaration.WindowsOnly,
        ["HasLinuxSpecifics"] = PlatformDeclaration.HasLinuxSpecifics,
        ["HasLinuxSpecificsAttribute"] = PlatformDeclaration.HasLinuxSpecifics,
        ["HasWindowsSpecifics"] = PlatformDeclaration.HasWindowsSpecifics,
        ["HasWindowsSpecificsAttribute"] = PlatformDeclaration.HasWindowsSpecifics,
    };

    /// <summary>The index of the checkout at repoRoot. phase, when given, receives each phase's name and wall time in order.
    /// parsed, when given, may answer a tracked path with the root of a tree the caller already has; null means parse it here.</summary>
    internal static DerivedImpactIndex Build(string repoRoot, Action<string, TimeSpan>? phase = null, Func<string, SyntaxNode?>? parsed = null)
    {
        var lap = Stopwatch.StartNew();
        void Phase(string name)
        {
            phase?.Invoke(name, lap.Elapsed);
            lap.Restart();
        }

        var tracked = TrackedPaths(repoRoot);
        Phase("git-ls-files");
        var scans = ScanTracked(repoRoot, tracked, parsed);
        Phase("parse");
        var hits = CollectHits(scans, tracked);
        Phase("hits");

        var lanes = ClassifyLanes(scans, ReadOverrideNames(repoRoot));
        Phase("lanes");
        var windowsOnly = lanes.WindowsOnly;
        var linuxOnly = lanes.LinuxOnly;
        Console.WriteLine(
            "derived-impact windowsOnly count=" + windowsOnly.Count.ToString()
            + " linuxOnly count=" + linuxOnly.Count.ToString());

        var allow = new HashSet<string>(Allowlist, StringComparer.Ordinal);
        var handByPath = HandClassesByPath(repoRoot, hits.Keys);
        var capped = new List<CappedPath>();
        var edges = new List<ImpactEdge>();
        foreach (var path in hits.Keys.Order(StringComparer.Ordinal))
        {
            handByPath.TryGetValue(path, out var hand);
            var ranked = hits[path]
                .Select(pair => (Name: pair.Key, pair.Value.Rank, pair.Value.Count))
                .OrderBy(item => hand is not null && hand.Contains(item.Name) ? 1 : 0)
                .ThenByDescending(item => item.Rank)
                .ThenByDescending(item => item.Count)
                .ThenBy(item => item.Name, StringComparer.Ordinal)
                .ToArray();
            if (allow.Contains(path))
            {
                capped.Add(new CappedPath(path, ranked.Length, "allowlist", 0, null, null));
                continue;
            }

            if (ranked.Length > Cap)
            {
                var kept = ranked.Take(Cap).Select(item => item.Name).Order(StringComparer.Ordinal).ToArray();
                var remainder = ranked.Skip(Cap).Select(item => item.Name).ToArray();
                var first = remainder.Take(OwedFirstNames).ToArray();
                edges.Add(new ImpactEdge(path, kept));
                // The whole remainder too (ordinal): the qualification selection (impacted-classes --release-uncapped) runs it.
                capped.Add(new CappedPath(path, ranked.Length, "cap", remainder.Length, first, remainder.Order(StringComparer.Ordinal).ToArray()));
                continue;
            }

            edges.Add(new ImpactEdge(path, ranked.Select(item => item.Name).Order(StringComparer.Ordinal).ToArray()));
        }

        Phase("edges");
        var document = new IndexDocument
        {
            schema = 1,
            cap = Cap,
            byteLimit = ByteLimit,
            testProjects = tracked.Where(p => p.StartsWith("tests/", StringComparison.Ordinal) && p.EndsWith(".csproj", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal).ToArray(),
            allowlist = Allowlist,
            windowsOnly = windowsOnly.ToArray(),
            linuxOnly = linuxOnly.ToArray(),
            cappedPaths = capped.Select(row => new CappedDocument
            {
                path = row.Path,
                classes = row.Classes,
                reason = row.Reason,
                owed = row.Reason == "cap" ? row.Owed : null,
                first = row.Reason == "cap" ? row.First : null,
                owedClasses = row.Reason == "cap" ? row.OwedClasses : null,
            }).ToArray(),
            edges = edges.Select(row => new EdgeDocument
            {
                path = row.Path,
                classes = row.Classes.ToArray(),
            }).ToArray(),
        };
        if (NewLineSource() is null)
            throw new InvalidOperationException("newline source returned null.");
        var utf8 = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(document, JsonOptions) + "\n");
        if (utf8.Length > ByteLimit)
            throw new InvalidOperationException(
                "derived-impact index is " + utf8.Length.ToString() + " bytes, over the " + ByteLimit.ToString() + " limit.");

        Phase("serialize");
        return new DerivedImpactIndex(
            1, Cap, Allowlist, windowsOnly.ToArray(), linuxOnly.ToArray(), capped, edges, utf8);
    }

    internal static void Write(string repoRoot, DerivedImpactIndex index)
    {
        var path = Path.Combine(repoRoot, "tests", "derived-impact-index.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
                stream.Write(index.Utf8);
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            // Keep the write or move error if the temporary file also cannot be removed.
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    // In-memory lane classification. The agreement witness compares this with PlatformTaxonomy.Derive.
    internal static LaneSets ClassifyTexts(
        IReadOnlyList<(string Relative, string Text)> sources,
        IReadOnlyCollection<string> overrides)
    {
        var scans = new FileScan[sources.Count];
        for (var i = 0; i < sources.Count; i++)
            scans[i] = ScanText(sources[i].Relative, sources[i].Text);
        var names = new HashSet<string>(overrides, StringComparer.Ordinal);
        return ClassifyLanes(scans, names);
    }

    // Each override name must still be a test class and must not yet carry a platform attribute.
    internal static IReadOnlyList<OverrideInspection> InspectOverrides(string repoRoot)
    {
        var wanted = ReadOverrideNames(repoRoot).Order(StringComparer.Ordinal).ToArray();
        var bySimple = new Dictionary<string, List<ClassPiece>>(StringComparer.Ordinal);
        foreach (var piece in MergePieces(ScanAll(repoRoot, out _)).Values)
        {
            if (!bySimple.TryGetValue(piece.Simple, out var same))
            {
                same = [];
                bySimple[piece.Simple] = same;
            }

            same.Add(piece);
        }

        var rows = new List<OverrideInspection>(wanted.Length);
        foreach (var name in wanted)
        {
            if (!bySimple.TryGetValue(name, out var pieces))
            {
                rows.Add(new OverrideInspection(name, false, false));
                continue;
            }

            var declared = false;
            foreach (var piece in pieces)
            {
                if (piece.ClassConflict || piece.ClassDeclaration is not null)
                    declared = true;
                foreach (var method in piece.Methods)
                {
                    if (method.IsTest && (method.Conflict || method.Declaration != PlatformDeclaration.Unannotated))
                        declared = true;
                }
            }

            rows.Add(new OverrideInspection(name, true, declared));
        }

        return rows;
    }


    internal static ReleaseLegacyReader[] LegacyReaders(IReadOnlyDictionary<string, string> inputs)
    {
        var readers = new HashSet<ReleaseLegacyReader>();
        var paths = inputs.Keys.ToHashSet(StringComparer.Ordinal);
        var scans = inputs.Where(pair => IsWalkedSource(pair.Key)).Select(pair => ScanText(pair.Key, pair.Value)).ToArray();
        CollectHits(scans, paths, (path, name, kind) => readers.Add(new(path, name, kind)));
        if (inputs.TryGetValue("tests/impacted-classes.json", out var hand) && hand.Length > 0)
        {
            foreach (var (path, names) in ReadHandClasses(hand, paths))
                foreach (var name in names)
                    readers.Add(new(path, name, "hand"));
        }
        return readers.OrderBy(reader => reader.Path, StringComparer.Ordinal).ThenBy(reader => reader.Class, StringComparer.Ordinal)
            .ThenBy(reader => reader.Kind, StringComparer.Ordinal).ToArray();
    }

    private static Dictionary<string, Dictionary<string, Hit>> CollectHits(FileScan[] scans, HashSet<string> tracked,
        Action<string, string, string>? reader = null)
    {
        var bySimple = new Dictionary<string, List<Decl>>(StringComparer.Ordinal);
        var filesByFull = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var productionFiles = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var scan in scans)
        {
            foreach (var decl in scan.Decls)
            {
                if (!bySimple.TryGetValue(decl.Simple, out var same))
                {
                    same = [];
                    bySimple[decl.Simple] = same;
                }

                same.Add(decl);
                if (!filesByFull.TryGetValue(decl.Full, out var files))
                {
                    files = new HashSet<string>(StringComparer.Ordinal);
                    filesByFull[decl.Full] = files;
                }

                files.Add(decl.File);
                if (!decl.Production || decl.Full.IndexOf('.') < 0)
                    continue;
                if (!productionFiles.TryGetValue(decl.Full, out var produced))
                {
                    produced = [];
                    productionFiles[decl.Full] = produced;
                }

                if (!produced.Contains(decl.File))
                    produced.Add(decl.File);
            }
        }

        var uniqueBySimple = UniqueSimpleNames(bySimple);
        var productionNames = new HashSet<string>(productionFiles.Keys, StringComparer.Ordinal);
        var hits = new Dictionary<string, Dictionary<string, Hit>>(StringComparer.Ordinal);
        var hops = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var scan in scans)
        {
            foreach (var use in scan.Idents)
            {
                if (!uniqueBySimple.TryGetValue(use.Text, out var decls))
                    continue;
                filesByFull.TryGetValue(use.TestFull, out var ownFiles);
                var rank = use.Created ? RankSpecific : RankType;
                foreach (var decl in decls)
                {
                    RememberHop(hops, use.TestSimple, decl.File);
                    if (ownFiles is not null && ownFiles.Contains(decl.File))
                        continue;
                    AddHit(hits, decl.File, use.TestSimple, rank);
                }
            }

            foreach (var use in scan.DirectStrings)
                AddStringHits(hits, use.Text, use.TestSimple, tracked, productionFiles, productionNames, reader);
        }

        var stringHitsByFile = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var scan in scans)
        {
            var found = new HashSet<string>(StringComparer.Ordinal);
            foreach (var text in scan.Strings)
                CollectStringTargets(found, text, tracked, productionFiles, productionNames);
            stringHitsByFile[scan.Path] = [.. found];
        }

        foreach (var hop in hops)
        {
            foreach (var file in hop.Value)
            {
                if (!stringHitsByFile.TryGetValue(file, out var targets))
                    continue;
                foreach (var target in targets)
                {
                    AddHit(hits, target, hop.Key, RankHop);
                    reader?.Invoke(target, hop.Key, "legacy-type-reader");
                }
            }
        }
        return hits;
    }

    private static void AddStringHits(
        Dictionary<string, Dictionary<string, Hit>> hits,
        string raw,
        string testSimple,
        HashSet<string> tracked,
        Dictionary<string, List<string>> productionFiles,
        HashSet<string> productionNames,
        Action<string, string, string>? reader)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        CollectStringTargets(found, raw, tracked, productionFiles, productionNames);
        foreach (var path in found)
        {
            AddHit(hits, path, testSimple, RankPath);
            reader?.Invoke(path, testSimple, "legacy-literal-reader");
        }
    }

    private static void CollectStringTargets(
        HashSet<string> found,
        string raw,
        HashSet<string> tracked,
        Dictionary<string, List<string>> productionFiles,
        HashSet<string> productionNames)
    {
        var text = raw.Replace('\\', '/');
        if (text.Length >= 8 && tracked.Contains(text))
            found.Add(text);
        if (raw.IndexOf('.') < 0)
            return;
        foreach (var name in DottedNames(raw, productionNames))
        {
            if (!productionFiles.TryGetValue(name, out var files))
                continue;
            foreach (var file in files)
                found.Add(file);
        }
    }

    private static IEnumerable<string> DottedNames(string raw, HashSet<string> productionNames)
    {
        foreach (Match match in DottedToken.Matches(raw))
        {
            var parts = match.Value.Split('.');
            if (parts.Length < 2)
                continue;
            for (var start = 0; start < parts.Length - 1; start++)
            {
                for (var end = start + 1; end < parts.Length; end++)
                {
                    var candidate = string.Join('.', parts, start, end - start + 1);
                    if (productionNames.Contains(candidate))
                        yield return candidate;
                }
            }
        }
    }

    private static void RememberHop(Dictionary<string, HashSet<string>> hops, string testSimple, string file)
    {
        if (!hops.TryGetValue(testSimple, out var files))
        {
            files = new HashSet<string>(StringComparer.Ordinal);
            hops[testSimple] = files;
        }

        files.Add(file);
    }

    private static void AddHit(Dictionary<string, Dictionary<string, Hit>> hits, string path, string testSimple, int rank)
    {
        if (!hits.TryGetValue(path, out var names))
        {
            names = new Dictionary<string, Hit>(StringComparer.Ordinal);
            hits[path] = names;
        }

        if (!names.TryGetValue(testSimple, out var current))
            names[testSimple] = new Hit(rank, 1);
        else
            names[testSimple] = new Hit(Math.Max(current.Rank, rank), current.Count + 1);
    }

    // A hand row already selects its classes. Cap slots stay for classes the table does not name.
    private static Dictionary<string, HashSet<string>> HandClassesByPath(string repoRoot, IEnumerable<string> paths)
    {
        var table = Path.Combine(repoRoot, "tests", "impacted-classes.json");
        return File.Exists(table) ? ReadHandClasses(File.ReadAllText(table), paths)
            : new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
    }

    private static Dictionary<string, HashSet<string>> ReadHandClasses(string legacyTable, IEnumerable<string> paths)
    {
        var covered = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        using var document = JsonDocument.Parse(legacyTable);
        if (!document.RootElement.TryGetProperty("kinds", out var kinds) || kinds.ValueKind != JsonValueKind.Array)
            return covered;
        var matchers = new List<(Regex Pattern, string[] Classes)>();
        foreach (var kind in kinds.EnumerateArray())
        {
            var names = new List<string>();
            if (kind.TryGetProperty("classes", out var classes) && classes.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in classes.EnumerateArray())
                {
                    if (item.GetString() is { Length: > 0 } name)
                        names.Add(name);
                }
            }

            if (kind.TryGetProperty("methods", out var methods) && methods.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in methods.EnumerateArray())
                {
                    var text = item.GetString();
                    if (string.IsNullOrEmpty(text))
                        continue;
                    var slash = text.IndexOf('/');
                    names.Add(slash > 0 ? text[..slash] : text);
                }
            }

            if (!kind.TryGetProperty("globs", out var globs) || globs.ValueKind != JsonValueKind.Array)
                continue;
            var distinct = names.Distinct(StringComparer.Ordinal).ToArray();
            foreach (var glob in globs.EnumerateArray())
            {
                var pattern = glob.GetString();
                if (string.IsNullOrEmpty(pattern))
                    continue;
                matchers.Add((new Regex(GlobToRegex(pattern), RegexOptions.CultureInvariant | RegexOptions.Compiled), distinct));
            }
        }

        foreach (var path in paths)
        {
            HashSet<string>? hand = null;
            foreach (var (pattern, classes) in matchers)
            {
                if (!pattern.IsMatch(path))
                    continue;
                hand ??= new HashSet<string>(StringComparer.Ordinal);
                foreach (var name in classes)
                    hand.Add(name);
            }

            if (hand is not null)
                covered[path] = hand;
        }

        return covered;
    }

    private static string GlobToRegex(string glob)
    {
        var sb = new StringBuilder("^");
        for (var i = 0; i < glob.Length;)
        {
            if (i + 2 < glob.Length && glob.Substring(i, 3) == "**/")
            {
                sb.Append("(?:.*/)?");
                i += 3;
                continue;
            }

            if (i + 1 < glob.Length && glob.Substring(i, 2) == "**")
            {
                sb.Append(".*");
                i += 2;
                continue;
            }

            var c = glob[i];
            if (c == '*')
                sb.Append("[^/]*");
            else if (@"\.+()[]{}|^$?".Contains(c))
                sb.Append('\\').Append(c);
            else
                sb.Append(c);
            i++;
        }

        sb.Append('$');
        return sb.ToString();
    }

    internal static bool IsWalkedSource(string path) =>
        path.EndsWith(".cs", StringComparison.Ordinal)
        && (path.StartsWith("src/", StringComparison.Ordinal)
            || path.StartsWith("server/", StringComparison.Ordinal)
            || path.StartsWith("tests/", StringComparison.Ordinal));

    private static HashSet<string> TrackedPaths(string repoRoot)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("core.quotepath=false");
        start.ArgumentList.Add("ls-files");
        start.ArgumentList.Add("-c");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("git did not start.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException("git ls-files failed: " + stderr.Trim());

        var tracked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            tracked.Add(line.Replace('\\', '/'));
        return tracked;
    }

    private static FileScan[] ScanAll(string repoRoot, out HashSet<string> tracked)
    {
        tracked = TrackedPaths(repoRoot);
        return ScanTracked(repoRoot, tracked);
    }

    private static FileScan[] ScanTracked(string repoRoot, HashSet<string> tracked, Func<string, SyntaxNode?>? parsed = null)
    {
        var sources = new List<string>();
        foreach (var path in tracked)
        {
            if (IsWalkedSource(path))
                sources.Add(path);
        }

        var scans = new ConcurrentBag<FileScan>();
        Parallel.ForEach(
            sources,
            new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
            path => scans.Add(parsed?.Invoke(path) is { } root ? ScanRoot(path, root) : Scan(repoRoot, path)));
        return scans.ToArray();
    }

    private static FileScan Scan(string repoRoot, string relative)
    {
        var full = Path.Combine(repoRoot, relative.Replace('/', Path.DirectorySeparatorChar));
        return ScanText(relative, File.ReadAllText(full));
    }

    private static FileScan ScanText(string relative, string text) =>
        ScanRoot(relative, CSharpSyntaxTree.ParseText(text, ParseOptions, relative).GetRoot());

    private static FileScan ScanRoot(string relative, SyntaxNode root)
    {
        var scan = new FileScan(relative);
        new IndexSyntaxWalker(scan).Visit(root);
        return scan;
    }

    private sealed class IndexSyntaxWalker(FileScan scan) : CSharpSyntaxWalker
    {
        private readonly bool _testsFile = scan.Path.StartsWith("tests/", StringComparison.Ordinal);
        private readonly bool _productionFile = scan.Path.StartsWith("src/", StringComparison.Ordinal)
            || scan.Path.StartsWith("server/", StringComparison.Ordinal);
        private (string Full, string Simple)? _testOwner;

        public override void Visit(SyntaxNode? node)
        {
            switch (node)
            {
                case TypeDeclarationSyntax type when IsClassLike(type):
                    VisitDeclaration(type);
                    return;
                case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression):
                    VisitString(literal.Token.ValueText);
                    return;
                case IdentifierNameSyntax identifier when _testOwner is { } owner:
                    var name = identifier.Identifier.ValueText;
                    if (name.Length >= 3 && name != owner.Simple && CountsAsTypeUse(identifier))
                        scan.Idents.Add(new OwnedText(owner.Full, owner.Simple, name, IsObjectCreation(identifier)));
                    return;
                default:
                    base.Visit(node);
                    return;
            }
        }

        private void VisitDeclaration(TypeDeclarationSyntax type)
        {
            var full = FullName(type);
            var simple = type.Identifier.ValueText;
            scan.Decls.Add(new Decl(simple, full, scan.Path, _productionFile));
            var previous = _testOwner;
            if (simple.EndsWith("Tests", StringComparison.Ordinal))
            {
                _testOwner = (full, simple);
                if (_testsFile)
                    scan.Pieces.Add(CollectPiece(type, simple, full));
            }
            base.Visit(type);
            _testOwner = previous;
        }

        private void VisitString(string value)
        {
            if (string.IsNullOrEmpty(value) || (value.Length < 8 && value.IndexOf('.') < 0))
                return;
            scan.Strings.Add(value);
            if (_testOwner is { } owner)
                scan.DirectStrings.Add(new OwnedText(owner.Full, owner.Simple, value, false));
        }
    }

    // A simple name shared by two classes is not a type use: [Category] would otherwise
    // select every nested logger Category. Attribute names are not type edges.
    private static Dictionary<string, List<Decl>> UniqueSimpleNames(Dictionary<string, List<Decl>> bySimple)
    {
        var unique = new Dictionary<string, List<Decl>>(StringComparer.Ordinal);
        foreach (var pair in bySimple)
        {
            string? full = null;
            var same = true;
            foreach (var decl in pair.Value)
            {
                if (full is null)
                    full = decl.Full;
                else if (!string.Equals(full, decl.Full, StringComparison.Ordinal))
                {
                    same = false;
                    break;
                }
            }

            if (same && full is not null)
                unique[pair.Key] = pair.Value;
        }

        return unique;
    }

    private static bool CountsAsTypeUse(IdentifierNameSyntax ident)
    {
        if (IsAttributeName(ident))
            return false;
        if (ident.Parent is MemberAccessExpressionSyntax member && member.Expression == ident)
            return true;
        if (ident.Parent is ConditionalAccessExpressionSyntax access && access.Expression == ident)
            return true;
        return IsInTypePosition(ident);
    }

    private static bool IsAttributeName(SyntaxNode node)
    {
        for (var current = node; current is not null; current = current.Parent)
        {
            if (current.Parent is AttributeSyntax attribute && attribute.Name == current)
                return true;
            if (current.Parent is QualifiedNameSyntax or AliasQualifiedNameSyntax)
                continue;
            return false;
        }

        return false;
    }

    private static bool IsInTypePosition(SyntaxNode node)
    {
        var current = node;
        while (current.Parent is not null)
        {
            var parent = current.Parent;
            switch (parent)
            {
                case QualifiedNameSyntax qualified when qualified.Right == current:
                    current = parent;
                    continue;
                case AliasQualifiedNameSyntax alias when alias.Name == current:
                    current = parent;
                    continue;
                case TypeArgumentListSyntax:
                    return true;
                case NullableTypeSyntax nullable when nullable.ElementType == current:
                case ArrayTypeSyntax array when array.ElementType == current:
                case PointerTypeSyntax pointer when pointer.ElementType == current:
                case RefTypeSyntax refType when refType.Type == current:
                    current = parent;
                    continue;
                case TupleElementSyntax tuple when tuple.Type == current:
                case SimpleBaseTypeSyntax simple when simple.Type == current:
                case ObjectCreationExpressionSyntax created when created.Type == current:
                case ArrayCreationExpressionSyntax arrayCreated when arrayCreated.Type == current:
                case CastExpressionSyntax cast when cast.Type == current:
                case TypeOfExpressionSyntax typeOf when typeOf.Type == current:
                case DefaultExpressionSyntax fallback when fallback.Type == current:
                case VariableDeclarationSyntax variable when variable.Type == current:
                case ParameterSyntax parameter when parameter.Type == current:
                case PropertyDeclarationSyntax property when property.Type == current:
                case IndexerDeclarationSyntax indexer when indexer.Type == current:
                case EventDeclarationSyntax ev when ev.Type == current:
                case DelegateDeclarationSyntax del when del.ReturnType == current:
                case MethodDeclarationSyntax method when method.ReturnType == current:
                case OperatorDeclarationSyntax op when op.ReturnType == current:
                case ConversionOperatorDeclarationSyntax conversion when conversion.Type == current:
                case LocalFunctionStatementSyntax local when local.ReturnType == current:
                case ForEachStatementSyntax each when each.Type == current:
                case CatchDeclarationSyntax caught when caught.Type == current:
                case TypeConstraintSyntax constraint when constraint.Type == current:
                case DeclarationPatternSyntax declared when declared.Type == current:
                case TypePatternSyntax typePattern when typePattern.Type == current:
                case RecursivePatternSyntax recursive when recursive.Type == current:
                    return true;
                case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AsExpression) && binary.Right == current:
                    return true;
                default:
                    return false;
            }
        }

        return false;
    }

    private static bool IsObjectCreation(SyntaxNode node)
    {
        for (var current = node; current is not null; current = current.Parent)
        {
            if (current.Parent is QualifiedNameSyntax or AliasQualifiedNameSyntax)
                continue;
            return current.Parent is ObjectCreationExpressionSyntax created && created.Type == current;
        }

        return false;
    }

    private static LaneSets ClassifyLanes(IEnumerable<FileScan> scans, HashSet<string> overrides)
    {
        var windowsOnly = new SortedSet<string>(StringComparer.Ordinal);
        var linuxOnly = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var piece in MergePieces(scans).Values)
        {
            var label = PlatformTaxonomy.Derive(MembersOf(piece));
            // Temporary override until CARD-1832 annotates the class. The witness refuses a
            // name that is already declared, so this list cannot hide a real declaration.
            var forced = overrides.Contains(piece.Simple);
            if (forced || label.WindowsOnly)
                windowsOnly.Add(piece.Simple);
            else if (label.LinuxOnly)
                linuxOnly.Add(piece.Simple);
        }

        return new LaneSets(windowsOnly.ToArray(), linuxOnly.ToArray());
    }

    private static Dictionary<string, ClassPiece> MergePieces(IEnumerable<FileScan> scans)
    {
        var byFull = new Dictionary<string, ClassPiece>(StringComparer.Ordinal);
        foreach (var scan in scans)
        {
            foreach (var piece in scan.Pieces)
            {
                if (!byFull.TryGetValue(piece.Full, out var merged))
                {
                    byFull[piece.Full] = piece;
                    continue;
                }

                if (piece.ClassConflict || merged.ClassConflict)
                {
                    merged.ClassConflict = true;
                    merged.ClassDeclaration = null;
                }
                else if (piece.ClassDeclaration is PlatformDeclaration incoming)
                {
                    if (merged.ClassDeclaration is PlatformDeclaration existing && existing != incoming)
                    {
                        merged.ClassConflict = true;
                        merged.ClassDeclaration = null;
                    }
                    else
                    {
                        merged.ClassDeclaration = incoming;
                    }
                }

                merged.Methods.AddRange(piece.Methods);
            }
        }

        return byFull;
    }

    private static List<PlatformMember> MembersOf(ClassPiece piece)
    {
        var tests = new List<MethodFact>();
        foreach (var method in piece.Methods)
        {
            if (method.IsTest)
                tests.Add(method);
        }

        // A class attribute is shorthand for every test method. A method attribute beside it
        // does not override. Conflicting attributes on one declaration stay on both lanes.
        if (piece.ClassConflict)
            return [new PlatformMember(true, PlatformDeclaration.Unannotated)];

        if (piece.ClassDeclaration is PlatformDeclaration classDeclaration)
        {
            if (tests.Count == 0)
                return [new PlatformMember(true, classDeclaration)];
            var shorthand = new List<PlatformMember>(tests.Count);
            for (var i = 0; i < tests.Count; i++)
                shorthand.Add(new PlatformMember(true, classDeclaration));
            return shorthand;
        }

        var members = new List<PlatformMember>(tests.Count);
        foreach (var method in tests)
        {
            var declaration = method.Conflict ? PlatformDeclaration.Unannotated : method.Declaration;
            members.Add(new PlatformMember(true, declaration));
        }

        return members;
    }

    private static ClassPiece CollectPiece(TypeDeclarationSyntax type, string simple, string full)
    {
        var piece = new ClassPiece(simple, full);
        var classPlatform = ReadPlatform(type.AttributeLists);
        piece.ClassDeclaration = classPlatform.Declaration;
        piece.ClassConflict = classPlatform.Conflict;
        foreach (var method in type.Members.OfType<MethodDeclarationSyntax>())
        {
            if (!IsTestMethod(method))
                continue;
            var platform = ReadPlatform(method.AttributeLists);
            piece.Methods.Add(new MethodFact(true, platform.Declaration ?? PlatformDeclaration.Unannotated, platform.Conflict));
        }

        return piece;
    }

    private static bool IsTestMethod(MethodDeclarationSyntax method)
    {
        foreach (var list in method.AttributeLists)
        {
            if (list.Target is not null)
                continue;
            foreach (var attribute in list.Attributes)
            {
                var name = SimpleTypeName(attribute.Name);
                if (name is "Test" or "TestAttribute")
                    return true;
            }
        }

        return false;
    }

    private readonly record struct PlatformRead(PlatformDeclaration? Declaration, bool Conflict);

    private static PlatformRead ReadPlatform(SyntaxList<AttributeListSyntax> lists)
    {
        PlatformDeclaration? found = null;
        var conflict = false;
        foreach (var list in lists)
        {
            if (list.Target is not null)
                continue;
            foreach (var attribute in list.Attributes)
            {
                var name = SimpleTypeName(attribute.Name);
                if (name is null || !PlatformNames.TryGetValue(name, out var declaration))
                    continue;
                if (found is null)
                    found = declaration;
                else if (found != declaration)
                    conflict = true;
            }
        }

        if (conflict)
            return new PlatformRead(null, true);
        return new PlatformRead(found, false);
    }

    private static HashSet<string> ReadOverrideNames(string repoRoot)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var path = Path.Combine(repoRoot, OverrideRelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path))
            return names;
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;
            names.Add(line);
        }

        return names;
    }

    private static string? SimpleTypeName(TypeSyntax type)
    {
        switch (type)
        {
            case IdentifierNameSyntax ident:
                return ident.Identifier.ValueText;
            case GenericNameSyntax generic:
                return generic.Identifier.ValueText;
            case QualifiedNameSyntax qualified:
                return qualified.Right.Identifier.ValueText;
            case AliasQualifiedNameSyntax alias:
                return alias.Name.Identifier.ValueText;
            case NullableTypeSyntax nullable:
                return SimpleTypeName(nullable.ElementType);
            default:
                return null;
        }
    }

    private static bool IsClassLike(TypeDeclarationSyntax type)
    {
        if (type is ClassDeclarationSyntax)
            return true;
        if (type is not RecordDeclarationSyntax record)
            return false;
        return !record.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword);
    }

    private static string FullName(TypeDeclarationSyntax type)
    {
        var segments = new List<string> { type.Identifier.ValueText };
        for (var parent = type.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is TypeDeclarationSyntax enclosing)
                segments.Add(enclosing.Identifier.ValueText);
            else if (parent is BaseNamespaceDeclarationSyntax ns)
                segments.Add(ns.Name.ToString());
        }

        segments.Reverse();
        return string.Join(".", segments);
    }

    private sealed class FileScan(string path)
    {
        public string Path { get; } = path;
        public List<Decl> Decls { get; } = [];
        public List<string> Strings { get; } = [];
        public List<OwnedText> DirectStrings { get; } = [];
        public List<OwnedText> Idents { get; } = [];
        public List<ClassPiece> Pieces { get; } = [];
    }

    private sealed class ClassPiece(string simple, string full)
    {
        public string Simple { get; } = simple;
        public string Full { get; } = full;
        public PlatformDeclaration? ClassDeclaration { get; set; }
        public bool ClassConflict { get; set; }
        public List<MethodFact> Methods { get; } = [];
    }

    private readonly record struct MethodFact(bool IsTest, PlatformDeclaration Declaration, bool Conflict);

    private readonly record struct Decl(string Simple, string Full, string File, bool Production);

    private readonly record struct OwnedText(string TestFull, string TestSimple, string Text, bool Created);

    private readonly record struct Hit(int Rank, int Count);

    private sealed class IndexDocument
    {
        public int schema { get; set; }
        public int cap { get; set; }
        public int byteLimit { get; set; }
        public string[] testProjects { get; set; } = [];
        public string[] allowlist { get; set; } = [];
        public string[] windowsOnly { get; set; } = [];
        public string[] linuxOnly { get; set; } = [];
        public CappedDocument[] cappedPaths { get; set; } = [];
        public EdgeDocument[] edges { get; set; } = [];
    }

    private sealed class CappedDocument
    {
        public string path { get; set; } = "";
        public int classes { get; set; }
        public string reason { get; set; } = "";
        public int? owed { get; set; }
        public string[]? first { get; set; }
        public string[]? owedClasses { get; set; }
    }

    private sealed class EdgeDocument
    {
        public string path { get; set; } = "";
        public string[] classes { get; set; } = [];
    }
}

internal readonly record struct CappedPath(string Path, int Classes, string Reason, int Owed, string[]? First, string[]? OwedClasses);

internal readonly record struct ImpactEdge(string Path, IReadOnlyList<string> Classes);
internal readonly record struct ReleaseLegacyReader(string Path, string Class, string Kind);

internal readonly record struct LaneSets(IReadOnlyList<string> WindowsOnly, IReadOnlyList<string> LinuxOnly);

internal readonly record struct OverrideInspection(string Name, bool Found, bool Declared);

internal sealed record DerivedImpactIndex(
    int Schema,
    int Cap,
    IReadOnlyList<string> Allowlist,
    IReadOnlyList<string> WindowsOnly,
    IReadOnlyList<string> LinuxOnly,
    IReadOnlyList<CappedPath> CappedPaths,
    IReadOnlyList<ImpactEdge> Edges,
    byte[] Utf8);
