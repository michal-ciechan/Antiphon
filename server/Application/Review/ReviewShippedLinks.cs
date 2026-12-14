using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// CARD-2418 (D-3): a release-notes compare link in the pull request body is a shipped bump. The body is the one the walk
/// already read; the link is parsed here and never requested. Only <c>https://github.com/{owner}/{repo}/compare/{from}...{to}</c>
/// is accepted; its compare is the ordinary <see cref="ReviewShippedChanges.ResolveAsync"/> path.
/// </summary>
public static partial class ReviewShippedLinks
{
    /// <summary>The leading part of the body that is scanned.</summary>
    public const int MaxScannedChars = 65_536;

    /// <summary>Most compare links read per body; later ones are ignored.</summary>
    public const int MaxLinks = 5;

    public const string BumpFile = "pull request body";
    public const string BumpKey = "release-notes";

    private const string Host = "github.com";

    // A URL token stops at whitespace and at the characters markdown and prose wrap a link in.
    [GeneratedRegex(@"https?://[^\s<>()\[\]""'`]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlToken();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex Name();

    /// <summary>
    /// The bumps named by the first <see cref="MaxLinks"/> compare links in the first <see cref="MaxScannedChars"/> characters of
    /// <paramref name="body"/>. A link counts toward the cap when its path has a <c>/compare/</c> segment, accepted or not.
    /// </summary>
    public static IReadOnlyList<ShippedBump> LinkBumps(string? body)
    {
        if (string.IsNullOrEmpty(body))
            return [];

        var scanned = body.Length > MaxScannedChars ? body[..MaxScannedChars] : body;
        var bumps = new List<ShippedBump>();
        var links = 0;
        foreach (Match match in UrlToken().Matches(scanned))
        {
            // A link cut by the scan limit could name a shorter ref than the one written.
            if (match.Index + match.Length == scanned.Length && scanned.Length < body.Length)
                break;
            var token = match.Value.TrimEnd('.', ',', ';', ':', '!', '?');
            if (token.IndexOf("/compare/", StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            if (++links > MaxLinks)
                break;
            if (Parse(token) is { } bump)
                bumps.Add(bump);
        }

        return bumps.DistinctBy(b => (b.SourceRepo, b.FromRef, b.ToRef)).ToList();
    }

    private static ShippedBump? Parse(string token)
    {
        const string scheme = "https://";
        if (!token.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            return null;

        var rest = token[scheme.Length..];
        var slash = rest.IndexOf('/');
        // The authority must be the host alone: no userinfo and no port.
        if (slash < 0 || !string.Equals(rest[..slash], Host, StringComparison.OrdinalIgnoreCase))
            return null;

        var path = rest[slash..];
        var end = path.IndexOfAny(['?', '#']);
        if (end >= 0)
            path = path[..end];

        var segments = path.Split('/');
        if (segments.Length != 5 || segments[0].Length != 0 || !string.Equals(segments[3], "compare", StringComparison.Ordinal))
            return null;

        var (owner, repo, spec) = (segments[1], segments[2], segments[4]);
        if (!IsName(owner) || !IsName(repo))
            return null;

        // Exactly one three-dot separator: two-dot compares and runs of dots are not this shape.
        var dots = spec.IndexOf("...", StringComparison.Ordinal);
        if (dots <= 0 || dots != spec.LastIndexOf("...", StringComparison.Ordinal))
            return null;
        var (from, to) = (spec[..dots], spec[(dots + 3)..]);
        if (!IsRef(from) || !IsRef(to))
            return null;

        return new ShippedBump(BumpFile, BumpKey, from, to, $"{owner}/{repo}", from, to);
    }

    private static bool IsName(string value) => Name().IsMatch(value) && value.Trim('.').Length > 0;

    private static bool IsRef(string value) =>
        value.Length > 0
        && !value.Contains("..", StringComparison.Ordinal)
        && !value.Any(c => c == '@' || c == '\\' || char.IsWhiteSpace(c) || char.IsControl(c));
}
