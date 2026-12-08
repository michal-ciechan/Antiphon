namespace Antiphon.Server.Api.Middleware;

/// <summary>
/// GitHub #180: the path prefixes the server owns. The client never routes under them, so a request there that no endpoint
/// matches is a JSON 404 (<see cref="Application.Exceptions.RouteNotFoundException"/>), and only other paths fall back to
/// the client's index.html. <c>/byoa</c> is not one: <c>/byoa/{area}.md</c> is a server route but <c>/byoa/{area}</c> and
/// <c>/byoa/keys</c> are client pages.
/// <para>
/// GitHub #203: <c>/metrics</c> is owned only while the Prometheus scrape endpoint is on
/// (<c>Observability:Metrics:Prometheus:Enabled</c>, default true). With it off the server serves nothing at <c>/metrics</c>,
/// so the prefix is given up rather than answering every scrape with a route_not_found.
/// </para>
/// </summary>
public sealed class ServerRoutePrefixes
{
    public const string Metrics = "/metrics";

    /// <summary>Every prefix the server can own; <see cref="Metrics"/> only while the Prometheus endpoint is on.</summary>
    public static IReadOnlyList<string> All { get; } = ["/api", "/hubs", "/hangfire", Metrics, "/health"];

    public ServerRoutePrefixes(bool metricsOwned)
    {
        MetricsOwned = metricsOwned;
        Owned = metricsOwned ? All : All.Where(prefix => prefix != Metrics).ToArray();
    }

    /// <summary>True when the Prometheus scrape endpoint is mapped at <see cref="Metrics"/>.</summary>
    public bool MetricsOwned { get; }

    public IReadOnlyList<string> Owned { get; }

    public bool Owns(PathString path) =>
        Owned.Any(prefix => path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase));
}
