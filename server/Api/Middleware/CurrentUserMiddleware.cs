using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Serilog.Context;

namespace Antiphon.Server.Api.Middleware;

/// <summary>
/// Resolves ICurrentUser for the request and extracts client IP from
/// HttpContext.Connection.RemoteIpAddress. Logs the IP on every request (NFR11).
/// UserId stays the seeded admin. UserName is that admin unless a trusted-proxy
/// header maps to a login of at most <see cref="MaxRecordedProxyNameLength"/> characters. That mapping is made once per
/// request (CARD-2225 S2) and stored as a <see cref="ReviewProxyIdentity"/> the scoped review viewer reuses.
/// The header grants no rights.
/// </summary>
public class CurrentUserMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<CurrentUserMiddleware> _logger;

    /// <summary>
    /// Well-known ID for the seeded default admin user.
    /// Must match the seed data in AppDbContext.
    /// </summary>
    public static readonly Guid DefaultAdminId = new("a0000000-0000-0000-0000-000000000001");
    public const string DefaultAdminUserName = "admin";

    /// <summary>
    /// Longest mapped proxy login stored on <see cref="ICurrentUser.UserName"/>.
    /// Abandon refuses an actor longer than 200 characters, and the operator-token suffix is 17.
    /// </summary>
    public const int MaxRecordedProxyNameLength = 183;

    public CurrentUserMiddleware(RequestDelegate next, ILogger<CurrentUserMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var ipAddress = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        _logger.LogInformation("Request from {ClientIp}: {Method} {Path}",
            ipAddress, context.Request.Method, context.Request.Path);

        var userName = DefaultAdminUserName;
        var services = context.RequestServices;
        if (services is not null && services.GetService<IOptions<ReviewSettings>>() is { } reviewOptions)
        {
            var settings = reviewOptions.Value;
            var headerName = string.IsNullOrWhiteSpace(settings.ViewerHeaderName)
                ? ReviewViewer.HeaderName
                : settings.ViewerHeaderName.Trim();
            string? header = context.Request.Headers.TryGetValue(headerName, out var value) ? value.ToString() : null;
            // CARD-2225 S2: the one mapping of the admitted header for this request, awaited (a registered identity extension
            // may answer) and kept for the scoped review viewer so the audit actor and the viewer never disagree.
            var proxy = await ReviewViewer.MapHeaderAsync(settings, header, services.GetService<ReviewIdentityMapper>(),
                context.RequestAborted);
            if (proxy is not null)
                context.Items[ReviewProxyIdentity.ItemKey] = proxy;
            var login = proxy?.Mapped.Login;
            if (!string.IsNullOrEmpty(login) && login.Length <= MaxRecordedProxyNameLength)
                userName = login;
        }

        var currentUser = new DefaultCurrentUser(DefaultAdminId, userName, ipAddress);

        // Register the resolved user into the DI scope so services can inject ICurrentUser
        context.Items["CurrentUser"] = currentUser;

        using (LogContext.PushProperty("UserId", currentUser.UserId))
        using (LogContext.PushProperty("UserName", currentUser.UserName))
        using (LogContext.PushProperty("ClientIp", ipAddress))
        {
            await _next(context);
        }
    }

    /// <summary>
    /// Default implementation of ICurrentUser for MVP (hardcoded admin).
    /// </summary>
    private sealed class DefaultCurrentUser : ICurrentUser
    {
        public Guid UserId { get; }
        public string UserName { get; }
        public string IpAddress { get; }

        /// <summary>GitHub #235: the seeded admin (bootstrap/break-glass) is an operator.</summary>
        public bool IsOperator => string.Equals(UserName, DefaultAdminUserName, StringComparison.OrdinalIgnoreCase);

        public DefaultCurrentUser(Guid userId, string userName, string ipAddress)
        {
            UserId = userId;
            UserName = userName;
            IpAddress = ipAddress;
        }
    }
}
