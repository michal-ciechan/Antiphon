using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Api.Byoa;

/// <summary>
/// GitHub #113: what the BYOA key pipeline leaves on a request, and the one check a handler adds when its route row is
/// not the whole story (<c>POST /api/review-runs</c> needs <c>reviews.write</c> unless the body asks for a dry run).
/// Every member is a no-op for a request made without a key.
/// </summary>
public static class ByoaRequest
{
    public const string KeyItem = "Antiphon.Byoa.Key";
    public const string FailureCodeItem = "Antiphon.Byoa.FailureCode";

    /// <summary>The authenticated key, or null when the request carried none.</summary>
    public static ByoaKeyIdentity? Key(HttpContext context) =>
        context.User.Identity is { IsAuthenticated: true, AuthenticationType: ByoaAuth.Scheme }
            ? context.Items[KeyItem] as ByoaKeyIdentity
            : null;

    public static bool IsKeyRequest(HttpContext context) => Key(context) is not null;

    /// <summary>Refuses a key request whose key does not grant <paramref name="scope"/> (fail closed).</summary>
    public static void RequireScope(HttpContext context, string scope)
    {
        if (Key(context) is { } key && !ByoaScopes.Grants(key.Scopes, scope))
            throw new ForbiddenException(
                $"This request needs the BYOA scope {scope}; the key '{key.Name}' holds {Describe(key.Scopes)}.",
                "byoa_scope_required");
    }

    /// <summary>Refuses any key request: the route is for a signed-in person only.</summary>
    public static void RefuseKey(HttpContext context, string what)
    {
        if (IsKeyRequest(context))
            throw new ForbiddenException($"{what} is kept out of reach of a BYOA key; sign in to do it.", "byoa_key_not_allowed");
    }

    public static string Describe(IReadOnlyCollection<string> scopes) =>
        scopes.Count == 0 ? "no scopes" : string.Join(", ", scopes);
}
