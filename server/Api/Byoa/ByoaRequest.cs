using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;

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

    /// <summary>The <c>Authorization</c> scheme that may carry a key (GitHub #133).</summary>
    public const string BearerScheme = "Bearer";

    /// <summary>The response property that carries <see cref="ByoaAuth.ApprovalHint"/>.</summary>
    public const string HintProperty = "hint";

    /// <summary>
    /// GitHub #133: 200 with <paramref name="value"/>; for a key request on an approving action, the same JSON object with a
    /// <c>hint</c> property (<see cref="ByoaAuth.ApprovalHint"/>) added. A request made without a key gets the plain value.
    /// </summary>
    public static IResult OkWithApprovalHint<T>(HttpContext context, T value, bool approving = true) where T : notnull
    {
        if (!approving || !IsKeyRequest(context))
            return Results.Ok(value);
        var options = context.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        if (JsonSerializer.SerializeToNode(value, options) is not JsonObject json)
            return Results.Ok(value);
        json[HintProperty] = ByoaAuth.ApprovalHint;
        return Results.Json(json, options);
    }

    /// <summary>
    /// GitHub #133: the key a request presents, from <c>X-Antiphon-Api-Key</c> or from <c>Authorization: Bearer byoa_...</c>.
    /// A bearer token that does not start with <c>byoa_</c> (an identity-provider token a gateway reads) is not a key and is
    /// left alone. Both headers at once, or more than one key, is refused as invalid rather than resolved by picking one.
    /// </summary>
    public static PresentedByoaKey ReadKey(HttpRequest request)
    {
        var bearer = BearerKeys(request.Headers.Authorization);
        var hasHeader = request.Headers.TryGetValue(ByoaAuth.HeaderName, out var values);
        if (!hasHeader && bearer.Count == 0)
            return PresentedByoaKey.None;
        if (hasHeader && bearer.Count > 0)
            return PresentedByoaKey.Invalid("Send the BYOA key in one header, X-Antiphon-Api-Key or Authorization: Bearer, not both.");
        if (hasHeader)
            return values.Count == 1 ? PresentedByoaKey.Of(values[0]) : PresentedByoaKey.Invalid("Send exactly one X-Antiphon-Api-Key header.");
        return bearer.Count == 1 ? PresentedByoaKey.Of(bearer[0]) : PresentedByoaKey.Invalid("Send exactly one Authorization: Bearer key.");
    }

    /// <summary>Whether the request presents a key in either header, well formed or not (the key gate then owns it).</summary>
    public static bool CarriesKey(HttpRequest request) => ReadKey(request).Present;

    /// <summary>The <c>byoa_</c> tokens among the <c>Authorization: Bearer</c> values; other schemes and tokens are not keys.</summary>
    internal static List<string> BearerKeys(Microsoft.Extensions.Primitives.StringValues authorization)
    {
        var keys = new List<string>();
        foreach (var value in authorization)
        {
            var text = value?.Trim();
            if (string.IsNullOrEmpty(text) || text.Length <= BearerScheme.Length
                || !text.StartsWith(BearerScheme, StringComparison.OrdinalIgnoreCase) || !char.IsWhiteSpace(text[BearerScheme.Length]))
                continue;
            var token = text[BearerScheme.Length..].Trim();
            if (token.StartsWith(ByoaKeyFormat.KeyPrefix, StringComparison.Ordinal))
                keys.Add(token);
        }

        return keys;
    }

    /// <summary>
    /// GitHub #133: the scheme (first token, such as <c>Bearer</c>, <c>Negotiate</c> or <c>Basic</c>) of an
    /// <c>Authorization</c> header that is not a BYOA key, such as one a company proxy authenticates with; null when the
    /// request has none or its <c>Authorization</c> carries a <c>byoa_</c> key. Only the scheme, never the credential.
    /// </summary>
    public static string? ProxyAuthorizationScheme(HttpRequest request)
    {
        var authorization = request.Headers.Authorization;
        if (BearerKeys(authorization).Count > 0)
            return null;
        foreach (var value in authorization)
        {
            var text = value?.Trim();
            if (string.IsNullOrEmpty(text))
                continue;
            var end = 0;
            while (end < text.Length && !char.IsWhiteSpace(text[end]))
                end++;
            // A scheme is a short RFC 9110 token followed by the credential. A lone token may be a bare credential, so it
            // is never repeated back; nor is anything that is not a token.
            var scheme = text[..end];
            if (end < text.Length && scheme.Length <= 32 && scheme.All(IsTokenChar))
                return scheme;
        }

        return null;
    }

    /// <summary>
    /// GitHub #208: the access token an authenticating gateway forwarded with the browser's request (Envoy's
    /// forward-access-token option): the one <c>Authorization: Bearer</c> value that is not a <c>byoa_</c> key; null
    /// without one, or with several. Callers must never log it.
    /// </summary>
    public static string? ForwardedAccessToken(HttpRequest request)
    {
        string? found = null;
        foreach (var value in request.Headers.Authorization)
        {
            var text = value?.Trim();
            if (string.IsNullOrEmpty(text) || text.Length <= BearerScheme.Length
                || !text.StartsWith(BearerScheme, StringComparison.OrdinalIgnoreCase) || !char.IsWhiteSpace(text[BearerScheme.Length]))
                continue;
            var token = text[BearerScheme.Length..].Trim();
            if (token.Length == 0 || token.StartsWith(ByoaKeyFormat.KeyPrefix, StringComparison.Ordinal))
                continue;
            if (found is not null)
                return null;
            found = token;
        }

        return found;
    }

    private static bool IsTokenChar(char c) => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c);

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

/// <summary>GitHub #133: what <see cref="ByoaRequest.ReadKey"/> found. <see cref="Key"/> is null when absent or refused.</summary>
public sealed record PresentedByoaKey(bool Present, string? Key, string? Error)
{
    public static readonly PresentedByoaKey None = new(false, null, null);

    public static PresentedByoaKey Of(string? key) => new(true, key, null);

    public static PresentedByoaKey Invalid(string error) => new(true, null, error);
}
