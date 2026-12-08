namespace Antiphon.Server.Application.Exceptions;

/// <summary>
/// GitHub #180: a request under a prefix the server owns (<c>/api</c>, <c>/hubs</c>, ...) that no route matches. It is a 404
/// with code <c>route_not_found</c>, a detail naming the method and path, and a pointer to the BYOA index for agents, never
/// the client's index.html with 200. A BYOA key whose route table refuses the request (fail closed) gets the same body with
/// 403. A wrong method on a route that exists is not this: routing answers it with 405.
/// </summary>
public sealed class RouteNotFoundException : HttpException
{
    public const string RouteNotFoundCode = "route_not_found";

    /// <summary>Where an agent finds the guides and the routes a key may call.</summary>
    public const string AgentGuidePath = "/api/byoa";

    public RouteNotFoundException(string method, string path, int statusCode = 404)
        : base(statusCode, Describe(method, path), RouteNotFoundCode,
            new Dictionary<string, object?> { ["agentGuide"] = AgentGuidePath })
    {
        Method = method.ToUpperInvariant();
        Path = path;
    }

    /// <summary>The request's method, upper case. GitHub #203: the 404 is logged as one line naming it and the path.</summary>
    public string Method { get; }

    public string Path { get; }

    public static string Describe(string method, string path) =>
        $"No API route {method.ToUpperInvariant()} {path}. Agents: GET {AgentGuidePath} lists the guides and the routes a key may call.";
}
