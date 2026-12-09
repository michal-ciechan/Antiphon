using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #205: the identity a background pass acts as in its own scope. A hosted service has no request, so the scoped
/// <see cref="ReviewViewer"/> factory cannot read the HTTP user (its <c>ICurrentUser</c> throws outside a request). A scope made by
/// <see cref="CreateScope"/> resolves <see cref="ReviewViewer"/> as the named actor instead, for the service it asks for and for every
/// dependency of it that takes the viewer too: the same system identity the poller and the layer re-merge pass to their own services
/// (<c>new ReviewViewer(actor, null, [])</c>), with no repository list (instance-wide read scope) and no teams.
/// </summary>
public sealed class ReviewSystemViewer
{
    /// <summary>The viewer of this scope's background pass, or null in a request scope (the viewer is the HTTP user).</summary>
    public ReviewViewer? Viewer { get; private set; }

    /// <summary>A new scope whose <see cref="ReviewViewer"/> is <paramref name="actor"/> with instance-wide access, never the HTTP user.</summary>
    public static AsyncServiceScope CreateScope(IServiceScopeFactory scopes, string actor)
    {
        var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ReviewSystemViewer>().Viewer = new ReviewViewer(actor, null, []) { LoginSource = "system" };
        return scope;
    }

    /// <summary>
    /// GitHub #183 phase 2: a new scope whose <see cref="ReviewViewer"/> is <paramref name="viewer"/> (a linked chat account's login),
    /// so an action from chat passes the same recipient and subject checks as the API.
    /// </summary>
    public static AsyncServiceScope CreateScope(IServiceScopeFactory scopes, ReviewViewer viewer)
    {
        var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ReviewSystemViewer>().Viewer = viewer;
        return scope;
    }
}
