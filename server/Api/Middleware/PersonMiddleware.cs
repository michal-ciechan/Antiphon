using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Application.Core;
using Microsoft.Extensions.Options;
using Serilog.Context;

namespace Antiphon.Server.Api.Middleware;

/// <summary>
/// GitHub #235: one identity on every route. Runs after authentication (so a GitHub sign-in session or a BYOA key is known)
/// and replaces the request's <see cref="ICurrentUser"/> with the real person: the review viewer's login when it came from
/// a sign-in, a BYOA key, the trusted-proxy header or <c>Review:DefaultViewerLogin</c>. A request with none of those stays
/// the seeded admin. Each person gets a <c>Users</c> row (<see cref="PersonDirectory"/>), so audit and owner fields record
/// who acted, on cards, agent tasks and attention routes as well as review routes.
/// </summary>
public sealed class PersonMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Items["CurrentUser"] is not ICurrentUser current
            || context.RequestServices.GetService<PersonDirectory>() is not { } directory
            || context.RequestServices.GetService<IOptions<ReviewSettings>>()?.Value is not { } settings
            || PersonSource(context, current, settings) is not { } source)
        {
            await next(context);
            return;
        }

        var viewer = context.RequestServices.GetRequiredService<ReviewViewer>();
        if (string.IsNullOrWhiteSpace(viewer.Login) || viewer.Login.Length > CurrentUserMiddleware.MaxRecordedProxyNameLength)
        {
            await next(context);
            return;
        }

        var person = await directory.ResolveAsync(viewer.Login, viewer.DisplayName, source, context.RequestAborted);
        var resolved = new PersonCurrentUser(person.Id, person.Login, current.IpAddress, person.IsOperator);
        context.Items["CurrentUser"] = resolved;
        using (LogContext.PushProperty("UserId", resolved.UserId))
        using (LogContext.PushProperty("UserName", resolved.UserName))
        {
            await next(context);
        }
    }

    /// <summary>How the request names a real person, or null when it is anonymous (the seeded admin).</summary>
    internal static string? PersonSource(HttpContext context, ICurrentUser current, ReviewSettings settings)
    {
        if (context.User.Identity is { IsAuthenticated: true, AuthenticationType: ByoaAuth.Scheme })
            return ByoaAuth.LoginSource;
        // The review session cookie: GitHub sign-in today; the OIDC sign-in (CARD-2188) issues the same session when wired.
        if ((settings.Auth.IsGitHub || settings.Auth.IsOidc)
            && context.User.Identity is { IsAuthenticated: true, AuthenticationType: ReviewViewer.AuthScheme })
            return settings.Auth.IsOidc ? "OIDC sign-in" : "code-host sign-in";
        if (!PersonDirectory.IsAdmin(current.UserName))
            return "proxy header";
        if (!string.IsNullOrWhiteSpace(settings.DefaultViewerLogin))
            return "default viewer";
        return null;
    }

    private sealed record PersonCurrentUser(Guid UserId, string UserName, string IpAddress, bool IsOperator) : ICurrentUser;
}

/// <summary>
/// GitHub #235: the scoped <see cref="ICurrentUser"/>. Reads the request's current person on each access, so a service
/// resolved before <see cref="PersonMiddleware"/> replaced it (the review viewer factory, for one) still sees the person.
/// </summary>
internal sealed class RequestCurrentUser(IHttpContextAccessor accessor, ICurrentUser initial) : ICurrentUser
{
    private ICurrentUser Current => accessor.HttpContext?.Items["CurrentUser"] as ICurrentUser ?? initial;

    public Guid UserId => Current.UserId;
    public string UserName => Current.UserName;
    public string IpAddress => Current.IpAddress;
    public bool IsOperator => Current.IsOperator;
}
