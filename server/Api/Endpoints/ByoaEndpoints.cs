using Antiphon.Server.Api.Byoa;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// GitHub #113: BYOA (bring your own agent). Personal keys (made, listed and revoked by a signed-in person, never with a
/// key), the scope catalogue, how an agent authenticates here, the key's own description, a review run's BYOA activity,
/// and the per-area guides as JSON and Markdown (<c>/byoa/{area}.md</c>). docs/features/014-byoa/reference.md.
/// </summary>
public static class ByoaEndpoints
{
    public const string MarkdownContentType = "text/markdown; charset=utf-8";

    public static void MapByoaEndpoints(this WebApplication app)
    {
        var byoa = app.MapGroup("/api/byoa").WithTags("BYOA");

        byoa.MapGet("/", (string? q, HttpContext http, IOptions<ReviewSettings> review) =>
            Results.Ok(Index(BaseUrl(http, review.Value, null), q))).WithMetadata(new RepositoryReviewEndpoint());

        byoa.MapGet("/guides/{area}", (string area, string? baseUrl, HttpContext http, IOptions<ReviewSettings> review) =>
            Guide(area, BaseUrl(http, review.Value, baseUrl))).WithMetadata(new RepositoryReviewEndpoint());

        byoa.MapGet("/scopes", () => Results.Ok(ByoaScopes.All
                .Select(s => new ByoaScopeDto(s.Name, s.Area, s.Description, ByoaRouteScopes.RoutesFor(s.Name)))
                .ToList()))
            .WithMetadata(new RepositoryReviewEndpoint());

        byoa.MapGet("/auth", (HttpContext http, IOptions<ReviewSettings> review, IOptions<ByoaSettings> settings, ReviewViewer viewer) =>
                Results.Ok(AuthMode(http, review.Value, settings.Value, viewer)))
            .WithMetadata(new RepositoryReviewEndpoint());

        byoa.MapGet("/me", (HttpContext http, ReviewViewer viewer) =>
        {
            var key = ByoaRequest.Key(http);
            return Results.Ok(new ByoaWhoAmIDto(
                viewer.Login,
                viewer.DisplayName,
                key?.Id,
                key?.Name,
                key?.Scopes ?? [],
                key?.ExpiresAt,
                key?.RateLimitPerMinute));
        }).WithMetadata(new RepositoryReviewEndpoint());

        // A run's BYOA activity: the run must be one the viewer can read (GetRunAsync enforces it).
        byoa.MapGet("/activity", async (Guid? reviewRunId, int? limit, ReviewService reviews, ByoaKeyService keys, CancellationToken ct) =>
        {
            if (reviewRunId is not { } runId)
                throw new ValidationException("reviewRunId", "Name the review run: ?reviewRunId=<id>.");
            await reviews.GetRunAsync(runId, ct);
            return Results.Ok(await keys.ListRunActivityAsync(runId, limit, ct));
        }).WithMetadata(new RepositoryReviewEndpoint());

        // GitHub #208: the drawer's opt-in short-lived credential behind a gateway that does not pass keys through.
        byoa.MapPost("/gateway-token", async (CreateByoaGatewayCredentialRequest? request, HttpContext http, ReviewViewer viewer,
            IOptions<ReviewSettings> review, IOptions<ByoaSettings> settings, ByoaGatewayCredentialService service, CancellationToken ct) =>
        {
            ByoaRequest.RefuseKey(http, "Issuing a gateway credential");
            var gateway = Gateway(http, review.Value, settings.Value);
            var credential = await service.IssueAsync(
                viewer.Login, request?.Access, gateway.KeysReachApp, gateway.TokenHeader, ByoaRequest.ForwardedAccessToken(http.Request), ct);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(credential);
        }).WithMetadata(new RepositoryReviewEndpoint());

        var keyRoutes = byoa.MapGroup("/keys");

        keyRoutes.MapGet("/", async (HttpContext http, ReviewViewer viewer, ByoaKeyService service, CancellationToken ct) =>
        {
            ByoaRequest.RefuseKey(http, "Listing BYOA keys");
            return Results.Ok(await service.ListAsync(viewer.Login, ct));
        }).WithMetadata(new RepositoryReviewEndpoint());

        keyRoutes.MapPost("/", async (CreateByoaKeyRequest request, HttpContext http, ReviewViewer viewer, IOptions<ReviewSettings> review,
            ByoaKeyService service, CancellationToken ct) =>
        {
            ByoaRequest.RefuseKey(http, "Making a BYOA key");
            var auth = review.Value.Auth;
            var owner = new ByoaKeyOwner(
                viewer.Login,
                viewer.Identity,
                viewer.DisplayName,
                auth.IsGitHub ? auth.Issuer().AbsoluteUri : null,
                viewer.RepositoryKeys);
            var created = await service.CreateAsync(owner, request, ct);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Created($"/api/byoa/keys/{created.Key.Id}", created);
        }).WithMetadata(new RepositoryReviewEndpoint());

        keyRoutes.MapPost("/{id:guid}/revoke", async (Guid id, HttpContext http, ReviewViewer viewer, ByoaKeyService service, CancellationToken ct) =>
        {
            ByoaRequest.RefuseKey(http, "Revoking a BYOA key");
            return Results.Ok(await service.RevokeAsync(viewer.Login, id, ct));
        }).WithMetadata(new RepositoryReviewEndpoint());

        keyRoutes.MapGet("/{id:guid}/requests", async (Guid id, int? limit, HttpContext http, ReviewViewer viewer, ByoaKeyService service,
            CancellationToken ct) =>
        {
            ByoaRequest.RefuseKey(http, "Reading a BYOA key's history");
            return Results.Ok(await service.ListRequestsAsync(viewer.Login, id, limit, ct));
        }).WithMetadata(new RepositoryReviewEndpoint());

        // The guides as Markdown outside /api, for agents (`curl {base}/byoa/reviews.md`). They carry no data.
        app.MapGet("/byoa/{area}.md", (string area, HttpContext http, IOptions<ReviewSettings> review) =>
            Guide(area, BaseUrl(http, review.Value, null))).WithTags("BYOA");
    }

