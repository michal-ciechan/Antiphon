using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// A diff line that hosts the thread of a finding anchored outside the diff, and what chose it (GitHub #93): <see cref="Picker"/>
/// <c>rules</c> with the rule, or <c>model</c> with the model's probability and one-line reason.
/// </summary>
public sealed record ReviewProxyHost(string Path, int Line, string Rule, string Picker = ReviewProxyAnchor.RulesPicker,
    double? Probability = null, string? Reason = null);

/// <summary>
/// The proxy host stored on a finding (<c>ReviewFinding.HostAnchorJson</c>, GitHub #93): the line its thread sits on, the rule that
/// chose it, whether the rules or the model picked it (null in hosts stored before the picker existed: the rules) with the model's
/// probability, and, once the real line has entered the diff, the head and line the one note named.
/// </summary>
public sealed record ReviewHostAnchor(string Path, int Line, string Rule, string? NotedHeadSha = null, int? NotedLine = null,
    string? Picker = null, double? Probability = null);

/// <summary>
/// GitHub #93: GitHub takes inline comments only on lines in the PR diff, so a finding anchored elsewhere (an unchanged
/// line, or a file the PR does not touch) got no thread. A proxy host is the most innocent right-side diff line: in the
/// finding's file when it is in the diff, else (with <c>any-file</c>) a file in the same folder, else any changed file.
/// Within a file: a blank line, then a comment or closing bracket, then the file's first line in the diff, then any line;
/// never a line in <c>taken</c>: publish passes the lines of this publish's threads and of the threads this run posted in
/// earlier rounds (inline findings and proxy hosts). Threads people opened on the PR are not read. Rules only, no model.
/// </summary>
public static partial class ReviewProxyAnchor
{
    public const string Off = "off";
    public const string SameFile = "same-file";
    public const string AnyFile = "any-file";

    /// <summary><c>ProxyAnchorPicker</c> values (GitHub #93).</summary>
    public const string RulesPicker = "rules";
    public const string ModelPicker = "model";

    [GeneratedRegex(@"^@@ -\d+(?:,\d+)? \+(?<start>\d+)(?:,(?<count>\d+))? @@", RegexOptions.CultureInvariant)]
    private static partial Regex HunkHeader();

    /// <summary>
    /// Right-side diff lines (added or context) per file: new-file line number and text. An empty line inside a hunk is a blank
    /// context line whose leading space was stripped, counted as <see cref="ReviewDiffAnchors"/> counts it; the hunk header's
    /// right-side line count bounds the hunk, and the empty row a section's last newline leaves is never a line, so a proxy
    /// host is always a line GitHub can comment on.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<(int Line, string Text)>> RightSideLines(string? diff)
    {
        var lines = new Dictionary<string, IReadOnlyList<(int, string)>>(StringComparer.Ordinal);
        foreach (var (path, section) in ReviewDiffAnchors.Sections(diff))
        {
            var list = new List<(int, string)>();
            var next = 0;
            var left = 0;
            var rows = section.Split('\n');
            for (var i = 0; i < rows.Length; i++)
            {
                var line = rows[i].TrimEnd('\r');
                if (HunkHeader().Match(line) is { Success: true } header)
                {
                    next = int.Parse(header.Groups["start"].Value, System.Globalization.CultureInfo.InvariantCulture);
                    left = header.Groups["count"].Success ? int.Parse(header.Groups["count"].Value, System.Globalization.CultureInfo.InvariantCulture) : 1;
                    continue;
                }

                // The section's own last newline leaves an empty last row: not a line, whatever the header counted.
                if (left <= 0 || line.StartsWith('\\') || line.Length == 0 && i == rows.Length - 1)
                    continue;
                if (line.Length == 0 || line[0] == '+' || line[0] == ' ')
                {
                    list.Add((next++, line.Length == 0 ? "" : line[1..]));
                    left--;
                }
            }

            if (list.Count > 0)
                lines[path] = list;
        }

        return lines;
    }

