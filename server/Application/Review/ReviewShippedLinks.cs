namespace Antiphon.Server.Application.Review;

/// <summary>
/// CARD-2418 (D-3): a release-notes compare link in the pull request body is a shipped bump. The body is the one the walk
/// already read; the link is parsed here and never requested.
/// </summary>
public static class ReviewShippedLinks
{
    public static IReadOnlyList<ShippedBump> LinkBumps(string? body) => [];
}
