using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

internal static class ReviewGatePermission
{
    /// <summary>
    /// GitHub #96: with sign-in off and <c>Review:HeaderViewerRequiredRepoPermission</c> set, a header or default viewer
    /// decides a GitHub repo's gates only with that permission, checked for their code-host login with the instance token.
    /// GitHub sign-in checks repo access at sign-in instead. CARD-2196: it fails closed. An unknown required value refuses
    /// everyone, a host there is no code host to ask (a Local review) is refused, and so is a login whose permission cannot
    /// be read. Returns why the viewer may not decide, or null.
    /// </summary>
    internal static async Task<string?> RefusalAsync(ReviewHost host, string repo, string login, ReviewSettings settings,
        IReviewRepoAccess? repoAccess, CancellationToken ct)
    {
        var required = settings.HeaderViewerRequiredRepoPermission?.Trim();
        if (settings.Auth.IsGitHub || string.IsNullOrEmpty(required))
            return null;
        if (ReviewAuthSettings.Rank(required) == 0)
        {
            return $"Review:HeaderViewerRequiredRepoPermission '{required}' is not read, triage, write, maintain or admin, "
                + "so no one may decide gates until it is corrected.";
        }

        if (host != ReviewHost.GitHub)
            return $"Review:HeaderViewerRequiredRepoPermission ({required}) cannot be checked for a {host} review, so its gates cannot be decided while it is set.";
        try
        {
            var permission = repoAccess is null ? null : await repoAccess.GetLoginPermissionAsync(repo, login, ct);
            return permission is null || ReviewAuthSettings.Rank(permission) < ReviewAuthSettings.Rank(required)
                ? $"{login} needs {required} permission on {repo} to decide its gates (has {permission ?? "none"})."
                : null;
        }
        catch (Exception ex) when (ex is CodeHostException or HttpRequestException
                                   || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return $"{login}'s permission on {repo} could not be read ({ex.GetType().Name}), so they may not decide its gates.";
        }
    }
}
