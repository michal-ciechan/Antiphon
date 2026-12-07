using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #182: a pinned upstream registered with the review source watcher from code rather than <c>Review:Sources</c> (for
/// example the vendored grill-with-ui skill). The watcher checks each one with the configured sources: a move is reported with
/// its changed files and diff, and accepted or rejected through the same <c>/api/review-sources/{name}</c> routes.
/// </summary>
public interface IReviewWatchedSourceProvider
{
    IReadOnlyList<ReviewSourceSettings> Sources();
}
