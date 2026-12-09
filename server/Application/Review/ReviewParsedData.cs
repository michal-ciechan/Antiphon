using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #211: a reader unit's parse calls and the keys they read.</summary>
internal sealed record ReviewParsedReader(ReviewVerifyUnits.Unit Unit, IReadOnlyList<string> Keys);

/// <summary>GitHub #211: a file at the head that writes keys a reader parses, and the units that write them.</summary>
internal sealed record ReviewParsedProducer(string Path, IReadOnlyList<ReviewVerifyUnits.Unit> Units, IReadOnlyList<string> Keys, int Chars);

/// <summary>GitHub #211: how a producer search ended: the producers found, and how many source files it read of how many.</summary>
internal sealed record ReviewParsedProducerSearch(IReadOnlyList<ReviewParsedProducer> Producers, int Scanned, int Sources)
{
    public bool Capped => Scanned < Sources;
}

/// <summary>
/// GitHub #211: the code that writes the serialized data a reader parses, and the throw sites that reach a changed failure handler.
/// A reader and its writer share no symbol (only a key as a string literal, or a DTO property's JSON name), so the related-file
/// discovery (imports, tests, symbol references) never links them; this links them by the keys.
/// </summary>
internal static partial class ReviewParsedData
{
    /// <summary>The most keys one search looks for.</summary>
    internal const int MaxKeys = 24;

    /// <summary>The most producer units kept per producer file.</summary>
    internal const int MaxUnitsPerProducer = 4;

    /// <summary>
    /// The keys <paramref name="unit"/> reads through parse calls: <c>TryGetProperty("key", ...)</c>, <c>GetProperty("key")</c>,
    /// <c>GetValue&lt;T&gt;("key")</c> (also through a same-file string constant or <c>nameof</c>), and, in a file that parses
    /// JSON or YAML, <c>["key"]</c> indexers and <c>.get("key")</c>.
    /// </summary>
    internal static IReadOnlyList<string> ReadKeys(ReviewVerifyUnits.Unit unit, string fileText)
    {
        var text = unit.Source[unit.Start..unit.End];
        var keys = new List<string>();
        foreach (Match match in PropertyRead().Matches(text))
            Add(match.Groups["key"].Value);
        foreach (Match match in PropertyReadByName().Matches(text))
        {
            var name = match.Groups["id"].Value;
            if (Regex.Match(fileText, $@"\b(?:const\s+string|static\s+readonly\s+string)\s+{Regex.Escape(name)}\s*=\s*""(?<v>[^""\\\r\n]{{1,64}})""")
                is { Success: true } constant)
                Add(constant.Groups["v"].Value);
        }

        foreach (Match match in PropertyReadByNameof().Matches(text))
            Add(CamelCase(match.Groups["id"].Value));
        if (ParsesData().IsMatch(fileText))
        {
            foreach (Match match in IndexerRead().Matches(text))
                Add(match.Groups["key"].Value);
            foreach (Match match in GetRead().Matches(text))
                Add(match.Groups["key"].Value);
        }

        return keys;

        void Add(string key)
        {
            if (key.Length >= 2 && keys.Count < MaxKeys && !keys.Contains(key, StringComparer.Ordinal))
                keys.Add(key);
        }
    }