    private static IResult Guide(string area, string baseUrl)
    {
        // GitHub #241: the configuration guides are served beside the usage guides, at the same addresses.
        if (ByoaGuides.Find(area) is { } guide)
            return Results.Text(ByoaGuides.Render(guide, baseUrl), MarkdownContentType);
        var config = ConfigGuides.Find(area) ?? throw new NotFoundException("BYOA guide", area);
        return Results.Text(ConfigGuides.Render(config, baseUrl), MarkdownContentType);
    }

    private static ByoaIndexDto Index(string baseUrl, string? query)
    {
        var root = baseUrl.TrimEnd('/');
        var q = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        return new ByoaIndexDto(
            ByoaAuth.HeaderName,
            ByoaKeyFormat.EnvironmentVariable,
            $"{root}/api/byoa/scopes",
            $"{root}/api/byoa/auth",
            ByoaGuides.All.Select(g => new ByoaGuideSummaryDto(
                g.Area, g.Title, g.Summary, g.Scopes, $"{root}/byoa/{g.Area}.md", $"{root}/byoa/{g.Area}")).ToList(),
            q,
            q is null
                ? null
                : ByoaGuides.Search(q, root)
                    .Select(h => new ByoaSearchHitDto(h.Guide.Area, h.Guide.Title, h.Action, h.Request, h.Scope, $"{root}/byoa/{h.Guide.Area}.md"))
                    .ToList());
    }

    private sealed record GatewayView(string Mode, bool KeysReachApp, string TokenHeader, string ViewerHeader);

    private static GatewayView Gateway(HttpContext http, ReviewSettings review, ByoaSettings settings)
    {
        var headerName = string.IsNullOrWhiteSpace(review.ViewerHeaderName) ? ReviewViewer.HeaderName : review.ViewerHeaderName.Trim();
        var headerPresent = !string.IsNullOrWhiteSpace(http.Request.Headers[headerName].ToString());
        var mode = ByoaAuth.ResolveMode(settings.Gateway.Mode, review.Auth.IsGitHub, review.AllowViewerHeader && !review.Auth.IsGitHub, headerPresent);
        return new GatewayView(
            mode,
            ByoaAuth.KeysReachApp(mode, settings.Gateway.PassesApiKeyHeader),
            string.IsNullOrWhiteSpace(settings.Gateway.TokenHeader) ? "Authorization" : settings.Gateway.TokenHeader.Trim(),
            headerName);
    }

    private static ByoaAuthModeDto AuthMode(HttpContext http, ReviewSettings review, ByoaSettings settings, ReviewViewer viewer)
    {
        var gateway = Gateway(http, review, settings);
        var mode = gateway.Mode;
        var keysReachApp = gateway.KeysReachApp;
        // GitHub #133: the page's own request carried a non-key Authorization (a company proxy): only its scheme.
        var proxyScheme = ByoaRequest.ProxyAuthorizationScheme(http.Request);
        // GitHub #208: behind a header-identity gateway, a bearer on the browser's request is the gateway's forwarded
        // access token (forwardAccessToken). Only its presence and expiry are reported, never the token.
        var forwarded = mode == ByoaAuth.Modes.HeaderIdentity ? ByoaRequest.ForwardedAccessToken(http.Request) : null;
        var baseUrl = string.IsNullOrWhiteSpace(review.PublicBaseUrl) ? null : review.PublicBaseUrl.TrimEnd('/');
        var host = baseUrl is not null && Uri.TryCreate(baseUrl, UriKind.Absolute, out var publicUri) ? publicUri.Host : http.Request.Host.Host;
        return new ByoaAuthModeDto(
            mode,
            ByoaAuth.HeaderName,
            ByoaKeyFormat.EnvironmentVariable,
            keysReachApp,
            // Shown whenever the agent needs an identity-provider token: keys do not reach the app, or a proxy wants one.
            keysReachApp && proxyScheme is null ? null : settings.Gateway.DeviceFlowCommand,
            gateway.TokenHeader,
            ByoaAuth.TokenEnvironmentVariable,
            baseUrl,
            viewer.Login,
            ByoaRequest.IsKeyRequest(http),
            proxyScheme,
            forwarded is not null,
            ByoaGateway.Setup(mode, settings.Gateway, forwarded is not null),
            ByoaGateway.CredentialSource(keysReachApp, settings.Gateway, forwarded is not null),
            ByoaGateway.JwtExpiry(forwarded)?.UtcDateTime,
            mode == ByoaAuth.Modes.HeaderIdentity ? ByoaGateway.EnvoyKeyPassThroughSnippet(gateway.ViewerHeader, host) : null);
    }

    /// <summary>
    /// The address placeholders are filled with: an explicit absolute http(s) <paramref name="requested"/> (the UI passes
    /// its own origin), else <c>Review:PublicBaseUrl</c>, else the request's own scheme and host.
    /// </summary>
    internal static string BaseUrl(HttpContext http, ReviewSettings review, string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested)
            && Uri.TryCreate(requested, UriKind.Absolute, out var asked)
            && (asked.Scheme == Uri.UriSchemeHttps || asked.Scheme == Uri.UriSchemeHttp))
            return asked.GetLeftPart(UriPartial.Authority);
        if (!string.IsNullOrWhiteSpace(review.PublicBaseUrl))
            return review.PublicBaseUrl.TrimEnd('/');
        return $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}".TrimEnd('/');
    }
}
