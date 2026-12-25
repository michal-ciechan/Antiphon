using System.Text;
using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Review;

/// <summary>Where an anchor sits at the reviewed head: its line in the new file, and the diff hunk around it when it is in the diff.</summary>
public sealed record ReviewAnchorLocation(int Line, bool InDiff, string? Hunk);

/// <summary>
/// Resolves a finding's anchor (one verbatim code line, ABF 7.1) at the reviewed head (design 4.8):
/// first among the new-side lines of the unified diff, then in the whole file when the host can
/// read it. Trimmed equality wins over a trimmed substring match. Also splits a diff by file. Pure.
/// </summary>
public static partial class ReviewDiffAnchors
{
    public const int HunkContextLines = 3;

    [GeneratedRegex("^@@ -\\d+(?:,\\d+)? \\+(?<start>\\d+)(?:,\\d+)? @@", RegexOptions.CultureInvariant)]
    private static partial Regex HunkHeader();

    internal const string FileMarker = "diff --git ";

    /// <summary>The diff text per new path (old path for a deletion). Keep every section for a path, in patch order.</summary>
    public static IReadOnlyDictionary<string, string> Sections(string? diff)
    {
        if (string.IsNullOrEmpty(diff))
            return new Dictionary<string, string>(StringComparer.Ordinal);
        return Split(diff).GroupBy(s => s.Path, s => s.Text, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => string.Concat(group), StringComparer.Ordinal);
    }

    private static IEnumerable<(string Path, string Text)> Split(string diff)
    {
        string? path = null;
        string? oldPath = null;
        var inHunk = false;
        var text = new StringBuilder();
        foreach (var line in Lines(diff))
        {
            if (line.StartsWith(FileMarker, StringComparison.Ordinal))
            {
                if (path is not null)
                    yield return (path, text.ToString());
                text.Clear();
                inHunk = false;
                oldPath = null;
                var b = line.LastIndexOf(" \"b/", StringComparison.Ordinal);
                if (b < 0)
                    b = line.LastIndexOf(" b/", StringComparison.Ordinal);
                path = b >= 0 ? HeaderPath(line[(b + 1)..], "b/") : null;
            }
            else if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                // An added "++ count;" and a removed "-- count;" look exactly like file headers.
                inHunk = true;
            }
            else if (!inHunk && line.StartsWith("--- ", StringComparison.Ordinal))
            {
                oldPath = HeaderPath(line[4..], "a/");
            }
            else if (!inHunk && line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                path = HeaderPath(line[4..], "b/") ?? oldPath ?? path;
            }

            text.Append(line).Append('\n');
        }

