namespace Antiphon.Server.Application.Review;

internal static class ReviewRunUrl
{
    public static string? Create(string? publicBaseUrl, Guid runId)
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
        return $"{root.TrimEnd('/')}/reviews/{runId:D}";
    }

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
}