    public static ReviewProxyHost? Pick(string? diff, string findingFile, string mode, IReadOnlySet<(string Path, int Line)> taken) =>
        Pick(RightSideLines(diff), findingFile, mode, taken);

    /// <summary><see cref="Pick(string?, string, string, IReadOnlySet{ValueTuple{string, int}})"/> over lines already read.</summary>
    public static ReviewProxyHost? Pick(IReadOnlyDictionary<string, IReadOnlyList<(int Line, string Text)>> right, string findingFile, string mode,
        IReadOnlySet<(string Path, int Line)> taken)
    {
        mode = (mode ?? SameFile).Trim().ToLowerInvariant();
        if (mode == Off)
            return null;
        if (right.TryGetValue(findingFile, out var own) && Best(own, findingFile, taken) is { } inFile)
            return inFile with { Rule = "same file, " + inFile.Rule };
        if (mode != AnyFile)
            return null;

        var folder = Folder(findingFile);
        foreach (var (path, list) in OtherFiles(right, findingFile))
        {
            if (Best(list, path, taken) is { } host)
                return host with { Rule = (Folder(path) == folder ? "same folder, " : "another changed file, ") + host.Rule };
        }

        return null;
    }

    /// <summary>
    /// GitHub #93: the files a proxy host may come from besides the finding's own, in the rules' order: the same folder first, then
    /// any other changed file, each in diff order.
    /// </summary>
    internal static IEnumerable<(string Path, IReadOnlyList<(int Line, string Text)> Lines)> OtherFiles(
        IReadOnlyDictionary<string, IReadOnlyList<(int Line, string Text)>> right, string findingFile)
    {
        var folder = Folder(findingFile);
        var others = right.Where(r => r.Key != findingFile).ToList();
        return others.Where(r => Folder(r.Key) == folder).Concat(others.Where(r => Folder(r.Key) != folder)).Select(r => (r.Key, r.Value));
    }

    private static ReviewProxyHost? Best(IReadOnlyList<(int Line, string Text)> lines, string path, IReadOnlySet<(string, int)> taken)
    {
        var first = lines[0].Line;
        return lines.Where(l => !taken.Contains((path, l.Line)))
            .Select(l => (l.Line, Rank: Rank(l.Text, l.Line == first)))
            .OrderBy(l => l.Rank.Order).ThenBy(l => l.Line)
            .Select(l => new ReviewProxyHost(path, l.Line, l.Rank.Rule))
            .FirstOrDefault();
    }

