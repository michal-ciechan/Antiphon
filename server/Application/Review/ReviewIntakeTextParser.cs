using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Review;

/// <summary>What the typed text looks like, before anything is looked up.</summary>
public enum ReviewIntakeTextShape
{
    /// <summary><c>/{owner}/{repo}/pull/{n}</c> under the web root of a configured GitHub host.</summary>
    PullRequestLink,

    /// <summary>A link under a configured host's web root that is not a pull request link.</summary>
    OtherLink,

    /// <summary>A link whose host is not a configured GitHub host.</summary>
    UnknownHostLink,

    /// <summary><c>owner/repo#N</c>, or <c>repo#N</c> with no owner.</summary>
    PullRequestShorthand,

    /// <summary>An absolute, home-relative or dot-relative file system path.</summary>
    Path,

    /// <summary><c>repo@branch</c>: a branch of a repository, by name.</summary>
    BranchShorthand,

    FreeText,
}

/// <summary>A configured GitHub host as people see it: its id in <c>Review:CodeHosts:Hosts</c> and its web root.</summary>
public sealed record ReviewIntakeKnownHost(string Id, Uri WebRoot, bool Enterprise)
{
    /// <summary>The web root with no trailing slash, as the API reports it: <c>https://github.com</c>.</summary>
    public string Url => WebRoot.AbsoluteUri.TrimEnd('/');
}

/// <summary>
/// The typed text and its shape. <see cref="Host"/> is set for a link under a known web root;
/// <see cref="LinkHost"/> is the host a link names. <see cref="Owner"/> is null for <c>repo#N</c>.
/// </summary>
public sealed record ReviewIntakeText(ReviewIntakeTextShape Shape, string Text)
{
    public ReviewIntakeKnownHost? Host { get; init; }
    public string? LinkHost { get; init; }
    public string? Owner { get; init; }
    public string? RepoName { get; init; }
    public int? Number { get; init; }
    public string? Path { get; init; }
    public string? Branch { get; init; }

    /// <summary><c>owner/name</c>, or the bare name when no owner was given.</summary>
    public string? Repo => RepoName is null ? null : Owner is null ? RepoName : $"{Owner}/{RepoName}";
}

/// <summary>
/// Reads the "New review" text by pattern alone: no network, no file system, no git. It says what the
/// text looks like; <see cref="ReviewIntakeResolver"/> decides what it is.
/// </summary>
public static partial class ReviewIntakeTextParser
{
    public static ReviewIntakeText Parse(string? text, IReadOnlyList<ReviewIntakeKnownHost> hosts)
    {
        var typed = Unwrap(text ?? "");
        return Link(typed, hosts) ?? PullRequestShorthand(typed) ?? FilePath(typed) ?? BranchShorthand(typed)
            ?? new ReviewIntakeText(ReviewIntakeTextShape.FreeText, typed);
    }

