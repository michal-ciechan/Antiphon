namespace Antiphon.Server.Application.Review;

internal static class ReviewRunUrl
{
    /// <summary>
    /// The instance's public root (<c>Review:PublicBaseUrl</c> without a trailing slash), or null when it is absent or not a public
    /// http(s) URL (loopback, localhost, credentials, a query or a fragment), so no link is made from it.
    /// </summary>
    public static string? Root(string? publicBaseUrl)
    {
        if (!Uri.TryCreate(publicBaseUrl?.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http")
            || uri.IsLoopback
            || uri.UserInfo.Length != 0
            || uri.Query.Length != 0
            || uri.Fragment.Length != 0)
            return null;

        var host = uri.IdnHost.TrimEnd('.');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return null;

        var root = uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
        return root.TrimEnd('/');
    }

    public static string? Create(string? publicBaseUrl, Guid runId) =>
        Root(publicBaseUrl) is { } root ? $"{root}/reviews/{runId:D}" : null;

    /// <summary>
    /// GitHub #202: a check's detail page on the instance (<c>/review-checks/{id}</c>), with <c>?run=</c> for the run whose context
    /// (why it was selected, its result) the page shows; null when <paramref name="publicBaseUrl"/> is absent or invalid.
    /// </summary>
    public static string? CheckUrl(string? publicBaseUrl, string checkId, Guid? runId = null) =>
        Root(publicBaseUrl) is { } root && !string.IsNullOrWhiteSpace(checkId)
            ? $"{root}/review-checks/{Uri.EscapeDataString(checkId.Trim())}" + (runId is { } id ? $"?run={id:D}" : "")
            : null;

    /// <summary>
    /// The recipient backlink for the run (summary, inline comments and thread replies), or null when
    /// <paramref name="publicBaseUrl"/> is absent or invalid, so the posted text stays as it was.
    /// </summary>
    public static string? Link(string? publicBaseUrl, Guid runId) =>
        Create(publicBaseUrl, runId) is { } url ? $"[View this review in Antiphon](<{url}>)" : null;

    /// <summary>
    /// The backlink for one finding (inline comments and thread replies, GH-59): the run page with the Findings tab
    /// opened on <paramref name="findingKey"/>, or null when <paramref name="publicBaseUrl"/> is absent or invalid.
    /// </summary>
    public static string? FindingLink(string? publicBaseUrl, Guid runId, string findingKey) =>
        Create(publicBaseUrl, runId) is { } url
            ? $"[View this finding in Antiphon](<{url}?tab=findings&finding={Uri.EscapeDataString(findingKey)}>)"
            : null;

    /// <summary>
    /// GitHub #317: the link to the deck for one finding (the standalone deck page, which opens or writes it), or null when
    /// <paramref name="publicBaseUrl"/> is absent or invalid.
    /// </summary>
    public static string? FindingDeckLink(string? publicBaseUrl, Guid runId, string findingKey) =>
        Create(publicBaseUrl, runId) is { } url
            ? $"[Explain it in a deck](<{url}/decks/current?kind=finding&finding={Uri.EscapeDataString(findingKey)}>)"
            : null;
}