    private static (int Order, string Rule) Rank(string text, bool first)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
            return (0, "blank line");
        if (trimmed.StartsWith("//") || trimmed.StartsWith('#') || trimmed.StartsWith("/*") || trimmed.StartsWith('*')
            || trimmed.StartsWith("<!--") || trimmed.StartsWith("--"))
            return (1, "comment line");
        if (trimmed.Trim('}', ']', ')', ';', ',').Length == 0)
            return (1, "closing bracket");
        return first ? (2, "first line in the diff") : (3, "a line of the diff");
    }

    internal static string Folder(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : "";

    /// <summary>
    /// The note above a proxied finding (GitHub #93): what it is really about, with a permalink at the reviewed head when known, and why
    /// it sits on this line (<see cref="Reason"/>).
    /// </summary>
    public static string Header(string path, int? line, string? blobRoot, string headSha, string reason)
    {
        var where = line is { } l ? $"{path}:{l}" : path;
        var link = blobRoot is null ? "" : $" ([view]({blobRoot}/blob/{headSha}/{path}{(line is { } n ? $"#L{n}" : "")}))";
        return $"ℹ️ This finding is about `{where}`{link}, which is outside the diff; it is posted here because {reason}.\n\n";
    }

    /// <summary>
    /// GitHub #93: the short reason the header gives. A model pick gives its own one-line reason; a rule pick says what kind of line
    /// it is and where (<c>it is a blank line in the same file, unlikely to be read as the subject</c>).
    /// </summary>
    public static string Reason(ReviewProxyHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.Picker == ModelPicker)
        {
            if (string.IsNullOrWhiteSpace(host.Reason))
                return "the review model judged it the line most related to the finding";
            var said = string.Join(' ', host.Reason.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).TrimEnd('.', ' ');
            if (said.Length > 160)
                said = said[..157].TrimEnd() + "...";
            return said.Length > 1 && char.IsUpper(said[0]) && !char.IsUpper(said[1]) ? char.ToLowerInvariant(said[0]) + said[1..] : said;
        }

        var parts = host.Rule.Split(", ", 2);
        var where = parts[0] switch
        {
            "same file" => "in the same file",
            "same folder" => "in a file in the same folder",
            "another changed file" => "in another changed file",
            _ => null,
        };
        var kind = (parts.Length > 1 ? parts[1] : parts[0]) switch
        {
            "blank line" => "a blank line",
            "comment line" => "a comment line",
            "closing bracket" => "a closing bracket",
            "first line in the diff" => "the file's first line in the diff",
            _ => "a line of the diff",
        };
        return where is null ? $"it is {kind}, unlikely to be read as the subject" : $"it is {kind} {where}, unlikely to be read as the subject";
    }

    private static readonly JsonSerializerOptions HostJson = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The stored form of <paramref name="host"/>: camelCase JSON, null noted fields omitted. Always a new string.</summary>
    public static string Write(ReviewHostAnchor host) => JsonSerializer.Serialize(host, HostJson);

    /// <summary>The stored host, or null for no host or JSON that does not read as one (never throws).</summary>
    public static ReviewHostAnchor? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<ReviewHostAnchor>(json, HostJson) is { Path.Length: > 0, Line: > 0 } host ? host : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The line the finding's anchor is on in <paramref name="diff"/>'s right side (an added or context line), or null when the
    /// diff does not show it. No file text: a line that is only in the file is not in the diff.
    /// </summary>
    public static int? RealLine(string? diff, string path, string anchor) => ReviewDiffAnchors.Locate(diff, path, anchor)?.Line;

    /// <summary>
    /// The one reply on a proxy thread saying the real line is now in the diff, with a permalink at <paramref name="headSha"/> when
    /// the blob root is known; null when the real line is not in the diff or the host was already noted.
    /// </summary>
    public static string? Note(ReviewHostAnchor host, int? realLine, string path, string? blobRoot, string headSha)
    {
        if (realLine is not { } line || host.NotedHeadSha is not null)
            return null;
        var link = blobRoot is null ? "" : $" ([view]({blobRoot}/blob/{headSha}/{path}#L{line}))";
        return $"ℹ️ The line this thread is about, `{path}:{line}`, is now in this PR's diff{link}. The conversation stays on this thread. This host line is still not the subject.";
    }

    /// <summary>
    /// True when an outdated thread is the stored proxy host line, so its change says nothing about the finding: a stored host and
    /// the thread on the same path and line, or a thread the code host reports without a path or line. No stored host: false.
    /// </summary>
    public static bool OutdatedLineIsProxyHost(string? hostAnchorJson, string? threadPath, int? threadLine)
    {
        if (Read(hostAnchorJson) is not { } host)
            return false;
        if (threadPath is null || threadLine is null)
            return true;
        return string.Equals(threadPath, host.Path, StringComparison.Ordinal) && threadLine == host.Line;
    }

    /// <summary><c>https://github.com/owner/repo</c> from a pull request URL, or null.</summary>
    public static string? BlobRoot(string? pullRequestUrl)
    {
        if (string.IsNullOrWhiteSpace(pullRequestUrl))
            return null;
        var at = pullRequestUrl.IndexOf("/pull/", StringComparison.Ordinal);
        return at > 0 ? pullRequestUrl[..at] : null;
    }
}
