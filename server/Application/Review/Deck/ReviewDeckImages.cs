using System.Net;
using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>
/// GitHub #315: the screenshots of a pull request's body as deck image blocks, written by code: Markdown images and <c>&lt;img&gt;</c> tags
/// whose file is in the pull request's own repository (a relative path, or a blob or raw link on the code host), paired before/after
/// by their table column, their alt text or the line above them. The model never writes an image's address, and the server reads
/// each one through the code host with the run's credentials (<see cref="Candidates"/>), so an image outside the repository is never
/// fetched.
/// </summary>
public static partial class ReviewDeckImages
{
    public const string Before = "before";
    public const string After = "after";

    /// <summary>The most images a deck shows.</summary>
    public const int MaxImages = 8;

    /// <summary>The largest image the server serves or inlines.</summary>
    public const int MaxBytes = 5_000_000;

    /// <summary>The most image bytes one downloaded deck inlines.</summary>
    public const int MaxDownloadBytes = 15_000_000;

    [GeneratedRegex(@"!\[(?<alt>[^\]\r\n]*)\]\(\s*(?:<(?<url>[^>\r\n]+)>|(?<url>[^)\s]+))(?:\s+""[^""\r\n]*"")?\s*\)", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownImage();

    [GeneratedRegex(@"<img\b[^>]*>", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex HtmlImage();

    [GeneratedRegex(@"\b(?<name>src|alt)\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^\s>]+))", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Attribute();

    [GeneratedRegex(@"<table\b.*?</table\s*>", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlTable();

    [GeneratedRegex(@"<tr\b.*?(?=<tr\b|</table)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlRow();

    [GeneratedRegex(@"<t[hd]\b[^>]*>(?<cell>.*?)(?=<t[hd]\b|</tr|$)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlCell();

    [GeneratedRegex(@"<[^>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex Tag();

    [GeneratedRegex(@"\b(?<pair>before|after)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PairWord();

    [GeneratedRegex(@"^[0-9a-fA-F]{40}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha();

    private sealed record Found(int At, string Src, string Alt);

    /// <summary>
    /// The images of <paramref name="body"/> in the repository <paramref name="repo"/> (<c>owner/name</c>) of the pull request at
    /// <paramref name="prUrl"/>, in body order, at most <see cref="MaxImages"/>, each with an id (<c>img1</c>, ...), its caption and its
    /// pair. <paramref name="dropped"/> counts the images left out because their file is not in the repository.
    /// </summary>
    public static IReadOnlyList<DeckImageBlock> Parse(string? body, string repo, string? prUrl, out int dropped)
    {
        dropped = 0;
        if (string.IsNullOrWhiteSpace(body))
            return [];
        var found = MarkdownImage().Matches(body).Select(m => new Found(m.Index, m.Groups["url"].Value.Trim(), m.Groups["alt"].Value.Trim()))
            .Concat(HtmlImage().Matches(body).Select(m =>
            {
                var attributes = Attribute().Matches(m.Value).GroupBy(a => a.Groups["name"].Value.ToLowerInvariant())
                    .ToDictionary(g => g.Key, g => WebUtility.HtmlDecode(g.First().Groups["v"].Value).Trim());
                return new Found(m.Index, attributes.GetValueOrDefault("src") ?? "", attributes.GetValueOrDefault("alt") ?? "");
            }))
            .Where(f => f.Src.Length > 0)
            .OrderBy(f => f.At).ToList();
        if (found.Count == 0)
            return [];

        var columns = TableColumns(body);
        var images = new List<DeckImageBlock>();
        foreach (var image in found)
        {
            if (Candidates(image.Src, repo, prUrl, "head").Count == 0)
            {
                dropped++;
                continue;
            }

            if (images.Count == MaxImages || images.Any(i => i.Src == image.Src))
                continue;
            var header = columns.FirstOrDefault(c => image.At >= c.Start && image.At < c.End).Header;
            var pair = PairOf(header) ?? PairOf(image.Alt) ?? PairOf(LineAbove(body, image.At), whole: true);
            var caption = image.Alt.Length > 0 ? image.Alt : header is { Length: > 0 } ? header : FileName(image.Src);
            images.Add(new DeckImageBlock($"img{images.Count + 1}", image.Src, image.Alt, ReviewDeckBuilder.Clip(caption, 200) ?? "", pair));
        }

        return images;
    }

    /// <summary>
    /// Where the server reads <paramref name="src"/>: the commit and repository path to try, in order. A relative path is read at
    /// <paramref name="headSha"/>; a blob or raw link of the same repository on the code host at its commit when it names one, else at
    /// <paramref name="headSha"/> (a branch name may hold slashes, so each split of the ref and the path is tried). Empty for any other
    /// address, which is never fetched.
    /// </summary>
    public static IReadOnlyList<(string Sha, string Path)> Candidates(string src, string repo, string? prUrl, string headSha)
    {
        var text = src.Trim();
        if (text.Length == 0 || text.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || text.StartsWith("//", StringComparison.Ordinal))
            return [];
        if (!text.Contains("://", StringComparison.Ordinal))
            return Clean(Strip(text).TrimStart('.', '/')) is { } relative ? [(headSha, relative)] : [];
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || prUrl is null || !Uri.TryCreate(prUrl, UriKind.Absolute, out var pr))
            return [];
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToList();
        var owner = repo.Split('/')[0];
        var name = repo.Split('/').ElementAtOrDefault(1) ?? "";
        bool Same(int at) => segments.Count > at + 1 && string.Equals(segments[at], owner, StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[at + 1], name, StringComparison.OrdinalIgnoreCase);

        List<string>? rest = null;
        if (string.Equals(uri.Host, pr.Host, StringComparison.OrdinalIgnoreCase))
        {
            if (Same(0) && segments.Count > 4 && segments[2] is "blob" or "raw")
                rest = segments[3..];
            else if (segments.Count > 4 && segments[0] == "raw" && Same(1))
                rest = segments[3..];
        }
        else if (string.Equals(pr.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Host, "raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase) && Same(0) && segments.Count > 3)
        {
            rest = segments[2..];
        }

        if (rest is not { Count: >= 2 })
            return [];
        if (Sha().IsMatch(rest[0]))
            return Clean(string.Join('/', rest.Skip(1))) is { } atSha ? [(rest[0].ToLowerInvariant(), atSha)] : [];
        var candidates = new List<(string, string)>();
        for (var split = 1; split < rest.Count && split <= 4; split++)
            if (Clean(string.Join('/', rest.Skip(split))) is { } path)
                candidates.Add((headSha, path));
        return candidates;
    }

    /// <summary>The image type of <paramref name="bytes"/> (PNG, JPEG, GIF or WebP), or null for anything else (SVG included).</summary>
    public static string? ContentType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 8 && bytes[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
            return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";
        if (bytes.Length >= 6 && bytes[..4].SequenceEqual("GIF8"u8))
            return "image/gif";
        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8))
            return "image/webp";
        return null;
    }

    /// <summary>
    /// Reads <paramref name="image"/> with <paramref name="read"/> (a commit and a path to the file's bytes, or null): the first candidate
    /// that is a PNG, JPEG, GIF or WebP of at most <see cref="MaxBytes"/>. Null when none is.
    /// </summary>
    public static async Task<(byte[] Bytes, string ContentType)?> ReadAsync(DeckImageBlock image, string repo, string? prUrl, string headSha,
        Func<string, string, CancellationToken, Task<byte[]?>> read, CancellationToken ct)
    {
        foreach (var (sha, path) in Candidates(image.Src, repo, prUrl, headSha))
        {
            if (await read(sha, path, ct) is not { Length: > 0 and <= MaxBytes } bytes)
                continue;
            if (ContentType(bytes) is { } type)
                return (bytes, type);
        }

        return null;
    }

    private static string? PairOf(string? text, bool whole = false)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        if (whole)
        {
            var bare = text.Trim().Trim('#', '*', '_', ':', ' ', '`').Trim().ToLowerInvariant();
            return bare is Before or After ? bare : null;
        }

        return PairWord().Match(text) is { Success: true } match ? match.Groups["pair"].Value.ToLowerInvariant() : null;
    }

    /// <summary>The text of the nearest non-empty line above position <paramref name="at"/>, without tags.</summary>
    private static string? LineAbove(string body, int at)
    {
        var start = body.LastIndexOf('\n', Math.Max(0, at - 1));
        var lineStart = start < 0 ? 0 : start + 1;
        var before = body[lineStart..at];
        if (Tag().Replace(before, "").Trim().Length > 0)
            return Tag().Replace(before, "").Trim();
        var lines = body[..lineStart].Split('\n');
        for (var i = lines.Length - 1; i >= 0 && i >= lines.Length - 3; i--)
        {
            var line = Tag().Replace(lines[i], "").Trim();
            if (line.Length > 0)
                return line;
        }

        return null;
    }

    /// <summary>Each table cell's span in the body with its column header: Markdown pipe tables and HTML tables.</summary>
    private static List<(int Start, int End, string Header)> TableColumns(string body)
    {
        var cells = new List<(int, int, string)>();
        var lines = new List<(int Start, string Text)>();
        var offset = 0;
        foreach (var line in body.Split('\n'))
        {
            lines.Add((offset, line));
            offset += line.Length + 1;
        }

        for (var i = 0; i + 1 < lines.Count; i++)
        {
            if (!IsPipeRow(lines[i].Text) || !lines[i + 1].Text.Trim().Trim('|').Split('|').All(c => c.Trim().Trim(':').Trim('-').Length == 0 && c.Contains('-')))
                continue;
            var headers = PipeCells(lines[i].Text).Select(c => Tag().Replace(c.Text, "").Trim()).ToList();
            for (var row = i + 2; row < lines.Count && IsPipeRow(lines[row].Text); row++)
            {
                var columns = PipeCells(lines[row].Text);
                for (var c = 0; c < columns.Count && c < headers.Count; c++)
                    cells.Add((lines[row].Start + columns[c].Start, lines[row].Start + columns[c].Start + columns[c].Text.Length, headers[c]));
            }
        }

        foreach (Match table in HtmlTable().Matches(body))
        {
            var rows = HtmlRow().Matches(table.Value).ToList();
            if (rows.Count < 2)
                continue;
            var headers = HtmlCell().Matches(rows[0].Value).Select(c => WebUtility.HtmlDecode(Tag().Replace(c.Groups["cell"].Value, "")).Trim()).ToList();
            foreach (var row in rows.Skip(1))
            {
                var columns = HtmlCell().Matches(row.Value).ToList();
                for (var c = 0; c < columns.Count && c < headers.Count; c++)
                {
                    var start = table.Index + row.Index + columns[c].Index;
                    cells.Add((start, start + columns[c].Length, headers[c]));
                }
            }
        }

        return cells;
    }

    private static bool IsPipeRow(string line) => line.TrimStart().StartsWith('|') && line.Count(ch => ch == '|') >= 2;

    private static List<(int Start, string Text)> PipeCells(string line)
    {
        var cells = new List<(int, string)>();
        var first = line.IndexOf('|');
        var last = line.TrimEnd().LastIndexOf('|');
        var start = first + 1;
        for (var i = start; i <= last; i++)
        {
            if (line[i] != '|' || (i > 0 && line[i - 1] == '\\'))
                continue;
            cells.Add((start, line[start..i]));
            start = i + 1;
        }

        return cells;
    }

    private static string Strip(string src)
    {
        var cut = src.IndexOfAny(['?', '#']);
        return cut < 0 ? src : src[..cut];
    }

    /// <summary>A repository path with no empty, <c>.</c> or <c>..</c> segment; null otherwise.</summary>
    private static string? Clean(string path)
    {
        var decoded = Uri.UnescapeDataString(Strip(path));
        var segments = decoded.Split('/');
        return decoded.Length == 0 || decoded.Contains('\\') || decoded.Contains(':') || segments.Any(s => s.Length == 0 || s is "." or "..")
            ? null : decoded;
    }

    private static string FileName(string src)
    {
        var path = Strip(src);
        var slash = path.LastIndexOf('/');
        return Uri.UnescapeDataString(slash < 0 ? path : path[(slash + 1)..]);
    }
}
