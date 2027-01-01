using System.Text.RegularExpressions;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>One saved login on <c>GET</c> and <c>PUT /api/me/identities</c>.</summary>
public sealed record ReviewViewerIdentityItemDto(string Host, string Login, DateTimeOffset UpdatedAt);

/// <summary>The signed-in viewer's own saved logins. <see cref="CanEdit"/> is false for GitHub sign-in and a BYOA key.</summary>
public sealed record ReviewViewerIdentitiesDto(string Identity, bool CanEdit, IReadOnlyList<ReviewViewerIdentityItemDto> Items);

/// <summary>
/// The body of <c>PUT /api/me/identities</c>. A null, missing or whitespace <see cref="Login"/> clears the row. CARD-2933 review:
/// <see cref="Identity"/> is the identity the editor showed, required (not blank) for saving and for clearing wherever the viewer
/// can edit (400 identity_required); another signed-in identity is refused (409 identity_changed), so a page still holding one
/// person's editor, or an old page that never sends it, never writes for the next.
/// </summary>
public sealed record ReviewViewerIdentityUpdate(string? Host, string? Login, string? Identity = null);

/// <summary>
/// GitHub #97: the signed-in viewer saves or clears their own GitHub login. The key is <see cref="ReviewViewer.Identity"/>.
/// Slice 1 accepts only host <c>github</c>. A saved login is published on the catalog before the response returns.
/// </summary>
public sealed class ReviewViewerIdentityService(
    ReviewViewer viewer,
    IReviewViewerIdentityStore store,
    IReviewViewerIdentityCatalog catalog,
    IOptionsMonitor<ReviewSettings> settings,
    TimeProvider time)
{
    public const string GitHubHost = "github";

    /// <summary>GitHub: 1 to 39 letters, digits or single hyphens, with no leading, trailing or doubled hyphen.</summary>
    internal static readonly Regex LoginPattern = new(
        "^[A-Za-z0-9]([A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    public ReviewViewerIdentitiesDto Get() => Document();

    public ReviewViewerIdentitiesDto Put(ReviewViewerIdentityUpdate update)
    {
        RefuseUnlessEditable();
        if (string.IsNullOrWhiteSpace(update.Identity))
            throw new BadRequestException(
                "Say whose login this is: send the identity the editor showed.",
                "identity_required");
        if (!string.Equals(update.Identity, viewer.Identity, StringComparison.OrdinalIgnoreCase))
            throw new ConflictException(
                "The signed-in person changed since this login was shown; read it again before saving.",
                "identity_changed");
        var host = ResolveHost(update.Host);
        var login = update.Login?.Trim();
        if (string.IsNullOrEmpty(login))
        {
            store.Delete(viewer.Identity, host);
            catalog.Remove(viewer.Identity, host);
            return Document();
        }

        if (!LoginPattern.IsMatch(login))
            throw new BadRequestException(
                "A GitHub login is 1 to 39 letters, digits or single hyphens.",
                "identity_login_invalid");

        store.Upsert(viewer.Identity, host, login, time.GetUtcNow());
        catalog.Set(viewer.Identity, host, login);
        return Document();
    }

    private ReviewViewerIdentitiesDto Document()
    {
        if (!CanEdit(viewer.LoginSource))
            return new ReviewViewerIdentitiesDto(viewer.Identity, false, []);

        var row = store.Find(viewer.Identity, GitHubHost);
        IReadOnlyList<ReviewViewerIdentityItemDto> items = row is null
            ? []
            : [new ReviewViewerIdentityItemDto(row.Host, row.Login, row.UpdatedAt)];
        return new ReviewViewerIdentitiesDto(viewer.Identity, true, items);
    }

    private static bool CanEdit(string? source) =>
        source is "user" or "override" or "resolver" or ReviewIdentityMapper.ExtensionSource or "rule" or "identity";

    private void RefuseUnlessEditable()
    {
        if (CanEdit(viewer.LoginSource))
            return;
        if (viewer.LoginSource == "code-host sign-in")
            throw new ConflictException("GitHub sign-in already supplies the login.", "identity_login_from_code_host");
        if (viewer.LoginSource == ByoaAuth.LoginSource)
            throw new ForbiddenException("A BYOA key cannot set a login.", "identity_login_not_for_byoa");
        throw new ForbiddenException("This viewer cannot set a login.", "identity_login_not_for_byoa");
    }

    private string ResolveHost(string? host)
    {
        var resolved = string.IsNullOrWhiteSpace(host) ? settings.CurrentValue.Identity.DefaultHost : host.Trim();
        if (!resolved.Equals(GitHubHost, StringComparison.OrdinalIgnoreCase))
            throw new BadRequestException("Only a GitHub login can be saved.", "identity_host_unsupported");
        return GitHubHost;
    }
}