    /// <summary>A drive (<c>C:\</c>), a UNC share or a POSIX root, on whichever system the server runs.</summary>
    private static bool IsRooted(string path) => DrivePath().IsMatch(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith('/');

    /// <summary>Trims the text and one pair of quotes or angle brackets around it (a pasted <c>"C:\src\repo"</c> or <c>&lt;url&gt;</c>).</summary>
    private static string Unwrap(string text)
    {
        var typed = text.Trim();
        if (typed.Length >= 2 && (typed[0], typed[^1]) is ('"', '"') or ('\'', '\'') or ('<', '>') or ('`', '`'))
            typed = typed[1..^1].Trim();
        return typed;
    }

    private static ReviewIntakeText? Link(string typed, IReadOnlyList<ReviewIntakeKnownHost> hosts)
    {
        if (typed.Any(char.IsWhiteSpace))
            return null;
        var address = typed;
        if (!HasWebScheme(address))
        {
            // github.com/acme/widgets/pull/12, pasted without its scheme: only for a host we know.
            if (address.Contains("://", StringComparison.Ordinal) || !hosts.Any(h => StartsWithHost(address, h.WebRoot)))
                return null;
            address = "https://" + address;
        }

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
            return null;
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        var host = hosts.FirstOrDefault(h => SameAuthority(uri, h.WebRoot) && UnderRoot(segments, h.WebRoot));
        var linkHost = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        if (host is null)
        {
            // Still report what a pull request link on an unknown host names: the model may be told.
            return PullRequestSegments(segments, 0) is { } elsewhere
                ? new ReviewIntakeText(ReviewIntakeTextShape.UnknownHostLink, typed) { LinkHost = linkHost, Owner = elsewhere.Owner, RepoName = elsewhere.Repo, Number = elsewhere.Number }
                : new ReviewIntakeText(ReviewIntakeTextShape.UnknownHostLink, typed) { LinkHost = linkHost };
        }

        var skip = RootSegments(host.WebRoot).Length;
        if (PullRequestSegments(segments, skip) is { } pull)
            return new ReviewIntakeText(ReviewIntakeTextShape.PullRequestLink, typed) { Host = host, LinkHost = linkHost, Owner = pull.Owner, RepoName = pull.Repo, Number = pull.Number };
        return segments.Length >= skip + 2 && IsName(segments[skip]) && IsName(segments[skip + 1])
            ? new ReviewIntakeText(ReviewIntakeTextShape.OtherLink, typed) { Host = host, LinkHost = linkHost, Owner = segments[skip], RepoName = segments[skip + 1] }
            : new ReviewIntakeText(ReviewIntakeTextShape.OtherLink, typed) { Host = host, LinkHost = linkHost };
    }

    /// <summary><c>{owner}/{repo}/pull/{n}</c> from <paramref name="skip"/>, whatever follows (<c>/files</c>, <c>/commits/…</c>).</summary>
    private static (string Owner, string Repo, int Number)? PullRequestSegments(string[] segments, int skip)
    {
        if (segments.Length < skip + 4 || !IsName(segments[skip]) || !IsName(segments[skip + 1]))
            return null;
        if (segments[skip + 2] is not ("pull" or "pulls") || !TryNumber(segments[skip + 3], out var number))
            return null;
        return (segments[skip], segments[skip + 1], number);
    }

    private static ReviewIntakeText? PullRequestShorthand(string typed)
    {
        var match = Shorthand().Match(typed);
        if (!match.Success || !TryNumber(match.Groups["n"].Value, out var number))
            return null;
        return new ReviewIntakeText(ReviewIntakeTextShape.PullRequestShorthand, typed)
        {
            Owner = match.Groups["owner"].Success ? match.Groups["owner"].Value : null,
            RepoName = match.Groups["repo"].Value,
            Number = number,
        };
    }

    private static ReviewIntakeText? FilePath(string typed)
    {
        if (typed.Length == 0 || typed.Any(c => c is '\n' or '\r' or '\0'))
            return null;
        if (typed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            return Uri.TryCreate(typed, UriKind.Absolute, out var file) && file.IsFile
                ? new ReviewIntakeText(ReviewIntakeTextShape.Path, typed) { Path = file.LocalPath }
                : null;
        }

        var isPath = IsRooted(typed)
            || typed is "~" or "." or ".."
            || typed.StartsWith("~/", StringComparison.Ordinal) || typed.StartsWith(@"~\", StringComparison.Ordinal)
            || typed.StartsWith("./", StringComparison.Ordinal) || typed.StartsWith(@".\", StringComparison.Ordinal)
            || typed.StartsWith("../", StringComparison.Ordinal) || typed.StartsWith(@"..\", StringComparison.Ordinal);
        return isPath ? new ReviewIntakeText(ReviewIntakeTextShape.Path, typed) { Path = typed } : null;
    }

    private static ReviewIntakeText? BranchShorthand(string typed)
    {
        var match = RepoAtBranch().Match(typed);
        return match.Success
            ? new ReviewIntakeText(ReviewIntakeTextShape.BranchShorthand, typed) { RepoName = match.Groups["repo"].Value, Branch = match.Groups["branch"].Value }
            : null;
    }

    private static bool HasWebScheme(string text) =>
        text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    /// <summary><c>host/…</c> or <c>host:port/…</c> for this web root, with or without <c>www.</c>.</summary>
    private static bool StartsWithHost(string text, Uri webRoot)
    {
        var authority = webRoot.IsDefaultPort ? webRoot.Host : $"{webRoot.Host}:{webRoot.Port}";
        return text.StartsWith(authority + "/", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("www." + authority + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The same host (a leading <c>www.</c> aside) and port; http and https are not told apart.</summary>
    private static bool SameAuthority(Uri link, Uri webRoot)
    {
        var host = link.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? link.Host[4..] : link.Host;
        if (!string.Equals(host, webRoot.Host, StringComparison.OrdinalIgnoreCase))
            return false;
        return link.Port == webRoot.Port || (link.IsDefaultPort && webRoot.IsDefaultPort);
    }

    private static string[] RootSegments(Uri webRoot) => webRoot.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>A web root with a path (<c>https://corp.example/github/</c>) owns only the links under it.</summary>
    private static bool UnderRoot(string[] segments, Uri webRoot)
    {
        var root = RootSegments(webRoot);
        return segments.Length >= root.Length
            && root.Select((segment, i) => string.Equals(segment, segments[i], StringComparison.OrdinalIgnoreCase)).All(same => same);
    }

    private static bool IsName(string segment) => Name().IsMatch(segment);

    private static bool TryNumber(string text, out int number) =>
        int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out number) && number > 0;

    [GeneratedRegex(@"^[A-Za-z0-9._-]+$")]
    private static partial Regex Name();

    [GeneratedRegex(@"^(?:(?<owner>[A-Za-z0-9][A-Za-z0-9-]*)/)?(?<repo>[A-Za-z0-9._-]+)\s*#(?<n>[0-9]{1,9})$")]
    private static partial Regex Shorthand();

    [GeneratedRegex(@"^(?<repo>[^\s@#:\\]+)@(?<branch>[^\s@]+)$")]
    private static partial Regex RepoAtBranch();

    [GeneratedRegex(@"^[A-Za-z]:[\\/]")]
    private static partial Regex DrivePath();
}