    /// <summary>
    /// The offsets in <paramref name="text"/> that write one of <paramref name="keys"/>, with the key: <c>Utf8JsonWriter</c> writes
    /// (<c>WriteNull("key")</c>, <c>WriteString</c>, <c>WriteNumber</c>, <c>WritePropertyName</c>...), JSON-name attributes and tags,
    /// <c>["key"] = </c> and <c>.Add("key", </c> sets, <c>"key":</c> literals, and, in a file that serializes, DTO properties with the
    /// key as their (camel-cased) JSON name.
    /// </summary>
    internal static IReadOnlyList<(int Offset, string Key)> Writes(string text, IReadOnlyCollection<string> keys)
    {
        var found = new List<(int, string)>();
        var serializes = Serializes().IsMatch(text);
        foreach (var key in keys)
        {
            if (!text.Contains(key, StringComparison.OrdinalIgnoreCase))
                continue;
            var quoted = Regex.Escape(key);
            var pattern = $@"\bWrite\w*\(\s*""{quoted}""|\bJsonProperty(?:Name)?\(\s*""{quoted}""|@JsonProperty\(\s*(?:value\s*=\s*)?""{quoted}"""
                + $@"|@SerializedName\(\s*""{quoted}""|json:""{quoted}[,""]|\[\s*[""']{quoted}[""']\s*\]\s*=(?!=)|\.Add\(\s*""{quoted}""\s*,"
                + $@"|[""']{quoted}[""']\s*:(?!:)";
            foreach (Match match in Regex.Matches(text, pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                found.Add((match.Index, key));
            if (serializes)
            {
                var property = $@"\bpublic\s+[\w<>\[\]?,. ]+?\s+(?<name>{Regex.Escape(PascalCase(key))}|{quoted})\s*\{{\s*get";
                foreach (Match match in Regex.Matches(text, property, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                    found.Add((match.Groups["name"].Index, key));
            }
        }

        return found;
    }

    /// <summary>
    /// The files at the head that write a key one of <paramref name="readers"/> reads: up to <paramref name="scanFiles"/> source
    /// files (not tests, not <paramref name="exclude"/>), nearest to the readers first, and of those the <paramref name="maxFiles"/>
    /// writing the most keys, each with its writing units.
    /// </summary>
    internal static async Task<ReviewParsedProducerSearch> SearchAsync(ReviewWalk walk, IReadOnlyList<(string Path, ReviewParsedReader Reader)> readers,
        IReadOnlyList<string> headPaths, IReadOnlySet<string> exclude, int maxFiles, int scanFiles, CancellationToken ct)
    {
        var keys = readers.SelectMany(r => r.Reader.Keys).Distinct(StringComparer.Ordinal).Take(MaxKeys).ToList();
        if (keys.Count == 0 || maxFiles <= 0)
            return new([], 0, 0);
        var readerPaths = readers.Select(r => r.Path).Distinct(StringComparer.Ordinal).ToList();
        var sources = headPaths.Where(p => ReviewRelatedFiles.IsSource(p) && !ReviewRelatedFiles.IsTest(p) && !exclude.Contains(p)).ToList();
        var ordered = sources.OrderByDescending(p => readerPaths.Max(r => SharedSegments(r, p))).ThenBy(p => p, StringComparer.Ordinal)
            .Take(Math.Max(0, scanFiles)).ToList();
        var hits = new List<(string Path, string Text, IReadOnlyList<(int Offset, string Key)> Writes, int Near)>();
        foreach (var path in ordered)
        {
            string? text;
            try
            {
                text = await walk.ReadReviewFileAsync(walk.WholeRange.HeadSha, path, ct);
            }
            catch (CodeHostException)
            {
                continue;
            }

            if (text is null || text.Length > 256_000 || text.Contains('\0'))
                continue;
            text = text.ReplaceLineEndings("\n");
            if (Writes(text, keys) is { Count: > 0 } writes)
                hits.Add((path, text, writes, readerPaths.Max(r => SharedSegments(r, path))));
        }

        var producers = new List<ReviewParsedProducer>();
        foreach (var hit in hits.OrderByDescending(h => h.Writes.Select(w => w.Key).Distinct().Count()).ThenByDescending(h => h.Near)
                     .ThenBy(h => h.Path, StringComparer.Ordinal).Take(maxFiles))
        {
            var document = await walk.ContextDocumentAsync(hit.Path, ct);
            var units = document is null ? [] : document.Units
                .Where(u => hit.Writes.Any(w => w.Offset >= u.Start && w.Offset < u.End))
                .OrderByDescending(u => hit.Writes.Count(w => w.Offset >= u.Start && w.Offset < u.End)).ThenBy(u => u.Start)
                .Take(MaxUnitsPerProducer).OrderBy(u => u.Start).ToList();
            producers.Add(new(hit.Path, units, hit.Writes.Select(w => w.Key).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
                hit.Text.Length));
        }

        return new(producers, ordered.Count, sources.Count);
    }

    /// <summary>The most characters of producer units one finding's verifier input holds.</summary>
    internal const int MaxVerifyProducerChars = 12_000;

    /// <summary>
    /// GitHub #211: the producer units the verifier gets for each finding about a parsed value: a finding in a reader file whose line
    /// is in a unit that parses a key, or whose text names a key that file's readers parse. With the run's context plan they are
    /// the plan's producers of those keys (the same units the packs hold); without one (the plan off, per-check packs) the
    /// finding's reader unit is searched the same way. Empty when <c>Review:ContextPlan:ProducerMaxFiles</c> is 0 or the host
    /// reads no files.
    /// </summary>
    internal static async Task<IReadOnlyList<ReviewUnitContext>> VerifyContextsAsync(ReviewWalk walk, IReadOnlyList<FindingCandidate> candidates,
        ReviewContextPlanSettings settings, CancellationToken ct)
    {
        if (settings.ProducerMaxFiles <= 0 || !walk.Host.Capabilities.CanReadFiles || candidates.Count == 0)
            return [];
        var plan = ReviewContextPlanSteps.PlanOf(walk)?.Producers;
        IReadOnlyList<string>? headPaths = null;
        var searched = new Dictionary<string, ReviewParsedProducerSearch>(StringComparer.Ordinal);
        var contexts = new List<ReviewUnitContext>();
        foreach (var finding in candidates.Where(c => ReviewRelatedFiles.IsSource(c.File)))
        {
            var mentioned = ReviewVerifyUnits.Words($"{finding.Title}\n{finding.Body}\n{finding.Anchor}\n{finding.Hunk}");
            var producers = new List<(string Path, IReadOnlyList<ReviewVerifyUnits.Unit> Units, IReadOnlyList<string> Keys)>();
            if (plan is not null)
            {
                var keys = plan.Readers.Where(r => r.Path == finding.File)
                    .SelectMany(r => finding.Line >= r.StartLine && finding.Line <= r.EndLine ? r.Keys : r.Keys.Where(mentioned.Contains))
                    .ToHashSet(StringComparer.Ordinal);
                foreach (var producer in plan.Producers.Where(p => p.Keys.Any(keys.Contains)))
                {
                    var wanted = producer.Units.Select(u => u.Id).ToHashSet(StringComparer.Ordinal);
                    var units = (await walk.ContextDocumentAsync(producer.Path, ct))?.Units.Where(u => wanted.Contains(u.Id)).ToList() ?? [];
                    if (units.Count > 0)
                        producers.Add((producer.Path, units, producer.Keys.Where(keys.Contains).ToList()));
                }
            }
            else
            {
                if (await walk.ContextDocumentAsync(finding.File, ct) is not { } document)
                    continue;
                var reader = document.Units.FirstOrDefault(u => finding.Line >= u.StartLine && finding.Line <= u.EndLine);
                IReadOnlyList<string> keys = reader is null ? [] : ReadKeys(reader, document.Text);
                if (keys.Count == 0)
                    continue;
                try
                {
                    headPaths ??= await walk.TemplateHeadPathsAsync(ct);
                }
                catch (CodeHostException)
                {
                    headPaths = null;
                }

                if (headPaths is null)
                    continue;
                var key = finding.File + "\n" + string.Join("\n", keys);
                if (!searched.TryGetValue(key, out var found))
                    searched[key] = found = await SearchAsync(walk, [(finding.File, new ReviewParsedReader(reader!, keys))], headPaths,
                        new HashSet<string>(StringComparer.Ordinal) { finding.File }, settings.ProducerMaxFiles, settings.ProducerScanFiles, ct);
                producers.AddRange(found.Producers.Where(p => p.Units.Count > 0).Select(p => (p.Path, p.Units, p.Keys)));
            }

            if (producers.Count == 0)
                continue;
            var text = new System.Text.StringBuilder()
                .Append("Code at the reviewed head that writes the serialized data ").Append(finding.File).Append(" parses (keys: ")
                .Append(string.Join(", ", producers.SelectMany(p => p.Keys).Distinct(StringComparer.Ordinal))).Append(").\n");
            var selected = new List<ReviewSelectedUnit>();
            foreach (var (path, units, _) in producers)
            {
                foreach (var unit in units)
                {
                    var block = unit.Header + unit.Source[unit.Start..unit.End];
                    if (text.Length + block.Length + 1 > MaxVerifyProducerChars)
                        break;
                    text.Append('\n').Append(block);
                    selected.Add(new(unit.Id, unit.Kind, unit.Name, path, unit.StartLine, unit.EndLine, unit.Tokens, 0, false));
                }
            }

            if (selected.Count > 0)
                contexts.Add(new ReviewUnitContext(text.ToString(), new ReviewFindingContext(finding.Cid, Scorer, selected)));
        }

        return contexts;
    }

    /// <summary>The scorer name a finding's producer units are recorded under (<c>contextSelections</c> on the verify output).</summary>
    internal const string Scorer = "producers";

    /// <summary>
    /// GitHub #211: whether a changed line changes how a failure is classified: a <c>catch</c> or <c>except</c> (made broader or
    /// narrower), a log level, or a failed, skipped or "could not run" state.
    /// </summary>
    internal static bool ChangesFailureClassification(string line) => FailureClassification().IsMatch(line);

    /// <summary>The names a unit calls (<c>Name(</c>), keywords left out.</summary>
    internal static IReadOnlySet<string> Callees(ReviewVerifyUnits.Unit unit) =>
        Call().Matches(unit.Source[unit.Start..unit.End]).Select(m => m.Groups["name"].Value)
            .Where(n => !Keywords.Contains(n)).ToHashSet(StringComparer.Ordinal);

    /// <summary>Whether a unit can throw on its input: a <c>throw</c> or <c>raise</c>, a parse, or a typed JSON read.</summary>
    internal static bool HasThrowSite(ReviewVerifyUnits.Unit unit) => ThrowSite().IsMatch(unit.Source[unit.Start..unit.End]);

    /// <summary>A unit's member name (the last segment of its name).</summary>
    internal static string MemberName(ReviewVerifyUnits.Unit unit) => unit.Name[(unit.Name.LastIndexOf('.') + 1)..];

    /// <summary>
    /// GitHub #211: the throw sites that can reach the handlers among <paramref name="units"/> that hold one of
    /// <paramref name="failureLines"/>: the handler units that can throw themselves, and the units the handlers call that can.
    /// </summary>
    internal static (IReadOnlyList<ReviewVerifyUnits.Unit> Handlers, IReadOnlySet<string> Callees, IReadOnlyList<ReviewVerifyUnits.Unit> ThrowSites)
        Reaching(IReadOnlyList<ReviewVerifyUnits.Unit> units, IReadOnlyCollection<int> failureLines)
    {
        var handlers = units.Where(u => failureLines.Any(l => l >= u.StartLine && l <= u.EndLine)).ToList();
        if (handlers.Count == 0)
            return ([], new HashSet<string>(), []);
        var callees = handlers.SelectMany(Callees).ToHashSet(StringComparer.Ordinal);
        var sites = units.Where(u => handlers.Contains(u) ? HasThrowSite(u) : callees.Contains(MemberName(u)) && HasThrowSite(u)).ToList();
        return (handlers, callees, sites);
    }

    private static int SharedSegments(string a, string b)
    {
        var left = a.Split('/');
        var right = b.Split('/');
        var shared = 0;
        while (shared < left.Length - 1 && shared < right.Length - 1 && left[shared] == right[shared])
            shared++;
        return shared;
    }

    private static string CamelCase(string name) => name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name[1..];

    private static string PascalCase(string name) => name.Length == 0 ? name : char.ToUpperInvariant(name[0]) + name[1..];

    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "if", "for", "foreach", "while", "switch", "catch", "using", "lock", "return", "nameof", "typeof", "sizeof", "new", "await",
        "when", "base", "this", "default", "checked", "unchecked", "fixed", "except", "elif", "print", "function", "async",
    };

    [GeneratedRegex(@"\b(?:TryGetProperty|GetProperty|TryGetValue|GetValue|Value)\s*(?:<[^<>()]*>)?\(\s*""(?<key>[^""\\\r\n]{1,64})""",
        RegexOptions.CultureInvariant)]
    private static partial Regex PropertyRead();

    [GeneratedRegex(@"\b(?:TryGetProperty|GetProperty)\s*\(\s*(?:\w+\.)*(?<id>[A-Za-z_]\w*)\s*[,)]", RegexOptions.CultureInvariant)]
    private static partial Regex PropertyReadByName();

    [GeneratedRegex(@"\b(?:TryGetProperty|GetProperty)\s*\(\s*nameof\((?:\w+\.)*(?<id>\w+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex PropertyReadByNameof();

    [GeneratedRegex(@"\[\s*[""'](?<key>[A-Za-z_][\w$-]{0,63})[""']\s*\](?!\s*=(?!=))", RegexOptions.CultureInvariant)]
    private static partial Regex IndexerRead();

    [GeneratedRegex(@"\.get\(\s*[""'](?<key>[A-Za-z_][\w$-]{0,63})[""']", RegexOptions.CultureInvariant)]
    private static partial Regex GetRead();

    [GeneratedRegex(@"\bJson(?:Document|Element|Node|Serializer\.Deserialize)\b|\bJ(?:Object|Token)\b|\bDeserialize\b|\bjson\.loads?\b|\bJSON\.parse\b|\byaml\.(?:safe_)?load\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex ParsesData();

    [GeneratedRegex(@"\bJsonSerializer\.Serialize|\bSerializeToUtf8Bytes\b|\bWriteAsJson|\bJsonConvert\.SerializeObject\b|\bjson\.dumps?\b|\bJSON\.stringify\b|\bUtf8JsonWriter\b|\bToJsonString\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex Serializes();

    [GeneratedRegex(@"\bcatch\b|\bexcept\b|\brescue\b|\.catch\(|\bLog(?:Warning|Error|Critical|Information|Debug|Trace)\b|\b(?:logger|log|logging|console)\.(?:warn|warning|error|info|debug|critical|exception)\b|[Cc]ould not run|\b(?:Failed|CouldNotRun|NotRun|Skipped|Errored)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex FailureClassification();

    [GeneratedRegex(@"\b(?<name>[A-Za-z_]\w{2,})\s*(?:<[^<>()]*>)?\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex Call();

    [GeneratedRegex(@"\bthrow\b|\braise\b|\bParse\w*\s*\(|\.Parse\(|\bGetProperty\(|\.Get(?:String|Int16|Int32|Int64|UInt16|UInt32|UInt64|Double|Single|Decimal|Boolean|DateTime|DateTimeOffset|Guid|Byte|Bytes)\(\)|\bDeserialize\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex ThrowSite();
}