        if (path is not null)
            yield return (path, text.ToString());
    }

    // Git appends a tab to unquoted ---/+++ names containing spaces. Spaces themselves belong to the path.
    internal static string? HeaderPath(string value, string prefix)
    {
        var name = value.TrimEnd('\t');
        if (name is "" or "/dev/null")
            return null;
        if (name is ['"', .., '"'])
            name = Unquote(name);
        return name.StartsWith(prefix, StringComparison.Ordinal) ? name[prefix.Length..] : name;
    }

    private static string Unquote(string name)
    {
        // Git's octal escapes encode UTF-8 bytes, not individual Unicode characters.
        var bytes = Encoding.UTF8.GetBytes(name[1..^1]);
        var length = 0;
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != '\\' || i + 1 == bytes.Length)
            {
                bytes[length++] = bytes[i];
                continue;
            }

            var next = (char)bytes[++i];
            if (next is >= '0' and <= '3' && i + 2 < bytes.Length
                && (char)bytes[i + 1] is >= '0' and <= '7' && (char)bytes[i + 2] is >= '0' and <= '7')
            {
                bytes[length++] = (byte)((next - '0') * 64 + (bytes[i + 1] - '0') * 8 + bytes[i + 2] - '0');
                i += 2;
                continue;
            }

            bytes[length++] = (byte)(next switch
            {
                'a' => '\a', 'b' => '\b', 't' => '\t', 'n' => '\n', 'v' => '\v', 'f' => '\f', 'r' => '\r', _ => next,
            });
        }
        return Encoding.UTF8.GetString(bytes, 0, length);
    }

    internal static IReadOnlyList<int> ChangedHeadLines(string? section)
    {
        if (section is null)
            return [];
        var result = new List<int>();
        var number = 0;
        foreach (var line in Lines(section))
        {
            if (line.StartsWith(FileMarker, StringComparison.Ordinal))
                number = 0;
            else if (HunkHeader().Match(line) is { Success: true } header)
                int.TryParse(header.Groups["start"].Value, out number);
            else if (number > 0 && line.Length > 0 && line[0] is '+' or ' ')
            {
                if (line[0] == '+')
                    result.Add(number);
                number++;
            }
        }
        return result;
    }

    public static ReviewAnchorLocation? Locate(string? diff, string path, string anchor, string? fileText = null)
    {
        var wanted = anchor.Trim();
        if (wanted.Length == 0)
            return null;
        if (Sections(diff).TryGetValue(path, out var section) && InDiff(section, wanted) is { } inDiff)
            return inDiff;
        if (fileText is null)
            return null;
        var lines = Lines(fileText).ToList();
        var index = lines.FindIndex(l => l.Trim() == wanted);
        if (index < 0)
            index = lines.FindIndex(l => l.Contains(wanted, StringComparison.Ordinal));
        return index < 0 ? null : new ReviewAnchorLocation(index + 1, false, null);
    }

    internal static (string Anchor, ReviewAnchorLocation Location)? LocateLine(
        IReadOnlyDictionary<string, string> sections, string path, int line, string? fileText = null)
    {
        if (sections.TryGetValue(path, out var section)
            && InDiff(section, "", line, out var anchor) is { } location && !string.IsNullOrWhiteSpace(anchor))
            return (anchor, location);
        if (fileText is not null && Lines(fileText).ElementAtOrDefault(line - 1) is { } text && !string.IsNullOrWhiteSpace(text))
            return (text, new ReviewAnchorLocation(line, false, null));
        return null;
    }

    private static ReviewAnchorLocation? InDiff(string section, string wanted) => InDiff(section, wanted, null, out _);

    private static ReviewAnchorLocation? InDiff(string section, string wanted, int? exactLine, out string? anchor)
    {
        anchor = null;
        var lines = Lines(section).ToList();
        ReviewAnchorLocation? contained = null;
        var newLine = 0;
        var hunkStart = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.StartsWith(FileMarker, StringComparison.Ordinal))
            {
                hunkStart = -1;
                continue;
            }
            if (HunkHeader().Match(line) is { Success: true } header)
            {
                newLine = int.Parse(header.Groups["start"].Value);
                hunkStart = i;
                continue;
            }

            if (hunkStart < 0 || line.Length == 0 && i == lines.Count - 1)
                continue;
            if (line.StartsWith('-') || line.StartsWith('\\'))
                continue;
            if (!(line.StartsWith('+') || line.StartsWith(' ') || line.Length == 0))
                continue;

            var content = line.Length == 0 ? "" : line[1..];
            if (exactLine == newLine || exactLine is null && content.Trim() == wanted)
            {
                anchor = content;
                return new ReviewAnchorLocation(newLine, true, Hunk(lines, hunkStart, i));
            }
            if (exactLine is null && contained is null && content.Contains(wanted, StringComparison.Ordinal))
                contained = new ReviewAnchorLocation(newLine, true, Hunk(lines, hunkStart, i));
            newLine++;
        }

        return contained;
    }

    /// <summary>The hunk header, then up to <see cref="HunkContextLines"/> lines either side of the anchor.</summary>
    private static string Hunk(List<string> lines, int header, int at)
    {
        var from = Math.Max(header + 1, at - HunkContextLines);
        var end = at;
        for (var i = at + 1; i < lines.Count && i <= at + HunkContextLines; i++)
        {
            if (HunkHeader().IsMatch(lines[i]) || lines[i].StartsWith(FileMarker, StringComparison.Ordinal))
                break;
            end = i;
        }

        var text = new StringBuilder(lines[header]).Append('\n');
        for (var i = from; i <= end; i++)
            text.Append(lines[i]).Append('\n');
        return text.ToString().TrimEnd('\n');
    }

    private static IEnumerable<string> Lines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
}
