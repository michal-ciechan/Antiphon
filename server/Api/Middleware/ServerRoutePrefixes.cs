namespace Antiphon.Server.Api.Middleware;

/// <summary>
/// GitHub #180: the path prefixes the server owns. The client never routes under them, so a request there that no endpoint
/// matches is a JSON 404 (<see cref="Application.Exceptions.RouteNotFoundException"/>), and only other paths fall back to
/// the client's index.html. <c>/byoa</c> is not one: <c>/byoa/{area}.md</c> is a server route but <c>/byoa/{area}</c> and
/// <c>/byoa/keys</c> are client pages.
/// </summary>
public static class ServerRoutePrefixes
{
    public static IReadOnlyList<string> Owned { get; } = ["/api", "/hubs", "/hangfire", "/metrics", "/health"];

    public static bool Owns(PathString path) =>
        Owned.Any(prefix => path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase));
}
